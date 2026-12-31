using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Diagnostics;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public enum FuzeBackupKind { Automatic, Manual, PreOperation }
public enum FuzeRestoreScope { All, Media, Playlists, Settings, Progress }

public sealed class FuzeBackupPreferences
{
    public string Frequency { get; set; } = "weekly";
    public int RetentionCount { get; set; } = 10;
    public int UndoRetentionDays { get; set; } = 7;
    public string DirectoryPath { get; set; } = string.Empty;
}

public sealed class FuzeBackupFile
{
    public string Name { get; set; } = string.Empty;
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed record FuzeBackupMedia(string MediaId, string Title, string FilePath)
{
    public string Display => $"{Title} · {Path.GetFileName(FilePath)}";
}

public sealed class FuzeBackupArtwork
{
    public string OriginalPath { get; set; } = string.Empty;
    public string EntryName { get; set; } = string.Empty;
}

public sealed class FuzeBackupManifest
{
    public int FormatVersion { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string FuseVersion { get; set; } = string.Empty;
    public int DatabaseSchemaVersion { get; set; }
    public FuzeBackupKind Kind { get; set; }
    public string Reason { get; set; } = string.Empty;
    public List<FuzeBackupFile> Files { get; set; } = [];
    public List<FuzeBackupArtwork> Artwork { get; set; } = [];
    public long ContentSizeBytes { get; set; }
    public bool Validated { get; set; }
}

/// <summary>
/// Captures only durable user state. SQLite's online backup API provides one
/// coherent database image even when Fuze Library is writing in WAL mode.
/// Incomplete .pending files are never listed as restorable snapshots.
/// </summary>
public sealed class FuzeBackupService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
    private static readonly string DataDirectory = StorageRootService.Root;
    private static readonly string PreferencesPath = Path.Combine(DataDirectory,
        "backup-preferences.json");
    private static readonly string DefaultDirectory = StorageRootService.BackupsRoot;
    public static bool RestorationAppliedThisProcess { get; private set; }
    public static bool RestorationInProgress { get; private set; }
    public static bool IsBusy => Gate.CurrentCount == 0 || RestorationInProgress;
    private static string? _restoringSnapshotPath;

    private static FuzeBackupPreferences ReadPreferences()
    {
        try
        {
            return Normalize(JsonSerializer.Deserialize<FuzeBackupPreferences>(
                File.ReadAllText(PreferencesPath), JsonOptions) ?? throw new JsonException());
        }
        catch (FileNotFoundException) { return new(); }
    }

    public static FuzeBackupPreferences LoadPreferences()
    {
        try
        {
            return ReadPreferences();
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or JsonException or
                                          ArgumentException or NotSupportedException)
        {
            UiPerformanceTrace.Event("BACKUP_SETTINGS_RECOVERY", exception.Message);
            return new FuzeBackupPreferences();
        }
    }

