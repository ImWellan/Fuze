using System.Globalization;
using System.Text.RegularExpressions;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Localizes scheduler messages that were formatted before reaching the task center.
/// Keep the raw snapshots and user-provided names intact.</summary>
internal static class BackgroundTaskGeneratedCopy
{
    private const string Count = @"[0-9][0-9,.   ]*";

    private static Regex Pattern(string template) => new(
        "^" + Regex.Escape(template)
            .Replace(Regex.Escape("{n}"), "(" + Count + ")", StringComparison.Ordinal)
            .Replace(Regex.Escape("{text}"), "(.+?)", StringComparison.Ordinal) + "$",
        RegexOptions.CultureInvariant);

    private static readonly (Regex Pattern, string Key, Func<string, string>? FirstText)[] Stages =
    [
        (Pattern("Terminée — {n} synchronisées · {n} déjà prêtes · {n} indisponibles à la source · {n} erreurs"),
            "Settings.Tasks.Stage.SyncFinished", null),
        (Pattern("{text} · {n} réussies · {n} indisponibles à la source · {n} erreurs · {n} restantes"),
            "Settings.Tasks.Stage.SyncProgress", SyncStep),
        (Pattern("Réessai {n}/2 — attente temporaire de la source"), "Settings.Tasks.Stage.SourceRetry", null),
        (Pattern("{n} candidats · {n} correspondances · {n} ambiguës · {n} non retrouvés"),
            "Settings.Tasks.Stage.FileMatches", null),
        (Pattern("Recherche des fichiers — {text} · {n} candidats"), "Settings.Tasks.Stage.FileSearch", value => value),
        (Pattern("Copie et vérification : {n} / {n}"), "Settings.Tasks.Stage.CopyProgress", null),
        (Pattern("{n} fichiers vérifiés; base SQL copiée de façon cohérente."),
            "Settings.Tasks.Stage.StorageVerified", null)
    ];

    private static readonly (Regex Pattern, string Key, Func<string, string>? FirstText)[] Errors =
    [
        (Pattern("{n} élément(s) nécessitent une nouvelle tentative."), "Settings.Tasks.SyncRetryItems", null),
        (Pattern("Terminée avec {n} erreur(s) et {n} fiche(s) sans donnée supplémentaire disponible."),
            "Settings.Tasks.SyncWithErrors", null)
    ];

    private static string SyncStep(string text)
    {
        const string prefix = "Synchronisation — ";
        return text.StartsWith(prefix, StringComparison.Ordinal)
            ? LocalizationService.FormatKey("Settings.Tasks.SyncTarget", text[prefix.Length..])
            : text == "Synchronisation" ? LocalizationService.GetKey("Settings.Tasks.Stage.Syncing") : LocalizationService.Get(text);
    }

    internal static string? TryStage(string source) => Translate(source, Stages);
    internal static string Error(string source) => Translate(source, Errors) ?? LocalizationService.Get(source);

    private static string? Translate(string source,
        (Regex Pattern, string Key, Func<string, string>? FirstText)[] patterns)
    {
        if (string.IsNullOrEmpty(source)) return null;
        foreach (var (pattern, key, firstText) in patterns)
        {
            var match = pattern.Match(source);
            if (!match.Success) continue;
            var args = new object?[match.Groups.Count - 1];
            for (var i = 0; i < args.Length; i++)
            {
                var value = match.Groups[i + 1].Value;
                if (i == 0 && firstText is not null)
                    args[i] = firstText(value);
                else if (long.TryParse(string.Concat(value.Where(char.IsAsciiDigit)), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var number))
                    args[i] = number;
                else
                    return null;
            }
            return LocalizationService.FormatKey(key, args);
        }
        return null;
    }
}
