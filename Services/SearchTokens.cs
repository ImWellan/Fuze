using System.Globalization;
using System.Text;

namespace FusePlayer.Services;

/// <summary>Accent/case/separator normalization with word-prefix matching.
/// Never treats an arbitrary substring inside a word as a match.</summary>
internal static class SearchTokens
{
    internal static string[] From(string text)
    {
        var result = new StringBuilder(text.Length);
        // Keep malformed imported UTF-16 from breaking the statistics window.
        string decomposed;
        try { decomposed = text.Normalize(NormalizationForm.FormD); }
        catch (ArgumentException) { decomposed = text; }
        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            if (char.IsLetterOrDigit(c))
            {
                if (c is 'œ' or 'Œ') result.Append("oe");
                else if (c is 'æ' or 'Æ') result.Append("ae");
                else result.Append(char.ToLowerInvariant(c));
            }
            else if (result.Length > 0 && result[^1] != ' ') result.Append(' ');
        }
        return result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    // Query tokens match distinct words in order, allowing middle names.
    // The starting word also supplies the actor first-name/surname priority.
    internal static int MatchStart(string[] words, string[] query)
    {
        if (query.Length == 0) return 0;
        for (var start = 0; start < words.Length; start++)
        {
            if (!words[start].StartsWith(query[0], StringComparison.Ordinal)) continue;
            var next = 1;
            for (var index = start + 1; index < words.Length && next < query.Length; index++)
                if (words[index].StartsWith(query[next], StringComparison.Ordinal)) next++;
            if (next == query.Length) return start;
        }
        return -1;
    }
}
