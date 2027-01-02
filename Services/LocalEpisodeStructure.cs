using System.IO;
using System.Text.RegularExpressions;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Local numbering is independent of the optional TMDB structure.
/// Null means unknown; zero is a valid season/episode. No catalogue writes.</summary>
internal static class LocalEpisodeStructure
{
    internal const string OtherFolder = "Autre";

    internal static bool IsOtherFile(string path) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), OtherFolder,
            StringComparison.OrdinalIgnoreCase);

    internal static bool TrySeasonName(string? name, out int season)
    {
        season = 0;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (Regex.IsMatch(name.Trim(), @"^(?:Specials?|Spécial|Spéciaux|Speciaux|Spéciales?)(?=$|[\s._\-\[(])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
        var match = Regex.Match(name.Trim(),
            @"^(?:S|Season|Saison)[\s._-]*(?<season>\d{1,3})(?=$|[\s._\-\[(])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups["season"].Value, out season);
    }

    internal static bool TrySeason(string path, out int season)
    {
        season = 0;
        try
        {
            var directory = Directory.GetParent(Path.GetFullPath(path));
            for (var depth = 0; directory is not null && depth < 5; depth++, directory = directory.Parent)
                if (TrySeasonName(directory.Name, out season)) return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { return false; }
        return false;
    }

    internal static bool TryEpisodeName(string name, out int episode)
    {
        var match = Regex.Match(name,
            @"^\s*(?:(?:Épisode|Episode|EP|E)[\s._-]*)?(?<episode>\d{1,4})(?=$|[\s._\-\[(])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        episode = 0;
        return match.Success && int.TryParse(match.Groups["episode"].Value, out episode);
    }

    internal static bool TryNumbers(string path, out int season, out int episode)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (TryExplicitNumbers(name, out season, out episode))
        {
            if (TrySeason(path, out var folderSeason)) season = folderSeason;
            return true;
        }
        return TrySeason(path, out season) && TryEpisodeName(name, out episode);
    }

    internal static bool MatchesNumberedPath(string path, int season, int episode)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var hasFolder = TrySeason(path, out var folder);
        if (hasFolder && folder != season) return false;
        if (TryExplicitNumbers(name, out var taggedSeason, out var taggedEpisode))
            return taggedSeason == season && taggedEpisode == episode;
        return hasFolder && TryEpisodeName(name, out var number) && number == episode;
    }

    private static bool TryExplicitNumbers(string name, out int season, out int episode)
    {
        season = episode = 0;
        var match = Regex.Match(name,
            @"(?i)(?:\bS(?<season>\d{1,3})\s*E(?<episode>\d{1,4})\b|(?<!\d)(?<season>\d{1,3})\s*x\s*(?<episode>\d{1,4})(?!\d))");
        return match.Success && int.TryParse(match.Groups["season"].Value, out season) &&
            int.TryParse(match.Groups["episode"].Value, out episode);
    }

    internal static TmdbMediaMetadata Rebind(TmdbMediaMetadata source, int season, int episode)
    {
        var copy = source.CreateSynchronizationSnapshot();
        var seriesId = source.SeriesTmdbId ??
            (string.Equals(source.MediaType, "tv", StringComparison.OrdinalIgnoreCase) ? source.TmdbId : 0);
        copy.SeriesTmdbId = seriesId > 0 ? seriesId : null;
        copy.TmdbId = seriesId; // Series association only, until the exact episode is verified.
        copy.MediaType = "episode";
        copy.SeasonNumber = season;
        copy.EpisodeNumber = episode;
        copy.EpisodeAssociationVersion = 0;
        copy.EpisodeAirDate = "";
        copy.SecondaryText = "";
        copy.EpisodeStillLocalPath = null;
        copy.EpisodeStillResolved = false;
        copy.SourceData = (source.SourceData ?? []).Where(pair =>
            pair.Key is not ("Episode" or "EpisodeTitle" or "EpisodeStill" or "Synopsis")).ToDictionary(pair => pair.Key, pair => pair.Value);
        if (!source.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview)) copy.Overview = "";
        if (!source.UserEditedFields.HasFlag(TmdbMediaEditedFields.DisplayTitle))
        {
            var title = Regex.Replace(source.DisplayTitle ?? "", @"\s*[–—-]\s*S\d{1,3}E\d{1,4}$", "",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
            copy.DisplayTitle = $"{title} — S{season:00}E{episode:00}";
        }
        // A series poster remains shared; an old episode-specific poster does not.
        if (!source.UserEditedFields.HasFlag(TmdbMediaEditedFields.Poster) &&
            Path.GetFileName(source.PosterLocalPath ?? "").StartsWith("episode-", StringComparison.OrdinalIgnoreCase))
            copy.PosterLocalPath = null;
        copy.RuntimeMinutes = null;
        copy.MatchedUtc = DateTime.UtcNow;
        return copy;
    }
}
