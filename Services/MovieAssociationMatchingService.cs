using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

/// <summary>Film-only hypotheses and evidence. No metadata writes or network access.</summary>
internal static class MovieAssociationMatchingService
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Technical = new(
        @"(?<![\p{L}\p{N}])(?:\d{3,4}[pi]|[248]k|web[ ._-]?(?:dl|rip)|blu[ ._-]?ray|b[dr]rip|remux|hdtv|dvd(?:rip)?|[xh][ ._-]?26[45]|hevc|av1|xvid|hdr10\+?|hdr|dolby[ ._-]?vision|dts(?:[ ._-]?hd)?|truehd|aac|multi(?:lang)?|vostfr|vf[fiq]?)(?![\p{L}\p{N}])", IgnoreCase);
    private static readonly Regex Part = new(
        @"(?:[ ._-]+|[\[(])(?<kind>cd|disc|disk|part)(?<space>\s*)(?<index>0?[1-9])[\])]?(?=$|[ ._-])", IgnoreCase);
    private static readonly Regex Year = new(
        @"(?:\s*[\[(](?<year>(?:18|19|20)\d{2})[\])]|\s+(?<year>(?:18|19|20)\d{2}))$", IgnoreCase);
    private static readonly Regex Sequel = new(
        @"^(?<base>.+?)(?:\s*[:–—-]\s*|\s+)(?:(?<marker>chapter|chapitre|episode|épisode|part|partie|volume|vol)\s+)?(?<number>[1-9]\d?|[IVX]{1,5}|one|two|three|four|five|six|seven|eight|nine|un|deux|trois|quatre|cinq|sept|huit|neuf)(?=$|\s*[:–—-]|\s+(?:–|—|-))", IgnoreCase);
    private static readonly Regex Edition = new(
        @"(?:[ ._\[(\-]+)(?:director['’]s[ ._-]+cut|extended(?:[ ._-]+(?:edition|cut))?|version[ ._-]+longue|special[ ._-]+edition|unrated)(?:[\])])?$", IgnoreCase);
    private static readonly Regex TitleWord = new(
        @"(?<![\p{L}\p{N}])\p{L}{3,}(?![\p{L}\p{N}])", RegexOptions.RightToLeft | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> CommonTitleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "avec", "aux", "chez", "dans", "des", "les", "mes", "par", "pas", "pour", "sans", "ses", "sur", "une",
        "and", "are", "for", "from", "has", "the", "with"
    };

    internal sealed record Input(string Title, string OriginalTitle, int? Year, int? ExplicitYear,
        string? BaseTitle, int? Number, bool ExplicitNumber)
    {
        internal IEnumerable<string> Variants() =>
            new[] { Title, OriginalTitle, BaseTitle }
                .Where(static query => !string.IsNullOrWhiteSpace(query))
                .Select(static query => query!)
                .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed record Evidence(int BaseScore, string? MatchedTitle, string TitleMatch,
        int? ExpectedYear, int? CandidateYear, double? ReferenceMinutes, int? CandidateRuntime, int? Number,
        string? Collection, int? ReleasePosition, bool NumberConflict, bool NumberConfirmed, bool UsesActualDuration,
        bool HasTitleEvidence, bool Interactive)
    {
        internal bool Exact => TitleMatch is "Exact" or "NumberedTitle";
        internal bool YearMatches => ExpectedYear is not null && ExpectedYear == CandidateYear;
        internal bool YearConflict => ExpectedYear is not null && CandidateYear is not null && !YearMatches;
        internal bool PlausibleTitle => (Exact || TitleMatch == "NearTitle") && !YearConflict && !NumberConflict;
        internal double? MeasuredDelta => UsesActualDuration ? RuntimeDifference(CandidateRuntime) : null;
        internal bool DurationClose => RuntimeDifference(CandidateRuntime) is <= 3;
        internal bool NearTitleWithVerifiedRuntime => TitleMatch == "NearTitle" &&
            UsesActualDuration && RuntimeDifference(CandidateRuntime) is <= 1;
        internal int Score => ScoreForRuntime(CandidateRuntime);

        internal double? RuntimeDifference(int? runtime) =>
            ReferenceMinutes is > 0 && runtime is > 0 ? Math.Abs(ReferenceMinutes.Value - runtime.Value) : null;

        internal int ScoreForRuntime(int? runtime)
        {
            if (!HasTitleEvidence || NumberConflict) return BaseScore;
            var delta = RuntimeDifference(runtime);
            // The file probe is equally reliable in the worker and the picker.
            // Never give an entered duration the same weight as a measurement.
            var weight = UsesActualDuration
                ? delta switch { <= 1 => 46, <= 3 => 28, <= 8 => 12, <= 15 => 4, > 35 => -12, _ => 0 }
                : delta switch { <= 1 => 12, <= 3 => 8, <= 8 => 4, <= 15 => 2, > 35 => -5, _ => 0 };
            return BaseScore + weight;
        }
    }

    internal static Input Analyze(string text, int? preferredYear = null)
    {
        // Only an explicit technical marker starts the release suffix; a year
        // is contextual, never a global replace (1917, 2001, Blade Runner 2049).
        var title = Regex.Replace(text.Normalize(NormalizationForm.FormKC), @"[._]+", " ").Trim();
        var tech = Technical.Match(title);
        if (tech.Success && tech.Index > 0)
        {
            title = title[..tech.Index].TrimEnd(' ', '-', '[', '(');
            // A leading [group] is removed only with other release evidence.
            title = Regex.Replace(title, @"^\[[^\]\d][^\]]{0,31}\]\s+(?=\S)", "");
        }
        title = Edition.Replace(title, "");
        title = Compact(title);
        var withPart = title;
        var part = Part.Match(title);
        var compactPart = part.Success && part.Index > 0 && IsFilePartMarker(part);
        if (compactPart)
            title = Compact(title.Remove(part.Index, part.Length));
        var original = title;
        var year = Year.Match(title);
        int? detected = null;
        int? explicitYear = preferredYear;
        if (year.Success && year.Index > 0 && int.TryParse(year.Groups["year"].Value, out var value)
            && value <= DateTime.UtcNow.Year + 3)
        {
            var bracketed = year.Value.Contains('(') || year.Value.Contains('[');
            // An unbracketed terminal year could still be part of the title.
            // Search the yearless hypothesis without losing the full title.
            detected = value;
            if (bracketed)
            {
                original = Compact(title[..year.Index]);
                explicitYear ??= detected;
            }
            title = Compact(title[..year.Index]);
        }

        // CD/Disc is a physical-file marker. Compact Part1 could instead
        // be an official title: also keep that search hypothesis.
        if (compactPart && part.Groups["kind"].Value.Equals("part", StringComparison.OrdinalIgnoreCase))
        {
            var originalYear = Year.Match(withPart);
            original = originalYear.Success && (originalYear.Value.Contains('(') || originalYear.Value.Contains('['))
                ? Compact(withPart[..originalYear.Index]) : withPart;
        }
        if (title.Length == 0) title = text.Trim();
        var number = ReadNumber(title);
        return new(title, original, preferredYear ?? detected, explicitYear, number.Base, number.Number, number.Explicit);
    }

    private static bool IsFilePartMarker(Match part) =>
        !part.Groups["kind"].Value.Equals("part", StringComparison.OrdinalIgnoreCase) ||
        part.Groups["space"].Length == 0 || part.Value.Contains('[') || part.Value.Contains('(');

    private static (string? Base, int? Number, bool Explicit) ReadNumber(string title)
    {
        var m = Sequel.Match(title);
        if (!m.Success) return default;
        var raw = m.Groups["number"].Value;
        var marker = m.Groups["marker"].Success;
        // Lowercase words (and Roman-looking letters) alone are not proof of
        // sequence. Only named chapter/part forms make that evidence explicit.
        var n = raw.ToLowerInvariant() switch
        {
            "i" or "one" or "un" => 1, "ii" or "two" or "deux" => 2,
            "iii" or "three" or "trois" => 3, "iv" or "four" or "quatre" => 4,
            "v" or "five" or "cinq" => 5, "vi" or "six" => 6,
            "vii" or "seven" or "sept" => 7, "viii" or "eight" or "huit" => 8,
            "ix" or "nine" or "neuf" => 9, "x" => 10,
            _ => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) ? numeric : 0
        };
        return n > 0 ? (Compact(m.Groups["base"].Value), n, marker) : default;
    }

    internal static Evidence Rank(Input input, IEnumerable<string?> titles, int? year,
        double? localMinutes, bool usesActualDuration, int? runtime, string? collection, int? position, bool collectionFamily,
        bool interactive = false)
    {
        var title = Key(input.Title);
        var original = Key(input.OriginalTitle);
        var baseTitle = Key(input.BaseTitle);
        var best = 0;
        string? matched = null;
        var kind = "Unverified";
        var confirmed = false;
        var differentNumber = false;
        foreach (var name in titles.Where(static name => !string.IsNullOrWhiteSpace(name)).Distinct())
        {
            var candidate = Key(name);
            if (candidate.Length == 0) continue;
            var numbered = ReadNumber(name!);
            var sameBase = baseTitle.Length > 0 && Key(numbered.Base) == baseTitle;
            var equivalent = sameBase && numbered.Number == input.Number &&
                (numbered.Explicit || input.ExplicitNumber || collectionFamily);
            differentNumber |= sameBase && numbered.Number != input.Number && (numbered.Explicit || collectionFamily);
            var (score, match) = candidate == title || candidate == original ? (100, "Exact")
                : equivalent ? (100, "NumberedTitle")
                : candidate == baseTitle ? (98, "WithoutNumber")
                : numbered.Number == input.Number && IsNearTitle(title, candidate) ? (95, "NearTitle")
                : interactive && (HasOneFinalSDifference(title, candidate) || HasOneFinalSDifference(original, candidate))
                    ? (92, "FinalSVariant")
                : interactive && (HasOneLetterEdit(title, candidate) || HasOneLetterEdit(original, candidate))
                    ? (90, "SingleLetterVariant")
                : collectionFamily ? (64, "Collection")
                : SharesTitlePrefix(candidate, baseTitle.Length == 0 ? title : baseTitle) ? (48, "Partial")
                : (0, "Unverified");
            if (score > best) { best = score; matched = name; kind = match; }
            confirmed |= equivalent || sameBase && numbered.Number == input.Number && match == "Exact";
        }

        var numberConflict = kind != "Exact" && !confirmed &&
            (differentNumber || (collectionFamily && input.Number is not null && position is not null && input.Number != position));
        var fullTitleUsesYear = input.Year is not null && input.ExplicitYear is null &&
            original != title && Key(matched) == original;
        var expectedYear = fullTitleUsesYear ? null : input.Year;
        var yearScore = expectedYear is not null && year is not null
            ? expectedYear == year ? 27 : Math.Abs(expectedYear.Value - year.Value) == 1 ? -12 : -32 : 0;
        if (fullTitleUsesYear) best += 22;
        var sequelScore = confirmed ? 6
            : collectionFamily && position == input.Number && position is not null ? 12 : 0;
        return new(best + yearScore + sequelScore - (numberConflict ? 50 : 0), matched, kind, expectedYear, year,
            localMinutes, runtime, input.Number, collection, position, numberConflict, confirmed, usesActualDuration,
            best >= 48, interactive);
    }

    // Normalized Levenshtein similarity >= 95%. Compare the entire title,
    // never a prefix. Numbers (including sequels) are not spelling mistakes.
    private static bool IsNearTitle(string left, string right)
    {
        var length = Math.Max(left.Length, right.Length);
        var limit = length / 20;
        if (limit == 0 || Math.Abs(left.Length - right.Length) > limit ||
            !left.Where(char.IsDigit).SequenceEqual(right.Where(char.IsDigit))) return false;

        // Only the diagonal band within the edit budget can lead to a match.
        var row = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) row[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            var start = Math.Max(1, i - limit);
            var end = Math.Min(right.Length, i + limit);
            var diagonal = row[start - 1];
            row[start - 1] = start == 1 ? i : limit + 1;
            var minimum = limit + 1;
            for (var j = start; j <= end; j++)
            {
                var previous = row[j];
                var substitution = diagonal + (left[i - 1] == right[j - 1] ? 0 : 1);
                row[j] = Math.Min(substitution, 1 + Math.Min(previous, row[j - 1]));
                minimum = Math.Min(minimum, row[j]);
                diagonal = previous;
            }
            if (minimum > limit) return false;
            if (end < right.Length) row[end + 1] = limit + 1;
        }
        return row[right.Length] <= limit;
    }

    internal static bool SharesTitlePrefix(string first, string second) =>
        first.Length > 0 && second.Length > 0 &&
        (first == second || first.StartsWith(second + " ", StringComparison.Ordinal) ||
         second.StartsWith(first + " ", StringComparison.Ordinal));

    // Comparison uses the text committed for this search, not the name of the
    // file. Explicitly rank title beginnings above other approximate matches.
    internal static int? TitleProximity(string referenceKey, string? localizedTitle, string? originalTitle)
    {
        if (referenceKey.Length == 0) return null;
        var local = Key(localizedTitle);
        var original = Key(originalTitle);
        return local.Length == 0 && original.Length == 0 ? null : Math.Max(Weight(local), Weight(original));

        int Weight(string title)
        {
            if (title.Length == 0) return 0;
            if (title == referenceKey) return 1000;
            if (title.StartsWith(referenceKey, StringComparison.Ordinal))
                return 950 - Math.Min(60, title.Length - referenceKey.Length);
            if (HasOneLetterEdit(referenceKey, title)) return 850;
            if (title.Contains(" " + referenceKey, StringComparison.Ordinal)) return 780;
            if (referenceKey.StartsWith(title + " ", StringComparison.Ordinal))
                return 680 - Math.Min(60, referenceKey.Length - title.Length);
            var referenceWords = referenceKey.Split(' ').Where(word => !CommonTitleWords.Contains(word))
                .ToHashSet(StringComparer.Ordinal);
            var titleWords = title.Split(' ').Where(word => !CommonTitleWords.Contains(word))
                .ToHashSet(StringComparer.Ordinal);
            var common = titleWords.Count(referenceWords.Contains);
            return common == 0 ? 0 : 600 * (2 * common) / (referenceWords.Count + titleWords.Count);
        }
    }

    private static bool HasOneLetterEdit(string left, string right)
    {
        if (left.Length > right.Length) (left, right) = (right, left);
        if (left.Length < 4 || right.Length - left.Length > 1) return false;
        var index = 0;
        while (index < left.Length && left[index] == right[index]) index++;
        if (index == right.Length || !char.IsLetter(right[index])) return false;
        if (left.Length == right.Length)
            return char.IsLetter(left[index]) && left.AsSpan(index + 1).SequenceEqual(right.AsSpan(index + 1));
        return left.AsSpan(index).SequenceEqual(right.AsSpan(index + 1));
    }

    /// <summary>Extra interactive searches for a single added or missing final S.
    /// Prefer the last meaningful word; preserve punctuation, accents and numbers.</summary>
    internal static IEnumerable<string> FinalSQueryVariants(Input input)
    {
        return input.Variants().Take(2)
            .SelectMany(text => TitleWord.Matches(text).Cast<Match>()
                .Where(word => !CommonTitleWords.Contains(word.Value))
                .Select(word =>
                {
                    var value = word.Value;
                    if (value.EndsWith('s') || value.EndsWith('S'))
                        return value.Length > 3 ? text.Remove(word.Index + word.Length - 1, 1) : null;
                    return text.Insert(word.Index + word.Length, value.All(char.IsUpper) ? "S" : "s");
                })
                .Where(query => query is not null).Select(query => query!))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool HasOneFinalSDifference(string left, string right)
    {
        if (left.Length == 0 || Math.Abs(left.Length - right.Length) != 1) return false;
        var shortTitle = left.Length < right.Length ? left : right;
        var longTitle = left.Length < right.Length ? right : left;
        var index = 0;
        while (index < shortTitle.Length && shortTitle[index] == longTitle[index]) index++;
        // The extra letter must end a word of at least three letters, and
        // every other character (including any sequel number) must match.
        return index >= 3 && longTitle[index] == 's' &&
            (index + 1 == longTitle.Length || longTitle[index + 1] == ' ') &&
            char.IsLetter(shortTitle[index - 1]) && char.IsLetter(shortTitle[index - 2]) && char.IsLetter(shortTitle[index - 3]) &&
            shortTitle.AsSpan(index).SequenceEqual(longTitle.AsSpan(index + 1));
    }

    internal static string Key(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder();
        foreach (var rune in value.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune)) builder.Append(Rune.ToLowerInvariant(rune).ToString());
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark))
                builder.Append(' ');
        }
        return Compact(builder.ToString());
    }

    private static string Compact(string text) => Regex.Replace(text, @"\s+", " ").Trim(' ', '-', '–', '—');

    internal static async Task<double?> GetLocalMinutesAsync(string path, CancellationToken token)
    {
        var paths = FindPartFiles(path);
        var durations = new List<MediaDurationProbe.ActualMediaDuration>();
        foreach (var part in paths)
        {
            var duration = await MediaDurationProbe.GetActualDurationAsync(part, token).ConfigureAwait(false);
            if (duration is null) return null;
            durations.Add(duration);
        }
        return durations.Count > 0 && durations.All(MediaDurationProbe.IsCurrent)
            ? durations.Sum(part => part.Seconds) / 60 : null;
    }

    private static IReadOnlyList<string> FindPartFiles(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var marker = Part.Match(name);
        if (!marker.Success || marker.Index == 0 || !IsFilePartMarker(marker)) return [path];
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory)) return [path];
        var index = marker.Groups["index"];
        var pattern = "^" + Regex.Escape(name[..index.Index]) + @"(?<index>0?[1-9])" +
            Regex.Escape(name[(index.Index + index.Length)..] + Path.GetExtension(path)) + "$";
        try
        {
            var candidates = Directory.EnumerateFiles(directory, Path.GetFileName(path)[..index.Index] + "*")
                .Select(file => (File: file, Match: Regex.Match(Path.GetFileName(file), pattern, IgnoreCase)))
                .Where(static item => item.Match.Success)
                .Select(static item => (item.File, Index: int.Parse(item.Match.Groups["index"].Value, CultureInfo.InvariantCulture)))
                .OrderBy(static item => item.Index).ToArray();
            return candidates.Length > 1 && candidates.Select(static item => item.Index)
                .SequenceEqual(Enumerable.Range(1, candidates.Length)) &&
                candidates.Any(item => string.Equals(item.File, path, StringComparison.OrdinalIgnoreCase))
                ? candidates.Select(static item => item.File).ToArray() : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return []; }
    }
}
