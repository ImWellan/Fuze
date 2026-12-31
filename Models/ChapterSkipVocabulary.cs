// Original Fuze contributions: Copyright © 2026 ImWeLLaN.
// GPL-3.0-or-later. See LICENSE.txt and ATTRIBUTION.txt for section 7 terms.
namespace FusePlayer.Models;

/// <summary>Optional chapter vocabularies. UI language never determines which rules match.</summary>
internal static class ChapterSkipVocabulary
{
    internal const string Shared = "*";
    internal const string Unclassified = "";
    internal const string French = "fr";
    internal const string English = "en";
    internal const string Spanish = "es";
    internal const string Italian = "it"; // Legacy badge for previously imported names.
    internal const string Japanese = "ja";

    internal static IReadOnlyList<string> ImportLanguages { get; } = [French, English, Spanish, Japanese];

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ChapterSkipName>> Packs =
        new Dictionary<string, IReadOnlyList<ChapterSkipName>>(StringComparer.OrdinalIgnoreCase)
        {
            [Shared] = Pack(Shared, ["Intro", "Introduction"], [], [], []),
            [French] = Pack(French,
                ["Générique d'ouverture", "Générique de début"],
                ["Récapitulatif", "Récap", "Précédemment"],
                ["Générique de fin", "Crédits de fin"],
                ["Scène bonus", "Scène post-générique", "Scène protégée"]),
            [English] = Pack(English,
                ["Opening", "Opening Credits", "Open Credit Start"],
                ["Recap", "Previously On"],
                ["Ending", "End Credits", "End Credit", "Credits"],
                ["Bonus Scene", "Mid-Credits Scene", "Post-Credits Scene", "Protected Scene"])
                .Append(new ChapterSkipName("OP", ChapterSkipKind.Intro, Enabled: false, Language: English))
                .ToArray(),
            [Spanish] = Pack(Spanish,
                ["Introducción", "Créditos iniciales"],
                ["Resumen", "Anteriormente"],
                ["Créditos finales", "Créditos de cierre"],
                ["Escena extra", "Escena poscréditos", "Escena postcréditos"]),
            [Japanese] = Pack(Japanese,
                ["オープニング", "オープニングクレジット"],
                ["前回のあらすじ"],
                ["エンディング", "エンドクレジット", "スタッフロール"],
                ["ポストクレジットシーン", "エンドクレジット後のシーン", "おまけシーン"]),
            [Italian] = Pack(Italian,
                ["Introduzione", "Sigla iniziale"],
                ["Riepilogo", "Nelle puntate precedenti"],
                ["Sigla finale", "Titoli di coda"],
                ["Scena extra", "Scena dopo i titoli di coda"])
        };

    internal static IEnumerable<ChapterSkipName> Defaults =>
        Packs[Shared].Concat(Packs[French]).Concat(Packs[English]);

    internal static IReadOnlyList<ChapterSkipName> GetPack(string language) =>
        Packs.GetValueOrDefault(language) ?? [];

    internal static IEnumerable<ChapterSkipName> ImportableNames(string language) =>
        language is French or English ? Packs[Shared].Concat(GetPack(language)) : GetPack(language);

    internal static string? NormalizeLanguage(string? language)
    {
        var code = language?.Trim().ToLowerInvariant();
        return code is Shared or Unclassified or French or English or Spanish or Italian or Japanese ? code : null;
    }

    // The old add form tagged manual entries with the visible filter.
    // Only words actually present in that language pack keep that badge.
    internal static string? StoredLanguage(ChapterSkipName name)
    {
        var code = NormalizeLanguage(name.Language);
        return code is null || GetPack(code).Any(rule => rule.Kind == name.Kind &&
            rule.Name.Equals(name.Name, StringComparison.OrdinalIgnoreCase)) ? code : Unclassified;
    }

    internal static bool IsDefaultProtectedName(string name) => Defaults.Any(rule =>
        (rule.Kind is ChapterSkipKind.Credits or ChapterSkipKind.ProtectedScene) &&
        rule.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal static bool BlocksAudioCredits(string name, IReadOnlyDictionary<string, ChapterSkipName> aliases) =>
        AudioCreditsBlockReason(name, aliases) is not null;

    internal static string? AudioCreditsBlockReason(string name, IReadOnlyDictionary<string, ChapterSkipName> aliases)
    {
        if (aliases.TryGetValue(name, out var rule))
        {
            if (!rule.Enabled) return "disabled_chapter_name";
            if (rule.Kind == ChapterSkipKind.ProtectedScene) return "protected_scene";
            if (rule.Kind != ChapterSkipKind.Credits) return "overlapping_named_chapter";
        }
        return Packs.Values.Any(pack => pack.Any(item => item.Kind == ChapterSkipKind.ProtectedScene &&
            item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) ? "protected_scene" : null;
    }

    internal static bool IsInLanguage(ChapterSkipName rule, string language) =>
        (rule.Language ?? Unclassified) == language ||
        (rule.Language == Shared && language is French or English);

    private static IReadOnlyList<ChapterSkipName> Pack(string language, string[] intros, string[] recaps,
        string[] credits, string[] scenes) => Rules(intros, ChapterSkipKind.Intro, language)
            .Concat(Rules(recaps, ChapterSkipKind.Recap, language)).Concat(Rules(credits, ChapterSkipKind.Credits, language))
            .Concat(Rules(scenes, ChapterSkipKind.ProtectedScene, language)).ToArray();

    private static IEnumerable<ChapterSkipName> Rules(string[] names, ChapterSkipKind kind, string language) =>
        names.Select(name => new ChapterSkipName(name, kind, Language: language));
}
