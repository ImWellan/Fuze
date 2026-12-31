namespace FusePlayer.Services;

internal sealed record SeriesOfficialCountSummary(int SeriesId, int? Seasons, int? Episodes,
    int? Specials, DateTime ObservedUtc, string Source, bool SourceMismatch, string Details,
    bool NeedsValidation = false, string? ValidationReason = null);

/// <summary>Official = all known regular seasons/episodes, including announced future episodes.
/// Collection completeness uses these same identities but its existing aired-only policy.</summary>
internal static class SeriesOfficialCounts
{
    internal static IEnumerable<CollectionEpisode> UniqueEpisodes(CollectionSeasonFacts season) => season.Episodes
        .Where(item => item.Number >= 0).OrderBy(item => item.Number).DistinctBy(item => item.Number)
        .DistinctBy(item => item.TmdbId > 0 ? "id:" + item.TmdbId : "number:" + item.Number);

    internal static bool HasDetailedResponse(SeriesCollectionFacts facts, int number) =>
        facts.Seasons.TryGetValue(number, out var season) && season.CompleteResponse &&
        season.SourceSeriesId == facts.SeriesId && season.RemoteSeasonId > 0;

    internal static CollectionSeasonDefinition[] CanonicalDefinitions(SeriesCollectionFacts facts) => facts.Definitions
        .Where(item => item.Number > 0).GroupBy(item => item.Number).OrderBy(group => group.Key)
        .Select(group => group.First()).Select(item => HasDetailedResponse(facts, item.Number)
            ? item with { EpisodeCount = UniqueEpisodes(facts.Seasons[item.Number]).Count() } : item).ToArray();

