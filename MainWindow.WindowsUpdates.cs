using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _stableUpdateCheckStarted;

    private async void StartStableUpdateCheck()
    {
        if (_stableUpdateCheckStarted || !WindowsUpdateService.IsInstalledStable || _safeMode.IsSafeMode)
            return;
        _stableUpdateCheckStarted = true;

        using var cancellation = new CancellationTokenSource();
        EventHandler onClosed = (_, _) => cancellation.Cancel();
        Closed += onClosed;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12), cancellation.Token);
            var release = await WindowsUpdateService.CheckAsync(cancellation.Token);
            if (release is null || !release.IsNewerThan(FuzeApplicationVersion.Current)) return;

            // Don't open a dialog above a video, menu or another workflow.
            while (!_isClosing && (!IsActive || WindowState == WindowState.Minimized ||
                   _currentMedia is not null || _isFullscreen || HasOpenMenuOrVersionPicker ||
                   _modalDialogDepth > 0 || SecondaryWindowService.HasOpenWindows))
                await Task.Delay(TimeSpan.FromSeconds(3), cancellation.Token);
            if (_isClosing || cancellation.IsCancellationRequested || release.IsExpired) return;

            var confirmation = new ConfirmCloseDialog(
                "Mise à jour de Fuze",
                LocalizationService.Format("Fuze {0} est disponible", release.DisplayVersion),
                "Télécharger le programme d’installation ? Il vous laissera choisir quoi conserver.",
                "Télécharger le programme d’installation", requireExplicitConfirmation: true,
                expandForLongDescription: true);
            confirmation.SetCancelActionLabel("Plus tard");
            if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(confirmation, this)) != true || _isClosing) return;
            OpenAboutDialog(checkForUpdates: false);
            _aboutDialog?.BeginSetupDownload(release);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            JsonException or CryptographicException or FormatException or OperationCanceledException)
        {
            // A missing or untrusted site release must not interrupt startup.
        }
        finally { Closed -= onClosed; }
    }
}
