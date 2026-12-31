using System.IO;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed record OrganizationAlignmentEpisode(string MediaId, string Path, string SourceIdentity,
    int SeriesId, RegularEpisode Target, OrganizationEpisodeDetails? Details);

public sealed partial class MediaRepository
{
    internal bool TryFinalizeOrganizationEpisodes(IReadOnlyList<OrganizationAlignmentEpisode> episodes)
    {
        if (!_store.TryFinalizeOrganizationEpisodes(episodes, out var changed)) return false;
        if (changed.Length > 0) Invalidate(changed, "episode_identity");
        return true;
    }
}

public sealed partial class TmdbMetadataStore
{
    // The adaptation has already verified the target. This transition only
    // carries those details across when the physical path now proves the same
    // episode. Never replace a different real or manual association.
    internal bool TryFinalizeOrganizationEpisodes(IReadOnlyList<OrganizationAlignmentEpisode> episodes,
        out string[] changedPaths)
    {
        var changed = new List<string>();
        var finalized = false;
        var succeeded = WithMetadataWriteLock(() =>
        {
            using var catalog = FuzeCatalogDatabase.OpenConnection();
            using var transaction = catalog.BeginTransaction();
            var updates = new List<TmdbMediaMetadata>();
            foreach (var item in episodes)
            {
                var target = item.Target;
                if (!File.Exists(item.Path) || !LocalEpisodeStructure.MatchesNumberedPath(item.Path, target.Season, target.Episode))
                    return true;
                using var identity = catalog.CreateCommand();
                identity.Transaction = transaction;
                identity.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$path COLLATE NOCASE;";
                identity.Parameters.AddWithValue("$path", item.Path);
                if (!string.Equals(identity.ExecuteScalar() as string, item.MediaId, StringComparison.OrdinalIgnoreCase))
                    return true;
                var current = LoadOneCatalog(catalog, transaction, item.Path);
                if (current is null || current.SeriesTmdbId != item.SeriesId || current.MediaType != "episode" ||
                    SeriesOrganizationDetailsStore.SourceIdentity(current) != item.SourceIdentity) return true;
                var same = current.TmdbId == target.TmdbId && current.SeasonNumber == target.Season && current.EpisodeNumber == target.Episode;
                if (same && (item.Details is null ||
                    (EpisodeTitleResolver.ResolveName(current, target.Episode) is not null ||
                     EpisodeTitleResolver.NormalizeName(item.Details.Name, target.Episode) is null) &&
                    (string.IsNullOrWhiteSpace(item.Details.StillLocalPath) || File.Exists(current.EpisodeStillLocalPath)))) continue;
                if (!same && (current.IsManualAssociation ||
                    current.TmdbId > 0 && current.TmdbId != item.SeriesId && current.TmdbId != target.TmdbId)) return true;
                if (item.Details is not { } details || details.SeriesId != item.SeriesId || details.Season != target.Season ||
                    details.Episode != target.Episode || details.TmdbId != target.TmdbId || details.SourceIdentity != item.SourceIdentity)
                    return true;
                var episode = same ? current.CreateSynchronizationSnapshot() : LocalEpisodeStructure.Rebind(current, target.Season, target.Episode);
                episode.TmdbId = target.TmdbId;
                episode.EpisodeAssociationVersion = 1;
                episode.EpisodeAirDate = details.AirDate;
                if (!current.UserEditedFields.HasFlag(TmdbMediaEditedFields.DisplayTitle)) episode.SecondaryText = details.Name;
                if (!current.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview)) episode.Overview = details.Overview;
                episode.RuntimeMinutes = details.RuntimeMinutes ?? current.RuntimeMinutes;
                episode.EpisodeStillLocalPath = details.StillLocalPath ?? (same ? current.EpisodeStillLocalPath : null);
                episode.EpisodeStillResolved = details.StillResolved || same && current.EpisodeStillResolved;
                episode.SourceData["Episode"] = SourceData.Verified(true);
                episode.SourceData["EpisodeTitle"] = SourceData.Verified(EpisodeTitleResolver.NormalizeName(details.Name, target.Episode) is not null);
                updates.Add(episode);
            }
            if (updates.Count > 0)
            {
                UpsertCatalog(catalog, transaction, updates);
                FuzeCatalogDatabase.IncrementRevision(catalog, transaction);
            }
            transaction.Commit();
            changed.AddRange(updates.Select(item => item.FilePath));
            finalized = true;
            return true;
        });
        changedPaths = succeeded ? changed.ToArray() : [];
        return succeeded && finalized;
    }
}
