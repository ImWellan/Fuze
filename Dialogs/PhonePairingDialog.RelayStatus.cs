using System.Windows;
using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

public partial class PhonePairingDialog
{
    private CancellationTokenSource? _relayStatusLifetime;
    private FuzeRelayStatus? _relayStatus;
    private int _relayStatusRevision;
    private bool _relayCommandInProgress;
    private bool _relaySettingsClosed;

    private void InitializeRelayStatus()
    {
        Loaded += RelayStatus_OnLoaded;
        Closed += (_, _) =>
        {
            _relaySettingsClosed = true;
            StopRelayStatus();
        };
    }

    private void StopRelayStatus()
    {
        var previous = _relayStatusLifetime;
        _relayStatusLifetime = null;
        previous?.Cancel();
    }

    private async void RelayStatus_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_relayStatusLifetime is not null) return;

        var lifetime = _relayStatusLifetime = new CancellationTokenSource();
        var cancellation = lifetime.Token;
        _relayStatus = null;
        UpdateRelayButtons();
        RelayStateText.Text = FormatRelayState("Checking");
        RelayLocationText.Text = RelayStartupText.Text = "";
        RelayAddressText.Visibility = RelayOtherInstallText.Visibility = Visibility.Collapsed;
        if (!FuzeRelayControl.IsAvailable)
            SetRelayFeedback("Unavailable");
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                await RefreshRelayStatusAsync(lifetime);
            } while (await timer.WaitForNextTickAsync(cancellation));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_relayStatusLifetime, lifetime)) _relayStatusLifetime = null;
            lifetime.Dispose();
        }
    }

    private async Task RefreshRelayStatusAsync(CancellationTokenSource lifetime)
    {
        var revision = ++_relayStatusRevision;
        var cancellation = lifetime.Token;
        // Scheduled-task reads and process inspection do not run on the WPF dispatcher.
        var status = await Task.Run(() => FuzeRelayStatus.ReadAsync(cancellation), cancellation);
        if (revision != _relayStatusRevision || !ReferenceEquals(_relayStatusLifetime, lifetime))
            return;
        _relayStatus = status;
        ShowRelayStatus(status);
        UpdateRelayButtons();
    }

    private void UpdateRelayButtons()
    {
        var status = _relayStatus;
        var manageable = FuzeRelayControl.IsAvailable && !_relayCommandInProgress &&
            status is { FromAnotherInstallation: false, Startup: not FuzeRelayStartup.Unknown,
                Phase: not FuzeRelayPhase.Stopping };
        ActivateRelayButton.IsEnabled = manageable && status is not null &&
            (status.Startup != FuzeRelayStartup.Enabled || status.Phase == FuzeRelayPhase.Inactive);
        DisableRelayButton.IsEnabled = manageable && status is not null &&
            (status.Startup == FuzeRelayStartup.Enabled ||
                status.Phase is FuzeRelayPhase.Active or FuzeRelayPhase.Connecting);
        RemoveRelayStartupButton.IsEnabled = manageable &&
            status?.Startup is FuzeRelayStartup.Enabled or FuzeRelayStartup.Disabled;
    }

    private async void RelayCommand_OnClick(object sender, RoutedEventArgs e)
    {
        if (_relayCommandInProgress || sender is not Button { IsEnabled: true, Tag: string action } button ||
            !Enum.TryParse<FuzeRelayCommand>(action, out var command))
            return;

        if (command is FuzeRelayCommand.Activate or FuzeRelayCommand.Remove)
        {
            var label = LocalizationService.GetKey("Settings.Phone.Relay." + command);
            var confirmation = new ConfirmCloseDialog(
                LocalizationService.GetKey("Settings.Phone.OptionalRelay"), label,
                LocalizationService.GetKey("Settings.Phone.Relay.Confirm." + command), label,
                expandForLongDescription: true, requireExplicitConfirmation: true);
            if (SecondaryWindowService.ShowDialog(confirmation, this) != true || !confirmation.Confirmed ||
                !button.IsEnabled)
                return;
        }

        _relayCommandInProgress = true;
        UpdateRelayButtons();
        SetRelayFeedback("Working." + command);
        // Allow a requested change to complete even if the Settings view is closed.
        var result = await Task.Run(() => FuzeRelayControl.RunAsync(command));
        _relayCommandInProgress = false;
        if (_relaySettingsClosed) return;
        SetRelayFeedback(result == FuzeRelayCommandResult.Completed ? "Done." + command : result.ToString());
        _relayStatus = null;
        UpdateRelayButtons();
        if (_relayStatusLifetime is not { } lifetime) return;
        RelayStateText.Text = FormatRelayState("Checking");
        try { await RefreshRelayStatusAsync(lifetime); }
        catch (OperationCanceledException) { }
    }

    private void SetRelayFeedback(string key)
    {
        RelayCommandText.Text = LocalizationService.GetKey("Settings.Phone.Relay.Command." + key);
        RelayCommandText.Visibility = Visibility.Visible;
    }

    private static string FormatRelayState(string key) =>
        LocalizationService.FormatKey("Settings.Phone.Relay.State", LocalizationService.GetKey("Settings.Phone.Relay." + key));

    private void ShowRelayStatus(FuzeRelayStatus status)
    {
        var state = FormatRelayState(status.Phase.ToString());
        if (RelayStateText.Text != state) RelayStateText.Text = state;
        RelayStartupText.Text = LocalizationService.FormatKey("Settings.Phone.Relay.Startup",
            LocalizationService.GetKey("Settings.Phone.Relay.Startup." + status.Startup));
        RelayLocationText.Text = status.Executable is { } executable
            ? LocalizationService.FormatKey("Settings.Phone.Relay.Location", executable)
            : LocalizationService.GetKey("Settings.Phone.Relay.NoLocation");
        RelayOtherInstallText.Visibility = status.FromAnotherInstallation ? Visibility.Visible : Visibility.Collapsed;
        RelayAddressText.Text = status.Address is { } address
            ? LocalizationService.FormatKey("Settings.Phone.Relay.Address", address) : "";
        RelayAddressText.Visibility = status.Address is not null ? Visibility.Visible : Visibility.Collapsed;
    }
}