    internal static SeriesOfficialCountSummary Calculate(SeriesCollectionFacts? facts, int seriesId)
    {
        if (facts is null || facts.SeriesId != seriesId || !facts.DefinitionsComplete ||
            facts.DefinitionSource != "TMDBSeriesDetail" || facts.DefinitionObservedUtc == default)
        {
            var reason = seriesId <= 0 ? "MissingRemoteAssociation" : facts is null
                ? "RemoteDetailsNeverFetched" : "RemoteStructureUnavailable";
            if (facts?.SeriesId == seriesId && facts.LastKnownCounts is { } previous && previous.SeriesId == seriesId &&
                (previous.Seasons is >= 0 || previous.Episodes is >= 0))
                return previous with { Seasons = previous.Seasons is >= 0 ? previous.Seasons : null,
                    Episodes = previous.Episodes is >= 0 ? previous.Episodes : null,
                    NeedsValidation = true, ValidationReason = previous.Source == "HistoricalTMDBSeasonCache"
                        ? "MigrationMissingValue" : reason };
            return new(seriesId, null, null, null, default, "Unknown", false,
                $"{reason} : aucune structure officielle exploitable pour cette identité ; aucun recours aux fichiers détenus.",
                true, reason);
        }
        var raw = facts.ReportedSeasons ?? facts.Definitions;
        var regular = raw.Where(item => item.Number > 0).GroupBy(item => item.Number).Select(group => group.First()).ToArray();
        var canonical = CanonicalDefinitions(facts);
        var declared = regular.Sum(item => (long)Math.Max(0, item.EpisodeCount));
        var selected = canonical.Sum(item => (long)Math.Max(0, item.EpisodeCount));
        var specials = raw.Where(item => item.Number == 0).GroupBy(item => item.Number)
            .Select(group => group.First()).Sum(item => Math.Max(0, item.EpisodeCount));
        if (facts.SpecialSeason is { CompleteResponse: true } special && special.SourceSeriesId == seriesId && special.RemoteSeasonId > 0)
            specials = UniqueEpisodes(special).Count();
        var duplicates = raw.GroupBy(item => item.Number).Any(group => group.Select(item => item.EpisodeCount).Distinct().Count() > 1);
        var duplicateEpisodes = facts.Seasons.Where(pair => canonical.Any(item => item.Number == pair.Key))
            .Any(pair => pair.Value.Episodes.Count != UniqueEpisodes(pair.Value).Count());
        var globalIncludesSpecials = specials > 0 && facts.ReportedEpisodeCount == declared + specials;
        var mismatch = duplicates || duplicateEpisodes || raw.Any(item => item.EpisodeCount < 0 || item.Number < 0) ||
            facts.ReportedEpisodeCount is int global && global != declared && !globalIncludesSpecials ||
            facts.ReportedSeasonCount is int seasonTotal && seasonTotal != regular.Length || declared != selected;
        var detailed = canonical.All(item => HasDetailedResponse(facts, item.Number));
        // Validation confidence is not absence of a value. The reproducible,
        // deduplicated regular structure remains displayable during reconciliation.
        int? episodes = selected <= int.MaxValue ? (int)selected : null;
        if (episodes is null && facts.LastKnownCounts is { SeriesId: var oldId, Episodes: >= 0 } old && oldId == seriesId)
            episodes = old.Episodes;
        var future = canonical.Where(item => SeriesCollectionCompleteness.TryAirDate(item.AirDate, out var date) &&
            date > DateOnly.FromDateTime(DateTime.Today)).Select(item => item.Number);
        var source = detailed ? "TMDBRegularSeasonDetails" : "TMDBRegularSeasonSummaries";
        var countObserved = facts.DefinitionObservedUtc;
        if (mismatch && !detailed && facts.LastKnownCounts is { NeedsValidation: false, Episodes: >= 0 } validated &&
            validated.SeriesId == seriesId)
        {
            // A conflicting, not-yet-detailed refresh is weaker evidence than
            // the previous validated official total, not proof it disappeared.
            episodes = validated.Episodes;
            source = validated.Source + ":LastValidatedDuringReconciliation";
            countObserved = validated.ObservedUtc;
        }
        var detailDates = string.Join(';', facts.Seasons.Where(pair => canonical.Any(item => item.Number == pair.Key))
            .Select(pair => $"S{pair.Key}={pair.Value.ObservedUtc:O}"));
        var detail = $"TMDB Series ID : {seriesId}\nSource : {source}\nRécupération racine UTC : {facts.DefinitionObservedUtc:O}\n" +
            $"number_of_seasons : {facts.ReportedSeasonCount?.ToString() ?? "non capturé (cache historique)"}\n" +
            $"number_of_episodes : {facts.ReportedEpisodeCount?.ToString() ?? "non capturé (cache historique)"}\n" +
            $"Saisons déclarées : {string.Join(';', raw.Select(item => $"S{item.Number}={item.EpisodeCount}"))}\n" +
            $"Récupération des détails UTC : {detailDates}\n" +
            $"Somme régulière déclarée : {declared}\nSomme avec spéciaux : {declared + specials}\nSpéciaux : {specials}\n" +
            $"Total global incluant exactement les spéciaux : {globalIncludesSpecials}\n" +
            $"Saisons futures incluses dans l'officiel : {string.Join(',', future)}\n" +
            $"Structure canonique : {string.Join(';', canonical.Select(item => $"S{item.Number}={item.EpisodeCount}"))}\n" +
            $"Total retenu : {episodes?.ToString() ?? "inconnu — synchronisation détaillée requise"}\n" +
            $"Dernier checkpoint connu : saisons={facts.LastKnownCounts?.Seasons}, épisodes={facts.LastKnownCounts?.Episodes}, UTC={facts.LastKnownCounts?.ObservedUtc:O}\n" +
            "Politique : officiel connu, sans Saison 0 ni total local ; détails uniques prioritaires, futurs inclus.\n" +
            $"Détails complets : {detailed}\nDoublons contradictoires : {duplicates || duplicateEpisodes}";
        var needsValidation = mismatch || episodes is null || canonical.Length == 0 || episodes == 0;
        return new(seriesId, canonical.Length, episodes, facts.ReportedSeasons is null && facts.SpecialSeason is null ? null : specials,
            countObserved, source, mismatch, detail, needsValidation,
            needsValidation ? episodes is null ? "MetadataCountOverflow" : mismatch ? "MetadataCountMismatch" : "ZeroRemoteCount" : null);
    }
}
