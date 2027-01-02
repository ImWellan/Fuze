using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed partial class LocalAvailabilityService
{
    internal const int LocalDataValidationVersion = 3;
    private readonly LocalDataValidationStore _validation = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _validationLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _dirtyValidationPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, long> _dirtyValidationPeople = new();
    private readonly ConcurrentDictionary<string, long> _dirtyValidationArtifacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, long> _dirtyValidationSeries = new();
    private readonly AsyncLocal<Dictionary<string, LocalDataArtifact>?> _artifactObservation = new();
    private readonly AsyncLocal<HashSet<int>?> _personObservation = new();
    private readonly AsyncLocal<CancellationToken> _validationCancellation = new();
    private readonly ConcurrentDictionary<int, object> _personValidationLocks = new();
    private readonly ConcurrentDictionary<string, object> _mediaValidationLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (LocalDataArtifact[] Artifacts, int[] People)> _mediaObservations = new(StringComparer.OrdinalIgnoreCase);
    private static string MediaValidationScope(IReadOnlyList<FusePlayer.Models.TmdbMediaMetadata>? episodes) =>
        LocalDataValidationStore.Hash(string.Join('|', (episodes ?? []).Select(e => e.FilePath).Order(StringComparer.OrdinalIgnoreCase)));
    private readonly ConcurrentDictionary<(int, string), LocalDataArtifact[]> _personArtifacts = new();
    internal event Action<LocalDataValidationView, bool>? ValidationProgress;
    private sealed record Manifest(string Path, string MediaId, int SeriesId, string Signature);
    private sealed class ValidationYieldToPlayback : Exception { }

    private void CheckValidationBudget()
    {
        var cancellation = _validationCancellation.Value;
        if (!cancellation.CanBeCanceled) return;
        cancellation.ThrowIfCancellationRequested();
        if (BackgroundTaskScheduler.IsAtOrBelowPriority(
                BackgroundTaskScheduler.CurrentPriority, BackgroundWorkPriority.ProbableNavigation) &&
            BackgroundTaskScheduler.Shared.PlaybackMode == PlaybackPriorityMode.Active)
            throw new ValidationYieldToPlayback();
    }

    internal async Task RecheckSavedLibrariesAsync(IReadOnlyList<FusePlayer.Models.MediaLibraryData> libraries,
        BackgroundTaskScheduler scheduler, CancellationToken cancellation, Func<bool>? shouldWait = null)
    {
        foreach (var library in libraries)
        {
            cancellation.ThrowIfCancellationRequested();
            while (scheduler.HasCatalogOrActorWork || shouldWait?.Invoke() == true)
                await Task.Delay(1000, cancellation).ConfigureAwait(false);
            await scheduler.WaitForPlaybackBudgetAsync(cancellation, BackgroundWorkPriority.Offscreen).ConfigureAwait(false);
            var files = await scheduler.Schedule("local-availability.saved-index", BackgroundWorkPriority.Offscreen, BackgroundResource.Sql,
                _ => MediaRepository.Shared.TryLoadLibraryFast(library, out var cached) ? cached : null,
                cancellationToken: cancellation).ConfigureAwait(false);
            if (files is null) continue; // No directory scan to manufacture a startup index.
            try
            {
                await EvaluateLibraryAsync(files, library.Language, scheduler, BackgroundWorkPriority.Offscreen,
                    cancellation, libraryKey: LibraryIndexStore.GetLibraryKey(library), libraryName: library.Name).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception error) { BackgroundSchedulerTrace.Event("LOCAL_VALIDATION_STARTUP_FAILED", $"library={library.Name} error={error}"); }
        }
    }

    internal void LoadValidationState() => _validation.LoadViews();
    internal LocalDataValidationView? PeekLibraryValidation(string key, string? language) =>
        _validation.Peek(key, ValidationLanguage(language));
    internal LocalDataMediaPreview? PeekMediaValidation(string libraryKey, string path, string? language) =>
        _validation.PeekMedia(libraryKey, ValidationLanguage(language), path);
    internal LocalDataValidationView[] ValidationViews => _validation.Views;
    private readonly ConcurrentDictionary<string, FusePlayer.Models.MediaLibraryData> _validationLibraries = new();
    internal void SetValidationLibraries(IReadOnlyList<FusePlayer.Models.MediaLibraryData> libraries)
    {
        var keys = libraries.Select(LibraryIndexStore.GetLibraryKey).ToHashSet();
        foreach (var key in _validationLibraries.Keys.Where(key => !keys.Contains(key))) _validationLibraries.TryRemove(key, out _);
        foreach (var library in libraries)
            _validationLibraries[LibraryIndexStore.GetLibraryKey(library)] = new()
            {
                Name = library.Name,
                Type = library.Type,
                Language = library.Language,
                Files = [.. library.Files],
                Folders = [.. library.Folders]
            };
    }

    internal async Task RecheckAffectedLibrariesAsync(IReadOnlyList<LocalAvailabilityTarget> targets,
        BackgroundTaskScheduler scheduler, CancellationToken token)
    {
        foreach (var library in _validationLibraries.Values)
        {
            token.ThrowIfCancellationRequested();
            await scheduler.WaitForPlaybackBudgetAsync(token, BackgroundWorkPriority.UserSynchronization).ConfigureAwait(false);
            var files = await scheduler.Schedule("local-data.affected-index", BackgroundWorkPriority.UserSynchronization,
                BackgroundResource.Sql, _ => MediaRepository.Shared.TryLoadLibraryFast(library, out var cached) ? cached : null,
                cancellationToken: token).ConfigureAwait(false);
            if (files is null) continue;
            var view = PeekLibraryValidation(LibraryIndexStore.GetLibraryKey(library), library.Language);
            var affected = targets.Any(target => target.MediaPath.Length > 0 && files.Contains(target.MediaPath, StringComparer.OrdinalIgnoreCase)) ||
                targets.Any(target => target.PersonId > 0 && (view?.IncompleteUnits is null ||
                    view.IncompleteUnits.Any(unit => unit.Causes.Any(cause => cause.Target?.PersonId == target.PersonId))));
            if (!affected) continue;
            var affectedPaths = targets.Where(target => target.MediaPath.Length > 0 &&
                    files.Contains(target.MediaPath, StringComparer.OrdinalIgnoreCase))
                .Select(target => target.MediaPath)
                .Concat((view?.IncompleteUnits ?? []).Where(unit => unit.Causes.Any(cause =>
                    targets.Any(target => target.PersonId > 0 && target.PersonId == cause.Target?.PersonId)))
                    .SelectMany(unit => unit.Media.Select(member => member.Path)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            await EvaluateLibraryAsync(files, library.Language, scheduler, BackgroundWorkPriority.UserSynchronization, token,
                libraryKey: LibraryIndexStore.GetLibraryKey(library), libraryName: library.Name,
                forcePaths: affectedPaths.Length > 0 ? affectedPaths : null).ConfigureAwait(false);
        }
    }
    private static string ValidationLanguage(string? language) =>
        TmdbPersonStore.NormalizeLanguage(TmdbMetadataService.ResolveLanguage(language));

    private void InvalidateValidation(MediaRepositoryChange change)
    {
        // Progress/history/playlist changes do not change local-data completeness.
        if (change.Kind is "progress" or "playlist" || change.Kind.StartsWith("user_state:", StringComparison.Ordinal)) return;
        var now = DateTime.UtcNow.Ticks;
        foreach (var path in (change.Paths ?? []).Concat(new[] { change.FilePath, change.PreviousPath ?? "" }))
            if (path.Length > 0) _dirtyValidationPaths[path] = now;
        Invalidate(); // Keep durable results; the manifest detects external commits without a path list.
    }

    private void ObserveArtifact(FileInfo file)
    {
        if (_artifactObservation.Value is { } observation)
            observation[file.FullName] = new(file.FullName, file.Exists ? file.Length : -1,
                file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
    }

    private static bool ArtifactChanged(LocalDataArtifact saved)
    {
        try
        {
            var current = new FileInfo(saved.Path);
            return (current.Exists ? current.Length : -1) != saved.Length ||
                (current.Exists ? current.LastWriteTimeUtc.Ticks : 0) != saved.WrittenTicks;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static long FolderStamp(string directory)
    {
        try { return Directory.Exists(directory) ? Directory.GetLastWriteTimeUtc(directory).Ticks : 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return -1; }
    }

    // Header/source revisions only: no full metadata models, video reads/hashes,
    // image decoding or remote requests for complete, unchanged units.
    private static Dictionary<string, Manifest> ReadManifest(string[] files, CancellationToken token, bool headersOnly = false)
    {
        var result = new Dictionary<string, Manifest>(StringComparer.OrdinalIgnoreCase);
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var batch in files.Chunk(300))
        {
            token.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            var parameters = batch.Select((path, i) => "$p" + i).ToArray();
            command.CommandText = """
                SELECT e.file_path,e.media_id,coalesce(mm.media_type,''),mm.series_tmdb_id,coalesce(mm.tmdb_id,0),
                """ + (headersOnly ? "'',0,0,0 " : """
                       coalesce(mm.summary_payload,''),coalesce(mm.file_write_ticks,0),
                       (SELECT max(pm.updated_ticks) FROM media_cast mc JOIN person_metadata pm ON pm.person_id=mc.person_id WHERE mc.file_path=e.file_path),
                       (SELECT max(ps.verified_ticks) FROM media_cast mc JOIN person_source_data ps ON ps.person_id=mc.person_id WHERE mc.file_path=e.file_path)
                """) + " " + """
                FROM media_entities e LEFT JOIN media_metadata mm ON mm.file_path=e.file_path WHERE e.file_path IN (
                """ + string.Join(',', parameters) + ")";
            for (var i = 0; i < batch.Length; i++) command.Parameters.AddWithValue(parameters[i], batch[i]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var series = reader.IsDBNull(3) ? reader.GetString(2) == "tv" ? reader.GetInt32(4) : 0 : reader.GetInt32(3);
                var signature = headersOnly ? "" : LocalDataValidationStore.Hash(reader.GetString(5) + "|" + reader.GetInt64(6) +
                    "|" + (reader.IsDBNull(7) ? 0 : reader.GetInt64(7)) + "|" + (reader.IsDBNull(8) ? 0 : reader.GetInt64(8)));
                result[reader.GetString(0)] = new(reader.GetString(0), reader.GetString(1), series, signature);
            }
        }
        return result;
    }

    internal async Task<LibraryAvailabilityEvaluation> EvaluateLibraryAsync(
        IReadOnlyCollection<string> paths, string? language,
        BackgroundTaskScheduler scheduler, BackgroundWorkPriority priority,
        CancellationToken cancellationToken = default, Action<int, int>? progress = null,
        string? libraryKey = null, bool forceIncomplete = false, string libraryName = "",
        IReadOnlyCollection<string>? forcePaths = null, string? detailPath = null,
        Action<LocalAvailabilityResult?>? knownMediaResult = null)
    {
        if (BackgroundTaskScheduler.CurrentPriority == BackgroundWorkPriority.LocalDataCompletion)
            priority = BackgroundWorkPriority.LocalDataCompletion;
        var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var lang = ValidationLanguage(language);
        libraryKey ??= LocalDataValidationStore.Hash(string.Join('\n', files));
        var scanLock = _validationLocks.GetOrAdd("library:" + libraryKey + ":" + lang, _ => new(1));
        var opportunistic = priority == BackgroundWorkPriority.LocalDataCompletion;
        // Interactive scans retain their existing serialization. Bulk scans
        // never own a library-wide gate across yields, file checks or repairs.
        if (!opportunistic) await scanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = Stopwatch.StartNew();
        var nowStartedUtc = DateTime.UtcNow;
        var operation = scheduler.BeginOperation("local-validation:" + Guid.NewGuid().ToString("N"),
            "local-availability.scan", detailPath is null ? "Revérification incrémentale des données locales"
                : "Revérification ciblée des données locales du média", priority);
        using var scope = operation.EnterScope();
        try
        {
            await scheduler.WaitForPlaybackBudgetAsync(cancellationToken, priority).ConfigureAwait(false);
            var manifest = await scheduler.Schedule("local-availability.manifest", priority, BackgroundResource.Sql,
                token =>
                {
                    var headers = ReadManifest(files, token, headersOnly: detailPath is not null);
                    if (detailPath is null) return headers;
                    var series = headers.GetValueOrDefault(detailPath)?.SeriesId ?? 0;
                    var relevant = files.Where(path => string.Equals(path, detailPath, StringComparison.OrdinalIgnoreCase) ||
                        series > 0 && headers.GetValueOrDefault(path)?.SeriesId == series).ToArray();
                    foreach (var pair in ReadManifest(relevant, token)) headers[pair.Key] = pair.Value;
                    return headers;
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var policy = LocalDataValidationStore.Hash(JsonSerializer.Serialize(CacheProfileService.Current) +
                "|" + CacheProfileService.ActiveProfile + "|" + FuzeStoragePaths.ImagesDirectory + "|" + FuzeStoragePaths.ThumbnailsDirectory);
            var units = files.GroupBy(path => manifest.GetValueOrDefault(path)?.SeriesId is > 0
                ? "series:" + manifest[path].SeriesId : "media:" + (manifest.GetValueOrDefault(path)?.MediaId ?? path), StringComparer.OrdinalIgnoreCase)
                .Select(group => (Id: group.Key, Paths: group.ToArray(), Series: manifest.GetValueOrDefault(group.First())?.SeriesId ?? 0)).ToArray();
            var unitKeys = units.ToDictionary(unit => unit.Id, unit => lang + "|" + policy + "|" + unit.Id + "|" +
                LocalDataValidationStore.Hash(string.Join('\n', unit.Paths.Select(p => manifest.GetValueOrDefault(p)?.MediaId ?? p))));
            var currentFolders = FolderStamp(FuzeStoragePaths.ImagesDirectory) + ":" + FolderStamp(FuzeStoragePaths.ThumbnailsDirectory);
            var directoryStamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long CurrentDirectoryStamp(string directory)
            {
                if (!directoryStamps.TryGetValue(directory, out var stamp))
                    directoryStamps[directory] = stamp = FolderStamp(directory);
                return stamp;
            }
            var previous = _validation.Peek(libraryKey, lang);
            // Read the shared season file once per pass instead of once per series.
            var seasonIndex = units.Any(unit => unit.Series > 0) && detailPath is null && forcePaths is null
                ? MediaRepository.Shared.LoadSeriesArtworkSnapshot() : null;
            var previewsByKey = (previous?.MediaPreviews ?? []).ToDictionary(item => item.Key, StringComparer.Ordinal);
            var causesByKey = (previous?.IncompleteUnits ?? []).ToDictionary(item => item.Key, StringComparer.Ordinal);
            var results = new Dictionary<string, LocalDataValidationEntry>(StringComparer.Ordinal);
            var work = new List<(string Key, string Signature, string[] Paths, int Series, LocalDataValidationEntry? Old)>();
            var reused = 0;
            foreach (var unit in units)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await scheduler.WaitForPlaybackBudgetAsync(cancellationToken, priority).ConfigureAwait(false);
                var key = unitKeys[unit.Id];
                if (detailPath is not null && !unit.Paths.Contains(detailPath, StringComparer.OrdinalIgnoreCase))
                {
                    // Other units are summary bookkeeping only. Once the small
                    // preview index exists, opening a detail reads no entry files
                    // or artifact/season metadata for unrelated media.
                    if (previewsByKey.TryGetValue(key, out var preview))
                    {
                        var explanation = causesByKey.GetValueOrDefault(key);
                        var retainedResult = new LocalAvailabilityResult(preview.State, explanation?.Causes ?? [],
                            preview.Explanation, BlockingItems: explanation?.Causes);
                        results[key] = new(key, "", LocalDataValidationVersion, retainedResult, unit.Paths, [], [],
                            preview.CheckedUtc, DateTime.MinValue, 0, LocalDataValidationStatus.NeedsRecheck,
                            Media: explanation?.Media);
                    }
                    else if (_validation.ReadEntry(key) is { } retained) results[key] = retained; // Legacy index migration, no verification.
                    reused++;
                    continue;
                }
                var old = _validation.ReadEntry(key);
                if (detailPath is not null)
                {
                    // Callback happens before any reevaluation. Checking is
                    // technical state only; old.Result is still the business fact.
                    knownMediaResult?.Invoke(old?.Result);
                }
                if (forcePaths is not null && old is not null &&
                    !unit.Paths.Any(path => forcePaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
                {
                    // Post-repair publication targets this unit, not another
                    // pass over every season JSON/artifact in the library.
                    // The initial/final normal validation still checks dirty
                    // units and membership through the complete manifest.
                    results[key] = old;
                    reused++;
                    continue;
                }
                // Season definitions are small shared metadata, not image payloads.
                var seasons = unit.Series <= 0 ? "" : seasonIndex is null
                    ? JsonSerializer.Serialize(MediaRepository.Shared.LoadSeriesSeasons(unit.Series, lang))
                    : JsonSerializer.Serialize((seasonIndex.GetValueOrDefault(TmdbMetadataStore.GetSeriesSeasonsKey(unit.Series, lang)) ?? [])
                        .Where(s => s is not null && s.SeriesTmdbId == unit.Series && s.SeasonNumber >= 0)
                        .OrderBy(s => s.SeasonNumber).ToArray());
                var signature = LocalDataValidationStore.Hash(string.Join('|', unit.Paths.Select(p => manifest.GetValueOrDefault(p)?.Signature ?? "unassociated")) + seasons);
                // v3 enriches blocking causes/file evidence, not the definition
                // of already-present complete data. Migrate incompletes first;
                // do not decode every complete library again on next startup.
                var requiresMigration = old is not null && old.Version != LocalDataValidationVersion &&
                    (!old.Result.IsComplete || old.Result.Items.Any(item => item.IsUnavailableAtSource &&
                        item.Target?.Field is "Title" or "Metadata"));
                var changed = old is null || old.Directories is null || requiresMigration || old.Signature != signature ||
                    unit.Paths.Any(p => _dirtyValidationPaths.GetValueOrDefault(p) > old.CheckedUtc.Ticks) ||
                    _dirtyValidationSeries.GetValueOrDefault(unit.Series) > old.CheckedUtc.Ticks ||
                    old.People.Any(id => _dirtyValidationPeople.GetValueOrDefault(id) > old.CheckedUtc.Ticks) ||
                    old.Artifacts.Any(a => _dirtyValidationArtifacts.GetValueOrDefault(a.Path) > old.CheckedUtc.Ticks);
                // Offline create/delete/rename changes a cache directory stamp.
                // Check lightweight dependency stamps, not decoding all images.
                if (!changed && (previous?.ArtifactDirectoryStamp != currentFolders ||
                    old!.Directories!.Any(d => CurrentDirectoryStamp(d.Path) != d.WrittenTicks)))
                    changed = old!.Artifacts.Any(ArtifactChanged);
                // Each detail opening really rechecks its own dependency stamps,
                // including changes missed while Fuse was closed. No decoding or
                // network work for a complete, unchanged unit.
                if (!changed && detailPath is not null) changed = old!.Artifacts.Any(ArtifactChanged);
                if (old is not null) results[key] = old.Media is null ? old with
                {
                    Media = unit.Paths.Select(path => new LocalDataMedia(manifest.GetValueOrDefault(path)?.MediaId ?? "",
                        path, Path.GetFileNameWithoutExtension(path), "")).ToArray()
                } : old;
                if (changed || old!.NextCheckUtc <= DateTime.UtcNow || forceIncomplete && !old.Result.IsComplete ||
                    forcePaths is not null && unit.Paths.Any(path => forcePaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
                    work.Add((key, signature, unit.Paths, unit.Series, old));
                else reused++;
            }
            work = work.OrderBy(item => item.Old?.Result.IsComplete == false || item.Old?.Status == LocalDataValidationStatus.TemporaryError ? 0 : item.Old is null ? 1 : 2).ToList();
            operation.Report("Éléments à revoir", 0, work.Count);
            var verified = 0;
            var corrected = 0;
            async Task Publish(bool checking)
            {
                var view = await scheduler.Schedule("local-availability.checkpoint", priority, BackgroundResource.Disk,
                    _ => _validation.UpdateView(libraryKey, lang, current =>
                    {
                        // A foreground detail may have committed while this
                        // background scan yielded. Never repaint its older facts.
                        foreach (var preview in current?.MediaPreviews ?? [])
                            if (results.TryGetValue(preview.Key, out var candidate) && preview.CheckedUtc > candidate.CheckedUtc &&
                                _validation.ReadEntry(preview.Key) is { } newer) results[preview.Key] = newer;
                        if (opportunistic && current?.MediaPreviews is { } membership && current.CheckedUtc > nowStartedUtc &&
                            !membership.Select(item => item.Key).ToHashSet(StringComparer.Ordinal).SetEquals(unitKeys.Values))
                            return null; // Membership changed: next pass uses current files.
                        if (detailPath is not null && (current ?? previous) is { MediaPreviews: not null, IncompleteUnits: not null } latest &&
                            results.Values.FirstOrDefault(entry => entry.Paths.Contains(detailPath, StringComparer.OrdinalIgnoreCase)) is { } verifiedUnit)
                            return LocalDataCompleteness.UpdateKnownUnit(latest, verifiedUnit);
                        if (results.Count != units.Length) return null;
                        return LocalDataCompleteness.Snapshot(libraryKey, lang, libraryName, results.Values, currentFolders);
                    }), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (view is not null) ValidationProgress?.Invoke(view, checking);
            }
            if (detailPath is null && work.Count > 0 && previous is not null)
                ValidationProgress?.Invoke(previous, true);
            var lastPublished = Stopwatch.GetTimestamp();
            foreach (var item in work)
            {
                var finished = false;
                while (!finished)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (opportunistic) await scheduler.WaitForCompletionBudgetAsync(cancellationToken, operation.SetBudgetWait).ConfigureAwait(false);
                    else await scheduler.WaitForPlaybackBudgetAsync(cancellationToken, priority).ConfigureAwait(false);
                    var unitLock = _validationLocks.GetOrAdd("unit:" + item.Key, _ => new(1));
                    var entry = await scheduler.ScheduleAsync<LocalDataValidationEntry?>("local-availability.unit", priority, BackgroundResource.Disk, async token =>
                    {
                        await unitLock.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var latest = _validation.ReadEntry(item.Key);
                            // Another library/completion request may have just verified this exact unit.
                            if (!forceIncomplete && (forcePaths is null || !item.Paths.Any(path => forcePaths.Contains(path, StringComparer.OrdinalIgnoreCase))) &&
                                    latest is not null && latest.Version == LocalDataValidationVersion &&
                                    latest != item.Old && latest.Signature == item.Signature &&
                                    latest.NextCheckUtc > DateTime.UtcNow && latest.CheckedUtc > DateTime.UtcNow.AddSeconds(-5)) return latest;
                            if (latest is not null)
                                _validation.Save(latest with { Status = LocalDataValidationStatus.Checking, NextCheckUtc = DateTime.MinValue });
                            var observed = new Dictionary<string, LocalDataArtifact>(StringComparer.OrdinalIgnoreCase);
                            var people = new HashSet<int>();
                            var checkedUtc = DateTime.UtcNow;
                            _validationCancellation.Value = token;
                            _artifactObservation.Value = observed; _personObservation.Value = people;
                            LocalAvailabilityResult result;
                            LocalDataMedia[] members = item.Paths.Select(path => new LocalDataMedia(
                                    manifest.GetValueOrDefault(path)?.MediaId ?? "", path, Path.GetFileNameWithoutExtension(path), "")).ToArray();
                            try
                            {
                                var records = MediaRepository.Shared.LoadForFiles(item.Paths);
                                members = members.Select(member => records.TryGetValue(member.Path, out var record)
                                        ? member with
                                {
                                    Title = record.DisplayTitle,
                                    MediaType = record.MediaType,
                                    SeasonNumber = record.SeasonNumber,
                                    EpisodeNumber = record.EpisodeNumber
                                } : member).ToArray();
                                var metadata = records.Values.OrderByDescending(m => m.Cast?.Count ?? 0).FirstOrDefault();
                                var representative = metadata?.FilePath ?? item.Paths[0];
                                lock (_gate) foreach (var path in item.Paths) _media.Remove(path);
                                result = EvaluateMedia(metadata, representative, lang, records.Values.ToArray());
                            }
                            catch (ValidationYieldToPlayback) { return null; }
                            catch (Exception error) when (error is not OperationCanceledException)
                            { result = new(LocalAvailabilityState.Error, [new("Vérification locale", false, error.ToString(), SynchronizationDataState.Failed)], error.ToString()); }
                            finally { _artifactObservation.Value = null; _personObservation.Value = null; _validationCancellation.Value = default; }
                            var failures = result.State == LocalAvailabilityState.Error ? Math.Min(10, (latest?.Failures ?? 0) + 1) : 0;
                            var delay = result.IsComplete ? TimeSpan.FromDays(result.UnavailableCount > 0 ? 30 : 7)
                                    : failures > 0 ? TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, failures))) : TimeSpan.FromMinutes(10);
                            var state = result.IsComplete ? LocalDataValidationStatus.Complete : failures > 0
                                    ? LocalDataValidationStatus.TemporaryError : LocalDataValidationStatus.Incomplete;
                            var saved = new LocalDataValidationEntry(item.Key, item.Signature, LocalDataValidationVersion,
                                    result, item.Paths, people.ToArray(), observed.Values.ToArray(), checkedUtc,
                                    DateTime.UtcNow + delay, failures, state,
                                    observed.Keys.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                                        .Select(directory => new LocalDataArtifact(directory, 0, FolderStamp(directory))).ToArray(), members);
                            // These are verified leaf facts, not a progress-only
                            // notification. Publish resolved fields immediately
                            // even while other repairs in the same series run.
                            // BuildResult keeps genuinely ready data Complete.
                            token.ThrowIfCancellationRequested();
                            _validation.Save(saved);
                            return saved;
                        }
                        finally { unitLock.Release(); }
                    }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (entry is null) continue; // finally releases the unit before waiting for playback.
                    results[item.Key] = entry;
                    finished = true;
                    verified++;
                    if (item.Old is not null && item.Old.Result.IsComplete != entry.Result.IsComplete) corrected++;
                }
                progress?.Invoke(verified, work.Count);
                operation.Report("Éléments revérifiés", verified, work.Count);
                // Individual entries are already durable. Batch only the expensive
                // library-wide counters; the final publication is unconditional for changes.
                if (detailPath is null && verified < work.Count &&
                    Stopwatch.GetElapsedTime(lastPublished) >= TimeSpan.FromSeconds(2))
                {
                    await Publish(checking: true).ConfigureAwait(false);
                    lastPublished = Stopwatch.GetTimestamp();
                }
            }
            // A detail cache hit must not rewrite/repaint a whole library.
            // The first preview-index migration is bookkeeping, not a new scan.
            if (verified > 0 || previous?.MediaPreviews is null || detailPath is null &&
                (previous.LastError is not null || previous.ArtifactDirectoryStamp != currentFolders ||
                 previous.LibraryName != libraryName || previewsByKey.Count != units.Length ||
                 unitKeys.Values.Any(key => !previewsByKey.ContainsKey(key) ||
                     results.TryGetValue(key, out var entry) && entry.CheckedUtc > previewsByKey[key].CheckedUtc)))
                await Publish(checking: false).ConfigureAwait(false);
            var final = _validation.Peek(libraryKey, lang)?.Summary ??
                LocalDataCompleteness.Snapshot(libraryKey, lang, libraryName, results.Values, currentFolders).Summary;
            var targets = results.Values.SelectMany(e => (e.Result.SynchronizationTargets ?? []).Concat(e.Result.VerificationTargets ?? []))
                .DistinctBy(t => t.Key).ToArray();
            var incomplete = results.Values.Where(e => !e.Result.IsComplete).SelectMany(e => e.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            BackgroundSchedulerTrace.Event("LOCAL_VALIDATION_INCREMENTAL",
                $"library={libraryKey} detail={detailPath is not null} reused={reused} verified={verified} corrected={corrected} elapsed_ms={started.ElapsedMilliseconds} remote_requests=0 complete={final.Complete}/{final.Total}");
            operation.Complete();
            return new(final, incomplete, targets, detailPath is null ? null :
                results.Values.FirstOrDefault(entry => entry.Paths.Contains(detailPath, StringComparer.OrdinalIgnoreCase))?.Result);
        }
        catch (OperationCanceledException) { operation.Cancelled(); throw; }
        catch (Exception error)
        {
            if (_validation.Peek(libraryKey, lang) is { } previous)
            {
                var retained = previous with { LastError = error.Message };
                _validation.Save(retained);
                ValidationProgress?.Invoke(retained, false);
            }
            operation.Fail(error.Message); throw;
        }
        finally { if (!opportunistic) scanLock.Release(); }
    }
}
