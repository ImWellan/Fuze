using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed class SessionStore
{
    private readonly string _filePath;
    private readonly string _backupFilePath;
    private readonly string _lastValidatedPath;
    private readonly string[] _legacyFilePaths;
    private readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        // TryRead restores one property at a time and therefore has no
        // PlayerSession property attribute in scope for its type-only reads.
        Converters = { new NavigationRetentionDaysJsonConverter() }
    };
    private readonly NullabilityInfoContext _nullability = new();

    public SessionStore()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _filePath = Path.Combine(StorageRootService.Root, "session.json");
        _backupFilePath = _filePath + ".bak";
        _lastValidatedPath = _filePath + ".validated";
        _legacyFilePaths = StorageRootService.Mode == StorageMode.AppData
            ? [
                Path.Combine(appData, "Fuse", "session.json"),
                Path.Combine(appData, "FusePlayer", "session.json")
              ]
            : [];
    }

    public bool HasUnreadableCurrentConfiguration()
    {
        if (!File.Exists(_filePath)) return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_filePath));
            return document.RootElement.ValueKind != JsonValueKind.Object;
        }
        catch (Exception error) when (error is IOException or JsonException or
                                      UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("SETTINGS_VALIDATION_FAILED",
                $"file=session.json error={error}");
            return true;
        }
    }

    // Same durable session and validation as the full preferences load. Only
    // materialize the theme and UI locale: no repository, SQL or media models.
    private sealed class StartupThemeEnvelope
    {
        public StartupThemeEnvelope() { }
        public ThemeSettings? Theme { get; set; }
        public string? InterfaceLanguage { get; set; }
    }

    internal async Task<(ThemeSettings Theme, string Source, string? Language)> LoadStartupThemeAsync(CancellationToken cancellation)
    {
        foreach (var path in new[] { _filePath, _backupFilePath }
                     .Concat(_legacyFilePaths.SelectMany(path => new[] { path, path + ".bak" })))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(path)) continue;
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var envelope = await JsonSerializer.DeserializeAsync<StartupThemeEnvelope>(stream, _options, cancellation)
                    .ConfigureAwait(false);
                if (envelope is not null)
                    return ((envelope.Theme ?? new ThemeSettings()).ValidatedCopy(), Path.GetFileName(path), envelope.InterfaceLanguage);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                         ArgumentException or NotSupportedException)
            {
                // An invalid preference must never prevent startup. Normal
                // recovery logs the complete configuration error later.
            }
        }
        return (new ThemeSettings(), "defaults_or_unreadable", null);
    }

    public PlayerSession Load()
    {
        UiPerformanceTrace.Event("SETTINGS_LOAD_START");
        // Read the current file first. If it was interrupted while being
        // written, fall back to the last known-good backup instead of
        // returning an empty session that could overwrite the user's data
        // when the window closes.
        var current = TryRead(_filePath);
        if (current is not null)
        {
            UiPerformanceTrace.Event("SETTINGS_LOAD_COMPLETE", "source=session.json");
            return current;
        }

        var backup = TryRead(_backupFilePath);
        if (backup is not null)
        {
            UiPerformanceTrace.Event("SETTINGS_RECOVERY_USED", "source=session.json.bak");
            return backup;
        }

        foreach (var legacyPath in _legacyFilePaths)
        {
            var legacy = TryRead(legacyPath) ?? TryRead(legacyPath + ".bak");
            if (legacy is not null)
            {
                UiPerformanceTrace.Event("SETTINGS_RECOVERY_USED",
                    $"source={Path.GetFileName(Path.GetDirectoryName(legacyPath))}/session.json");
                return legacy;
            }
        }

        UiPerformanceTrace.Event("SETTINGS_LOAD_COMPLETE", "source=defaults");
        return new PlayerSession();
    }

    // Startup must not silently turn malformed authoritative collections into
    // empty defaults that a later normal shutdown could persist over them.
    internal PlayerSession LoadForStartup()
    {
        string path = _filePath;
        string json;
        try { json = File.ReadAllText(path); }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            path = _backupFilePath;
            try { json = File.ReadAllText(path); }
            catch (Exception noBackup) when (noBackup is FileNotFoundException or DirectoryNotFoundException)
            { return Load(); } // genuinely absent, not an access-denied fallback
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("La configuration doit être un objet.");
            var properties = typeof(PlayerSession).GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.SetMethod is not null).ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var saved in document.RootElement.EnumerateObject())
                if (properties.TryGetValue(saved.Name, out var property) &&
                    saved.Value.ValueKind == JsonValueKind.Null && !AcceptsNull(property))
                    throw new JsonException("Paramètre invalide : " + property.Name);
            // The model is the source of truth for value conversion, including
            // property-specific converters. A second type-only read can reject
            // valid values before the actual model has a chance to read them.
            var validated = JsonSerializer.Deserialize<PlayerSession>(json, _options)
                ?? throw new JsonException("Configuration vide.");
            // Use this exact validated snapshot, not a second racing read.
            return validated;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            // Preserve even the broken input before offering recovery. Do NOT
            // overwrite it with a reduced/empty session, or alter the backup.
            var copy = path + ".before-startup-recovery-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
            try { File.Copy(path, copy, overwrite: false); }
            catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
            { UiPerformanceTrace.Event("STARTUP_PREFERENCES_BACKUP_FAILED", backupError.ToString()); }
            throw new InvalidDataException("Préférences invalides ; original conservé. Le mode sécurisé permet de consulter le diagnostic sans les réécrire.", error);
        }
    }

    /// <summary>
    /// Safe mode never promotes its temporary settings to session.json. The
    /// current session supplies libraries, playlists and watch state; only
    /// configuration properties may come from the last validated startup.
    /// </summary>
    public PlayerSession LoadForSafeMode(bool reduced = false)
    {
        var current = TryRead(_filePath);
        if (File.Exists(_filePath))
        {
            try
            {
                var diagnostic = Path.Combine(Path.GetDirectoryName(_filePath)!,
                    current is null ? "session.invalid." : "session.recovery.") +
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json";
                File.Copy(_filePath, diagnostic, overwrite: false);
                UiPerformanceTrace.Event("SAFE_MODE_CONFIG_ISOLATED",
                    Path.GetFileName(diagnostic));
            }
            catch (Exception error) when (error is IOException or
                                          UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("SAFE_MODE_CONFIG_ISOLATION_FAILED",
                    error.ToString());
            }
        }
        var session = current ?? TryRead(_backupFilePath) ?? new PlayerSession();
        // A second safe-mode crash may implicate even the last validated
        // settings. Use defaults only for temporary configuration, never for
        // media and relations retained from the current durable session.
        var validated = reduced ? new PlayerSession() : TryRead(_lastValidatedPath);
        if (validated is not null)
        {
            foreach (var property in typeof(PlayerSession).GetProperties(
                         BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.SetMethod is null ||
                    SafeModePreservedSessionFields.Contains(property.Name))
                    continue;
                try { property.SetValue(session, property.GetValue(validated)); }
                catch (Exception error)
                {
                    UiPerformanceTrace.Event("SETTINGS_VALIDATION_FAILED",
                        $"parameter={property.Name} fallback=current " +
                        $"error={error.GetType().Name}");
                }
            }
            UiPerformanceTrace.Event("SAFE_MODE_LAST_VALID_SETTINGS_LOADED",
                reduced ? "temporary_defaults" :
                    Path.GetFileName(_lastValidatedPath));
        }
        session.SelectedLibraryName = string.Empty;
        session.LastMediaLocation = null;
        session.SelectedIndex = -1;
        session.PlaylistVisible = false;
        return session;
    }

    private static readonly HashSet<string> SafeModePreservedSessionFields =
        new(StringComparer.Ordinal)
        {
            nameof(PlayerSession.MediaStateRevision),
            nameof(PlayerSession.Playlist),
            nameof(PlayerSession.CustomPlaylists),
            nameof(PlayerSession.CustomPlaylistResumes),
            nameof(PlayerSession.Libraries),
            nameof(PlayerSession.ReorderTestLibrariesProvisioned),
            nameof(PlayerSession.TemporaryTestPlaylistsProvisioned),
            nameof(PlayerSession.PendingLibrarySynchronization),
            nameof(PlayerSession.SelectedLibraryName),
            nameof(PlayerSession.LibraryFolderPickerPath),
            nameof(PlayerSession.LibraryFolders),
            nameof(PlayerSession.SelectedIndex),
            nameof(PlayerSession.PlaylistVisible),
            nameof(PlayerSession.LastMediaLocation),
            nameof(PlayerSession.LastMediaPositionMilliseconds),
            nameof(PlayerSession.RecentMedia),
            nameof(PlayerSession.RecentMediaLastOpenedUtc),
            nameof(PlayerSession.MediaPlaybackPreferences),
            nameof(PlayerSession.SeriesTrackPreferences),
            nameof(PlayerSession.LibraryMediaProgress)
        };

    public void MarkCurrentValidated()
    {
        try
        {
            if (TryRead(_filePath) is null) return;
            var temporary = _lastValidatedPath + ".tmp";
            File.Copy(_filePath, temporary, overwrite: true);
            File.Move(temporary, _lastValidatedPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("SAFE_MODE_VALIDATED_SETTINGS_WRITE_FAILED",
                error.ToString());
        }
    }

    public bool Save(PlayerSession session)
    {
        return SaveToPath(_filePath, session);
    }

    /// <summary>Change lightweight shell preferences; never replay a media/playlist snapshot into SQLite.</summary>
    public bool SaveInterfacePresentation(ThemeSettings theme, ContextMenuSettings menus,
        CardQuickActionSettings quickActions, TextDisclosureSettings textDisclosure, BigInteger? navigationHistoryRetentionDays = null)
    {
        var session = TryRead(_filePath) ?? TryRead(_backupFilePath);
        if (session is null)
        {
            if (File.Exists(_filePath) || File.Exists(_backupFilePath)) return false;
            session = Load();
        }
        session.Theme = theme.ValidatedCopy();
        session.ContextMenus = ContextMenuCatalog.Normalize(menus);
        session.CardQuickActions = CardQuickActionCatalog.Normalize(quickActions);
        session.TextDisclosure = textDisclosure;
        if (navigationHistoryRetentionDays is { } days)
            session.NavigationHistoryRetentionDays = BigInteger.Max(BigInteger.Zero, days);
        return SaveToPath(_filePath, session);
    }

    /// <summary>Persist only the information-window mode, preserving all other preferences and media state.</summary>
    public bool SaveMediaInformationPresentation(bool showAdditionalInformation)
    {
        var session = TryRead(_filePath) ?? TryRead(_backupFilePath);
        if (session is null)
        {
            if (File.Exists(_filePath) || File.Exists(_backupFilePath)) return false;
            session = Load();
        }
        session.ShowAdditionalMediaInformation = showAdditionalInformation;
        return SaveToPath(_filePath, session);
    }

    /// <summary>Persist only statistics presentation, preserving the latest catalogue checkpoint.</summary>
    public bool SaveStatisticsPresentation(StatisticsViewSettings settings)
    {
        var session = TryRead(_filePath) ?? TryRead(_backupFilePath);
        if (session is null)
        {
            if (File.Exists(_filePath) || File.Exists(_backupFilePath)) return false;
            session = Load();
        }
        session.StatisticsView = settings.ValidatedCopy();
        return SaveToPath(_filePath, session);
    }

    /// <summary>Persist only list ordering; never rewrite catalogue or unrelated setting drafts.</summary>
    public bool SaveInterfaceOrder(IReadOnlyList<string> homeOrder, ContextMenuSettings menus,
        CardQuickActionSettings quickActions)
    {
        var session = TryRead(_filePath) ?? TryRead(_backupFilePath);
        if (session is null)
        {
            if (File.Exists(_filePath) || File.Exists(_backupFilePath)) return false;
            session = Load();
        }
        session.HomeSections = HomeSectionSettingsCatalog.Normalize(session.HomeSections)
            .OrderBy(section => homeOrder.ToList().IndexOf(section.Id) is var index && index >= 0 ? index : int.MaxValue).ToList();
        var existing = ContextMenuCatalog.Normalize(session.ContextMenus);
        foreach (var profile in existing.Profiles)
        {
            var draft = menus.Profiles.FirstOrDefault(candidate => candidate.Context == profile.Context);
            if (draft is null) continue;
            foreach (var action in profile.Actions)
                action.Order = draft.Actions.FirstOrDefault(candidate => candidate.ActionId == action.ActionId)?.Order ?? action.Order;
        }
        session.ContextMenus = existing;
        session.CardQuickActions = CardQuickActionCatalog.Normalize(quickActions);
        return SaveToPath(_filePath, session);
    }

    /// <summary>
    /// Exporte uniquement la configuration de Fuze. La file, la position
    /// courante et l'historique restent locaux à l'ordinateur et ne sont pas
    /// inclus dans le fichier partagé.
    /// </summary>
    public bool TryExportSettings(string destinationPath, PlayerSession snapshot)
    {
        try
        {
            var path = Path.GetFullPath(destinationPath);
            if (string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, _backupFilePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, _lastValidatedPath, StringComparison.OrdinalIgnoreCase))
                return false;
            return SaveToPath(path, snapshot, PlayerSettingsTransfer.CreateExport(snapshot, _options));
        }
        catch
        {
            return false;
        }
    }

    public bool TryImportSettings(string sourcePath, PlayerSession destination, out int importedCount) =>
        PlayerSettingsTransfer.TryRead(sourcePath, destination, _options, out importedCount);

    private bool SaveToPath(string targetPath, PlayerSession session, System.Text.Json.Nodes.JsonObject? export = null)
    {
        var temporaryPath = string.Empty;
        try
        {
            UiPerformanceTrace.Event("SETTINGS_WRITE_START",
                Path.GetFileName(targetPath));
            var fullPath = Path.GetFullPath(targetPath);
            var directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            var json = export?.ToJsonString(_options) ?? JsonSerializer.Serialize(session, _options);
            // Écriture atomique : une fermeture brutale ne doit pas laisser un
            // session.json vide ou partiellement écrit.
            temporaryPath = fullPath + ".tmp";
            File.WriteAllText(temporaryPath, json);

            // Keep the previous main session as a recovery point. This is
            // intentionally best-effort: a backup failure must not prevent a
            // normal save from succeeding.
            if (string.Equals(fullPath, _filePath, StringComparison.OrdinalIgnoreCase)
                && File.Exists(fullPath))
            {
                try
                {
                    File.Copy(fullPath, _backupFilePath, true);
                }
                catch
                {
                    // Recovery remains opportunistic.
                }
            }

            File.Move(temporaryPath, fullPath, true);
            UiPerformanceTrace.Event("SETTINGS_WRITE_COMPLETE",
                Path.GetFileName(targetPath));
            return true;
        }
        catch (Exception exception)
        {
            UiPerformanceTrace.Event("SETTINGS_WRITE_FAILED",
                $"file={Path.GetFileName(targetPath)} error={exception}");
            // Une erreur de persistance ne doit jamais interrompre la lecture.
            if (!string.IsNullOrWhiteSpace(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                    // Le nettoyage est opportuniste.
                }
            }

            return false;
        }
    }

    private PlayerSession? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var json = File.ReadAllText(path);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                UiPerformanceTrace.Event("SETTINGS_VALIDATION_FAILED",
                    $"source={Path.GetFileName(path)} parameter=<root> fallback=next-source");
                return null;
            }

            UiPerformanceTrace.Event("SETTINGS_FILE_READ", Path.GetFileName(path));
            UiPerformanceTrace.Event("SETTINGS_MIGRATION_START",
                $"source={Path.GetFileName(path)}");
            var session = new PlayerSession();
            var properties = typeof(PlayerSession)
                .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.SetMethod is not null)
                .ToDictionary(property => property.Name,
                    StringComparer.OrdinalIgnoreCase);
            var accepted = 0;
            var rejected = 0;
            var unknown = 0;
            foreach (var storedProperty in document.RootElement.EnumerateObject())
            {
                if (!properties.TryGetValue(storedProperty.Name, out var property))
                {
                    unknown++;
                    continue;
                }

                try
                {
                    if (storedProperty.Value.ValueKind == JsonValueKind.Null &&
                        !AcceptsNull(property))
                    {
                        rejected++;
                        LogRejectedSetting(path, property.Name,
                            storedProperty.Value, "default");
                        continue;
                    }

                    var value = JsonSerializer.Deserialize(
                        storedProperty.Value.GetRawText(), property.PropertyType,
                        _options);
                    if (value is null && !AcceptsNull(property))
                    {
                        rejected++;
                        LogRejectedSetting(path, property.Name,
                            storedProperty.Value, "default");
                        continue;
                    }

                    property.SetValue(session, value);
                    accepted++;
                }
                catch (Exception exception)
                {
                    rejected++;
                    LogRejectedSetting(path, property.Name,
                        storedProperty.Value,
                        $"default error={exception}");
                }
            }

            UiPerformanceTrace.Event("SETTINGS_MIGRATION_COMPLETE",
                $"source={Path.GetFileName(path)} accepted={accepted} " +
                $"rejected={rejected} unknown={unknown}");
            return session;
        }
        catch (Exception exception)
        {
            UiPerformanceTrace.Event("SETTINGS_VALIDATION_FAILED",
                $"source={Path.GetFileName(path)} parameter=<file> " +
                $"fallback=next-source error={exception}");
            return null;
        }
    }

    private bool AcceptsNull(PropertyInfo property) =>
        Nullable.GetUnderlyingType(property.PropertyType) is not null ||
        (!property.PropertyType.IsValueType &&
         _nullability.Create(property).WriteState == NullabilityState.Nullable);

    private static void LogRejectedSetting(string path, string property,
        JsonElement storedValue, string fallback)
    {
        var sensitive = property.Contains("key", StringComparison.OrdinalIgnoreCase) ||
            property.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            property.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            property.Contains("path", StringComparison.OrdinalIgnoreCase) ||
            property.Contains("folder", StringComparison.OrdinalIgnoreCase) ||
            property.Contains("location", StringComparison.OrdinalIgnoreCase);
        var oldValue = sensitive
            ? "<redacted>"
            : storedValue.GetRawText();
        if (oldValue.Length > 120)
            oldValue = oldValue[..120] + "…";

        UiPerformanceTrace.Event("SETTINGS_VALIDATION_FAILED",
            $"source={Path.GetFileName(path)} parameter={property} " +
            $"old_value={oldValue} fallback={fallback}");
    }
}
