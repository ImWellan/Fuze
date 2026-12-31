using System.Windows;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private async Task OfferTmdbSetupAtStartupAsync()
    {
        var credentials = new TmdbCredentialStore();
        if (_safeMode.IsSafeMode || TmdbReminderPreference.IsSuppressed || credentials.HasToken)
            return;

        using var cancellation = new CancellationTokenSource();
        EventHandler onClosed = (_, _) => cancellation.Cancel();
        Closed += onClosed;
        try
        {
            // Normal startup must be usable first. A launch that opens a video
            // should not put a configuration dialog over the player.
            await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);
            while (!_isClosing && (!IsActive || WindowState == WindowState.Minimized ||
                   _currentMedia is not null || _isFullscreen || HasOpenMenuOrVersionPicker ||
                   _modalDialogDepth > 0 || SecondaryWindowService.HasOpenWindows))
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);

            // The user may have configured the token while this prompt was deferred.
            if (!_isClosing && !cancellation.IsCancellationRequested &&
                !TmdbReminderPreference.IsSuppressed && !credentials.HasToken)
            {
                var dialog = new TmdbSettingsDialog(showStartupReminder: true);
                ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The application closed before the reminder could be shown.
        }
        finally
        {
            Closed -= onClosed;
        }
    }
}
