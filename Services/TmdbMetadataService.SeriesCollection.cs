using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class TmdbMetadataService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Lazy<Task>> _seriesStructureRecovery = new();
    private readonly SemaphoreSlim _seriesStructureRecoverySlots = new(2);

    // Explicit organization recheck: refresh remote source facts, not local
    // associations. Uses the existing transport/scheduler, with no image loading.
    internal async Task<bool> RefreshOrganizationStructureAsync(int seriesId, string? language, CancellationToken cancellation,
        bool refreshKnownSeasons = true, IReadOnlySet<int>? forceSeasons = null)
    {
        if (seriesId <= 0 || !IsConfigured) return false;
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token)) return false;
        await _seriesStructureRecoverySlots.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var resolved = Uri.EscapeDataString(ResolveLanguage(language));
            var priority = refreshKnownSeasons ? BackgroundWorkPriority.Interaction : BackgroundWorkPriority.Offscreen;
            var root = await GetAsync<TmdbTvDetail>($"tv/{seriesId}?language={resolved}", token, cancellation,
                workPriority: priority).ConfigureAwait(false);
            var facts = refreshKnownSeasons ? null : await ReadCollectionFactsAsync(seriesId, cancellation, BackgroundWorkPriority.Offscreen).ConfigureAwait(false);
            foreach (var season in root.Seasons.Where(item => item.SeasonNumber > 0 && item.EpisodeCount > 0).OrderBy(item => item.SeasonNumber))
            {
                if (!refreshKnownSeasons && forceSeasons?.Contains(season.SeasonNumber) != true && facts is not null &&
                    SeriesOfficialCounts.HasDetailedResponse(facts, season.SeasonNumber) &&
                    SeriesOfficialCounts.UniqueEpisodes(facts.Seasons[season.SeasonNumber]).Count() == season.EpisodeCount) continue;
                await GetAsync<TmdbTvSeasonDetail>($"tv/{seriesId}/season/{season.SeasonNumber}?language={resolved}",
                    token, cancellation, workPriority: priority).ConfigureAwait(false);
            }
            return true;
        }
        finally { _seriesStructureRecoverySlots.Release(); }
    }

    // Metadata only: one background series at a time, with a second slot for
    // the visible detail. Each HTTP/disk unit is scheduled independently; no
    // scheduler resource is held while awaiting another resource or playback.
    internal async Task RecoverSeriesStructureAsync(int seriesId, string? language,
        BackgroundWorkPriority priority, CancellationToken cancellation)
    {
        if (seriesId <= 0 || !IsConfigured) return;
        var work = _seriesStructureRecovery.GetOrAdd(seriesId, _ => new Lazy<Task>(() =>
            Task.Run(() => RecoverSeriesStructureCoreAsync(seriesId, language, priority, cancellation), cancellation)));
        try { await work.Value.WaitAsync(cancellation).ConfigureAwait(false); }
        finally
        {
            if (work.IsValueCreated && work.Value.IsCompleted)
                _seriesStructureRecovery.TryRemove(new KeyValuePair<int, Lazy<Task>>(seriesId, work));
        }
    }

    private async Task RecoverSeriesStructureCoreAsync(int id, string? language,
        BackgroundWorkPriority priority, CancellationToken cancellation)
    {
        await _seriesStructureRecoverySlots.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var facts = await ReadCollectionFactsAsync(id, cancellation, priority).ConfigureAwait(false);
            var summary = SeriesOfficialCounts.Calculate(facts, id);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var needsDetails = facts is null || !facts.DefinitionsComplete || facts.ReportedSeasonCount is null ||
                facts.ReportedEpisodeCount is null || facts.Definitions.Any(item => item.Number > 0 &&
                    (!SeriesCollectionCompleteness.TryAirDate(item.AirDate, out var air) || air <= today) &&
                    !SeriesOfficialCounts.HasDetailedResponse(facts, item.Number));
            if ((!summary.NeedsValidation && !needsDetails) || facts?.NextStructureRetryUtc > DateTime.UtcNow) return;
            var token = _credentials.LoadToken();
            if (string.IsNullOrWhiteSpace(token)) return;
            var resolved = ResolveLanguage(language);
            try
            {
                // Root counts become available atomically before season details.
                await GetAsync<TmdbTvDetail>($"tv/{id}?language={Uri.EscapeDataString(resolved)}",
                    token, cancellation, workPriority: priority).ConfigureAwait(false);
                facts = await ReadCollectionFactsAsync(id, cancellation, priority).ConfigureAwait(false)
                    ?? throw new IOException("Remote structure checkpoint was not persisted.");
                foreach (var season in facts.Definitions.Where(item => item.Number > 0))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (SeriesCollectionCompleteness.TryAirDate(season.AirDate, out var air) && air > today) continue;
                    if (SeriesOfficialCounts.HasDetailedResponse(facts, season.Number) &&
                        SeriesOfficialCounts.UniqueEpisodes(facts.Seasons[season.Number]).Count() == season.EpisodeCount) continue;
                    await GetAsync<TmdbTvSeasonDetail>($"tv/{id}/season/{season.Number}?language={Uri.EscapeDataString(resolved)}",
                        token, cancellation, workPriority: priority).ConfigureAwait(false);
                }
                await SaveRecoveryOutcomeAsync(id, null, priority, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (IsCollectionSourceError(error, cancellation))
            {
                // HTTP 429/5xx/timeouts are never evidence that the old count
                // disappeared. The transport already owns bounded HTTP retries.
                var reason = error is JsonException ? "MetadataParseFailure" : error is HttpRequestException http
                    ? $"RemoteRequestFailed:{http.StatusCode?.ToString() ?? "Network"}" : "RemoteStructureUnavailable";
                await SaveRecoveryOutcomeAsync(id, reason, priority, cancellation).ConfigureAwait(false);
                BackgroundSchedulerTrace.Event("SERIES_STRUCTURE_RECOVERY_FAILED", $"series={id} reason={reason} previous_counts_preserved=true {error}");
            }
        }
        finally { _seriesStructureRecoverySlots.Release(); }
    }

    private static Task SaveRecoveryOutcomeAsync(int id, string? reason,
        BackgroundWorkPriority priority, CancellationToken cancellation) =>
        BackgroundTaskScheduler.Shared.Schedule("series.structure-checkpoint", priority, BackgroundResource.Disk, _ =>
        {
            SeriesCollectionStore.Update(id, facts =>
            {
                facts.StructureRefreshFailures = reason is null ? 0 : Math.Min(8, facts.StructureRefreshFailures + 1);
                facts.StructureRefreshReason = reason;
                facts.NextStructureRetryUtc = DateTime.UtcNow.Add(reason is null ? TimeSpan.FromDays(1) :
                    TimeSpan.FromMinutes(Math.Min(360, 15 * Math.Pow(2, facts.StructureRefreshFailures - 1))));
            });
        }, cancellationToken: cancellation);

    private static async Task CaptureRegularCollectionFactsAsync<T>(string route, T result,
        CancellationToken cancellationToken, BackgroundWorkPriority? priority = null)
    {
        var parts = route.Split('?')[0].Trim('/').Split('/');
        if (parts.Length < 2 || parts[0] != "tv" || !int.TryParse(parts[1], out var seriesId) || seriesId <= 0) return;
        if (parts.Length == 4 && parts[2] == "season" && result is TmdbTvSeasonDetail seasonDetail &&
            (!seasonDetail.EpisodesProvided || seasonDetail.Id <= 0 || seasonDetail.Episodes.Any(item => item is null)))
            throw new JsonException("MetadataParseFailure: partial TMDB season response; previous structure retained.");
        Action<SeriesCollectionFacts>? update = null;
        if (parts.Length == 2 && result is TmdbTvDetail tv)
        {
            if (tv.Id != seriesId) throw new JsonException("TMDB series response identity mismatch.");
            if (!tv.SeasonsProvided || tv.Seasons.Any(item => item is null || item.SeasonNumber < 0 || item.EpisodeCount < 0) ||
                tv.NumberOfSeasons is < 0 || tv.NumberOfEpisodes is < 0 ||
                tv.NumberOfSeasons is > 0 && !tv.Seasons.Any(item => item.SeasonNumber > 0) ||
                tv.NumberOfEpisodes is > 0 && !tv.Seasons.Any(item => item.SeasonNumber > 0 && item.EpisodeCount > 0))
                throw new JsonException("MetadataParseFailure: incomplete TMDB TV detail; previous structure retained.");
            var reported = tv.Seasons.Select(item => new CollectionSeasonDefinition(item.SeasonNumber,
                Math.Max(0, item.EpisodeCount), item.AirDate)).ToList();
            var definitions = reported.Where(item => item.Number > 0).DistinctBy(item => item.Number).ToList();
            update = facts =>
            {
                foreach (var number in facts.Seasons.Keys.Where(number => !definitions.Any(item => item.Number == number) ||
                    facts.Definitions.FirstOrDefault(item => item.Number == number) != definitions.FirstOrDefault(item => item.Number == number)).ToArray())
                    facts.Seasons.Remove(number); // Derived rows from removed seasons cannot leak into this identity.
                facts.Definitions = definitions;
                facts.ReportedSeasons = reported;
                facts.ReportedSeasonCount = tv.NumberOfSeasons;
                facts.ReportedEpisodeCount = tv.NumberOfEpisodes;
                facts.DefinitionObservedUtc = DateTime.UtcNow;
                facts.DefinitionsComplete = true;
                facts.DefinitionSource = "TMDBSeriesDetail";
                // A successful explicit sync clears recovery backoff. Recovery
                // itself must retain failures until its season phase succeeds.
                if (priority is null)
                {
                    facts.StructureRefreshFailures = 0;
                    facts.StructureRefreshReason = null;
                    facts.NextStructureRetryUtc = default;
                }
            };
        }
        else if (parts.Length == 4 && parts[2] == "season" &&
                 int.TryParse(parts[3], out var number) && number >= 0 &&
                 result is TmdbTvSeasonDetail { Id: > 0, EpisodesProvided: true } detail)
        {
            var episodes = detail.Episodes.Where(item => item.EpisodeNumber >= 0)
                .Select(item => new CollectionEpisode(item.EpisodeNumber, item.AirDate, item.Id)).ToList();
            update = facts =>
            {
                if (episodes.Count == 0 && facts.Definitions.Any(item => item.Number == number && item.EpisodeCount > 0))
                    throw new JsonException("MetadataParseFailure: empty season detail contradicts known episodes; previous structure retained.");
                var season = new CollectionSeasonFacts { ObservedUtc = DateTime.UtcNow, Episodes = episodes,
                    SourceSeriesId = seriesId, RemoteSeasonId = detail.Id, CompleteResponse = true };
                if (number == 0) facts.SpecialSeason = season;
                else facts.Seasons[number] = season;
            };
        }
        if (update is null) return;
        await BackgroundTaskScheduler.Shared.Schedule("collection.source-facts",
            priority ?? BackgroundTaskScheduler.CurrentPriority, BackgroundResource.Disk,
            _ =>
            {
                if (!SeriesCollectionStore.Update(seriesId, update))
                    throw new IOException($"Series structure checkpoint failed: {seriesId}; previous file retained.");
                var summary = SeriesOfficialCounts.Calculate(SeriesCollectionStore.Load(seriesId), seriesId);
                if (summary.SourceMismatch)
                    BackgroundSchedulerTrace.Event("MetadataEpisodeCountMismatch", summary.Details);
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // Sync enriches the derived catalogue, including completely unowned
    // regular seasons. Filtering itself never performs network requests.
    private async Task EnsureRegularCollectionFactsAsync(IEnumerable<TmdbMediaMetadata> metadata,
        string language, string token, bool forceRefresh, CancellationToken cancellationToken)
    {
        var ids = metadata.Select(item => item.SeriesTmdbId is > 0 ? item.SeriesTmdbId.Value :
                item.MediaType == "tv" ? item.TmdbId : 0).Where(id => id > 0).Distinct().ToArray();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Explicit synchronization refreshes the complete season list,
                // not only seasons represented by the supplied local files.
                // A scoped successful response can still be shared by GetAsync.
                await GetAsync<TmdbTvDetail>($"tv/{id}?language={Uri.EscapeDataString(language)}",
                    token, cancellationToken).ConfigureAwait(false);
                var facts = await ReadCollectionFactsAsync(id, cancellationToken).ConfigureAwait(false);
                if (facts is null) continue;
                var today = DateOnly.FromDateTime(DateTime.Today);
                var lastSeason = facts.Definitions.Select(item => item.Number).DefaultIfEmpty().Max();
                foreach (var definition in facts.Definitions.Where(item => item.Number > 0))
                {
                    var countMismatch = SeriesOfficialCounts.Calculate(facts, id).SourceMismatch;
                    if (!countMismatch && SeriesCollectionCompleteness.TryAirDate(definition.AirDate, out var firstAir) && firstAir > today) continue;
                    if (facts.Seasons.TryGetValue(definition.Number, out var known) &&
                        known.Episodes.Count > 0 && known.Episodes.All(item => item.TmdbId > 0) &&
                        known.CompleteResponse && known.SourceSeriesId == id && !countMismatch &&
                        known.Episodes.Select(item => item.Number).Distinct().Count() == definition.EpisodeCount && !forceRefresh &&
                        !((definition.Number == lastSeason || known.Episodes.Any(item =>
                            !SeriesCollectionCompleteness.TryAirDate(item.AirDate, out var date) || date >= today)) &&
                            DateTime.UtcNow - known.ObservedUtc > TimeSpan.FromMinutes(5))) continue;
                    try
                    {
                        await GetAsync<TmdbTvSeasonDetail>($"tv/{id}/season/{definition.Number.ToString(CultureInfo.InvariantCulture)}?language={Uri.EscapeDataString(language)}",
                            token, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (IsCollectionSourceError(error, cancellationToken))
                    { BackgroundSchedulerTrace.Event("COLLECTION_SOURCE_UNKNOWN", $"series={id} season={definition.Number} {error}"); }
                }
            }
            catch (Exception error) when (IsCollectionSourceError(error, cancellationToken))
            { BackgroundSchedulerTrace.Event("COLLECTION_SOURCE_UNKNOWN", $"series={id} {error}"); }
        }
    }

    private static Task<SeriesCollectionFacts?> ReadCollectionFactsAsync(int id, CancellationToken cancellationToken,
        BackgroundWorkPriority? priority = null) =>
        BackgroundTaskScheduler.Shared.Schedule("collection.read-facts", priority ?? BackgroundTaskScheduler.CurrentPriority,
            BackgroundResource.Disk, _ => SeriesCollectionStore.Load(id), cancellationToken: cancellationToken);

    private static bool IsCollectionSourceError(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && error is HttpRequestException or IOException or
            JsonException or UnauthorizedAccessException or TaskCanceledException;
}
