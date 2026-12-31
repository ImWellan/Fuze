using System.IO;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

/// <summary>Manual specials remain media. Only regular seasons belong to the main automatic sequence.</summary>
internal static class SeriesPlaybackPolicy
{
    internal static bool IsRegular(int? season, bool customSeason = false) => season is > 0 && !customSeason;

    internal static int SelectStartIndex<T>(IReadOnlyList<T> regular, Func<T, bool> watched, bool replayWhenComplete)
    {
        for (var index = 0; index < regular.Count; index++)
            if (!watched(regular[index])) return index;
        return replayWhenComplete && regular.Count > 0 ? 0 : -1;
    }

    internal static int? Season(string path, int? declaredSeason)
    {
        if (declaredSeason == 0) return 0;
        if (LocalEpisodeStructure.TrySeason(path, out var folder)) return IsSpecialPath(path) ? 0 : folder;
        // A series legitimately named "Extras" or "Bonus" is not a special
        // merely because its root folder has that name. Keep established S/E.
        if (declaredSeason is > 0) return declaredSeason;
        if (IsSpecialPath(path)) return 0;
        if (LocalEpisodeStructure.TryNumbers(path, out var parsed, out _)) return parsed;
        return declaredSeason;
    }

    internal static bool IsSpecialPath(string path)
    {
        if (LocalEpisodeStructure.TrySeason(path, out var season) && season == 0) return true;
        try
        {
            var directory = Directory.GetParent(Path.GetFullPath(path));
            for (var depth = 0; directory is not null && depth < 5; depth++, directory = directory.Parent)
            {
                if (LocalEpisodeStructure.TrySeasonName(directory.Name, out var number)) return number == 0;
                if (Regex.IsMatch(directory.Name, @"^(?:OVAs?|ONAs?|OAVs?|Bonus|Extras?|Recaps?|Récaps?)(?:[\s._-]+\d+)?$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        return false;
    }
}
