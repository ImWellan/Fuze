using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>
/// Separate from session media/preferences and the Back/Forward timeline.
/// One writer, coalesced immutable snapshots, same-volume atomic replacement.
/// </summary>
internal sealed class NavigationHistoryStore
{
    private sealed record Document(int Version, long Revision, RecentNavigationPage[] Entries, RecentNavigationVisit? PendingVisit);
    private const int FormatVersion = 2;
    private readonly string _path = Path.Combine(StorageRootService.Root, "navigation-history.json");
    private readonly object _gate = new();
    private Document? _pending;
    private Document? _latest;
    private Task _writer = Task.CompletedTask;
    private bool _running;
    private bool _currentValid;
    private bool _readOnly;
    private long _revision;
    private long _writtenRevision;
    internal string? RecoveryDescription { get; private set; }
    internal NavigationHistoryStore(bool temporary = false) { _readOnly = temporary; _temporary = temporary; }
    private readonly bool _temporary;

    internal NavigationRecentSnapshot Load()
    {
        if (_temporary) return new([], null);
        var current = Read(_path);
        _currentValid = current is not null;
        var document = current ?? Read(_path + ".bak");
        if (document is null)
        {
            // Preserve invalid history; do not replace it with empty visits.
            if (File.Exists(_path) || File.Exists(_path + ".bak")) _readOnly = true;
            return new([], null);
        }
        _revision = document.Revision;
        _writtenRevision = document.Revision;
        if (current is null)
            UiPerformanceTrace.Event("NAV_RECENT_RECOVERED", "source=backup");
        return new(document.Entries, document.PendingVisit);
    }

    private Document? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (!json.RootElement.TryGetProperty("Version", out var version))
                throw new JsonException("Missing history format version.");
            if (version.GetInt32() is not (1 or FormatVersion))
            {
                // Do not replace a newer format with an empty legacy snapshot.
                _readOnly = true;
                RecoveryDescription = "Format d’historique non pris en charge : " + version.GetInt32();
                UiPerformanceTrace.Event("NAV_RECENT_LOAD_FAILED", $"reason=unsupported_version writes={(_readOnly ? "disabled" : "recoverable")}");
                return null;
            }
            var revision = json.RootElement.GetProperty("Revision").GetInt64();
            if (revision < 0 || revision == long.MaxValue) throw new JsonException("Invalid history revision.");
            var entries = new List<RecentNavigationPage>();
            var savedEntries = json.RootElement.GetProperty("Entries");
            foreach (var element in savedEntries.EnumerateArray())
            {
                try
                {
                    var page = element.Deserialize<RecentNavigationPage>();
                    if (page?.State is not { } state || !Enum.IsDefined(state.Page) ||
                        page.Order <= 0 || page.Order == long.MaxValue || page.VisitedUtc == default)
                        throw new JsonException("Invalid recent destination.");
                    entries.Add(page with
                    {
                        Id = page.Id == Guid.Empty ? Guid.NewGuid() : page.Id,
                        VisitedUtc = NavigationService.NormalizeVisitUtc(page.VisitedUtc),
                        State = state with
                        {
                            Selection = state.Selection ?? [], SelectedPlaylists = state.SelectedPlaylists ?? [],
                            Title = state.Title ?? "", Filter = state.Filter ?? "Tous", Sort = state.Sort ?? "Aucun tri",
                            VerticalOffset = double.IsFinite(state.VerticalOffset) ? Math.Max(0, state.VerticalOffset) : 0,
                            HorizontalOffset = double.IsFinite(state.HorizontalOffset) ? Math.Max(0, state.HorizontalOffset) : 0
                        }
                    });
                }
                catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
                {
                    // A malformed row must not discard all other destinations.
                    UiPerformanceTrace.Event("NAV_RECENT_ENTRY_REJECTED", error.Message);
                    PreserveInvalidInput(path, error);
                }
            }
            if (savedEntries.GetArrayLength() > 0 && entries.Count == 0)
                throw new JsonException("No valid history entries; try the backup.");
            RecentNavigationVisit? pending = null;
            if (version.GetInt32() >= 2 && json.RootElement.TryGetProperty("PendingVisit", out var savedVisit) &&
                savedVisit.ValueKind != JsonValueKind.Null)
            {
                try
                {
                    pending = savedVisit.Deserialize<RecentNavigationVisit>();
                    if (pending is null || pending.EntryId == Guid.Empty || pending.VisitedUtc == default ||
                        pending.Order <= 0 || pending.Order == long.MaxValue)
                        throw new JsonException("Invalid pending visit.");
                    pending = pending with { VisitedUtc = NavigationService.NormalizeVisitUtc(pending.VisitedUtc) };
                }
                catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
                {
                    pending = null;
                    UiPerformanceTrace.Event("NAV_RECENT_PENDING_REJECTED", error.Message);
                    PreserveInvalidInput(path, error);
                }
            }
            return new(FormatVersion, Math.Max(0, revision), entries.ToArray(), pending);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                      InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            UiPerformanceTrace.Event("NAV_RECENT_LOAD_FAILED", $"file={Path.GetFileName(path)} error={error}");
            PreserveInvalidInput(path, error);
            return null;
        }
    }

    private readonly HashSet<string> _preservedInputs = [];
    private void PreserveInvalidInput(string path, Exception error)
    {
        RecoveryDescription = error.ToString();
        if (!_preservedInputs.Add(path)) return;
        try { if (File.Exists(path)) File.Copy(path, path + ".before-startup-recovery-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak", false); }
        catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
        {
            _readOnly = true; // do not overwrite input that could not be saved
            UiPerformanceTrace.Event("NAV_RECENT_BACKUP_FAILED", copyError.ToString());
        }
    }

    internal void QueueSave(NavigationRecentSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_readOnly) return;
            _latest = _pending = new(FormatVersion, ++_revision, snapshot.Entries, snapshot.PendingVisit);
            StartWriter();
        }
    }

    // _gate is held when starting/draining. At most one task can ever write.
    private void StartWriter()
    {
        if (_running) return;
        _running = true;
        _writer = Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Document document;
            lock (_gate)
            {
                if (_pending is null) { _running = false; return; }
                document = _pending;
                _pending = null;
            }
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    WriteAtomic(document);
                    lock (_gate) _writtenRevision = document.Revision;
                    UiPerformanceTrace.Event("NAV_RECENT_SAVED", $"revision={document.Revision} pages={document.Entries.Length}");
                    break;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    UiPerformanceTrace.Event("NAV_RECENT_SAVE_FAILED", $"revision={document.Revision} attempt={attempt + 1} error={error}");
                    if (attempt < 2) await Task.Delay(100 * (attempt + 1)).ConfigureAwait(false);
                }
            }
        }
    }

    private void WriteAtomic(Document document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 16384, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, document);
                stream.Flush(flushToDisk: true);
            }
            if (_currentValid && File.Exists(_path))
                File.Replace(temporary, _path, _path + ".bak", ignoreMetadataErrors: true);
            else
                File.Move(temporary, _path, overwrite: true);
            _currentValid = true;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { UiPerformanceTrace.Event("NAV_RECENT_TEMP_CLEANUP_FAILED", error.Message); }
        }
    }

    internal async Task FlushAsync()
    {
        Task writer;
        lock (_gate)
        {
            // Retry a previous disk failure once more at normal shutdown.
            if (!_readOnly && !_running && _writtenRevision < _revision && _latest is not null)
            { _pending = _latest; StartWriter(); }
            writer = _writer;
        }
        await writer.ConfigureAwait(false);
    }
}
