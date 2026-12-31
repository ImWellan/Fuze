using System.Globalization;

namespace FusePlayer.Services;

/// <summary>Localizes known reason messages without rewriting the recovery marker or diagnostics.</summary>
internal static class StartupRecoveryCopy
{
    internal static string Reason(string reason) =>
        string.Join("\n", reason.Split('\n').Select(LocalizeLine));

    private static string LocalizeLine(string line)
    {
        const string countedFailure = " démarrages non validés.";
        var reason = line.TrimEnd('\r');
        if (reason.EndsWith(countedFailure, StringComparison.Ordinal) &&
            int.TryParse(reason.AsSpan(0, reason.Length - countedFailure.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            return LocalizationService.FormatKey("Settings.Recovery.CountedFailureReason", count);

        return reason switch
        {
            "Mode sans échec demandé manuellement." => LocalizationService.GetKey("Settings.Recovery.RequestedManually"),
            "Le redémarrage normal d’essai a échoué." => LocalizationService.GetKey("Settings.Recovery.NormalRetryFailed"),
            "Un démarrage en mode sans échec s’est interrompu." => LocalizationService.GetKey("Settings.Recovery.SafeStartupInterrupted"),
            "Les Paramètres principaux ont échoué plusieurs fois." => LocalizationService.GetKey("Settings.Recovery.SettingsFailed"),
            "Le démarrage précédent s’est interrompu avant validation." => LocalizationService.GetKey("Settings.Recovery.StartupInterrupted"),
            _ => LocalizationService.Get(reason)
        };
    }
}