    public static void SavePreferences(FuzeBackupPreferences preferences)
    {
        preferences = Normalize(preferences);
        Directory.CreateDirectory(DataDirectory);
        var temporary = PreferencesPath + ".pending";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences,
                JsonOptions));
            File.Move(temporary, PreferencesPath, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static FuzeBackupPreferences Normalize(FuzeBackupPreferences preferences)
    {
        preferences.Frequency = preferences.Frequency is "disabled" or "daily" or
            "weekly" ? preferences.Frequency : "weekly";
        preferences.RetentionCount = Math.Clamp(preferences.RetentionCount, 1, 100);
        preferences.UndoRetentionDays = Math.Clamp(preferences.UndoRetentionDays, 0, 999);
        if (!string.IsNullOrWhiteSpace(preferences.DirectoryPath))
        {
            try
            {
                if (!Path.IsPathFullyQualified(preferences.DirectoryPath))
                    preferences.DirectoryPath = string.Empty;
            }
            catch (Exception exception) when (exception is ArgumentException or
                                              NotSupportedException)
            {
                preferences.DirectoryPath = string.Empty;
            }
        }
        return preferences;
    }

    public static string GetDirectory(FuzeBackupPreferences? preferences = null) =>
        string.IsNullOrWhiteSpace(preferences?.DirectoryPath)
            ? DefaultDirectory : Path.GetFullPath(preferences.DirectoryPath);

    public static IReadOnlyList<(string Path, FuzeBackupManifest Manifest)> List(
        FuzeBackupPreferences? preferences = null)
    {
        var directory = GetDirectory(preferences ?? LoadPreferences());
        if (!Directory.Exists(directory))
            return [];
        var snapshots = new List<(string, FuzeBackupManifest)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.fuzebackup"))
            {
                try
                {
                    using var archive = ZipFile.OpenRead(path);
                    var manifest = ReadManifest(archive);
                    if (manifest is { Validated: true, FormatVersion: 1 })
                        snapshots.Add((path, manifest));
                }
                catch (Exception exception) when (exception is IOException or
                                                  UnauthorizedAccessException or
                                                  InvalidDataException or JsonException)
                {
                    UiPerformanceTrace.Event("BACKUP_VALIDATION_FAILED",
                        $"file={Path.GetFileName(path)} error={exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("BACKUP_LIST_FAILED", exception.Message);
        }
        return snapshots.OrderByDescending(item => item.Item2.CreatedUtc).ToArray();
    }

    public async Task<(string Path, FuzeBackupManifest Manifest)> CreateAsync(
        FuzeBackupKind kind, string reason, CancellationToken cancellation = default)
    {
        await Gate.WaitAsync(cancellation).ConfigureAwait(false);
        BackgroundTaskScheduler.OperationHandle? operation = null;
        try
        {
            // Scheduled and pre-operation backups already have a scheduler
            // parent. Manual backups otherwise ran in an invisible Task.Run.
            if (kind == FuzeBackupKind.Manual)
            {
                operation = BackgroundTaskScheduler.Shared.BeginOperation(
                    $"backup:manual:{Guid.NewGuid():N}", "backup.manual",
                    "Sauvegarde manuelle", BackgroundWorkPriority.UserSynchronization);
                operation.Report("Création et validation du snapshot");
            }
            var backup = await Task.Run(() => CreateCore(kind, reason, cancellation),
                cancellation).ConfigureAwait(false);
            operation?.Complete();
            return backup;
        }
        catch (OperationCanceledException)
        {
            operation?.Cancelled();
            throw;
        }
        catch (Exception error)
        {
            operation?.Fail(error.Message);
            throw;
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task CreateScheduledIfDueAsync(CancellationToken cancellation = default)
    {
        var preferences = LoadPreferences();
        if (preferences.Frequency == "disabled")
            return;
        var interval = preferences.Frequency == "daily"
            ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7);
        if (List(preferences).Any(item => item.Manifest.Kind == FuzeBackupKind.Automatic &&
            DateTime.UtcNow - item.Manifest.CreatedUtc < interval))
            return;
        await CreateAsync(FuzeBackupKind.Automatic, "Fréquence programmée",
            cancellation).ConfigureAwait(false);
    }

    private static (string Path, FuzeBackupManifest Manifest) CreateCore(
        FuzeBackupKind kind, string reason, CancellationToken cancellation)
    {
        var preferences = LoadPreferences();
        var directory = GetDirectory(preferences);
        Directory.CreateDirectory(directory);
        var manifest = new FuzeBackupManifest
        {
            Kind = kind,
            Reason = reason,
            FuseVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"
        };
        var temporaryDirectory = Path.Combine(directory, ".pending-" + manifest.Id);
        var pendingArchive = Path.Combine(directory, ".pending-" + manifest.Id + ".zip");
        var finalArchive = Path.Combine(directory,
            $"{manifest.CreatedUtc:yyyyMMdd-HHmmss}-{manifest.Id}.fuzebackup");
        UiPerformanceTrace.Event("BACKUP_START", $"id={manifest.Id} kind={kind} reason={reason}");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(temporaryDirectory);
            var databaseCopy = Path.Combine(temporaryDirectory, "catalog.db");
            FuzeCatalogDatabase.EnsureCreated();
            using (var source = FuzeCatalogDatabase.OpenConnection())
            using (var target = OpenDatabase(databaseCopy, SqliteOpenMode.ReadWriteCreate))
            {
                source.BackupDatabase(target);
                using var schema = source.CreateCommand();
                schema.CommandText = "PRAGMA user_version;";
                manifest.DatabaseSchemaVersion = Convert.ToInt32(schema.ExecuteScalar());
            }
            VerifyDatabase(databaseCopy);
            CopyValidSession(Path.Combine(temporaryDirectory, "session.json"));
            CopyIfExists(PreferencesPath,
                Path.Combine(temporaryDirectory, "backup-preferences.json"));
            CopyIfExists(FuzeStoragePaths.PreferencesPath,
                Path.Combine(temporaryDirectory, "storage-preferences.json"));
            CopyIfExists(Path.Combine(DataDirectory, "tmdb-token.dat"),
                Path.Combine(temporaryDirectory, "tmdb-token.dat"));
            CopyIfExists(Path.Combine(DataDirectory, "metadata", "library-index.json"),
                Path.Combine(temporaryDirectory, "library-index.json"));
            CopyIfExists(Path.Combine(DataDirectory, "metadata", "tmdb-metadata.json"),
                Path.Combine(temporaryDirectory, "tmdb-metadata.json"));
            CopyIfExists(Path.Combine(DataDirectory, "metadata", "tmdb-series-seasons.json"),
                Path.Combine(temporaryDirectory, "tmdb-series-seasons.json"));
            CopyIfExists(Path.Combine(DataDirectory, "metadata", "sync-problems.json"),
                Path.Combine(temporaryDirectory, "sync-problems.json"));
            CopyIfExists(Path.Combine(DataDirectory, "metadata", "sync-problems-ignored.json"),
                Path.Combine(temporaryDirectory, "sync-problems-ignored.json"));
            CollectUserArtwork(databaseCopy,
                Path.Combine(temporaryDirectory, "session.json"),
                Path.Combine(temporaryDirectory, "tmdb-series-seasons.json"),
                temporaryDirectory, manifest);
            cancellation.ThrowIfCancellationRequested();
            using (var archive = ZipFile.Open(pendingArchive, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(temporaryDirectory))
                {
                    var name = Path.GetFileName(file);
                    manifest.Files.Add(new FuzeBackupFile
                    {
                        Name = name,
                        Length = new FileInfo(file).Length,
                        Sha256 = HashFile(file)
                    });
                    archive.CreateEntryFromFile(file, name, CompressionLevel.Fastest);
                }
                manifest.ContentSizeBytes = manifest.Files.Sum(file => file.Length);
                manifest.Validated = true;
                var entry = archive.CreateEntry("manifest.json", CompressionLevel.Fastest);
                using var stream = entry.Open();
                JsonSerializer.Serialize(stream, manifest, JsonOptions);
            }
            Validate(pendingArchive);
            File.Move(pendingArchive, finalArchive);
            UiPerformanceTrace.Event("BACKUP_COMPLETE",
                $"id={manifest.Id} bytes={new FileInfo(finalArchive).Length}");
            if (kind != FuzeBackupKind.Manual)
                CleanupRetention(directory, preferences.RetentionCount);
            return (finalArchive, manifest);
        }
        catch (Exception exception)
        {
            UiPerformanceTrace.Event("BACKUP_VALIDATION_FAILED",
                $"id={manifest.Id} error={exception}");
            throw;
        }
        finally
        {
            try
            {
                if (File.Exists(pendingArchive)) File.Delete(pendingArchive);
                DeleteOwnedTemporaryDirectory(temporaryDirectory, directory);
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("BACKUP_TEMP_CLEANUP_FAILED",
                    exception.Message);
            }
        }
    }

    public static FuzeBackupManifest Validate(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var manifest = ReadManifest(archive) ?? throw new InvalidDataException(
            "Manifeste absent.");
        if (manifest.FormatVersion != 1 || !manifest.Validated ||
            manifest.Files.Count == 0)
            throw new InvalidDataException("Format de sauvegarde non compatible.");
        foreach (var item in manifest.Files)
        {
            if (Path.GetFileName(item.Name) != item.Name)
                throw new InvalidDataException("Chemin de sauvegarde invalide.");
            var entry = archive.GetEntry(item.Name) ?? throw new InvalidDataException(
                $"Fichier manquant : {item.Name}");
            using var stream = entry.Open();
            var checksum = Convert.ToHexString(SHA256.HashData(stream));
            if (entry.Length != item.Length || !string.Equals(checksum,
                    item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Checksum invalide : {item.Name}");
        }
        return manifest;
    }

    private static void CopyValidSession(string target)
    {
        foreach (var path in new[]
                 {
                     Path.Combine(DataDirectory, "session.json"),
                     Path.Combine(DataDirectory, "session.json.bak")
                 })
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var parsed = JsonDocument.Parse(File.ReadAllText(path));
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                    continue;
                File.Copy(path, target);
                return;
            }
            catch (JsonException)
            {
                // Try the last known-good session, not an invalid snapshot.
            }
        }
        throw new InvalidDataException("Aucune session Fuze valide à sauvegarder.");
    }

    private static FuzeBackupManifest? ReadManifest(ZipArchive archive)
    {
        var entry = archive.GetEntry("manifest.json");
        if (entry is null) return null;
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<FuzeBackupManifest>(stream, JsonOptions);
    }

    private static SqliteConnection OpenDatabase(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 30
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void VerifyDatabase(string path)
    {
        using var connection = OpenDatabase(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        if (!string.Equals(command.ExecuteScalar()?.ToString(), "ok",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("La copie SQLite est invalide.");
    }

    private static void CopyIfExists(string source, string target)
    {
        if (File.Exists(source)) File.Copy(source, target);
    }

    private static string HashFile(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void CollectUserArtwork(string databasePath,
        string sessionPath, string seasonsPath, string temporaryDirectory,
        FuzeBackupManifest manifest)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                !seen.Add(path)) return;
            var extension = Path.GetExtension(path);
            if (extension.Length is < 2 or > 8 ||
                extension.Any(character => !char.IsLetterOrDigit(character) && character != '.'))
                extension = ".img";
            var entryName = "artwork-" + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(path))).ToLowerInvariant() + extension;
            File.Copy(path, Path.Combine(temporaryDirectory, entryName));
            manifest.Artwork.Add(new FuzeBackupArtwork
            {
                OriginalPath = path,
                EntryName = entryName
            });
        }

        using (var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT payload FROM media_metadata;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var media = JsonSerializer.Deserialize<TmdbMediaMetadata>(
                        reader.GetString(0), JsonOptions);
                    if (media is null) continue;
                    if (media.UserEditedFields.HasFlag(TmdbMediaEditedFields.Poster))
                        Add(media.PosterLocalPath);
                    if (media.UserEditedFields.HasFlag(TmdbMediaEditedFields.Backdrop))
                        Add(media.BackdropLocalPath);
                }
                catch (JsonException)
                {
                    // An invalid single metadata payload cannot hide all other
                    // user artwork. SQLite itself is still backed up intact.
                }
            }
        }

        using var session = JsonDocument.Parse(File.ReadAllText(sessionPath));
        if (session.RootElement.TryGetProperty("CustomPlaylists", out var playlists) &&
            playlists.ValueKind == JsonValueKind.Array)
        {
            foreach (var playlist in playlists.EnumerateArray())
            {
                if (playlist.TryGetProperty("CustomImagePath", out var image) &&
                    image.ValueKind == JsonValueKind.String)
                    Add(image.GetString());
            }
        }

        if (File.Exists(seasonsPath))
        {
            var seasons = JsonSerializer.Deserialize<Dictionary<string,
                List<TmdbSeriesSeasonMetadata>>>(File.ReadAllText(seasonsPath),
                JsonOptions);
            foreach (var season in seasons?.Values.SelectMany(items => items) ?? [])
            {
                if (season.IsUserEdited) Add(season.PosterLocalPath);
            }
        }
    }

    private static void RestoreUserArtwork(string temporaryDirectory,
        FuzeBackupManifest manifest, FuzeRestoreScope scope, string? mediaId,
        string sessionPath)
    {
        if (manifest.Artwork.Count == 0) return;
        HashSet<string>? neededPaths = null;
        if (scope == FuzeRestoreScope.Media)
        {
            neededPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT m.poster_path, m.backdrop_path FROM media_metadata AS m
                JOIN media_entities AS e ON e.file_path=m.file_path
                WHERE e.media_id=$id;
                """;
            command.Parameters.AddWithValue("$id", mediaId!);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                if (!reader.IsDBNull(0)) neededPaths.Add(reader.GetString(0));
                if (!reader.IsDBNull(1)) neededPaths.Add(reader.GetString(1));
            }
        }
        else if (scope == FuzeRestoreScope.Playlists)
        {
            neededPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload FROM custom_playlists;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var payload = JsonNode.Parse(reader.GetString(0)) as JsonObject;
                var path = payload?["CustomImagePath"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(path)) neededPaths.Add(path);
            }
        }
        var artworkDirectory = Path.Combine(DataDirectory, "restored-artwork",
            manifest.Id);
        var replacement = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var artwork in manifest.Artwork)
        {
            if (neededPaths is not null && !neededPaths.Contains(artwork.OriginalPath))
                continue;
            var target = Path.Combine(artworkDirectory, artwork.EntryName);
            AtomicCopy(Path.Combine(temporaryDirectory, artwork.EntryName), target);
            replacement[artwork.OriginalPath] = target;
        }

        if (scope is FuzeRestoreScope.All or FuzeRestoreScope.Media)
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = scope == FuzeRestoreScope.Media
                ? """
                    SELECT m.file_path, m.payload, m.poster_path, m.backdrop_path
                    FROM media_metadata AS m JOIN media_entities AS e
                    ON e.file_path=m.file_path WHERE e.media_id=$id;
                    """
                : "SELECT file_path, payload, poster_path, backdrop_path FROM media_metadata;";
            if (scope == FuzeRestoreScope.Media)
                command.Parameters.AddWithValue("$id", mediaId!);
            var updates = new List<(string Path, string Payload, string? Poster, string? Backdrop)>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var poster = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var backdrop = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var changed = false;
                    var payload = JsonNode.Parse(reader.GetString(1)) as JsonObject;
                    if (payload is null) continue;
                    if (poster is not null && replacement.TryGetValue(poster, out var newPoster))
                    {
                        poster = newPoster;
                        payload["PosterLocalPath"] = newPoster;
                        changed = true;
                    }
                    if (backdrop is not null && replacement.TryGetValue(backdrop, out var newBackdrop))
                    {
                        backdrop = newBackdrop;
                        payload["BackdropLocalPath"] = newBackdrop;
                        changed = true;
                    }
                    if (changed)
                        updates.Add((reader.GetString(0), payload.ToJsonString(),
                            poster, backdrop));
                }
            }
            foreach (var item in updates)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE media_metadata SET payload=$payload, poster_path=$poster,
                        backdrop_path=$backdrop WHERE file_path=$path;
                    """;
                update.Parameters.AddWithValue("$payload", item.Payload);
                update.Parameters.AddWithValue("$poster", (object?)item.Poster ?? DBNull.Value);
                update.Parameters.AddWithValue("$backdrop", (object?)item.Backdrop ?? DBNull.Value);
                update.Parameters.AddWithValue("$path", item.Path);
                update.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        if (scope is FuzeRestoreScope.All or FuzeRestoreScope.Playlists)
        {
            using (var connection = FuzeCatalogDatabase.OpenConnection())
            using (var transaction = connection.BeginTransaction())
            {
                var updates = new List<(string Id, string Payload)>();
                using (var select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = "SELECT playlist_id, payload FROM custom_playlists;";
                    using var reader = select.ExecuteReader();
                    while (reader.Read())
                    {
                        var payload = JsonNode.Parse(reader.GetString(1)) as JsonObject;
                        var old = payload?["CustomImagePath"]?.GetValue<string>();
                        if (old is null || !replacement.TryGetValue(old, out var value))
                            continue;
                        payload!["CustomImagePath"] = value;
                        updates.Add((reader.GetString(0), payload.ToJsonString()));
                    }
                }
                foreach (var item in updates)
                {
                    using var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = "UPDATE custom_playlists SET payload=$payload WHERE playlist_id=$id;";
                    update.Parameters.AddWithValue("$payload", item.Payload);
                    update.Parameters.AddWithValue("$id", item.Id);
                    update.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            if (File.Exists(sessionPath))
            {
                var session = JsonNode.Parse(File.ReadAllText(sessionPath)) as JsonObject;
                if (session?["CustomPlaylists"] is JsonArray playlists)
                {
                    foreach (var playlist in playlists.OfType<JsonObject>())
                    {
                        var old = playlist["CustomImagePath"]?.GetValue<string>();
                        if (old is not null && replacement.TryGetValue(old, out var value))
                            playlist["CustomImagePath"] = value;
                    }
                    var temporary = sessionPath + ".restore-pending";
                    File.WriteAllText(temporary, session.ToJsonString(JsonOptions));
                    File.Move(temporary, sessionPath, true);
                }
            }
        }
        if (scope == FuzeRestoreScope.All)
        {
            var seasonsPath = Path.Combine(DataDirectory, "metadata",
                "tmdb-series-seasons.json");
            if (File.Exists(seasonsPath))
            {
                var seasons = JsonSerializer.Deserialize<Dictionary<string,
                    List<TmdbSeriesSeasonMetadata>>>(File.ReadAllText(seasonsPath),
                    JsonOptions);
                if (seasons is not null)
                {
                    var changed = false;
                    foreach (var season in seasons.Values.SelectMany(items => items))
                    {
                        if (season.IsUserEdited && season.PosterLocalPath is { } old &&
                            replacement.TryGetValue(old, out var value))
                        {
                            season.PosterLocalPath = value;
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        var temporary = seasonsPath + ".restore-pending";
                        File.WriteAllText(temporary,
                            JsonSerializer.Serialize(seasons, JsonOptions));
                        File.Move(temporary, seasonsPath, true);
                    }
                }
            }
        }
    }

    internal async Task<FuzePortableTransfer.ImportResult> ImportPortableTransferAsync(
        FuzePortableTransfer.Plan plan, SessionStore sessions, CancellationToken cancellation)
    {
        await Gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var safety = CreateCore(FuzeBackupKind.PreOperation, "Avant transfert de PC", cancellation);
                UiPerformanceTrace.Event("PORTABLE_TRANSFER_PREBACKUP_COMPLETE", $"id={safety.Manifest.Id}");
                cancellation.ThrowIfCancellationRequested();
                RestorationInProgress = true;
                var hostWasRunning = false;
                try
                {
                    hostWasRunning = QuiesceLibraryHost();
                    var result = FuzePortableTransfer.Apply(plan, sessions, cancellation);
                    RestorationAppliedThisProcess = true;
                    UiPerformanceTrace.Event("PORTABLE_TRANSFER_COMPLETE",
                        $"imported={result.Imported} retained_at_commit={result.Retained}");
                    return result;
                }
                catch
                {
                    if (hostWasRunning) RestartLibraryHost();
                    throw;
                }
                finally { RestorationInProgress = false; }
            }, cancellation).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    public async Task RestoreAsync(string snapshotPath, FuzeRestoreScope scope,
        string? mediaId = null, CancellationToken cancellation = default)
    {
        Volatile.Write(ref _restoringSnapshotPath, Path.GetFullPath(snapshotPath));
        var acquired = false;
        BackgroundTaskScheduler.OperationHandle? operation = null;
        try
        {
            await Gate.WaitAsync(cancellation).ConfigureAwait(false);
            acquired = true;
            operation = BackgroundTaskScheduler.Shared.BeginOperation(
                $"backup:restore:{Guid.NewGuid():N}", "backup.restore",
                "Restauration — " + scope,
                BackgroundWorkPriority.UserSynchronization, isCritical: true);
            operation.Report("Validation et restauration");
            await Task.Run(() => RestoreCore(snapshotPath, scope, mediaId,
                cancellation), cancellation).ConfigureAwait(false);
            operation.Complete();
        }
        catch (OperationCanceledException)
        {
            operation?.Cancelled();
            throw;
        }
        catch (Exception error)
        {
            operation?.Fail(error.Message);
            throw;
        }
        finally
        {
            Volatile.Write(ref _restoringSnapshotPath, null);
            if (acquired) Gate.Release();
        }
    }

    private static void RestoreCore(string snapshotPath, FuzeRestoreScope scope,
        string? mediaId, CancellationToken cancellation)
    {
        var fullSnapshotPath = Path.GetFullPath(snapshotPath);
        UiPerformanceTrace.Event("RESTORE_START", $"scope={scope} file={Path.GetFileName(fullSnapshotPath)}");
        UiPerformanceTrace.Event("RESTORE_SCOPE", scope.ToString());
        var manifest = Validate(fullSnapshotPath);
        if (scope == FuzeRestoreScope.Media && string.IsNullOrWhiteSpace(mediaId))
            throw new ArgumentException("Un Media ID Fuze est nécessaire.", nameof(mediaId));
        var temporaryDirectory = Path.Combine(Path.GetTempPath(),
            "fuze-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            ExtractValidated(fullSnapshotPath, manifest, temporaryDirectory);
            var snapshotDatabase = Path.Combine(temporaryDirectory, "catalog.db");
            VerifyDatabase(snapshotDatabase);
            using (var current = FuzeCatalogDatabase.OpenConnection())
            using (var version = current.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version;";
                var currentVersion = Convert.ToInt32(version.ExecuteScalar());
                if (manifest.DatabaseSchemaVersion > currentVersion)
                    throw new InvalidDataException("Cette sauvegarde utilise un schéma de base plus récent.");
            }

            // A restorable safety point is mandatory for *every* scope.
            // Do not alter the live database if validation or this snapshot fails.
            var safety = CreateCore(FuzeBackupKind.PreOperation,
                "Avant restauration de " + manifest.Id, cancellation);
            UiPerformanceTrace.Event("RESTORE_PREBACKUP_COMPLETE",
                $"id={safety.Manifest.Id}");
            cancellation.ThrowIfCancellationRequested();
            // The persistent library host monitors files and can write SQLite
            // even after the WPF dialog opens. Stop it through its own IPC
            // protocol before applying a restore, never by killing the worker.
            var hostWasRunning = QuiesceLibraryHost();
            RestorationInProgress = true;
            LocalAccounts.ClearPendingDeviceInvitations();
            var currentSessionPath = Path.Combine(DataDirectory, "session.json");
            var restoredSessionPath = Path.Combine(temporaryDirectory, "session.json");
            try
            {
                switch (scope)
                {
                    case FuzeRestoreScope.All:
                        if (!File.Exists(restoredSessionPath))
                            throw new InvalidDataException("La sauvegarde ne contient pas de session.");
                        var currentMediaPaths = ReadMediaPaths();
                        ReplaceDatabase(snapshotDatabase);
                        AtomicCopy(restoredSessionPath, currentSessionPath);
                        ReconnectRenamedMedia(currentMediaPaths, currentSessionPath);
                        RestoreOptionalFile(temporaryDirectory, "tmdb-token.dat",
                            Path.Combine(DataDirectory, "tmdb-token.dat"));
                        RestoreOptionalFile(temporaryDirectory, "backup-preferences.json",
                            PreferencesPath);
                        RestoreOptionalFile(temporaryDirectory, "storage-preferences.json",
                            FuzeStoragePaths.PreferencesPath);
                        RestoreOptionalFile(temporaryDirectory, "library-index.json",
                            Path.Combine(DataDirectory, "metadata", "library-index.json"));
                        RestoreOptionalFile(temporaryDirectory, "tmdb-metadata.json",
                            Path.Combine(DataDirectory, "metadata", "tmdb-metadata.json"));
                        RestoreOptionalFile(temporaryDirectory, "tmdb-series-seasons.json",
                            Path.Combine(DataDirectory, "metadata", "tmdb-series-seasons.json"));
                        RestoreOptionalFile(temporaryDirectory, "sync-problems.json",
                            Path.Combine(DataDirectory, "metadata", "sync-problems.json"));
                        RestoreOptionalFile(temporaryDirectory, "sync-problems-ignored.json",
                            Path.Combine(DataDirectory, "metadata", "sync-problems-ignored.json"));
                        break;
                    case FuzeRestoreScope.Settings:
                        RestoreSessionProperties(restoredSessionPath, currentSessionPath,
                            property => !NonSettingSessionProperties.Contains(property));
                        RestoreOptionalFile(temporaryDirectory, "tmdb-token.dat",
                            Path.Combine(DataDirectory, "tmdb-token.dat"));
                        RestoreOptionalFile(temporaryDirectory, "backup-preferences.json",
                            PreferencesPath);
                        RestoreOptionalFile(temporaryDirectory, "storage-preferences.json",
                            FuzeStoragePaths.PreferencesPath);
                        break;
                    case FuzeRestoreScope.Playlists:
                        RestoreDatabaseTables(snapshotDatabase, scope, null);
                        RestoreSessionProperties(restoredSessionPath, currentSessionPath,
                            property => PlaylistSessionProperties.Contains(property));
                        break;
                    case FuzeRestoreScope.Progress:
                        RestoreDatabaseTables(snapshotDatabase, scope, null);
                        RestoreSessionProperties(restoredSessionPath, currentSessionPath,
                            property => ProgressSessionProperties.Contains(property));
                        RemapSessionPathsForMediaIds(snapshotDatabase,
                            currentSessionPath);
                        break;
                    case FuzeRestoreScope.Media:
                        RestoreDatabaseTables(snapshotDatabase, scope, mediaId);
                        RestoreOneMediaSessionState(snapshotDatabase,
                            restoredSessionPath, currentSessionPath, mediaId!);
                        break;
                }
                if (scope is FuzeRestoreScope.All or FuzeRestoreScope.Media or
                    FuzeRestoreScope.Playlists)
                    RestoreUserArtwork(temporaryDirectory, manifest, scope,
                        mediaId, currentSessionPath);
                if (scope == FuzeRestoreScope.All)
                {
                    using var restoredCatalog = FuzeCatalogDatabase.OpenConnection();
                    using var restoredTransaction = restoredCatalog.BeginTransaction();
                    MarkWatchHistoryRestored(restoredCatalog, restoredTransaction, null);
                    LocalAccounts.RevokeDeviceSessionsAfterDatabaseReplacement(restoredCatalog, restoredTransaction, discardOldCheckpoints: true);
                    restoredTransaction.Commit();
                }
                RestorationAppliedThisProcess = true;
                UiPerformanceTrace.Event("RESTORE_COMPLETE",
                    $"scope={scope} id={manifest.Id}");
            }
            catch (Exception exception)
            {
                RestorationAppliedThisProcess = false;
                UiPerformanceTrace.Event("RESTORE_FAILED", exception.ToString());
                try
                {
                    // A failed database copy can leave a changed destination.
                    // The pre-restore snapshot is the only rollback source.
                    var safetyDirectory = Path.Combine(temporaryDirectory, "safety");
                    Directory.CreateDirectory(safetyDirectory);
                    ExtractValidated(safety.Path, safety.Manifest, safetyDirectory);
                    ReplaceDatabase(Path.Combine(safetyDirectory, "catalog.db"));
                    using (var rolledBackCatalog = FuzeCatalogDatabase.OpenConnection())
                    using (var rolledBackTransaction = rolledBackCatalog.BeginTransaction())
                    {
                        LocalAccounts.RevokeDeviceSessionsAfterDatabaseReplacement(rolledBackCatalog,
                            rolledBackTransaction, discardOldCheckpoints: false);
                        rolledBackTransaction.Commit();
                    }
                    RestorePreviousFileState(safetyDirectory, "session.json", currentSessionPath);
                    RestorePreviousFileState(safetyDirectory, "tmdb-token.dat",
                        Path.Combine(DataDirectory, "tmdb-token.dat"));
                    RestorePreviousFileState(safetyDirectory, "backup-preferences.json",
                        PreferencesPath);
                    RestorePreviousFileState(safetyDirectory, "storage-preferences.json",
                        FuzeStoragePaths.PreferencesPath);
                    RestorePreviousFileState(safetyDirectory, "library-index.json",
                        Path.Combine(DataDirectory, "metadata", "library-index.json"));
                    RestorePreviousFileState(safetyDirectory, "tmdb-metadata.json",
                        Path.Combine(DataDirectory, "metadata", "tmdb-metadata.json"));
                    RestorePreviousFileState(safetyDirectory, "tmdb-series-seasons.json",
                        Path.Combine(DataDirectory, "metadata", "tmdb-series-seasons.json"));
                    RestorePreviousFileState(safetyDirectory, "sync-problems.json",
                        Path.Combine(DataDirectory, "metadata", "sync-problems.json"));
                    RestorePreviousFileState(safetyDirectory, "sync-problems-ignored.json",
                        Path.Combine(DataDirectory, "metadata", "sync-problems-ignored.json"));
                    UiPerformanceTrace.Event("RESTORE_ROLLBACK",
                        $"safety={safety.Manifest.Id}");
                }
                catch (Exception rollbackException)
                {
                    UiPerformanceTrace.Event("RESTORE_ROLLBACK_FAILED",
                        rollbackException.ToString());
                    throw new IOException("La restauration et son annulation ont échoué. " +
                        "La sauvegarde de sécurité est conservée : " + safety.Path,
                        new AggregateException(exception, rollbackException));
                }
                if (hostWasRunning) RestartLibraryHost();
                throw;
            }
        }
        finally
        {
            RestorationInProgress = false;
            try
            {
                DeleteOwnedTemporaryDirectory(temporaryDirectory,
                    Path.GetTempPath());
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("RESTORE_TEMP_CLEANUP_FAILED",
                    exception.Message);
            }
        }
    }

    private static readonly HashSet<string> NonSettingSessionProperties = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "MediaStateRevision", "CustomPlaylists", "CustomPlaylistResumes", "Libraries", "Playlist",
        "SelectedIndex", "PlaylistVisible", "PendingLibrarySynchronization",
        "LibraryFolders", "LibraryFolderPickerPath", "SelectedLibraryName",
        "LibraryMediaProgress", "RecentMedia", "RecentMediaLastOpenedUtc",
        "MediaPlaybackPreferences", "SeriesTrackPreferences", "LastMediaLocation", "LastMediaPositionMilliseconds",
        "ReorderTestLibrariesProvisioned", "TemporaryTestPlaylistsProvisioned"
    };

    private static readonly HashSet<string> PlaylistSessionProperties = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "CustomPlaylists", "CustomPlaylistResumes", "TemporaryTestPlaylistsProvisioned",
        "PlaylistSortOptions", "PlaylistMediaSortCriterion", "PlaylistMediaSortDescending",
        "PlaylistOverviewSortCriterion", "PlaylistOverviewSortDescending",
        "PlaylistUsesGridView", "PlaylistGridColumns", "PlaylistDisplayMode"
    };

    private static readonly HashSet<string> ProgressSessionProperties = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "LibraryMediaProgress", "RecentMedia", "RecentMediaLastOpenedUtc",
        "LastMediaLocation", "LastMediaPositionMilliseconds"
    };

    private static void ExtractValidated(string archivePath, FuzeBackupManifest manifest,
        string directory)
    {
        Validate(archivePath);
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var file in manifest.Files)
        {
            if (Path.GetFileName(file.Name) != file.Name)
                throw new InvalidDataException("Chemin de sauvegarde invalide.");
            var entry = archive.GetEntry(file.Name)!;
            entry.ExtractToFile(Path.Combine(directory, file.Name));
        }
    }

