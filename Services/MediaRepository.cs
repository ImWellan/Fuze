using System.IO;
using System.Diagnostics;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed record MediaRepositoryChange(string Kind, string MediaId,
    string FilePath, string? PreviousPath = null,
    IReadOnlyList<string>? Paths = null,
    IReadOnlyList<(string OldPath, string NewPath)>? PathMoves = null);

/// <summary>
/// Single process entry point for persistent media state. SQLite remains the
/// authority; entries retained here are read-only accelerators and are dropped
/// whenever the catalog revision changes, including writes by Fuze Library.
/// </summary>
public sealed partial class MediaRepository
{
    public static MediaRepository Shared { get; } = new();

    private readonly TmdbMetadataStore _store;
    private readonly TmdbPersonStore _people;
    private readonly LibraryIndexStore _libraries;
    private readonly object _gate = new();
    private readonly Dictionary<string, TmdbMediaMetadata> _details =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TmdbMediaMetadata> _summaries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingDetails =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingSummaries =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, TmdbMediaMetadata>? _all;
    private (DateTime LastWriteUtc, long Length) _revision;
    private bool _revisionLoaded;
    private (DateTime LastWriteUtc, long Length) _observedRevision;
    private bool _observedRevisionLoaded;
    private long _cacheHitLogCounter;

    public event EventHandler<MediaRepositoryChange>? Changed;
    public event Action<int>? PersonChanged;
    public event Action<int>? SeriesChanged;
    public event Action<string, string>? Diagnostic;

    public MediaRepository(TmdbMetadataStore? store = null,
        TmdbPersonStore? people = null, LibraryIndexStore? libraries = null)
    {
        _store = store ?? new TmdbMetadataStore();
        _people = people ?? new TmdbPersonStore();
        _libraries = libraries ?? new LibraryIndexStore();
    }

    public bool TryLoadLibrary(MediaLibraryData library, out string[] files) =>
        _libraries.TryLoad(library, out files);

    public bool TryLoadLibraryFast(MediaLibraryData library, out string[] files) =>
        _libraries.TryLoadFast(library, out files);

    public bool TryLoadLibraryStale(MediaLibraryData library, out string[] files) =>
        _libraries.TryLoadStale(library, out files);

    public void SaveLibrary(MediaLibraryData library,
        IReadOnlyCollection<string> files) => _libraries.Save(library, files);

    public long ReadLibraryUpdatedTicks(MediaLibraryData library) =>
        _libraries.ReadUpdatedTicks(library);

    public bool TryLoadRecentBaseline(MediaLibraryData library,
        out LibraryRecentBaselineEntry[] files) =>
        _libraries.TryLoadRecentBaseline(library, out files);

    public bool SaveRecentBaseline(MediaLibraryData library,
        IReadOnlyCollection<LibraryRecentBaselineEntry> files, CancellationToken cancellation = default,
        bool refreshFingerprints = true, bool refreshKnownFingerprints = true) =>
        _libraries.SaveRecentBaseline(library, files, cancellation, refreshFingerprints, refreshKnownFingerprints);

    public string ImagesDirectory => _store.ImagesDirectory;
    public bool IsCatalogReady() => _store.IsCatalogReady();
    public bool AreCatalogThumbnailsReady() => _store.AreCatalogThumbnailsReady();
    public bool IsCatalogCastIndexReady() => _store.IsCatalogCastIndexReady();
    public bool PrepareCatalogFromLegacy(IProgress<string>? progress = null) =>
        _store.PrepareCatalogFromLegacy(progress);
    public int PrepareCatalogCastIndex() => _store.PrepareCatalogCastIndex();
    public void MarkCatalogThumbnailsReady() =>
        _store.MarkCatalogThumbnailsReady();
    public IReadOnlyList<string> LoadCatalogPaths() =>
        _store.LoadCatalogPaths();

    public (DateTime LastWriteUtc, long Length) GetMetadataFileStamp() =>
        _store.GetMetadataFileStamp();

