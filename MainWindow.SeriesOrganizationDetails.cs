using System.IO;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed class OrganizationDetailsJob(CancellationTokenSource cancellation)
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal Task Work { get; set; } = Task.CompletedTask;
    }
    private readonly Dictionary<string, OrganizationDetailsJob> _organizationDetailsJobs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _organizationDetailsRefreshPending = new(StringComparer.Ordinal);

    private Task<T> ScheduleOrganizationWork<T>(Func<T> action, BackgroundResource resource,
        BackgroundWorkPriority priority, CancellationToken cancellation) =>
        _backgroundTaskScheduler.Schedule("series.organization.details", priority, resource, _ => action(), cancellationToken: cancellation);
    private Task ScheduleOrganizationWork(Action action, BackgroundResource resource,
        BackgroundWorkPriority priority, CancellationToken cancellation) =>
        _backgroundTaskScheduler.Schedule("series.organization.details", priority, resource, _ => action(), cancellationToken: cancellation);

    internal TmdbMediaMetadata? OrganizationPresentationMetadata(string path, TmdbMediaMetadata? original, string? libraryId = null)
    {
        var library = libraryId is null ? FindOwningMediaLibrary(path, null) :
            _mediaLibraries.FirstOrDefault(item => LibraryIndexStore.GetLibraryKey(item) == libraryId);
        if (original is null || library is null || !HasSeriesOrganization(path, original, library)) return original;
        var local = GetLocalSeriesEntries(GetSeriesTmdbId(original), path, library)
            .FirstOrDefault(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        return local?.Adapted == true && SeriesOrganizationKey(path, original, library) is { } key &&
            SeriesOrganizationStore.Get(key) is { } owner
                ? OrganizationDisplayMetadata(key, owner, path, original, local.SeasonNumber, local.EpisodeNumber) ?? original : original;
    }

    private void QueueOrganizationDetailsSync(string key, string path, MediaLibraryData library, int seriesId, bool quiet = false, bool force = false,
        LocalSeriesEntry[]? prepared = null)
    {
        if (IsStartupStopping || !_safeMode.IsEnabled(SafeModeComponent.Synchronization) ||
            SeriesOrganizationStore.Get(key) is not { } owner) return;
        if (_organizationDetailsJobs.Remove(key, out var previous)) previous.Cancellation.Cancel();
        var entries = (prepared ?? GetLocalSeriesEntries(seriesId, path, library)).Where(item => item.Adapted).ToArray();
        var official = owner.Reference?.Episodes.ToDictionary(item => (item.Season, item.Episode));
        var targets = entries.Select(item =>
        {
            // Automatic adaptation uses its approved official tuple. A manual
            // display season is not automatically an official TMDB season.
            var targetSeries = owner.Reference?.SeriesId ?? GetSeriesTmdbId(item.Metadata);
            var targetSeason = owner.Reference is not null ? item.SeasonNumber : item.Metadata.SeasonNumber;
            var targetEpisode = owner.Reference is not null ? item.EpisodeNumber : item.Metadata.EpisodeNumber;
            var id = official?.GetValueOrDefault((item.SeasonNumber, item.EpisodeNumber))?.TmdbId ??
                (item.Metadata.MediaType == "episode" && item.Metadata.TmdbId != targetSeries ? item.Metadata.TmdbId : 0);
            return targetSeries > 0 && targetSeason is >= 0 && targetEpisode is >= 0
                ? new OrganizationSyncTarget(item.Path, SeriesOrganizationDetailsStore.SourceIdentity(item.Metadata),
                    targetSeries, targetSeason.Value, targetEpisode.Value, id) : null;
        }).Where(item => item is not null).Cast<OrganizationSyncTarget>().ToArray();
        var job = new OrganizationDetailsJob(CancellationTokenSource.CreateLinkedTokenSource(ApplicationStartup.Cancellation));
        _organizationDetailsJobs[key] = job;
        job.Work = RunOrganizationDetailsAsync(key, owner, targets, library.Language, job, quiet, force);
        ApplicationStartup.ObserveDiagnosticTask(job.Work);
    }

    private async Task RunOrganizationDetailsAsync(string key, SeriesOrganizationOptions owner,
        OrganizationSyncTarget[] requested, string? language, OrganizationDetailsJob job, bool quiet, bool force)
    {
        var cancellation = job.Cancellation.Token;
        try
        {
            var targets = await ScheduleOrganizationWork(() => requested.Where(item => File.Exists(item.Path)).ToArray(),
                BackgroundResource.Disk, BackgroundWorkPriority.Offscreen, cancellation);
            var cached = SeriesOrganizationDetailsStore.Read(key, owner).ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
            var complete = await ScheduleOrganizationWork(() => SeriesOrganizationDetailsStore.IsComplete(key, owner,
                    TmdbMetadataService.OrganizationLanguage(language)) && targets.Length == cached.Count &&
                targets.All(item => cached.TryGetValue(item.Path, out var row) && row.SourceIdentity == item.SourceIdentity &&
                    row.SeriesId == item.SeriesId && row.Season == item.Season && row.Episode == item.Episode &&
                    (item.ExpectedEpisodeId <= 0 || row.TmdbId == item.ExpectedEpisodeId)),
                BackgroundResource.Disk, BackgroundWorkPriority.Offscreen, cancellation);
            if (complete && !force) return;
            if (!quiet) ShowToast("Synchronisation des épisodes adaptés en arrière-plan…");
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_SYNC_STARTED",
                $"profile={SeriesOrganizationDetailsStore.KeyHash(key)} targets={targets.Length}");
            var synchronized = await _tmdbMetadataService.SynchronizeOrganizationAsync(key, owner, targets, language,
                () => QueueOrganizationDetailsRefresh(key), cancellation);
            if (!IsStartupStopping && synchronized && ReferenceEquals(SeriesOrganizationStore.Get(key), owner))
            {
                _organizationTrackingSignatures.Remove(key);
                QueueOrganizationTracking();
            }
            if (!IsStartupStopping && ReferenceEquals(SeriesOrganizationStore.Get(key), owner) && !quiet)
                ShowToast(synchronized ? "Les épisodes adaptés sont synchronisés." :
                    "Certains détails restent à synchroniser. La reprise se fera à la prochaine ouverture de Fuze.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_SYNC_FAILED",
                $"profile={SeriesOrganizationDetailsStore.KeyHash(key)} {error}");
            if (!IsStartupStopping && !quiet && ReferenceEquals(SeriesOrganizationStore.Get(key), owner))
                ShowToast("Synchronisation des épisodes adaptés interrompue. Les données reçues sont conservées pour la prochaine ouverture de Fuze.");
        }
        finally
        {
            if (_organizationDetailsJobs.GetValueOrDefault(key) == job) _organizationDetailsJobs.Remove(key);
            job.Cancellation.Dispose();
            if (!IsStartupStopping)
                await RunOrganizationDetailsCleanupAsync(key);
        }
    }

    private void QueueOrganizationDetailsRefresh(string key)
    {
        if (IsStartupStopping) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (IsStartupStopping || !_organizationDetailsRefreshPending.Add(key)) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _organizationDetailsRefreshPending.Remove(key);
                if (IsStartupStopping) return;
                _localSeriesProjections.Clear();
                if (_libraryDetailMediaPath is { } shown &&
                    SeriesOrganizationKey(shown, _libraryDetailMetadata, _selectedMediaLibrary) == key)
                {
                    foreach (var season in _libraryDetailEpisodesBySeason.Keys.ToArray())
                    {
                        var id = GetSeriesTmdbId(_libraryDetailMetadata);
                        _libraryDetailEpisodesBySeason[season] = BuildCachedOfficialEpisodeCards(id, season);
                        if (_librarySelectedSeasonNumber == season) BuildLibrarySeriesEpisodeCards(id, season);
                    }
                }
                if (_currentPlaybackContext is { } context && _currentIndex >= 0 && _currentIndex < Playlist.Count &&
                    MediaLocationsMatch(context.FilePath, Playlist[_currentIndex].Location) &&
                    SeriesOrganizationKey(context.FilePath, GetLibraryCardMetadata(context.FilePath,
                        FindOwningMediaLibrary(context.FilePath, null)), FindOwningMediaLibrary(context.FilePath, null)) == key)
                {
                    var item = Playlist[_currentIndex];
                    ResolvePlaylistPlaybackContext(item, "organization_details_refresh");
                    ApplyPlayerPlaybackContext(item, "organization_details_refresh");
                }
            }));
        }));
    }

    private void QueueOrganizationDetailsCleanup(string key)
    {
        var producer = _organizationDetailsJobs.GetValueOrDefault(key);
        producer?.Cancellation.Cancel();
        ApplicationStartup.ObserveDiagnosticTask(CleanAfterProducerAsync());
        QueueOrganizationDetailsRefresh(key);
        async Task CleanAfterProducerAsync()
        {
            if (producer is not null) await producer.Work;
            if (!IsStartupStopping) await RunOrganizationDetailsCleanupAsync(key);
        }
    }

    private async Task RunOrganizationDetailsCleanupAsync(string key)
    {
        try
        {
            await ScheduleOrganizationWork(() => SeriesOrganizationDetailsStore.CleanRetired(key),
                BackgroundResource.Disk, BackgroundWorkPriority.Maintenance, ApplicationStartup.Cancellation);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_CLEANUP_DEFERRED", error.ToString()); }
    }

    private async Task ResumeOrganizationDetailsAsync()
    {
        try
        {
            await ScheduleOrganizationWork(SeriesOrganizationDetailsStore.CleanOrphans, BackgroundResource.Disk,
                BackgroundWorkPriority.Maintenance, ApplicationStartup.Cancellation);
            QueueOrganizationTracking();
            await ReconcileOrganizationTrackingAsync();
            foreach (var library in _mediaLibraries.ToArray())
            {
                if (IsStartupStopping) return;
                var prefix = LibraryIndexStore.GetLibraryKey(library) + "\n";
                var activeKeys = SeriesOrganizationStore.Snapshot().Where(pair => pair.Value.Tracking is { } tracking
                    ? tracking.LibraryId.Length > 0 ? tracking.LibraryId == library.NavigationId : tracking.LibraryKey == LibraryIndexStore.GetLibraryKey(library)
                    : pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                if (activeKeys.Count == 0) continue;
                GetLibraryCardSnapshot(library, out var paths, out var metadata);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var inspected = 0;
                foreach (var path in paths)
                {
                    if (IsStartupStopping) return;
                    if (seen.Count == activeKeys.Count) break;
                    if (++inspected % 256 == 0) await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                    var original = metadata.GetValueOrDefault(path);
                    if (SeriesOrganizationKey(path, original, library) is not { } key ||
                        !activeKeys.Contains(key) || SeriesOrganizationStore.Get(key) is null || !seen.Add(key)) continue;
                    if (_organizationDetailsJobs.TryGetValue(key, out var existing)) { await existing.Work; continue; }
                    QueueOrganizationDetailsSync(key, path, library, GetSeriesTmdbId(original), quiet: true);
                    if (_organizationDetailsJobs.TryGetValue(key, out var job)) await job.Work;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_RESUME_FAILED", error.ToString()); }
    }
}
