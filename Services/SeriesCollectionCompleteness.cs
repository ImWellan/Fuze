using System.Globalization;

namespace FusePlayer.Services;

internal enum SeriesCollectionState { Unknown, Complete, Incomplete }
internal sealed record RegularEpisode(int Season, int Episode, int TmdbId = 0);
internal sealed record CollectionEpisode(int Number, string? AirDate, int TmdbId = 0);
internal sealed record CollectionSeasonDefinition(int Number, int EpisodeCount, string? AirDate);
internal sealed class CollectionSeasonFacts
{
    public DateTime ObservedUtc { get; set; }
    public int SourceSeriesId { get; set; }
    public int RemoteSeasonId { get; set; }
    public bool CompleteResponse { get; set; }
    public List<CollectionEpisode> Episodes { get; set; } = [];
}
internal sealed class SeriesCollectionFacts
{
    public int Version { get; set; } = 2;
    public int SeriesId { get; set; }
    public DateTime DefinitionObservedUtc { get; set; }
    public bool DefinitionsComplete { get; set; }
    public string DefinitionSource { get; set; } = "Unknown";
    // Display checkpoints are not proof of a complete expected episode set.
    // Keep them separate from DefinitionsComplete and from owned episode counts.
    public SeriesOfficialCountSummary? LastKnownCounts { get; set; }
    public DateTime NextStructureRetryUtc { get; set; }
    public int StructureRefreshFailures { get; set; }
    public string? StructureRefreshReason { get; set; }
    // Raw root evidence, deliberately separate from owned/local counts.
    // Null means a legacy response never captured the field, not zero.
    public int? ReportedSeasonCount { get; set; }
    public int? ReportedEpisodeCount { get; set; }
    public List<CollectionSeasonDefinition>? ReportedSeasons { get; set; }
    public CollectionSeasonFacts? SpecialSeason { get; set; } // Never participates in collection completeness.
    public List<CollectionSeasonDefinition> Definitions { get; set; } = [];
    public Dictionary<int, CollectionSeasonFacts> Seasons { get; set; } = [];
}
internal sealed record SeriesCollectionResult(SeriesCollectionState State,
    int Owned, int Expected, int Missing, string Reason,
    int[]? KnownRegularSeasons = null, int[]? OwnedRegularSeasons = null, int[]? MissingSeasons = null,
    RegularEpisode[]? MissingEpisodes = null, bool ExpectedEpisodeSetComplete = false);

/// <summary>Only regular seasons participate. Never use the TV-wide TMDB
/// episode count, presentation totals, watch state or official series status.</summary>
internal static class SeriesCollectionCompleteness
{
    internal static bool TryAirDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);

    internal static SeriesCollectionResult Evaluate(SeriesCollectionFacts? facts,
        IEnumerable<RegularEpisode> local, bool hasUnknownSeriesIdentity, DateOnly today,
        IReadOnlySet<int>? uncertainLocalSeasons = null, bool hasUnknownLocalSeason = false)
    {
        if (facts is not { Version: 2, SeriesId: > 0 } || facts.Definitions.Count == 0)
            return new(SeriesCollectionState.Unknown, 0, 0, 0, "Regular season metadata unavailable");

        var owned = local.Where(item => item.Season > 0 && item.Episode >= 0)
            .GroupBy(item => (item.Season, item.Episode)).ToDictionary(group => group.Key, group => group.ToArray());
        var localSeasons = owned.Keys.Select(key => key.Season).ToHashSet();
        var expected = new Dictionary<(int Season, int Episode), RegularEpisode>();
        var missingSeasons = new HashSet<int>();
        var unknown = !facts.DefinitionsComplete;
        var exactExpected = facts.DefinitionsComplete;
        var definitions = SeriesOfficialCounts.CanonicalDefinitions(facts);
        var knownSeasons = definitions.Select(item => item.Number).ToArray();
        foreach (var definition in definitions)
        {
            if (TryAirDate(definition.AirDate, out var firstAir) && firstAir > today) continue;
            if (!facts.Seasons.TryGetValue(definition.Number, out var season) || season.Episodes.Count == 0)
            {
                unknown = true;
                exactExpected = false;
                // First-air date + a positive official episode count proves
                // at least one aired episode, without inventing its identity
                // or assuming that the entire announced season has aired.
                if (definition.EpisodeCount > 0 && TryAirDate(definition.AirDate, out firstAir) && firstAir <= today &&
                    !localSeasons.Contains(definition.Number) && uncertainLocalSeasons?.Contains(definition.Number) != true &&
                    !hasUnknownLocalSeason) missingSeasons.Add(definition.Number);
                continue;
            }
            var episodes = SeriesOfficialCounts.UniqueEpisodes(season).ToArray();
            if (episodes.Length != definition.EpisodeCount) { unknown = true; exactExpected = false; }
            foreach (var episode in episodes)
            {
                var key = (definition.Number, episode.Number);
                var identity = new RegularEpisode(definition.Number, episode.Number, episode.TmdbId);
                if (!TryAirDate(episode.AirDate, out var airDate))
                {
                    // Undated, unowned episodes are not presumed aired.
                    exactExpected = false;
                    if (!owned.TryGetValue(key, out var claimed) || episode.TmdbId > 0 &&
                        !claimed.Any(item => item.TmdbId == episode.TmdbId)) unknown = true;
                }
                else if (airDate <= today) expected[key] = identity;
            }
        }
        var missingEpisodes = expected.Where(pair => !owned.TryGetValue(pair.Key, out var matches) ||
                pair.Value.TmdbId > 0 && !matches.Any(item => item.TmdbId == pair.Value.TmdbId))
            .Select(pair => pair.Value).OrderBy(item => item.Season).ThenBy(item => item.Episode).ToArray();
        foreach (var season in missingEpisodes.Select(item => item.Season).Distinct())
            if (!localSeasons.Contains(season) && uncertainLocalSeasons?.Contains(season) != true && !hasUnknownLocalSeason)
                missingSeasons.Add(season);
        var definiteMissing = missingEpisodes.Any(item => uncertainLocalSeasons?.Contains(item.Season) != true && !hasUnknownLocalSeason);
        var state = hasUnknownSeriesIdentity ? SeriesCollectionState.Unknown : missingSeasons.Count > 0 || definiteMissing
            ? SeriesCollectionState.Incomplete : unknown || missingEpisodes.Length > 0 || hasUnknownLocalSeason ||
                uncertainLocalSeasons is { Count: > 0 } ? SeriesCollectionState.Unknown : SeriesCollectionState.Complete;
        return new(state, expected.Count - missingEpisodes.Length, expected.Count, missingEpisodes.Length,
            hasUnknownSeriesIdentity ? "Unresolved series association" : missingSeasons.Count > 0
                ? "Aired regular seasons entirely absent locally" : definiteMissing ? "Aired regular episode identities missing locally"
                : state == SeriesCollectionState.Unknown ? "Partial expected structure or unresolved local associations"
                : "All expected aired regular identities held locally; specials excluded",
            knownSeasons, localSeasons.Order().ToArray(), missingSeasons.Order().ToArray(), missingEpisodes,
            exactExpected);
    }
}