    public bool PollExternalChanges()
    {
        var current = _store.GetMetadataFileStamp();
        bool changed;
        lock (_gate)
        {
            changed = _observedRevisionLoaded && _observedRevision != current;
            _observedRevision = current;
            _observedRevisionLoaded = true;
        }
        if (!changed)
            return false;
        InvalidateReadCache();
        PublishChange(new MediaRepositoryChange("external", "", ""));
        return true;
    }

    public string? FindMediaId(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT media_id FROM media_entities WHERE file_path = $path;";
            command.Parameters.AddWithValue("$path", Path.GetFullPath(path));
            return command.ExecuteScalar() as string;
        }
        catch (Exception exception) when (exception is SqliteException or
                                          IOException or ArgumentException)
        {
            return null;
        }
    }

    internal IReadOnlyDictionary<string, string> FindMediaIds(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var batch in paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(400))
        {
            using var command = connection.CreateCommand();
            var parameters = batch.Select((path, index) => "$p" + index).ToArray();
            command.CommandText = "SELECT file_path,media_id FROM media_entities WHERE file_path IN (" + string.Join(",", parameters) + ")";
            for (var index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        }
        return result;
    }

    public string? FindPath(string mediaId)
    {
        if (string.IsNullOrWhiteSpace(mediaId))
            return null;
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT file_path FROM media_entities WHERE media_id = $id;";
            command.Parameters.AddWithValue("$id", mediaId);
            return command.ExecuteScalar() as string;
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            return null;
        }
    }

    internal IReadOnlyDictionary<string, string> FindPaths(IEnumerable<string> mediaIds)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var batch in mediaIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(400))
        {
            using var command = connection.CreateCommand();
            var parameters = batch.Select((id, index) => "$p" + index).ToArray();
            command.CommandText = "SELECT media_id,file_path FROM media_entities WHERE media_id IN (" + string.Join(",", parameters) + ")";
            for (var index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        }
        return result;
    }

    public void MoveIdentities(IEnumerable<(string OldPath, string NewPath)> moves)
    {
        var changes = moves.Where(move =>
                !string.Equals(move.OldPath, move.NewPath,
                    StringComparison.OrdinalIgnoreCase))
            .Distinct().ToArray();
        if (changes.Length == 0)
            return;
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var change in changes)
                FuzeCatalogDatabase.MoveMediaId(connection, transaction,
                    change.OldPath, change.NewPath);
            transaction.Commit();
        }
        foreach (var change in changes)
            Invalidate([change.NewPath], "path", change.OldPath);
        InvalidateUserStateCache();
    }

    public IReadOnlyDictionary<string, TmdbMediaMetadata> Load()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = RefreshRevision();
            lock (_gate)
            {
                if (_all is not null)
                    return SnapshotCatalog(_all);
            }
            var loaded = _store.Load();
            var after = _store.GetMetadataFileStamp();
            if (before != after && attempt == 0)
                continue;
            if (before == after)
            {
                lock (_gate)
                {
                    if (_revision == after)
                        _all = loaded;
                }
            }
            return SnapshotCatalog(loaded);
        }
        return SnapshotCatalog(_store.Load());
    }

    private static IReadOnlyDictionary<string, TmdbMediaMetadata> SnapshotCatalog(
        IReadOnlyDictionary<string, TmdbMediaMetadata> catalog) =>
        catalog.ToDictionary(pair => pair.Key,
            pair => pair.Value.CreateSynchronizationSnapshot(),
            StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadForFiles(
        IEnumerable<string> files) => LoadCached(files, summary: false);

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadSummariesForFiles(
        IEnumerable<string> files, bool includeCast = false) =>
        includeCast ? _store.LoadSummariesForFiles(files, true)
            : LoadCached(files, summary: true);

    private IReadOnlyDictionary<string, TmdbMediaMetadata> LoadCached(
        IEnumerable<string> files, bool summary)
    {
        var paths = files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
            return new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = RefreshRevision();
            var result = new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);
            string[] missing;
            lock (_gate)
            {
                var cache = summary ? _summaries : _details;
                var absent = summary ? _missingSummaries : _missingDetails;
                foreach (var path in paths)
                {
                    if (cache.TryGetValue(path, out var cached))
                        result[path] = cached.CreateSynchronizationSnapshot();
                }
                missing = paths.Where(path => !result.ContainsKey(path) &&
                    !absent.Contains(path)).ToArray();
            }
            if (missing.Length > 0 ||
                Interlocked.Increment(ref _cacheHitLogCounter) % 128 == 0)
                Diagnostic?.Invoke("MEDIA_REPOSITORY_READ",
                    $"source={(missing.Length == 0 ? "cache" : "cache+database")} " +
                    $"requested={paths.Length} cache={result.Count} database={missing.Length}");
            if (missing.Length == 0)
                return result;
            if (missing.Length > 0)
            {
                var sqlStarted = Stopwatch.GetTimestamp();
                var loaded = summary
                    ? _store.LoadSummariesForFiles(missing)
                    : _store.LoadForFiles(missing);
                var sqlMs = Stopwatch.GetElapsedTime(sqlStarted).TotalMilliseconds;
                if (sqlMs >= 100)
                    Diagnostic?.Invoke("SQL_SLOW_QUERY",
                        $"operation=metadata.load requested={missing.Length} " +
                        $"rows={loaded.Count} duration_ms={sqlMs:0.0}");
                foreach (var pair in loaded)
                    result[pair.Key] = pair.Value;
            }

            var after = _store.GetMetadataFileStamp();
            if (before != after && attempt == 0)
                continue;
            if (before == after && missing.Length > 0)
            {
                lock (_gate)
                {
                    if (_revision == after)
                    {
                        var cache = summary ? _summaries : _details;
                        var absent = summary ? _missingSummaries : _missingDetails;
                        foreach (var path in missing)
                        {
                            if (result.TryGetValue(path, out var metadata))
                                cache[path] = metadata.CreateSynchronizationSnapshot();
                            else
                                absent.Add(path);
                        }
                    }
                }
            }
            return result;
        }
        return new Dictionary<string, TmdbMediaMetadata>(
            StringComparer.OrdinalIgnoreCase);
    }

    private (DateTime LastWriteUtc, long Length) RefreshRevision()
    {
        var revision = _store.GetMetadataFileStamp();
        lock (_gate)
        {
            if (!_revisionLoaded || _revision != revision)
            {
                _details.Clear();
                _summaries.Clear();
                _missingDetails.Clear();
                _missingSummaries.Clear();
                _all = null;
                _revision = revision;
                _revisionLoaded = true;
            }
        }
        return revision;
    }

    public void InvalidateReadCache()
    {
        InvalidateUserStateCache();
        lock (_gate)
        {
            _details.Clear();
            _summaries.Clear();
            _missingDetails.Clear();
            _missingSummaries.Clear();
            _all = null;
            _revisionLoaded = false;
        }
    }

    public void NotifyArtworkCacheRelocated()
    {
        InvalidateReadCache();
        Changed?.Invoke(this, new MediaRepositoryChange(
            "artwork_cache_relocated", string.Empty, string.Empty));
    }

    private void Invalidate(IEnumerable<string> paths, string kind,
        string? previousPath = null)
    {
        var changed = paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var committedRevision = _store.GetMetadataFileStamp();
        lock (_gate)
        {
            foreach (var path in changed)
            {
                _details.Remove(path);
                _summaries.Remove(path);
                _missingDetails.Remove(path);
                _missingSummaries.Remove(path);
            }
            if (!string.IsNullOrWhiteSpace(previousPath))
            {
                _details.Remove(previousPath);
                _summaries.Remove(previousPath);
                _missingDetails.Remove(previousPath);
                _missingSummaries.Remove(previousPath);
            }
            _all = null;
            _revisionLoaded = false;
            _observedRevision = committedRevision;
            _observedRevisionLoaded = true;
        }
        if (Diagnostic is null && Changed is null)
            return;
        if (changed.Length > 25)
        {
            Diagnostic?.Invoke("MEDIA_REPOSITORY_INVALIDATE",
                $"kind={kind} count={changed.Length}");
            PublishChange(new MediaRepositoryChange(kind, "", "",
                previousPath, changed));
            return;
        }
        foreach (var path in changed)
        {
            var mediaId = FindMediaId(path) ?? string.Empty;
            Diagnostic?.Invoke("MEDIA_REPOSITORY_INVALIDATE",
                $"kind={kind} media_id={mediaId} path={path}");
            PublishChange(new MediaRepositoryChange(kind,
                mediaId, path, previousPath));
        }
    }

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadSummariesForTmdbIds(
        IEnumerable<int> movieIds, IEnumerable<int> seriesIds) =>
        _store.LoadSummariesForTmdbIds(movieIds, seriesIds);

    public IReadOnlyDictionary<int, IReadOnlyList<TmdbMediaMetadata>>
        LoadSummariesForCastMembers(IEnumerable<int> personIds) =>
        _store.LoadSummariesForCastMembers(personIds);

    public IReadOnlyList<TmdbSeriesSeasonMetadata> LoadSeriesSeasons(
        int seriesId, string? language) =>
        _store.LoadSeriesSeasons(seriesId, language);

    public IReadOnlyDictionary<string, List<TmdbSeriesSeasonMetadata>> LoadSeriesArtworkSnapshot() =>
        _store.LoadSeriesArtworkSnapshot();

    public IReadOnlyList<TmdbMediaMetadata> LoadSeriesMembers(int seriesId) =>
        _store.LoadSeriesMembers(seriesId);

    public void SaveSeriesSeasons(int seriesId, string? language,
        IEnumerable<TmdbSeriesSeasonMetadata> seasons)
    {
        _store.SaveSeriesSeasons(seriesId, language, seasons);
        SeriesChanged?.Invoke(seriesId);
    }

    public (TmdbPersonMetadata Person, DateTime UpdatedUtc)? LoadPerson(
        int personId, string language) => _people.Load(personId, language);

    public HashSet<int> LoadFreshPersonIds(IReadOnlyCollection<int> personIds,
        string language, int minimumDataVersion,
        IReadOnlySet<int>? portraitRequiredIds = null,
        int requiredDetailFlags = 3) =>
        _people.LoadFreshPersonIds(personIds, language, minimumDataVersion,
            portraitRequiredIds, requiredDetailFlags);

    public string? LoadPersonProfileImagePath(int personId) =>
        _people.LoadProfileImagePath(personId);

    internal TmdbPersonStore.PortraitResolution ResolvePersonPortrait(int personId,
        string language, string? fallback = null, Func<string, bool>? isValid = null) =>
        _people.ResolvePortrait(personId, language, fallback, isValid);

    public void SavePerson(TmdbPersonMetadata person, string language)
    {
        _people.Save(person, language);
        OnPersonStatisticsChanged();
        PersonChanged?.Invoke(person.TmdbId);
    }

    // Presentation aggregates exist only in the application. The headless
    // worker shares this repository without taking a dependency on its UI.
    partial void OnPersonStatisticsChanged();

    public bool SavePersonProfileImagePath(int personId, string language,
        string profileLocalPath)
    {
        var changed = _people.SaveProfileImagePath(personId, language, profileLocalPath);
        if (changed) PersonChanged?.Invoke(personId);
        return changed;
    }

    public bool Merge(IEnumerable<TmdbMediaMetadata> metadata,
        bool replaceLegacyAutoTitles = false, string? expectedMediaId = null, bool explicitMatch = false)
    {
        var entries = metadata.ToArray();
        if (!_store.Merge(entries, replaceLegacyAutoTitles, expectedMediaId, explicitMatch))
            return false;
        Invalidate(entries.Select(entry => entry.FilePath), "metadata");
        return true;
    }

    public bool RestoreFiles(IEnumerable<string> files,
        IReadOnlyDictionary<string, TmdbMediaMetadata> snapshot)
    {
        var paths = files.ToArray();
        if (!_store.RestoreFiles(paths, snapshot))
            return false;
        Invalidate(paths, "restore");
        return true;
    }

    public bool MovePaths(IEnumerable<TmdbMetadataPathMove> moves, out int moved,
        IReadOnlyDictionary<string, string?>? expectedIdentities = null, int? expectedMetadataCount = null,
        Action<TmdbMediaMetadata>? remapLocalAssets = null, Action? onCommitted = null,
        IReadOnlyList<RenameDisplacedMedia>? displaced = null, string? renameOperationId = null,
        IReadOnlyList<RenameDisplacedMedia>? restoreDisplaced = null, string? restoreOperationId = null)
    {
        var changes = moves.ToArray();
        if (!_store.MovePaths(changes, out moved, expectedIdentities, expectedMetadataCount, remapLocalAssets, onCommitted,
            displaced, renameOperationId, restoreDisplaced, restoreOperationId))
            return false;
        foreach (var item in displaced ?? []) Invalidate([item.ArchivePath], "path", item.OriginalPath);
        foreach (var item in restoreDisplaced ?? []) Invalidate([item.OriginalPath], "path", item.ArchivePath);
        foreach (var change in changes)
            Invalidate([change.NewPath], "path", change.OldPath);
        if (expectedIdentities is not null) InvalidateUserStateCache();
        return true;
    }

    internal void ReconcileEpisodeFiles(MediaLibraryData library, IReadOnlyCollection<string> files, CancellationToken token)
    {
        var result = _store.ReconcileEpisodeFiles(library, files, token);
        foreach (var move in result.Moves) Invalidate([move.NewPath], "path", move.OldPath);
        if (result.ChangedPaths.Count > 0) Invalidate(result.ChangedPaths, "episode_identity");
        if (result.Moves.Count > 0) InvalidateUserStateCache();
    }

    internal void UpdateExactEpisodeDetails(int seriesId, int seasonNumber,
        IReadOnlyDictionary<int, TmdbSeriesEpisodeMetadata> details, IEnumerable<string> files,
        IReadOnlySet<int> resolvedStills)
    {
        var paths = files.ToArray();
        if (!_store.UpdateExactEpisodeDetails(seriesId, seasonNumber, details, paths, resolvedStills))
            throw new IOException("Les données exactes des épisodes n’ont pas pu être enregistrées.");
        Invalidate(paths, "episode_details");
    }

    public int Remove(IEnumerable<string> files, bool excludeFromMatching = false)
    {
        var paths = files.ToArray();
        var removed = _store.Remove(paths, excludeFromMatching);
        if (removed > 0 || excludeFromMatching)
            Invalidate(paths, "metadata_removed");
        return removed;
    }

    public void Clear()
    {
        _store.Clear();
        lock (_gate)
        {
            _details.Clear();
            _summaries.Clear();
            _missingDetails.Clear();
            _missingSummaries.Clear();
            _all = null;
            _revisionLoaded = false;
        }
        PublishChange(new MediaRepositoryChange("reset", "", ""));
    }

    private void PublishChange(MediaRepositoryChange change)
    {
        if (Changed is not { } handlers)
            return;
        foreach (EventHandler<MediaRepositoryChange> handler in
                 handlers.GetInvocationList())
        {
            try { handler(this, change); }
            catch (Exception)
            {
                // A presentation failure cannot turn a committed database
                // write into an apparent write failure.
            }
        }
    }

    public bool UpdateEpisodeNames(int seriesId, int seasonNumber,
        IReadOnlyDictionary<int, string> names, IEnumerable<string> files,
        IReadOnlyDictionary<int, string>? stillPaths = null,
        IReadOnlySet<int>? resolvedStillEpisodes = null)
    {
        var paths = files.ToArray();
        if (!_store.UpdateEpisodeNames(seriesId, seasonNumber, names, paths,
                stillPaths, resolvedStillEpisodes))
            return false;
        Invalidate(paths, "episode");
        return true;
    }
}
