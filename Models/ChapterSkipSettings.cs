// Original Fuze contributions: Copyright © 2026 ImWeLLaN.
// GPL-3.0-or-later. See LICENSE.txt and ATTRIBUTION.txt for section 7 terms.
using System.Text;

namespace FusePlayer.Models;

public enum ChapterSkipKind { Intro, Recap, Credits, ProtectedScene }

public sealed record ChapterSkipName(string Name, ChapterSkipKind Kind, bool Enabled = true, string? Language = null);

public sealed record ChapterSkipProfile(bool? SkipIntro = null, bool? SkipRecap = null,
    IReadOnlyList<ChapterSkipName>? Names = null, IReadOnlyList<string>? RemovedNames = null,
    bool? SkipCredits = null, bool? SkipProtectedScenes = null)
{
    internal bool HasEnabledSkips() => SkipIntro == true || SkipRecap == true ||
        SkipCredits == true || SkipProtectedScenes == true;

    public ChapterSkipProfile ValidatedCopy() => this with
    {
        Names = (Names ?? []).Where(name => name is not null && Enum.IsDefined(name.Kind))
            .Select(name => name with { Name = NormalizeName(name.Name) })
            .Where(name => name.Name.Length is > 0 and <= 120)
            .Select(name => name with { Language = ChapterSkipVocabulary.StoredLanguage(name) })
            .GroupBy(name => name.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last()).ToArray(),
        RemovedNames = (RemovedNames ?? []).Select(NormalizeName).Where(name => name.Length is > 0 and <= 120)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
    };

    public static string NormalizeName(string? value) => string.Join(' ',
        (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Replace('\u2019', '\u0027').Normalize(NormalizationForm.FormC);
}

public sealed record ChapterSkipSettings(ChapterSkipProfile? Global = null,
    IReadOnlyDictionary<string, ChapterSkipProfile>? Series = null,
    bool? DetectByAudio = null, bool? DetectByChapters = null,
    IReadOnlyDictionary<string, ChapterSkipProfile>? Films = null, bool? DoubleCredits = null)
{
    internal const string FilmKeyPrefix = "film:";

    public ChapterSkipSettings ValidatedCopy() => this with
    {
        Global = (Global ?? new()).ValidatedCopy(),
        Series = ValidateProfiles(Series),
        Films = ValidateProfiles(Films)
    };

    private static Dictionary<string, ChapterSkipProfile> ValidateProfiles(IReadOnlyDictionary<string, ChapterSkipProfile>? profiles)
    {
        var copy = new Dictionary<string, ChapterSkipProfile>(StringComparer.OrdinalIgnoreCase);
        if (profiles is not null)
            foreach (var (key, profile) in profiles)
                if (!string.IsNullOrWhiteSpace(key) && profile is not null)
                    copy[key] = profile.ValidatedCopy();
        return copy;
    }

    private static bool IsFilmKey(string key) => key.StartsWith(FilmKeyPrefix, StringComparison.OrdinalIgnoreCase);

    public ChapterSkipProfile ForMedia(string? key) =>
        key is not null && (IsFilmKey(key) ? Films : Series)?.TryGetValue(key, out var profile) == true
            ? profile : new();

    public IReadOnlyDictionary<string, ChapterSkipName> EffectiveNames(string? key, bool inheritedOnly = false)
    {
        var rules = ChapterSkipVocabulary.Defaults.ToDictionary(alias => alias.Name, StringComparer.OrdinalIgnoreCase);
        void Add(ChapterSkipProfile? profile)
        {
            foreach (var name in profile?.RemovedNames ?? [])
                rules.Remove(name);
            foreach (var alias in profile?.Names ?? [])
            {
                // Older overrides inherit the default language. Explicitly unclassified
                // manual words use the empty code instead of the legacy null.
                var language = alias.Language ?? rules.GetValueOrDefault(alias.Name)?.Language;
                rules[alias.Name] = alias with { Language = language };
            }
        }
        if (!inheritedOnly || key is not null) Add(Global);
        if (!inheritedOnly && key is not null) Add(ForMedia(key));
        return rules;
    }

    public ChapterSkipSettings WithMedia(string key, ChapterSkipProfile profile)
    {
        var film = IsFilmKey(key);
        var profiles = film ? Films : Series;
        Dictionary<string, ChapterSkipProfile> copy = profiles is null ? new(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ChapterSkipProfile>(profiles, StringComparer.OrdinalIgnoreCase);
        profile = profile.ValidatedCopy();
        if (profile.SkipIntro is null && profile.SkipRecap is null &&
            profile.SkipCredits is null && profile.SkipProtectedScenes is null &&
            profile.Names?.Count == 0 && profile.RemovedNames?.Count == 0)
            copy.Remove(key);
        else
            copy[key] = profile;
        return film ? this with { Films = copy } : this with { Series = copy };
    }
}
