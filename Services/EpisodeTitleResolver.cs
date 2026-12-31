using System.Globalization;
using System.Text.RegularExpressions;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Shared by episode pages and playback. SecondaryText is the
/// synchronized episode name; DisplayTitle can be a legacy episode title or
/// a series/SxxExx label, which must never be mistaken for the episode name.</summary>
internal static class EpisodeTitleResolver
{
    internal static string? NormalizeName(string? value, int episodeNumber)
    {
        var candidate = value?.Trim();
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var prefixed = Regex.Match(candidate,
            @"^(?:Épisode|Episode)\s+(\d+)\s*[–—-]\s*(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (prefixed.Success)
        {
            if (!int.TryParse(prefixed.Groups[1].Value, out var number) ||
                number != episodeNumber) return null;
            candidate = prefixed.Groups[2].Value.Trim();
        }
        return Regex.IsMatch(candidate,
                @"^(?:(?:Épisode|Episode)\s*\d+|(?:19|20)\d{2}|S\d{1,3}E\d{1,4})$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            Regex.IsMatch(candidate, @"(?:^|\s|[–—-])S\d{1,3}E\d{1,4}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? null : candidate;
    }

    internal static string? ResolveName(TmdbMediaMetadata? metadata, int episodeNumber) =>
        NormalizeName(metadata?.SecondaryText, episodeNumber) ??
        (metadata is not null && string.Equals(metadata.MediaType, "episode", StringComparison.OrdinalIgnoreCase)
            ? NormalizeName(metadata.DisplayTitle, episodeNumber) : null);

    internal static string Format(int episodeNumber, string? name, string episodeFormat)
    {
        var prefix = string.Format(CultureInfo.CurrentCulture, episodeFormat,
            episodeNumber == 0 ? "00" : (object)episodeNumber);
        var resolved = NormalizeName(name, episodeNumber);
        return resolved is null ? prefix : $"{prefix} – {resolved}";
    }

    internal static object NumberLabel(int episodeNumber) => episodeNumber == 0 ? "00" : (object)episodeNumber;

    internal static string SeriesTitle(string? displayTitle) =>
        Regex.Replace(displayTitle ?? string.Empty,
            @"\s*[–—-]\s*S\d{1,3}E\d{1,4}$", string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
}