    public static IReadOnlyList<FuzeBackupMedia> ListMedia(string snapshotPath)
    {
        var manifest = Validate(snapshotPath);
        var temporaryDirectory = Path.Combine(Path.GetTempPath(),
            "fuze-backup-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            using (var archive = ZipFile.OpenRead(snapshotPath))
            {
                if (!manifest.Files.Any(file => file.Name == "catalog.db"))
                    throw new InvalidDataException("Catalogue absent de la sauvegarde.");
                archive.GetEntry("catalog.db")!.ExtractToFile(
                    Path.Combine(temporaryDirectory, "catalog.db"));
            }
            var database = Path.Combine(temporaryDirectory, "catalog.db");
            VerifyDatabase(database);
            using var connection = OpenDatabase(database, SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT e.media_id,
                       COALESCE(NULLIF(m.display_title, ''), e.file_path),
                       e.file_path
                FROM media_entities AS e
                LEFT JOIN media_metadata AS m ON m.file_path=e.file_path
                ORDER BY 2 COLLATE NOCASE;
                """;
            using var reader = command.ExecuteReader();
            var items = new List<FuzeBackupMedia>();
            while (reader.Read())
                items.Add(new FuzeBackupMedia(reader.GetString(0),
                    reader.GetString(1), reader.GetString(2)));
            return items;
        }
        finally
        {
            try
            {
                DeleteOwnedTemporaryDirectory(temporaryDirectory,
                    Path.GetTempPath());
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("BACKUP_TEMP_CLEANUP_FAILED",
                    exception.Message);
            }
        }
    }

    private static void ReplaceDatabase(string sourcePath)
    {
        VerifyDatabase(sourcePath);
        SqliteConnection.ClearAllPools();
        using (var source = OpenDatabase(sourcePath, SqliteOpenMode.ReadOnly))
        using (var target = OpenDatabase(FuzeCatalogDatabase.DatabasePath,
                   SqliteOpenMode.ReadWrite))
        {
            source.BackupDatabase(target);
            using var check = target.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok",
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("La base restaurée a échoué au contrôle SQLite.");
        }
        FuzeCatalogDatabase.RefreshSchemaAfterRestore();
    }

    private static Dictionary<string, string> ReadMediaPaths()
        => ReadMediaPaths(FuzeCatalogDatabase.DatabasePath);

    private static Dictionary<string, string> ReadMediaPaths(string databasePath)
    {
        using var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT media_id, file_path FROM media_entities;";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private static void RemapSessionPathsForMediaIds(string savedDatabasePath,
        string sessionPath)
    {
        var saved = ReadMediaPaths(savedDatabasePath);
        var current = ReadMediaPaths();
        var moves = saved
            .Where(pair => current.TryGetValue(pair.Key, out var path) &&
                !string.Equals(pair.Value, path, StringComparison.OrdinalIgnoreCase))
            .Select(pair => new TmdbMetadataPathMove(pair.Value, current[pair.Key]))
            .ToArray();
        if (moves.Length > 0) RemapSessionPaths(sessionPath, moves);
    }

    private static void ReconnectRenamedMedia(
        IReadOnlyDictionary<string, string> pathsBeforeRestore, string sessionPath)
    {
        var restored = ReadMediaPaths();
        var pathOwners = restored.ToDictionary(pair => pair.Value, pair => pair.Key,
            StringComparer.OrdinalIgnoreCase);
        var moves = new List<TmdbMetadataPathMove>();
        foreach (var pair in pathsBeforeRestore)
        {
            if (!restored.TryGetValue(pair.Key, out var oldPath) ||
                string.Equals(oldPath, pair.Value, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(pair.Value))
                continue;
            if (pathOwners.TryGetValue(pair.Value, out var otherId) &&
                !string.Equals(otherId, pair.Key, StringComparison.OrdinalIgnoreCase))
                continue;
            moves.Add(new TmdbMetadataPathMove(oldPath, pair.Value));
        }
        if (moves.Count == 0) return;
        var store = new TmdbMetadataStore();
        if (!store.MovePaths(moves, out _))
            throw new IOException("Impossible de reconnecter les chemins des médias renommés.");
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var move in moves)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE media_progress SET location=$new WHERE location=$old;
                    UPDATE playlist_media SET location=$new WHERE location=$old;
                    DELETE FROM library_files WHERE file_path=$new;
                    UPDATE library_files SET file_path=$new WHERE file_path=$old;
                    DELETE FROM library_recent_baseline WHERE file_path=$new;
                    UPDATE library_recent_baseline SET file_path=$new WHERE file_path=$old;
                    """;
                update.Parameters.AddWithValue("$old", move.OldPath);
                update.Parameters.AddWithValue("$new", move.NewPath);
                update.ExecuteNonQuery();
            }
            var indexUpdates = new List<(string Key, string Json)>();
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT library_key, files_json FROM library_indexes;";
                using var reader = select.ExecuteReader();
                var byPath = moves.ToDictionary(move => move.OldPath,
                    move => move.NewPath, StringComparer.OrdinalIgnoreCase);
                while (reader.Read())
                {
                    var files = JsonSerializer.Deserialize<List<string>>(
                        reader.GetString(1)) ?? [];
                    var changed = false;
                    for (var index = 0; index < files.Count; index++)
                    {
                        if (!byPath.TryGetValue(files[index], out var mapped)) continue;
                        files[index] = mapped;
                        changed = true;
                    }
                    if (changed)
                        indexUpdates.Add((reader.GetString(0),
                            JsonSerializer.Serialize(files)));
                }
            }
            foreach (var item in indexUpdates)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE library_indexes SET files_json=$json WHERE library_key=$key;";
                update.Parameters.AddWithValue("$json", item.Json);
                update.Parameters.AddWithValue("$key", item.Key);
                update.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        RemapSessionPaths(sessionPath, moves);
        UiPerformanceTrace.Event("RESTORE_MEDIA_ID_RECONNECTED",
            $"count={moves.Count}");
    }

