using System.IO;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly Dictionary<string, IReadOnlyList<TmdbSeriesEpisodeMetadata>> _officialEpisodeCheckpoints = new(StringComparer.OrdinalIgnoreCase);
    private int? _canonicalOfficialSeasonSeriesId;
    // Official rows define the expected catalogue, not what is playable locally.
    private void SetOfficialSeasonCards(int seriesId, IReadOnlyList<TmdbSeriesSeasonMetadata> seasons,
        SeriesCollectionFacts? facts = null)
    {
        var remote = seasons.Where(season => season.SeriesTmdbId == seriesId && season.SeasonNumber >= 0 &&
            !season.IsLocalCustomSeason).DistinctBy(season => season.SeasonNumber).ToDictionary(season => season.SeasonNumber);
        _canonicalOfficialSeasonSeriesId = null;
        if (facts is { DefinitionsComplete: true, DefinitionSource: "TMDBSeriesDetail" } && facts.SeriesId == seriesId)
        {
            _canonicalOfficialSeasonSeriesId = seriesId;
            var definitions = SeriesOfficialCounts.CanonicalDefinitions(facts)
                .Concat((facts.ReportedSeasons ?? []).Where(item => item.Number == 0)).ToList();
            if (facts.SpecialSeason is { CompleteResponse: true, RemoteSeasonId: > 0 } specials && specials.SourceSeriesId == seriesId)
            {
                var count = SeriesOfficialCounts.UniqueEpisodes(specials).Count();
                if (count > 0)
                {
                    definitions.RemoveAll(item => item.Number == 0);
                    definitions.Add(new(0, count, null));
                }
            }
            var official = definitions.Select(item => item.Number).ToHashSet();
            foreach (var season in remote.Keys.Where(number => !official.Contains(number)).ToArray())
                remote.Remove(season);
            foreach (var definition in definitions.DistinctBy(item => item.Number))
            {
                var number = definition.Number;
                if (number < 0) continue;
                var season = remote.GetValueOrDefault(number)?.CreateSnapshot() ?? new TmdbSeriesSeasonMetadata
                {
                    SeriesTmdbId = seriesId, SeasonNumber = number,
                    Name = GetSeasonPresentationTitle(null, number),
                    HasGeneratedName = true,
                    AirDate = definition.AirDate ?? string.Empty
                };
                season.EpisodeCount = definition.EpisodeCount;
                remote[number] = season;
            }
        }
        _libraryDetailSeasons = remote.Values.ToArray();
        RefreshLocalSeasonCards(seriesId);
    }

    private void RefreshLocalSeasonCards(int seriesId)
    {
        var official = _libraryDetailSeasons.Where(season => season.SeriesTmdbId == seriesId &&
            !season.IsLocalCustomSeason).ToArray();
        var officialNumbers = official.Select(season => season.SeasonNumber).ToHashSet();
        // Keep the season of each playable file, including numbered folders TMDB
        // does not list. The same projection already applies any approved adaptation.
        var localOnly = GetLocalSeriesEntries(seriesId).Where(item => !officialNumbers.Contains(item.SeasonNumber))
            .GroupBy(item => item.SeasonNumber).Select(group => new TmdbSeriesSeasonMetadata
            {
                SeriesTmdbId = seriesId,
                SeasonNumber = group.Key,
                Name = group.First().SeasonName,
                IsLocalCustomSeason = true,
                EpisodeCount = group.DistinctBy(item => item.EpisodeNumber).Count()
            });
        var cards = official.Concat(localOnly).OrderBy(season => season.SeasonNumber).ToList();
        // Empty folders are not part of the media index. The folder itself is
        // the source of truth; never invent an episode or a TMDB record.
        if (!cards.Any(card => card.SeasonNumber == OtherSeasonId) &&
            _libraryDetailMediaPath is { } anchor &&
            GetOtherSeasonDirectory(anchor, _selectedMediaLibrary) is { } other && Directory.Exists(other))
            cards.Add(new TmdbSeriesSeasonMetadata
            {
                SeriesTmdbId = seriesId, SeasonNumber = OtherSeasonId,
                Name = OtherSeasonFolder, IsLocalCustomSeason = true
            });
        _libraryDetailSeasons = cards;
        _libraryDetailTotalSeasons = _libraryDetailSeasons;
        _librarySeriesSeasonTotalsLoaded = _libraryDetailSeasons.Count > 0;
    }

    private bool IsLocalOnlySeasonCard(int seriesId, int season) => _libraryDetailSeasons.Any(item =>
        item.SeriesTmdbId == seriesId && item.SeasonNumber == season && item.IsLocalCustomSeason);

    private bool HasNoOfficialSeason(int seriesId, int season) => season == OtherSeasonId || IsLocalOnlySeasonCard(seriesId, season) &&
        (_canonicalOfficialSeasonSeriesId == seriesId ||
         GetLocalSeriesEntries(seriesId).Any(item => item.SeasonNumber == season && item.CustomSeason));

    private static IReadOnlyList<TmdbSeriesEpisodeMetadata> ReadOfficialEpisodeStructure(int seriesId, int season)
    {
        var facts = SeriesCollectionStore.Load(seriesId);
        if (facts is null) return [];
        if (season != 0 && facts.DefinitionsComplete && !(facts.ReportedSeasons ?? facts.Definitions).Any(item => item.Number == season))
            return [];
        var detail = season == 0 ? facts.SpecialSeason : facts.Seasons.GetValueOrDefault(season);
        if (detail is not { CompleteResponse: true, RemoteSeasonId: > 0 } || detail.SourceSeriesId != seriesId) return [];
        return SeriesOfficialCounts.UniqueEpisodes(detail).Select(episode => new TmdbSeriesEpisodeMetadata
        {
            SeriesTmdbId = seriesId, SeasonNumber = season, EpisodeNumber = episode.Number,
            TmdbId = episode.TmdbId, AirDate = episode.AirDate ?? string.Empty
        }).ToArray();
    }

    private string OfficialEpisodeCacheKey(int seriesId, int season) => $"{seriesId}:{season}:{_selectedMediaLibrary?.Language}";

    private readonly record struct OfficialSeasonCard(TmdbSeriesSeasonMetadata Season,
        int LocalEpisodes, int WatchedEpisodes)
    {
        public bool IsOwned => LocalEpisodes > 0;
        public bool AllLocalEpisodesWatched => IsOwned && WatchedEpisodes >= LocalEpisodes;
    }

    private IEnumerable<OfficialSeasonCard> GetOfficialSeasonCardsWithLocalState()
    {
        // Use the same indexed and adapted series structure as the episode
        // list. A TMDB row or an empty season directory does not count as owned.
        foreach (var series in _libraryDetailSeasons.GroupBy(season => season.SeriesTmdbId))
        {
            var counts = GetLocalSeriesEntries(series.Key).GroupBy(episode => episode.SeasonNumber)
                .ToDictionary(season => season.Key, season =>
                {
                    var distinct = season.GroupBy(episode => episode.EpisodeNumber).ToArray();
                    return (Local: distinct.Length, Watched: distinct.Count(episode =>
                        episode.Any(version => IsLibraryMediaWatched(version.Path))));
                });
            foreach (var season in series)
            {
                var (local, watched) = counts.GetValueOrDefault(season.SeasonNumber);
                yield return new(season, local, watched);
            }
        }
    }

    private static string? FormatOfficialSeasonBadge(OfficialSeasonCard card)
    {
        if (!card.IsOwned && card.Season.SeasonNumber == OtherSeasonId) return null;
        if (!card.IsOwned) return LocalizationService.GetKey("Library.SeasonNotOwned");
        // Watch progress is local. Incomplete seasons must not imply that a
        // missing TMDB row is a playable unwatched episode.
        if (card.Season.EpisodeCount > 0 && card.LocalEpisodes >= card.Season.EpisodeCount)
            return card.AllLocalEpisodesWatched
                ? LocalizationService.Get("Vu") : $"{card.WatchedEpisodes} / {card.LocalEpisodes}";
        return LocalizationService.FormatKey("Library.EpisodeAvailability.LocalWatchCount",
            card.WatchedEpisodes, card.LocalEpisodes);
    }

    private IReadOnlyList<TmdbSeriesEpisodeMetadata> BuildOfficialEpisodeCards(int seriesId, int season,
        IReadOnlyList<TmdbSeriesEpisodeMetadata> official)
    {
        var anchor = _libraryDetailMediaPath;
        var approved = anchor is not null && SeriesOrganizationKey(anchor, _libraryDetailMetadata, _selectedMediaLibrary) is { } key
            ? SeriesOrganizationStore.Get(key)?.Reference : null;
        var verified = approved?.SeriesId == seriesId
            ? approved.Episodes.ToDictionary(item => (item.Season, item.Episode), item => item.TmdbId) : null;
        (LocalSeriesEntry Item, int? Season, int? Episode, int Id) Candidate(LocalSeriesEntry item)
        {
            var original = item.Metadata;
            if (item.Adapted && verified?.TryGetValue((item.SeasonNumber, item.EpisodeNumber), out var target) == true)
                return (Item: item, Season: (int?)item.SeasonNumber, Episode: (int?)item.EpisodeNumber, Id: target);
            return GetSeriesTmdbId(original) == seriesId && original.MediaType == "episode"
                ? (item, original.SeasonNumber, original.EpisodeNumber, original.TmdbId == seriesId ? 0 : original.TmdbId)
                : (item, (int?)null, (int?)null, 0);
        }
        // The projected season is the one shown in the library. Until a
        // file is moved by an approved organization, its local position wins.
        var localEntries = GetLocalSeriesEntries(seriesId)
            .Where(item => item.SeasonNumber == season).ToArray();
        var locals = localEntries.Select(Candidate)
            .Where(item => item.Season == season && item.Episode == item.Item.EpisodeNumber)
            .ToLookup(item => item.Episode!.Value);
        var matchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var officialCards = official.Where(row => row.SeriesTmdbId == seriesId && row.SeasonNumber == season && row.EpisodeNumber >= 0)
            .DistinctBy(row => row.EpisodeNumber).OrderBy(row => row.EpisodeNumber).Select(row =>
            {
                var matches = locals[row.EpisodeNumber]
                    .Where(item => item.Id <= 0 || row.TmdbId <= 0 || item.Id == row.TmdbId)
                    .ToArray();
                // If two encodes point at the same official episode, an old
                // unavailable path must not mask the other playable version.
                var match = matches.Length > 1 ? matches.FirstOrDefault(item => File.Exists(item.Item.Path)) : default;
                if (match.Item is null) match = matches.FirstOrDefault();
                var file = match.Item;
                foreach (var candidate in matches) matchedFiles.Add(candidate.Item.Path);
                var metadata = file is { Adapted: true } && verified?.ContainsKey((season, row.EpisodeNumber)) == true
                    ? file.DisplayMetadata : file?.Metadata;
                var name = EpisodeTitleResolver.NormalizeName(row.Name, row.EpisodeNumber)
                    ?? EpisodeTitleResolver.ResolveName(metadata, row.EpisodeNumber);
                return new TmdbSeriesEpisodeMetadata
                {
                    SeriesTmdbId = seriesId, SeasonNumber = season, EpisodeNumber = row.EpisodeNumber,
                    TmdbId = row.TmdbId, IsOfficialListEntry = true, LocalFilePath = file?.Path,
                    Name = name ?? LocalizationService.Format("Épisode {0}", EpisodeTitleResolver.NumberLabel(row.EpisodeNumber)),
                    Overview = string.IsNullOrWhiteSpace(row.Overview) ? metadata?.Overview ?? "" : row.Overview,
                    AirDate = row.AirDate, RuntimeMinutes = row.RuntimeMinutes ?? metadata?.RuntimeMinutes,
                    StillLocalPath = metadata?.EpisodeStillLocalPath ?? row.StillLocalPath
                };
            }).ToArray();

        // A playable file remains visible even when TMDB has no row for its
        // local number, or the official list is still loading. This is not
        // an official episode and never counts as a TMDB match or a gap.
        var localCards = localEntries.Where(item => !matchedFiles.Contains(item.Path))
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(item =>
            {
                var metadata = item.DisplayMetadata;
                return new TmdbSeriesEpisodeMetadata
                {
                    SeriesTmdbId = seriesId, SeasonNumber = season, EpisodeNumber = item.EpisodeNumber,
                    IsLocalOnly = true, LocalFilePath = item.Path,
                    Name = season == OtherSeasonId ? Path.GetFileNameWithoutExtension(item.Path) :
                        EpisodeTitleResolver.ResolveName(metadata, item.EpisodeNumber) ?? string.Empty,
                    Overview = metadata.Overview ?? string.Empty,
                    AirDate = metadata.EpisodeAirDate ?? string.Empty,
                    RuntimeMinutes = metadata.RuntimeMinutes,
                    StillLocalPath = metadata.EpisodeStillLocalPath
                };
            });
        var cards = officialCards.Concat(localCards).OrderBy(item => item.EpisodeNumber).ToArray();
        // Only decorate newly projected cards. Never mutate the official cache,
        // the episode's local position or the parent series identity.
        foreach (var card in cards)
        {
            if (card.LocalFilePath is not { } path || !_otherMatches.TryGetValue(path, out var linked) ||
                (season != OtherSeasonId && linked.Type != "episode")) continue;
            card.OtherMatch = linked;
            card.Name = linked.Type == "episode" ? linked.Subtitle : linked.Title;
            card.Overview = linked.Overview;
            card.AirDate = linked.AirDate;
            card.RuntimeMinutes = linked.RuntimeMinutes ?? card.RuntimeMinutes;
            card.StillLocalPath = linked.Artwork;
        }
        return cards;
    }

    private IReadOnlyList<TmdbSeriesEpisodeMetadata> BuildCachedOfficialEpisodeCards(int seriesId, int season)
    {
        if (HasNoOfficialSeason(seriesId, season)) return BuildOfficialEpisodeCards(seriesId, season, []);
        var key = OfficialEpisodeCacheKey(seriesId, season);
        return BuildOfficialEpisodeCards(seriesId, season, _librarySeriesEpisodeCache.GetValueOrDefault(key) ??
            _officialEpisodeCheckpoints.GetValueOrDefault(key) ?? []);
    }
}
