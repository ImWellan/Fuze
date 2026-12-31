using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FusePlayer.Playback;

namespace FusePlayer.Services;

internal static class SeriesTrackLanguages
{
    internal const string Disabled = "off";
    internal const string Forced = "forced";

    private static readonly (string Code, string Alias, string French, string English)[] Common =
    [
        ("fr", "fra|fre", "francais", "french"), ("en", "eng", "anglais", "english"),
        ("ja", "jpn", "japonais", "japanese"), ("es", "spa", "espagnol|espanol", "spanish"),
        ("de", "deu|ger", "allemand", "german"), ("it", "ita", "italien", "italian"),
        ("pt", "por", "portugais", "portuguese"), ("ru", "rus", "russe", "russian"),
        ("zh", "zho|chi|cmn", "chinois", "chinese|mandarin"), ("ko", "kor", "coreen", "korean"),
        ("ar", "ara", "arabe", "arabic"), ("hi", "hin", "hindi", "hindi"),
        ("nl", "nld|dut", "neerlandais", "dutch"), ("pl", "pol", "polonais", "polish"),
        ("tr", "tur", "turc", "turkish"), ("uk", "ukr", "ukrainien", "ukrainian"),
        ("vi", "vie", "vietnamien", "vietnamese"), ("th", "tha", "thailandais", "thai")
    ];

    internal static IEnumerable<string> Suggested => Common.Select(item => item.Code).Concat(["fr-ca", "fr-fr"]);

    internal static string? LanguageOf(MpvMediaTrack track)
    {
        var tag = Normalize(track.Language);
        var title = Regex.Replace(Fold(track.Description), @"[^\p{L}\p{N}]+", " ");
        bool Has(string word) => (" " + title + " ").Contains(" " + word + " ", StringComparison.Ordinal);
        if (tag is null or "fr")
        {
            if (Has("vfq") || Has("quebec") || Has("quebecois") || Has("canadien")) return "fr-ca";
            if (Has("vff") || Has("france")) return "fr-fr";
        }
        if (tag is not null) return tag;
        return Common.Where(item => (item.French + "|" + item.English).Split('|').Any(Has))
            .Select(item => item.Code).FirstOrDefault();
    }

    internal static string? Normalize(string? tag)
    {
        var value = tag?.Trim().Replace('_', '-').ToLowerInvariant();
        if (string.IsNullOrEmpty(value) || value.Length > 25 ||
            !Regex.IsMatch(value, @"^[a-z]{2,3}(-[a-z0-9]{2,8}){0,3}$")) return null;
        var chunks = value.Split('-', 2);
        if (chunks[0] is "und" or "unk" or "mul" or "zxx" or "mis") return null;
        var primary = Common.FirstOrDefault(item => item.Alias.Split('|').Contains(chunks[0], StringComparer.Ordinal)).Code;
        if (primary is null)
        {
            primary = chunks[0];
            try
            {
                var culture = CultureInfo.GetCultureInfo(primary);
                if (culture.TwoLetterISOLanguageName.Length == 2)
                    primary = culture.TwoLetterISOLanguageName;
            }
            catch (CultureNotFoundException) { }
        }
        return chunks.Length == 1 ? primary : primary + "-" + chunks[1];
    }

    internal static int? Select(MpvMediaTrack[] tracks, string choice, bool subtitle, bool preferSdh)
    {
        if (subtitle && choice == Disabled) return -1;
        var candidates = tracks.Where(track => track.TrackType == (subtitle ? MpvTrackType.Text : MpvTrackType.Audio));
        if (subtitle && choice == Forced)
        {
            return candidates.Where(IsForced).OrderByDescending(track => track.IsDefault)
                .Select(track => (int?)track.Id).FirstOrDefault() ?? -1;
        }

        return candidates.Where(track => !subtitle || !IsForced(track))
            .Select(track => (Track: track, Score: LanguageScore(LanguageOf(track), choice)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => subtitle && preferSdh && IsSdh(candidate.Track))
            .ThenByDescending(candidate => candidate.Track.IsDefault)
            .Select(candidate => (int?)candidate.Track.Id).FirstOrDefault();
    }

    private static int LanguageScore(string? actual, string requested) => actual == requested ? 2 :
        actual?.StartsWith(requested + "-", StringComparison.Ordinal) == true ? 1 : 0;

    private static bool IsForced(MpvMediaTrack track) => track.IsForced ||
        Regex.IsMatch(Fold(track.Description), @"\b(forced|force|forces|forcee|forcedonly)\b");
    private static bool IsSdh(MpvMediaTrack track) => Regex.IsMatch(Fold(track.Description),
        @"\b(sdh|cc|hearing impaired|malentendants?)\b");

    private static string Fold(string? value) => value is null ? "" : string.Concat(value.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();

    // Lite has no catalogue. Require episode-like naming; for season folders
    // group at the parent, and for flat folders keep each series prefix distinct.
    internal static string? IdentifyLocalSeries(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) return null;
        var stem = Path.GetFileNameWithoutExtension(path);
        var episode = Regex.Match(stem, @"(?<![\p{L}\d])(?:s\d{1,3}[ ._-]*e\d{1,4}|\d{1,3}x\d{1,4}|(?:épisode|episode|ep)[ ._-]*\d{1,4})(?!\d)", RegexOptions.IgnoreCase);
        var seasonFolder = Regex.IsMatch(Path.GetFileName(directory),
            @"^(?:(?:saison|season|s)[ ._-]*\d{1,3}|specials|speciaux|spéciaux)$", RegexOptions.IgnoreCase);
        if (!episode.Success && !(seasonFolder && Regex.IsMatch(stem, @"^(?:e[ ._-]*)?\d{1,4}(?:$|[ ._-])", RegexOptions.IgnoreCase)))
            return null;

        if (seasonFolder && Path.GetDirectoryName(directory) is { Length: > 0 } parent &&
            Path.GetFileName(parent).Length > 0)
            return "folder:" + parent;
        var prefix = episode.Success ? stem[..episode.Index].Trim(' ', '.', '_', '-') : "";
        if (prefix.Length == 0) return null;
        return "folder:" + directory + "\n" + Regex.Replace(Fold(prefix), @"[^\p{L}\p{N}]+", " ").Trim();
    }
}
