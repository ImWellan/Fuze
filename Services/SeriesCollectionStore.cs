using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Reconstructible, language-independent source facts. No user or
/// association data is modified. Call only on a background disk worker.</summary>
internal static class SeriesCollectionStore
{
    internal static string DirectoryPath => Path.Combine(StorageRootService.MetadataRoot, "series-collection");
    internal static string FilePath(int seriesId) => Path.Combine(DirectoryPath, $"{seriesId}.json");

    // Upgrade presentation from the existing remote season cache, never from
    // local season cards (whose counts include owned files). Do not union language
    // snapshots: they can represent different retrieval dates/old season lists.
    internal static Dictionary<int, SeriesOfficialCountSummary> ReadDisplaySnapshot()
    {
        var result = new Dictionary<int, SeriesOfficialCountSummary>();
        foreach (var pair in MediaRepository.Shared.LoadSeriesArtworkSnapshot())
        {
            if (!int.TryParse(pair.Key.Split(':')[0], out var id) || id <= 0 || pair.Value is null) continue;
            var rows = pair.Value.Where(row => row is not null && !row.IsLocalCustomSeason &&
                row.SeriesTmdbId == id && row.SeasonNumber >= 0 && row.EpisodeCount >= 0 &&
                row.SourceData?.Values.Any(SourceData.IsVerified) == true).ToArray();
            var regular = rows.Where(row => row.SeasonNumber > 0).GroupBy(row => row.SeasonNumber)
                .Select(group => group.First()).OrderBy(row => row.SeasonNumber).ToArray();
            if (regular.Length == 0) continue;
            var total = regular.Sum(row => (long)row.EpisodeCount);
            if (total > int.MaxValue) continue;
            var observed = regular.SelectMany(row => row.SourceData.Values).Where(SourceData.IsVerified)
                .Max(evidence => evidence.VerifiedUtc);
            var specials = rows.Where(row => row.SeasonNumber == 0).Select(row => row.EpisodeCount).DefaultIfEmpty().Max();
            var summary = new SeriesOfficialCountSummary(id, regular.Length, (int)total, specials, observed,
                "HistoricalTMDBSeasonCache", false,
                $"TMDB Series ID : {id}\nCache distant historique : {pair.Key}\nUTC : {observed:O}\n" +
                $"Saisons régulières : {string.Join(';', regular.Select(row => $"S{row.SeasonNumber}={row.EpisodeCount}"))}\n" +
                "Migration du dernier total distant connu ; validation racine en attente. Aucun total détenu/local.",
                true, "MigrationMissingValue");
            if (!result.TryGetValue(id, out var old) || observed > old.ObservedUtc) result[id] = summary;
        }
        if (Directory.Exists(DirectoryPath))
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out var id) || id <= 0) continue;
                var summary = ReadDisplay(id);
                if (summary.Seasons is >= 0 || summary.Episodes is >= 0 || !result.ContainsKey(id)) result[id] = summary;
            }
        return result;
    }

    internal static SeriesOfficialCountSummary ReadDisplay(int seriesId, SeriesOfficialCountSummary? fallback = null)
    {
        var facts = Load(seriesId);
        var summary = SeriesOfficialCounts.Calculate(facts, seriesId);
        if (facts is null && File.Exists(FilePath(seriesId)))
            summary = summary with { ValidationReason = "MetadataParseFailure",
                Details = "MetadataParseFailure : checkpoint structurel illisible ou incompatible ; ancien total conservé si disponible." };
        return summary.Seasons is null && summary.Episodes is null && fallback?.SeriesId == seriesId
            ? fallback with { NeedsValidation = true, ValidationReason = summary.ValidationReason } : summary;
    }

    internal static void MigrateDisplayCheckpoint(SeriesOfficialCountSummary summary)
    {
        if (summary.Source != "HistoricalTMDBSeasonCache") return;
        Update(summary.SeriesId, facts =>
        {
            if (!facts.DefinitionsComplete && facts.LastKnownCounts is null) facts.LastKnownCounts = summary;
        });
    }

    internal static SeriesCollectionFacts? Load(int seriesId)
    {
        if (seriesId <= 0) return null;
        try
        {
            var file = new FileInfo(FilePath(seriesId));
            if (!file.Exists) return null;
            if (file.Length > 16 * 1024 * 1024) throw new InvalidDataException("Oversized collection facts");
            using var stream = file.OpenRead();
            var facts = JsonSerializer.Deserialize<SeriesCollectionFacts>(stream);
            if (facts is { Version: 1 })
            {
                // v1 wrote definition dates only from the complete TV root
                // response, never from a locally limited season projection.
                facts.Version = 2;
                facts.DefinitionsComplete = facts.DefinitionObservedUtc > DateTime.MinValue &&
                    facts.DefinitionObservedUtc <= DateTime.UtcNow.AddMinutes(5);
                facts.DefinitionSource = facts.DefinitionsComplete ? "TMDBSeriesDetail" : "Unknown";
            }
            return facts is { Version: 2 } && facts.SeriesId == seriesId &&
                facts.Definitions is not null && facts.Definitions.All(item => item is not null) &&
                (facts.ReportedSeasons is null || facts.ReportedSeasons.All(item => item is not null)) &&
                (facts.SpecialSeason is null || facts.SpecialSeason.Episodes is not null && facts.SpecialSeason.Episodes.All(item => item is not null)) &&
                facts.Seasons is not null && facts.Seasons.Values.All(season => season?.Episodes is not null &&
                    season.Episodes.All(episode => episode is not null)) ? facts : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            BackgroundSchedulerTrace.Event("COLLECTION_FACTS_READ_FAILED", $"series={seriesId} {error}");
            return null;
        }
    }

    internal static Dictionary<int, CollectionSeasonDefinition[]> ReadKnownDefinitions() =>
        MediaRepository.Shared.LoadSeriesArtworkSnapshot()
            .Where(pair => pair.Value is not null && int.TryParse(pair.Key.Split(':')[0], out var id) && id > 0)
            .GroupBy(pair => int.Parse(pair.Key.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture))
            .ToDictionary(group => group.Key, group => group.SelectMany(pair => pair.Value)
                .Where(season => season is not null && !season.IsLocalCustomSeason && season.SeasonNumber > 0 &&
                    (season.SeriesTmdbId == group.Key || season.SeriesTmdbId == 0))
                .GroupBy(season => season.SeasonNumber).Select(seasonGroup =>
                {
                    var dates = seasonGroup.Select(season => season.AirDate).Where(date => !string.IsNullOrWhiteSpace(date))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    return new CollectionSeasonDefinition(seasonGroup.Key, seasonGroup.Max(season => Math.Max(0, season.EpisodeCount)),
                        dates.Length == 1 ? dates[0] : null);
                }).OrderBy(season => season.Number).ToArray());

    internal static string DefinitionFingerprint(IEnumerable<CollectionSeasonDefinition> definitions) =>
        string.Join('|', definitions.OrderBy(item => item.Number).Select(item => $"{item.Number}:{item.EpisodeCount}:{item.AirDate}"));

    // Old season metadata can prove a known aired season is missing. It can
    // never prove that the complete remote series consists only of these rows.
    // The filter only reads this merge; it does not create local season objects
    // or write any business metadata / artwork / health diagnostics.
    internal static SeriesCollectionFacts? WithKnownDefinitions(int seriesId, SeriesCollectionFacts? facts,
        IReadOnlyList<CollectionSeasonDefinition>? known)
    {
        if (facts?.DefinitionsComplete == true || known is not { Count: > 0 }) return facts;
        return new SeriesCollectionFacts
        {
            SeriesId = seriesId,
            DefinitionObservedUtc = facts?.DefinitionObservedUtc ?? default,
            DefinitionsComplete = false,
            DefinitionSource = "KnownSeasonMetadataPartial",
            LastKnownCounts = facts?.LastKnownCounts,
            ReportedSeasonCount = facts?.ReportedSeasonCount,
            ReportedEpisodeCount = facts?.ReportedEpisodeCount,
            ReportedSeasons = facts?.ReportedSeasons,
            SpecialSeason = facts?.SpecialSeason,
            Definitions = (facts?.Definitions ?? []).Concat(known).DistinctBy(item => item.Number).OrderBy(item => item.Number).ToList(),
            Seasons = new(facts?.Seasons ?? [])
        };
    }

    internal static bool Update(int seriesId, Action<SeriesCollectionFacts> update)
    {
        if (seriesId <= 0) return false;
        using var mutex = new Mutex(false, $@"Local\Fuze.SeriesCollection.{seriesId}");
        var acquired = false;
        string? temporary = null;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Collection facts writer busy");
            var facts = Load(seriesId) ?? new SeriesCollectionFacts { SeriesId = seriesId };
            update(facts);
            // S0 cannot enter even through a stale/foreign cache file.
            facts.Definitions.RemoveAll(item => item.Number <= 0);
            foreach (var number in facts.Seasons.Keys.Where(number => number <= 0).ToArray()) facts.Seasons.Remove(number);
            var summary = SeriesOfficialCounts.Calculate(facts, seriesId);
            if ((summary.Seasons is >= 0 || summary.Episodes is >= 0) &&
                (!summary.NeedsValidation || facts.LastKnownCounts is not { NeedsValidation: false }))
                facts.LastKnownCounts = summary;
            Directory.CreateDirectory(DirectoryPath);
            temporary = FilePath(seriesId) + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = File.Create(temporary)) JsonSerializer.Serialize(stream, facts);
            File.Move(temporary, FilePath(seriesId), overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { BackgroundSchedulerTrace.Event("COLLECTION_FACTS_WRITE_FAILED", $"series={seriesId} {error}"); return false; }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
            if (temporary is not null && File.Exists(temporary))
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { BackgroundSchedulerTrace.Event("COLLECTION_FACTS_TEMP_CLEANUP_FAILED", error.ToString()); }
        }
    }
}
