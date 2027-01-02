using System.IO;
using System.Security.Cryptography;
using System.Text;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record LocalSeriesEntry(string Path, TmdbMediaMetadata Metadata,
        int SeasonNumber, int EpisodeNumber, string SeasonName, bool CustomSeason, bool LocalOnly,
        bool Adapted = false, TmdbMediaMetadata? PresentationMetadata = null)
    {
        internal TmdbMediaMetadata DisplayMetadata => PresentationMetadata ?? Metadata;
    }
    private sealed record LocalSeriesProjection(string[] Files, object Metadata, MediaLibraryData? Library,
        string? Group, string? OrganizationKey, int SeriesId, long OrganizationRevision, long DetailsRevision, IReadOnlyList<LocalSeriesEntry> Entries);
    private readonly List<LocalSeriesProjection> _localSeriesProjections = [];

    // One indexed local projection for cards, counters, watch actions and the
    // playback queue. It never persists/renumbers a valid TMDB association.
    private IReadOnlyList<LocalSeriesEntry> GetLocalSeriesEntries(int seriesId,
        string? referencePath = null, MediaLibraryData? libraryOverride = null)
    {
        var library = libraryOverride ?? _selectedMediaLibrary;
        GetLibraryCardSnapshot(libraryOverride, out var files, out var metadataByFile);
        var anchor = referencePath ?? _libraryDetailMediaPath;
        if (!string.IsNullOrWhiteSpace(anchor) && Directory.Exists(anchor))
            anchor = files.FirstOrDefault(path => path.StartsWith(anchor.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) ?? anchor;
        var group = string.IsNullOrWhiteSpace(anchor) ? null : GetLibrarySeriesDisplayGroupKey(anchor,
            metadataByFile.GetValueOrDefault(anchor), true, library);
        var organizationKey = library is not null && anchor is not null
            ? SeriesOrganizationKey(anchor, metadataByFile.GetValueOrDefault(anchor), library) : null;
        var organizationActive = organizationKey is not null && SeriesOrganizationStore.Get(organizationKey) is not null;
        var cached = _localSeriesProjections.FirstOrDefault(item => ReferenceEquals(item.Files, files) &&
            ReferenceEquals(item.Metadata, metadataByFile) && ReferenceEquals(item.Library, library) &&
            item.SeriesId == seriesId && item.OrganizationRevision == SeriesOrganizationStore.Revision &&
            item.OrganizationKey == organizationKey &&
            item.DetailsRevision == SeriesOrganizationDetailsStore.Revision &&
            string.Equals(item.Group, group, StringComparison.OrdinalIgnoreCase));
        if (cached is not null) return cached.Entries;
        var candidates = files.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => MediaExtensions.Contains(Path.GetExtension(path)))
            .Where(path => organizationActive
                ? SeriesOrganizationKey(path, metadataByFile.GetValueOrDefault(path), library) == organizationKey
                : group is not null
                ? string.Equals(GetLibrarySeriesDisplayGroupKey(path, metadataByFile.GetValueOrDefault(path), true, library), group, StringComparison.OrdinalIgnoreCase)
                : metadataByFile.TryGetValue(path, out var item) && GetSeriesTmdbId(item) == seriesId)
            .ToArray();
        var entries = ProjectLocalSeriesEntries(candidates, metadataByFile, library, group);
        if (_localSeriesProjections.Count >= 32) _localSeriesProjections.RemoveAt(0);
        _localSeriesProjections.Add(new LocalSeriesProjection(files, metadataByFile, library, group, organizationKey, seriesId,
            SeriesOrganizationStore.Revision, SeriesOrganizationDetailsStore.Revision, entries));
        UiPerformanceTrace.Event("SERIES_LOCAL_STRUCTURE", $"series={seriesId} group={group} " +
            $"seasons={entries.Select(item => item.SeasonNumber).Distinct().Count()} files={entries.Length} " +
            $"zero_episodes={entries.Count(item => item.EpisodeNumber == 0)} specials={entries.Count(item => item.SeasonNumber == 0)}");
        return entries;
    }

    internal static LocalSeriesEntry[] ProjectLocalSeriesEntries(IEnumerable<string> candidates,
        IReadOnlyDictionary<string, TmdbMediaMetadata> metadataByFile, MediaLibraryData? library,
        string? group, bool readFileStamps = true)
    {
        var paths = candidates.OrderBy(path => path, NaturalPathComparer.Instance).ToArray();
        var result = new List<LocalSeriesEntry>(paths.Length);
        var occupied = new Dictionary<int, HashSet<int>>();
        var customIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Reserve the same identity for the empty folder and its future files.
        customIds[OtherSeasonFolder] = OtherSeasonId;
        var usedViewIds = new HashSet<int> { OtherSeasonId };
        var prepared = paths.Select(path =>
        {
            metadataByFile.TryGetValue(path, out var metadata);
            metadata ??= library is not null ? CreateLocalSeriesMetadata(path, library, readFileStamps) : new TmdbMediaMetadata { FilePath = path };
            var parsed = TryGetSeriesSeasonEpisode(path, out var season, out var episode);
            var folderNumber = TryGetSeriesSeasonNumber(path, out var folderSeason);
            var other = IsOtherSeasonFile(path);
            var custom = other ? OtherSeasonFolder : !folderNumber ? GetCustomLocalSeasonFolder(path, library, group) : null;
            var customId = 0;
            if (custom is not null && !customIds.TryGetValue(custom, out customId))
            {
                customId = CustomSeasonViewId(custom);
                while (!usedViewIds.Add(customId)) customId++;
                customIds[custom] = customId;
            }
            season = custom is not null ? customId : folderNumber ? folderSeason
                : parsed ? season : metadata.SeasonNumber is >= 0 ? metadata.SeasonNumber.Value : 1;
            // Extras from different shows can both be E11. Give each file a
            // separate local slot; only its TMDB label uses the original S/E.
            int? number = other ? null : parsed ? episode : LocalEpisodeStructure.TryEpisodeName(Path.GetFileNameWithoutExtension(path), out var leading)
                ? leading : metadata.EpisodeNumber is >= 0 ? metadata.EpisodeNumber : null;
            // These are view identities only; unknown episode names are given
            // a stable natural-order position without changing catalogue data.
            var localOnly = custom is not null || !parsed && metadata.EpisodeNumber is not >= 0 ||
                metadata.SeasonNumber != season || metadata.EpisodeNumber != number;
            var name = custom ?? (season == 0 ? LocalizationService.Get("Spéciaux") : LocalizationService.Format("Saison {0}", season));
            if (!occupied.TryGetValue(season, out var used)) occupied[season] = used = [];
            if (number.HasValue) used.Add(number.Value);
            return (path, metadata, season, number, name, custom, localOnly);
        }).ToArray();
        var nextBySeason = new Dictionary<int, int>();
        foreach (var item in prepared)
        {
            var number = item.number;
            if (!number.HasValue)
            {
                var next = nextBySeason.GetValueOrDefault(item.season, 1);
                while (occupied[item.season].Contains(next)) next++;
                number = next;
                occupied[item.season].Add(next);
                nextBySeason[item.season] = next + 1;
            }
            result.Add(new LocalSeriesEntry(item.path, item.metadata, item.season, number.Value,
                item.name, item.custom is not null, item.localOnly));
        }
        var ordered = result.OrderBy(item => item.CustomSeason ? 1 : 0)
            .ThenBy(item => item.CustomSeason ? 0 : item.SeasonNumber)
            .ThenBy(item => item.SeasonName, NaturalTextComparer.Instance)
            .ThenBy(item => item.EpisodeNumber).ThenBy(item => item.Path, NaturalPathComparer.Instance).ToArray();
        return ApplySeriesOrganizationProjection(ordered, library, group);
    }

    private static string? GetCustomLocalSeasonFolder(string path, MediaLibraryData? library, string? group)
    {
        if (library is null || group is null) return null;
        if (IsOtherSeasonFile(path)) return OtherSeasonFolder;
        var full = Path.GetFullPath(path);
        var root = library.Folders.Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => Path.GetFullPath(folder).TrimEnd('\\', '/'))
            .Where(folder => full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(folder => folder.Length).FirstOrDefault();
        if (root is null) return null;
        var directories = Path.GetRelativePath(root, full).Split(['\\', '/'])[..^1];
        var rootIsSeries = string.Equals("folder:" + NormalizeLibraryDuplicateText(Path.GetFileName(root)).ToLowerInvariant(), group, StringComparison.OrdinalIgnoreCase);
        var index = rootIsSeries ? 0 : 1;
        if (directories.Length <= index) return null;
        var name = directories[index];
        // Quality/language wrappers aren't seasons. Arbitrary arc/bonus
        // folders are otherwise valid, independently of official numbering.
        return System.Text.RegularExpressions.Regex.IsMatch(name,
            @"^(?:\d{3,4}p|4k|2160p|VO|VF|VOSTFR|MULTI|x26[45]|HEVC)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? null : name;
    }

    private static int CustomSeasonViewId(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name.Normalize().ToUpperInvariant()));
        return 1_000_000 + (int)(BitConverter.ToUInt32(hash, 0) % 1_000_000_000);
    }

    private static string? GetCustomSeriesRootGroup(string path, MediaLibraryData? library, TmdbMediaMetadata? metadata)
    {
        if (library is null || metadata is null || TryGetSeriesSeasonNumber(path, out _)) return null;
        var seriesTitle = NormalizeSeriesComparisonTitle(EpisodeTitleResolver.SeriesTitle(
            string.IsNullOrWhiteSpace(metadata.MatchedQuery) ? metadata.DisplayTitle : metadata.MatchedQuery));
        if (seriesTitle.Length == 0) return null;
        var root = library.Folders.Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => Path.GetFullPath(folder).TrimEnd('\\', '/'))
            .Where(folder => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NormalizeSeriesComparisonTitle(Path.GetFileName(folder)), seriesTitle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(folder => folder.Length).FirstOrDefault();
        return root is null ? null : NormalizeLibraryDuplicateText(Path.GetFileName(root)).ToLowerInvariant();
    }

    private string GetLocalSeasonDisplayName(int season) => GetSeasonPresentationTitle(
        _libraryDetailSeasons.FirstOrDefault(item => item.SeasonNumber == season), season, preferSortTitle: false);

    private static string GetSeasonPresentationTitle(TmdbSeriesSeasonMetadata? season, int number, bool preferSortTitle = true)
    {
        if (number == OtherSeasonId) return LocalizationService.GetKey("Library.OtherSeason.Title");
        if (season is not null)
        {
            // Count-only specials created by older builds have neither source
            // evidence nor descriptive metadata. Do not rewrite official/custom names.
            var legacyCountOnly = number == 0 &&
                (season.Name is "Épisodes spéciaux" or "Specials") && season.SortTitle == season.Name &&
                season.PosterSource == SeasonPosterSource.Unknown &&
                string.IsNullOrWhiteSpace(season.PosterRemotePath) && string.IsNullOrWhiteSpace(season.PosterLocalPath) &&
                string.IsNullOrWhiteSpace(season.AirDate) && string.IsNullOrWhiteSpace(season.Overview) &&
                season.SourceData is null or { Count: 0 };
            // The previous summary builder could combine an English fallback
            // name with its injected French sort title.
            var legacyMixedSpecials = number == 0 && season.Name == "Specials" &&
                season.SortTitle == "Épisodes spéciaux" &&
                string.IsNullOrWhiteSpace(season.AirDate) && string.IsNullOrWhiteSpace(season.Overview) &&
                string.IsNullOrWhiteSpace(season.PosterRemotePath);
            if (season.IsUserEdited || season.IsLocalCustomSeason ||
                !(season.HasGeneratedName || legacyCountOnly || legacyMixedSpecials))
            {
                if (preferSortTitle && !string.IsNullOrWhiteSpace(season.SortTitle)) return season.SortTitle;
                if (!string.IsNullOrWhiteSpace(season.Name)) return season.Name;
            }
        }
        return number == 0 ? LocalizationService.GetKey("Library.Season.Specials")
            : LocalizationService.Format("Saison {0}", number);
    }

}
