using System.IO;
using System.Security.Cryptography;
using System.Text;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed record OrganizationSyncTarget(string Path, string SourceIdentity, int SeriesId,
    int Season, int Episode, int ExpectedEpisodeId);

public sealed partial class TmdbMetadataService
{
    internal static string OrganizationLanguage(string? language) => ResolveLanguage(language);
    internal async Task<bool> SynchronizeOrganizationAsync(string key, SeriesOrganizationOptions owner,
        OrganizationSyncTarget[] targets, string? language, Action changed, CancellationToken cancellation)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token) || targets.Length == 0) return false;
        var resolved = ResolveLanguage(language);
        using var responseScope = BeginTargetedSynchronizationScope();
        var existing = SeriesOrganizationDetailsStore.Read(key, owner).ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var rows = targets.Where(target => existing.TryGetValue(target.Path, out var row) &&
                row.SourceIdentity == target.SourceIdentity && row.SeriesId == target.SeriesId &&
                row.Season == target.Season && row.Episode == target.Episode)
            .ToDictionary(target => target.Path, target => existing[target.Path], StringComparer.OrdinalIgnoreCase);
        var prefix = SeriesOrganizationDetailsStore.ImagePrefix(key, owner);
        var complete = true;
        bool Current() => ReferenceEquals(SeriesOrganizationStore.Get(key), owner);
        async Task Publish(bool finished = false)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException(cancellation);
            var saved = await BackgroundTaskScheduler.Shared.Schedule("series.organization.details-save",
                BackgroundWorkPriority.Offscreen, BackgroundResource.Disk,
                _ => SeriesOrganizationDetailsStore.Save(key, owner, resolved, rows.Values, finished), cancellationToken: cancellation);
            if (!saved) throw new OperationCanceledException(cancellation);
            changed();
        }
        // Season units are sequential; images are requested only for owned files.
        // The existing transport supplies quotas, cancellation and playback yielding.
        foreach (var group in targets.GroupBy(item => (item.SeriesId, item.Season)))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Current()) return false;
            var detail = await GetAsync<TmdbTvSeasonDetail>(
                $"tv/{group.Key.SeriesId}/season/{group.Key.Season}?language={Uri.EscapeDataString(resolved)}",
                token, cancellation, allowMissingSource: true, workPriority: BackgroundWorkPriority.Offscreen).ConfigureAwait(false);
            if (detail is null) { complete = false; continue; }
            var remote = detail.Episodes.GroupBy(item => item.EpisodeNumber).ToDictionary(set => set.Key, set => set.ToArray());
            foreach (var target in group)
            {
                if (!remote.TryGetValue(target.Episode, out var matches) || matches.Length != 1 ||
                    matches[0].Id <= 0 || target.ExpectedEpisodeId > 0 && matches[0].Id != target.ExpectedEpisodeId)
                {
                    complete = false;
                    rows.Remove(target.Path);
                    UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_IDENTITY_REJECTED",
                        $"series={target.SeriesId} season={target.Season} episode={target.Episode} expected_id={target.ExpectedEpisodeId} path={target.Path}");
                    continue;
                }
                var episode = matches[0];
                rows.TryGetValue(target.Path, out var previous);
                rows[target.Path] = new(target.Path, target.SourceIdentity, target.SeriesId, target.Season,
                    target.Episode, episode.Id, episode.Name ?? string.Empty, episode.Overview ?? string.Empty,
                    episode.AirDate ?? string.Empty, episode.Runtime > 0 ? episode.Runtime : null,
                    previous?.TmdbId == episode.Id ? previous.StillLocalPath : null,
                    string.IsNullOrWhiteSpace(episode.StillPath));
            }
            await Publish(); // Titles survive an interrupted image transfer.
            foreach (var target in group)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Current()) return false;
                if (!rows.TryGetValue(target.Path, out var row) || row.StillResolved) continue;
                var episode = remote[target.Episode][0];
                var imageVersion = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(episode.StillPath!)))[..16];
                var image = await CacheImageAsync(episode.StillPath, prefix + imageVersion + "-episode", episode.Id,
                    token, cancellation, verifyExisting: true).ConfigureAwait(false);
                rows[target.Path] = row with { StillLocalPath = image, StillResolved = image is not null };
                if (image is null) complete = false;
            }
            await Publish();
        }
        complete &= rows.Count == targets.Length && rows.Values.All(item => item.StillResolved);
        await Publish(complete);
        UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_SYNC_COMPLETED",
            $"profile={SeriesOrganizationDetailsStore.KeyHash(key)} files={targets.Length} resolved={rows.Count} complete={complete}");
        return complete;
    }
}