    private static void RemapSessionPaths(string sessionPath,
        IReadOnlyCollection<TmdbMetadataPathMove> moves)
    {
        var map = moves.ToDictionary(move => move.OldPath,
            move => move.NewPath, StringComparer.OrdinalIgnoreCase);
        static JsonNode? Rewrite(JsonNode? node,
            IReadOnlyDictionary<string, string> replacements)
        {
            if (node is JsonObject source)
            {
                var target = new JsonObject();
                foreach (var property in source)
                {
                    var key = replacements.TryGetValue(property.Key, out var mapped)
                        ? mapped : property.Key;
                    target[key] = Rewrite(property.Value, replacements);
                }
                return target;
            }
            if (node is JsonArray array)
            {
                var target = new JsonArray();
                foreach (var item in array)
                    target.Add(Rewrite(item, replacements));
                return target;
            }
            if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
                text is not null && replacements.TryGetValue(text, out var newPath))
                return JsonValue.Create(newPath);
            return node?.DeepClone();
        }
        var session = JsonNode.Parse(File.ReadAllText(sessionPath)) ??
            throw new InvalidDataException("Session sauvegardée invalide.");
        var rewritten = Rewrite(session, map) ??
            throw new InvalidDataException("Session sauvegardée invalide.");
        var temporary = sessionPath + ".restore-pending";
        File.WriteAllText(temporary, rewritten.ToJsonString(JsonOptions));
        File.Move(temporary, sessionPath, true);
    }

    private static bool QuiesceLibraryHost()
    {
        var hostPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "Runtime", "FuzeLibrary", "FuzeLibrary.exe"));
        var workerPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "Runtime", "FuzeWorker", "FuzeWorker.exe"));
        foreach (var worker in Process.GetProcessesByName("FuzeWorker"))
        {
            using (worker)
            {
                if (!worker.HasExited && string.Equals(worker.MainModule?.FileName,
                        workerPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Un traitement FuzeWorker est encore actif; restauration reportée.");
            }
        }
        var hosts = Process.GetProcessesByName("FuzeLibrary")
            .Where(process => !process.HasExited &&
                string.Equals(process.MainModule?.FileName, hostPath,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hosts.Length == 0) return false;
        try
        {
            using var client = Process.Start(new ProcessStartInfo
            {
                FileName = hostPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(hostPath)!,
                ArgumentList = { "--shutdown" }
            }) ?? throw new IOException("Impossible de contacter Fuze Library.");
            if (!client.WaitForExit(10000) || client.ExitCode != 0)
                throw new IOException("Fuze Library traite encore une opération.");
            foreach (var host in hosts)
            {
                if (!host.WaitForExit(10000))
                    throw new IOException("Fuze Library ne s’est pas fermé à temps.");
            }
            UiPerformanceTrace.Event("RESTORE_LIBRARY_HOST_STOPPED");
            return true;
        }
        finally
        {
            foreach (var host in hosts) host.Dispose();
        }
    }

    private static void RestartLibraryHost()
    {
        try
        {
            var hostPath = Path.Combine(AppContext.BaseDirectory, "Runtime",
                "FuzeLibrary", "FuzeLibrary.exe");
            if (!File.Exists(hostPath)) return;
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = hostPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(hostPath)!,
                ArgumentList = { "--background" }
            });
        }
        catch (Exception exception) when (exception is IOException or
                                          InvalidOperationException or
                                          UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("RESTORE_LIBRARY_HOST_RESTART_FAILED",
                exception.ToString());
        }
    }

    private static void RestoreDatabaseTables(string snapshotDatabase,
        FuzeRestoreScope scope, string? mediaId)
    {
        using var target = FuzeCatalogDatabase.OpenConnection();
        using (var attach = target.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS saved;";
            attach.Parameters.AddWithValue("$path", snapshotDatabase);
            attach.ExecuteNonQuery();
        }
        using var transaction = target.BeginTransaction();
        try
        {
            switch (scope)
            {
                case FuzeRestoreScope.Progress:
                    Execute(target, transaction, "DELETE FROM media_progress;");
                    Execute(target, transaction, """
                        INSERT INTO media_progress(entity_key, media_id, location,
                            position_ms, duration_ms, is_watched, updated_ticks)
                        SELECT CASE WHEN e.media_id IS NOT NULL THEN e.media_id ELSE p.entity_key END,
                               e.media_id, COALESCE(e.file_path, p.location),
                               p.position_ms, p.duration_ms, p.is_watched, p.updated_ticks
                        FROM saved.media_progress AS p
                        LEFT JOIN main.media_entities AS e ON e.media_id = p.media_id;
                        """);
                    BumpSessionRevision(target, transaction);
                    RestoreWatchHistory(target, transaction, null);
                    break;
                case FuzeRestoreScope.Playlists:
                    Execute(target, transaction, "DELETE FROM playlist_media; DELETE FROM custom_playlists;");
                    Execute(target, transaction, """
                        INSERT INTO custom_playlists(playlist_id, ordinal, payload)
                        SELECT playlist_id, ordinal, payload FROM saved.custom_playlists;
                        INSERT INTO playlist_media(playlist_id, ordinal, media_id, location, added_ticks)
                        SELECT p.playlist_id, p.ordinal, e.media_id,
                               COALESCE(e.file_path, p.location), p.added_ticks
                        FROM saved.playlist_media AS p
                        LEFT JOIN main.media_entities AS e ON e.media_id = p.media_id;
                        """);
                    BumpSessionRevision(target, transaction);
                    break;
                case FuzeRestoreScope.Media:
                    RestoreOneMedia(target, transaction, mediaId!);
                    RestoreWatchHistory(target, transaction, mediaId);
                    BumpSessionRevision(target, transaction);
                    FuzeCatalogDatabase.IncrementRevision(target, transaction);
                    break;
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static void MarkWatchHistoryRestored(SqliteConnection connection,
        SqliteTransaction transaction, string? mediaId)
    {
        FuzeCatalogDatabase.WriteState(connection, transaction,
            "watch_history_restore:" + (mediaId ?? "*"), DateTime.UtcNow.Ticks.ToString());
        FuzeCatalogDatabase.WriteState(connection, transaction,
            "watch_aggregate_version", "0");
        FuzeCatalogDatabase.WriteState(connection, transaction,
            "watch_history_epoch", Guid.NewGuid().ToString("N"));
        Execute(connection, transaction,
            "DELETE FROM catalog_state WHERE key LIKE 'watch_stats_report:%';");
    }

    private static void RestoreWatchHistory(SqliteConnection connection,
        SqliteTransaction transaction, string? mediaId)
    {
        using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT 1 FROM saved.sqlite_master WHERE type='table' AND name='watch_intervals';";
        if (exists.ExecuteScalar() is null)
        {
            // A legacy snapshot cannot supply measured history. Do not invent
            // it, or erase newer sessions merely because its format predates it.
            UiPerformanceTrace.Event("WATCH_STATS_LEGACY_RESTORE", "measured_history_preserved=true");
            return;
        }
        var hasMaximum = false;
        using (var columns = connection.CreateCommand())
        {
            columns.Transaction = transaction;
            columns.CommandText = "PRAGMA saved.table_info(watch_intervals);";
            using var reader = columns.ExecuteReader();
            while (reader.Read())
                if (reader.GetString(1) == "maximum_position_ms") hasMaximum = true;
        }
        using var restore = connection.CreateCommand();
        restore.Transaction = transaction;
        restore.CommandText = $$"""
            DELETE FROM main.watch_intervals WHERE $id='' OR media_id=$id;
            INSERT INTO main.watch_intervals(interval_id,session_id,group_id,media_id,
                started_ticks,ended_ticks,local_day,played_ms,from_ms,to_ms,duration_ms,reached_watched,maximum_position_ms)
            SELECT interval_id,session_id,group_id,media_id,started_ticks,ended_ticks,
                local_day,played_ms,from_ms,to_ms,duration_ms,reached_watched,
                {{(hasMaximum ? "maximum_position_ms" : "MAX(from_ms,to_ms)")}}
            FROM saved.watch_intervals WHERE $id='' OR media_id=$id;
            """;
        restore.Parameters.AddWithValue("$id", mediaId ?? "");
        restore.ExecuteNonQuery();
        MarkWatchHistoryRestored(connection, transaction, mediaId);
    }

    private static void RestoreOneMedia(SqliteConnection connection,
        SqliteTransaction transaction, string mediaId)
    {
        using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = "SELECT file_path FROM main.media_entities WHERE media_id=$id;";
        lookup.Parameters.AddWithValue("$id", mediaId);
        var currentPath = lookup.ExecuteScalar()?.ToString();
        if (string.IsNullOrWhiteSpace(currentPath) || !File.Exists(currentPath))
            throw new FileNotFoundException("Le média physique n'existe plus.", currentPath);
        using var oldLookup = connection.CreateCommand();
        oldLookup.Transaction = transaction;
        oldLookup.CommandText = "SELECT file_path FROM saved.media_entities WHERE media_id=$id;";
        oldLookup.Parameters.AddWithValue("$id", mediaId);
        var oldPath = oldLookup.ExecuteScalar()?.ToString();
        if (string.IsNullOrWhiteSpace(oldPath))
            throw new InvalidDataException("Ce Media ID est absent de la sauvegarde.");

        using var metadata = connection.CreateCommand();
        metadata.Transaction = transaction;
        metadata.CommandText = """
            INSERT INTO main.media_metadata(file_path, display_title, sort_title,
                release_year, media_type, tmdb_id, series_tmdb_id, season_number,
                episode_number, poster_path, backdrop_path, file_write_ticks,
                matched_ticks, summary_payload, payload)
            SELECT $current, display_title, sort_title, release_year, media_type,
                tmdb_id, series_tmdb_id, season_number, episode_number, poster_path,
                backdrop_path, file_write_ticks, matched_ticks, summary_payload, payload
            FROM saved.media_metadata WHERE file_path=$old
            ON CONFLICT(file_path) DO UPDATE SET
                display_title=excluded.display_title, sort_title=excluded.sort_title,
                release_year=excluded.release_year, media_type=excluded.media_type,
                tmdb_id=excluded.tmdb_id, series_tmdb_id=excluded.series_tmdb_id,
                season_number=excluded.season_number, episode_number=excluded.episode_number,
                poster_path=excluded.poster_path, backdrop_path=excluded.backdrop_path,
                file_write_ticks=excluded.file_write_ticks, matched_ticks=excluded.matched_ticks,
                summary_payload=excluded.summary_payload, payload=excluded.payload;
            """;
        metadata.Parameters.AddWithValue("$current", currentPath);
        metadata.Parameters.AddWithValue("$old", oldPath);
        if (metadata.ExecuteNonQuery() == 0)
            throw new InvalidDataException("Aucune métadonnée de ce média dans la sauvegarde.");
        // The SQL key has the current path, but legacy readers also use the
        // path serialized inside payload/summary_payload as their lookup key.
        // Repoint both after a rename while retaining the same Fuse Media ID.
        using (var payloadSelect = connection.CreateCommand())
        {
            payloadSelect.Transaction = transaction;
            payloadSelect.CommandText = """
                SELECT payload, summary_payload FROM main.media_metadata
                WHERE file_path=$path;
                """;
            payloadSelect.Parameters.AddWithValue("$path", currentPath);
            using var reader = payloadSelect.ExecuteReader();
            if (reader.Read())
            {
                var payload = JsonNode.Parse(reader.GetString(0)) as JsonObject ??
                    throw new InvalidDataException("Métadonnées du média invalides.");
                payload["FilePath"] = currentPath;
                var summary = !reader.IsDBNull(1) &&
                              !string.IsNullOrWhiteSpace(reader.GetString(1))
                    ? JsonNode.Parse(reader.GetString(1)) as JsonObject
                    : null;
                if (summary is not null) summary["FilePath"] = currentPath;
                reader.Close();
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE main.media_metadata SET payload=$payload,
                        summary_payload=$summary WHERE file_path=$path;
                    """;
                update.Parameters.AddWithValue("$payload", payload.ToJsonString());
                update.Parameters.AddWithValue("$summary",
                    summary?.ToJsonString() ?? string.Empty);
                update.Parameters.AddWithValue("$path", currentPath);
                update.ExecuteNonQuery();
            }
        }
        using var cast = connection.CreateCommand();
        cast.Transaction = transaction;
        cast.CommandText = """
            DELETE FROM main.media_cast WHERE file_path=$current;
            INSERT INTO main.media_cast(file_path, person_id, billing_order)
            SELECT $current, person_id, billing_order
            FROM saved.media_cast WHERE file_path=$old;
            """;
        cast.Parameters.AddWithValue("$current", currentPath);
        cast.Parameters.AddWithValue("$old", oldPath);
        cast.ExecuteNonQuery();
        using var progress = connection.CreateCommand();
        progress.Transaction = transaction;
        progress.CommandText = """
            DELETE FROM main.media_progress WHERE media_id=$id;
            INSERT INTO main.media_progress(entity_key, media_id, location,
                position_ms, duration_ms, is_watched, updated_ticks)
            SELECT $id, $id, $current, position_ms, duration_ms, is_watched,
                updated_ticks FROM saved.media_progress WHERE media_id=$id
            LIMIT 1;
            """;
        progress.Parameters.AddWithValue("$id", mediaId);
        progress.Parameters.AddWithValue("$current", currentPath);
        progress.ExecuteNonQuery();

        // Old snapshots predate user flags. Keep the current flags when the
        // source has no such table; never reset a newer user preference.
        using (var table = connection.CreateCommand())
        {
            table.Transaction = transaction;
            table.CommandText = """
                SELECT 1 FROM saved.sqlite_master
                WHERE type='table' AND name='media_user_state';
                """;
            if (table.ExecuteScalar() is not null)
            {
                using var flags = connection.CreateCommand();
                flags.Transaction = transaction;
                flags.CommandText = """
                    DELETE FROM main.media_user_state WHERE media_id=$id;
                    INSERT INTO main.media_user_state(media_id,
                        watchlist, hidden, updated_ticks)
                    SELECT $id, watchlist, hidden, updated_ticks
                    FROM saved.media_user_state WHERE media_id=$id;
                    """;
                flags.Parameters.AddWithValue("$id", mediaId);
                flags.ExecuteNonQuery();
            }
        }

        var playlists = new List<string>();
        using (var memberships = connection.CreateCommand())
        {
            memberships.Transaction = transaction;
            memberships.CommandText = """
                SELECT DISTINCT p.playlist_id FROM saved.playlist_media AS p
                JOIN main.custom_playlists AS c ON c.playlist_id=p.playlist_id
                WHERE p.media_id=$id ORDER BY p.playlist_id;
                """;
            memberships.Parameters.AddWithValue("$id", mediaId);
            using var reader = memberships.ExecuteReader();
            while (reader.Read()) playlists.Add(reader.GetString(0));
        }
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM main.playlist_media WHERE media_id=$id;";
            clear.Parameters.AddWithValue("$id", mediaId);
            clear.ExecuteNonQuery();
        }
        foreach (var playlistId in playlists)
        {
            using var add = connection.CreateCommand();
            add.Transaction = transaction;
            add.CommandText = """
                INSERT INTO main.playlist_media(playlist_id, ordinal, media_id,
                    location, added_ticks)
                SELECT $playlist,
                    COALESCE((SELECT MAX(ordinal)+1 FROM main.playlist_media
                              WHERE playlist_id=$playlist), 0),
                    $id, $current, p.added_ticks
                FROM saved.playlist_media AS p
                WHERE p.playlist_id=$playlist AND p.media_id=$id
                LIMIT 1;
                """;
            add.Parameters.AddWithValue("$playlist", playlistId);
            add.Parameters.AddWithValue("$id", mediaId);
            add.Parameters.AddWithValue("$current", currentPath);
            add.ExecuteNonQuery();
        }
    }

    private static void RestoreOneMediaSessionState(string snapshotDatabase,
        string sourceSessionPath, string targetSessionPath, string mediaId)
    {
        if (!File.Exists(sourceSessionPath) || !File.Exists(targetSessionPath))
            return;
        static string? FindPath(SqliteConnection connection, string id)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT file_path FROM media_entities WHERE media_id=$id;";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteScalar()?.ToString();
        }
        using var savedDatabase = OpenDatabase(snapshotDatabase, SqliteOpenMode.ReadOnly);
        using var currentDatabase = FuzeCatalogDatabase.OpenConnection();
        var oldPath = FindPath(savedDatabase, mediaId);
        var currentPath = FindPath(currentDatabase, mediaId);
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(currentPath))
            return;
        var saved = JsonNode.Parse(File.ReadAllText(sourceSessionPath)) as JsonObject;
        var current = JsonNode.Parse(File.ReadAllText(targetSessionPath)) as JsonObject;
        if (saved is null || current is null) return;
        foreach (var propertyName in new[]
                 {
                     "LibraryMediaProgress", "RecentMediaLastOpenedUtc",
                     "MediaPlaybackPreferences"
                 })
        {
            if (current[propertyName] is not JsonObject currentMap)
            {
                currentMap = new JsonObject();
                current[propertyName] = currentMap;
            }
            currentMap.Remove(currentPath);
            if (!string.Equals(oldPath, currentPath, StringComparison.OrdinalIgnoreCase))
                currentMap.Remove(oldPath);
            if (saved[propertyName] is JsonObject savedMap &&
                savedMap[oldPath] is { } value)
                currentMap[currentPath] = value.DeepClone();
        }
        if (current["RecentMedia"] is JsonArray currentRecent)
        {
            for (var index = currentRecent.Count - 1; index >= 0; index--)
            {
                if (string.Equals(currentRecent[index]?.GetValue<string>(),
                        currentPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(currentRecent[index]?.GetValue<string>(),
                        oldPath, StringComparison.OrdinalIgnoreCase))
                    currentRecent.RemoveAt(index);
            }
            if (saved["RecentMedia"] is JsonArray savedRecent &&
                savedRecent.Any(item => string.Equals(item?.GetValue<string>(),
                    oldPath, StringComparison.OrdinalIgnoreCase)))
                currentRecent.Insert(0, currentPath);
        }
        if (string.Equals(saved["LastMediaLocation"]?.GetValue<string>(),
                oldPath, StringComparison.OrdinalIgnoreCase))
        {
            current["LastMediaLocation"] = currentPath;
            current["LastMediaPositionMilliseconds"] =
                saved["LastMediaPositionMilliseconds"]?.DeepClone();
        }
        var temporary = targetSessionPath + ".restore-pending";
        File.WriteAllText(temporary, current.ToJsonString(JsonOptions));
        File.Move(temporary, targetSessionPath, true);
    }

    private static void BumpSessionRevision(SqliteConnection connection,
        SqliteTransaction transaction)
    {
        FuzeCatalogDatabase.WriteState(connection, transaction,
            "session_media_revision", DateTime.UtcNow.Ticks.ToString());
        FuzeCatalogDatabase.WriteState(connection, transaction,
            "session_media_migrated", "1");
    }

    private static void Execute(SqliteConnection connection,
        SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void RestoreSessionProperties(string sourcePath,
        string targetPath, Func<string, bool> predicate)
    {
        if (!File.Exists(sourcePath))
            throw new InvalidDataException("La sauvegarde ne contient pas de session.");
        var source = JsonNode.Parse(File.ReadAllText(sourcePath)) as JsonObject ??
            throw new InvalidDataException("Session sauvegardée invalide.");
        var current = File.Exists(targetPath)
            ? JsonNode.Parse(File.ReadAllText(targetPath)) as JsonObject
            : new JsonObject();
        current ??= new JsonObject();
        foreach (var property in source)
        {
            if (predicate(property.Key))
                current[property.Key] = property.Value?.DeepClone();
        }
        var temporary = targetPath + ".restore-pending";
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.WriteAllText(temporary, current.ToJsonString(JsonOptions));
        File.Move(temporary, targetPath, true);
    }

    private static void RestoreOptionalFile(string directory, string fileName,
        string targetPath)
    {
        var source = Path.Combine(directory, fileName);
        if (File.Exists(source)) AtomicCopy(source, targetPath);
    }

    // Rollback restores the previous *state*, including a file's absence.
    // Otherwise a newly restored optional file could survive a failed restore.
    private static void RestorePreviousFileState(string directory, string fileName,
        string targetPath)
    {
        var source = Path.Combine(directory, fileName);
        if (File.Exists(source))
            AtomicCopy(source, targetPath);
        else if (File.Exists(targetPath))
            File.Delete(targetPath);
    }

    private static void AtomicCopy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".restore-pending";
        File.Copy(source, temporary, true);
        File.Move(temporary, target, true);
    }

    private static long _nextUndoSweep;

    internal static void RequestUndoCleanup(bool force = true)
    {
        var now = Environment.TickCount64;
        if (!force && now < Volatile.Read(ref _nextUndoSweep)) return;
        Volatile.Write(ref _nextUndoSweep, now + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        _ = Task.Run(async () =>
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (RestorationInProgress || RestorationAppliedThisProcess) return;
                // Never use a fallback setting to purge data if the preferences
                // file is unreadable. Only IDs returned by the journal qualify.
                var preferences = ReadPreferences();
                var expired = FuzeOperationJournal.PruneExpiredUndo(preferences.UndoRetentionDays);
                if (expired.Count == 0) return;
                var directory = GetDirectory(preferences);
                if (!Directory.Exists(directory)) return;
                var retry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in Directory.EnumerateFiles(directory, "*.fuzebackup"))
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    if (name.Length != 48 || name[15] != '-' || !expired.Contains(name[16..])) continue;
                    var id = name[16..];
                    if (string.Equals(path, Volatile.Read(ref _restoringSnapshotPath), StringComparison.OrdinalIgnoreCase))
                    {
                        retry.Add(id);
                        continue;
                    }
                    try
                    {
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                        var verified = Validate(path);
                        if (verified.Kind != FuzeBackupKind.PreOperation || verified.Id != id ||
                            name != $"{verified.CreatedUtc:yyyyMMdd-HHmmss}-{id}") continue;
                        File.Delete(path);
                        UiPerformanceTrace.Event("UNDO_BACKUP_EXPIRED", $"id={id}");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                    {
                        if (error is IOException or UnauthorizedAccessException) retry.Add(id);
                        UiPerformanceTrace.Event("UNDO_BACKUP_CLEANUP_FAILED", error.Message);
                    }
                }
                FuzeOperationJournal.SavePendingBackupCleanup(retry);
            }
            catch (Exception error)
            {
                Volatile.Write(ref _nextUndoSweep, 0);
                UiPerformanceTrace.Event("UNDO_RETENTION_FAILED", error.Message);
            }
            finally { Gate.Release(); }
        });
    }

    private static void CleanupRetention(string directory, int count)
    {
        // Manual snapshots are never purged automatically. Scheduled and
        // pre-operation snapshots share the automatic retention budget.
        foreach (var item in List(new FuzeBackupPreferences { DirectoryPath = directory })
                     .Where(item => item.Manifest.Kind != FuzeBackupKind.Manual &&
                         !string.Equals(item.Path, Volatile.Read(ref _restoringSnapshotPath),
                             StringComparison.OrdinalIgnoreCase))
                     .Skip(count))
        {
            try
            {
                Validate(item.Path);
                File.Delete(item.Path);
                UiPerformanceTrace.Event("BACKUP_RETENTION_CLEANUP",
                    $"id={item.Manifest.Id}");
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("BACKUP_RETENTION_FAILED", exception.Message);
            }
            catch (InvalidDataException exception)
            {
                UiPerformanceTrace.Event("BACKUP_VALIDATION_FAILED",
                    $"file={Path.GetFileName(item.Path)} error={exception.Message}");
            }
        }
    }

    private static void DeleteOwnedTemporaryDirectory(string path, string parent)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var fullParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(Path.GetDirectoryName(fullPath), fullParent,
                StringComparison.OrdinalIgnoreCase) ||
            !(Path.GetFileName(fullPath).StartsWith(".pending-", StringComparison.Ordinal) ||
              Path.GetFileName(fullPath).StartsWith("fuze-restore-", StringComparison.Ordinal) ||
              Path.GetFileName(fullPath).StartsWith("fuze-backup-media-", StringComparison.Ordinal)))
            throw new IOException("Nettoyage temporaire refusé : chemin inattendu.");
        if (Directory.Exists(fullPath)) Directory.Delete(fullPath, true);
    }
}
