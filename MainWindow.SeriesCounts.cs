using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly Dictionary<int, SeriesOfficialCountSummary> _officialSeriesCounts = [];
    private readonly Dictionary<int, Task> _officialSeriesCountLoads = [];
    private readonly HashSet<int> _officialSeriesCountsDirty = [];

    private async Task LoadOfficialSeriesCountSnapshotAsync()
    {
        try
        {
            var snapshot = await RunScheduled(SeriesCollectionStore.ReadDisplaySnapshot,
                BackgroundResource.Disk, BackgroundWorkPriority.Visible);
            foreach (var pair in snapshot) _officialSeriesCounts[pair.Key] = pair.Value;
            UiPerformanceTrace.Event("SERIES_COUNTS_CHECKPOINT_LOADED",
                $"series={snapshot.Count} historical={snapshot.Values.Count(item => item.Source == "HistoricalTMDBSeasonCache")} network=false");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { UiPerformanceTrace.Event("SERIES_COUNTS_CHECKPOINT_LOAD_FAILED", error.ToString()); }
    }

    private async Task RecoverSavedSeriesStructuresAsync()
    {
        try
        {
            var owners = await RunScheduled(_mediaRepository.LoadSeriesStructureOwners,
                BackgroundResource.Sql, BackgroundWorkPriority.Offscreen);
            if (IsStartupStopping) return;
            var libraries = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
            owners = owners.Where(owner => libraries.Any(library =>
                (LibraryMediaTypePolicy.ContentKinds(library.Type) & LibraryContentKinds.Series) != 0 &&
                FuzeHealthCenterService.WithinLibrary(owner.Path, library)))
                .OrderBy(owner => _officialSeriesCounts.TryGetValue(owner.SeriesId, out var summary) &&
                    summary.Seasons is not null && summary.Episodes is not null ? 1 : 0).ToArray();
            var missing = owners.Count(owner => !_officialSeriesCounts.TryGetValue(owner.SeriesId, out var summary) ||
                summary.Seasons is null || summary.Episodes is null || summary.NeedsValidation);
            if (owners.Length >= 10 && missing * 2 >= owners.Length)
                UiPerformanceTrace.Event("SeriesStructureMetadataRegression",
                    $"associated={owners.Length} needing_validation_or_migration={missing} reason=CanonicalStructureMissingOrRejected");
            // Sequential producer, not hundreds of queued network jobs. A visible
            // series may join an existing recovery or use the spare slot.
            foreach (var owner in owners)
            {
                if (IsStartupStopping) return;
                var previous = _officialSeriesCounts.GetValueOrDefault(owner.SeriesId);
                if (previous is { Source: "HistoricalTMDBSeasonCache" })
                    await RunScheduled(() => SeriesCollectionStore.MigrateDisplayCheckpoint(previous),
                        BackgroundResource.Disk, BackgroundWorkPriority.Offscreen);
                var summary = previous ?? SeriesOfficialCounts.Calculate(null, owner.SeriesId);
                if (summary.Seasons is null || summary.Episodes is null || summary.NeedsValidation)
                    UiPerformanceTrace.Event("SERIES_STRUCTURE_METADATA_STATE",
                        $"media={owner.MediaId} series={owner.SeriesId} library={string.Join(';', libraries.Where(library => FuzeHealthCenterService.WithinLibrary(owner.Path, library)).Select(LibraryIndexStore.GetLibraryKey))} " +
                        $"path={owner.Path} title={owner.Title} cache_seasons={summary.Seasons} cache_episodes={summary.Episodes} " +
                        $"source={summary.Source} db_count_columns=not_used remote_root_available={summary.Source != "Unknown" && summary.Source != "HistoricalTMDBSeasonCache"} " +
                        $"reason={summary.ValidationReason ?? "RemoteDetailsNeverFetched"} observed_utc={summary.ObservedUtc:O}");
                var language = libraries.FirstOrDefault(library => FuzeHealthCenterService.WithinLibrary(owner.Path, library))?.Language;
                await _tmdbMetadataService.RecoverSeriesStructureAsync(owner.SeriesId, language,
                    BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
                await RefreshOfficialSeriesCountsAsync(owner.SeriesId);
            }
        }
        catch (OperationCanceledException) when (IsStartupStopping) { }
        catch (Exception error) { UiPerformanceTrace.Event("SERIES_STRUCTURE_RECOVERY_QUEUE_FAILED", error.ToString()); }
    }

    private async Task RecoverVisibleSeriesStructureAsync(int seriesId, string? language)
    {
        try
        {
            if (_safeMode.IsSafeMode || IsStartupStopping) return;
            await _tmdbMetadataService.RecoverSeriesStructureAsync(seriesId, language,
                BackgroundWorkPriority.Visible, ApplicationStartup.Cancellation);
            if (!IsStartupStopping) await RefreshOfficialSeriesCountsAsync(seriesId);
        }
        catch (OperationCanceledException) when (IsStartupStopping) { }
        catch (Exception error) { UiPerformanceTrace.Event("SERIES_STRUCTURE_VISIBLE_RECOVERY_FAILED", $"series={seriesId} {error}"); }
    }

    private Task RefreshOfficialSeriesCountsAsync(int seriesId)
    {
        if (seriesId <= 0 || _isClosing) return Task.CompletedTask;
        if (_officialSeriesCountLoads.TryGetValue(seriesId, out var existing))
        { _officialSeriesCountsDirty.Add(seriesId); return existing; }
        var task = RefreshOfficialSeriesCountsCoreAsync(seriesId);
        if (!task.IsCompleted) _officialSeriesCountLoads[seriesId] = task;
        return task;
    }

    private async Task RefreshOfficialSeriesCountsCoreAsync(int seriesId)
    {
        try
        {
            var priority = GetSeriesTmdbId(_libraryDetailMetadata) == seriesId
                ? BackgroundWorkPriority.Visible : BackgroundWorkPriority.Offscreen;
            var previous = _officialSeriesCounts.GetValueOrDefault(seriesId);
            var summary = await RunScheduled(() => SeriesCollectionStore.ReadDisplay(seriesId, previous),
                BackgroundResource.Disk, priority);
            if (_isClosing) return;
            _officialSeriesCounts[seriesId] = summary;
            if (GetSeriesTmdbId(_libraryDetailMetadata) == seriesId)
            {
                var before = LibraryDetailEpisodeCountText?.Text;
                var owned = GetLocalSeriesEntries(seriesId).Where(item => !item.CustomSeason &&
                        (item.Adapted ? item.Metadata.SeasonNumber : item.SeasonNumber) > 0)
                    .Select(item => item.Adapted ? (item.Metadata.SeasonNumber, item.Metadata.EpisodeNumber) :
                        ((int?)item.SeasonNumber, (int?)item.EpisodeNumber)).Distinct().Count();
                if (previous != summary) SetLibrarySeriesEpisodeCountLabels(seriesId, visible: true);
                UiPerformanceTrace.Event("SERIES_OFFICIAL_COUNTS", summary.Details +
                    $"\nÉpisodes réguliers indexés localement (distincts) : {owned}\nAvant : {before}\nAprès : {LibraryDetailEpisodeCountText?.Text}");
            }
            var path = _libraryMetadataByFile.FirstOrDefault(pair => GetSeriesTmdbId(pair.Value) == seriesId).Key;
            if (GetSeriesTmdbId(_libraryDetailMetadata) == seriesId && _libraryDetailMediaPath is { } detailPath)
                path = detailPath;
            string? sourceTitle = null;
            if (string.IsNullOrWhiteSpace(path) && summary.SourceMismatch)
            {
                var owners = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
                var owner = await RunScheduled(() => _mediaRepository.FindSeriesCountRepresentative(seriesId,
                    candidate => owners.Any(library => FuzeHealthCenterService.WithinLibrary(candidate, library) &&
                        (LibraryMediaTypePolicy.ContentKinds(library.Type) & LibraryContentKinds.Series) != 0)),
                    BackgroundResource.Sql, priority);
                path = owner?.Path;
                sourceTitle = owner?.Title;
            }
            if (!string.IsNullOrWhiteSpace(path))
            {
                var title = sourceTitle ?? _libraryMetadataByFile.GetValueOrDefault(path)?.DisplayTitle ?? _libraryDetailMetadata?.DisplayTitle ?? "";
                await _healthCenterService.UpdateSeriesCountDiagnosticAsync(summary, path, title,
                    _mediaLibraries.Select(CloneMediaLibrary).ToArray(), priority);
            }
            else
                await _healthCenterService.UpdateSeriesCountDiagnosticAsync(summary, "", "", [], priority);
            if (summary.Seasons is null || summary.Episodes is null)
                UiPerformanceTrace.Event("SERIES_STRUCTURE_UNKNOWN",
                    $"series={seriesId} path={path} previous_seasons={previous?.Seasons} previous_episodes={previous?.Episodes} " +
                    $"persisted_or_cache_seasons={summary.Seasons} persisted_or_cache_episodes={summary.Episodes} " +
                    $"source={summary.Source} reason={summary.ValidationReason ?? "RemoteStructureUnavailable"}\n{summary.Details}");
        }
        catch (OperationCanceledException) when (ApplicationStartup.Cancellation.IsCancellationRequested) { }
        catch (Exception error) { UiPerformanceTrace.Event("SERIES_OFFICIAL_COUNTS_FAILED", $"series={seriesId} {error}"); }
        finally
        {
            _officialSeriesCountLoads.Remove(seriesId);
            if (_officialSeriesCountsDirty.Remove(seriesId) && !_isClosing)
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() => _ = RefreshOfficialSeriesCountsAsync(seriesId)));
        }
    }
}
