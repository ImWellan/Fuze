using System.Windows;
using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _confirmingPairedActivityClose;

    private static string PairedCloseText(string key) => LocalizationService.GetKey("Playback.PairedClose." + key);

    private bool AskToCloseDuringPairedActivity(IReadOnlyList<FuzeMobileApi.CloseActivity> activity)
    {
        var details = new StackPanel();
        foreach (var item in activity)
        {
            var kind = PairedCloseText(item.Kind.ToString());
            var role = LocalizationService.GetKey(item.Owner ? "Settings.Devices.Owner" : "Settings.Devices.Guest");
            var label = LocalizationService.FormatKey("Playback.PairedClose.DeviceAction", item.Device, role, kind);
            var device = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            device.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryShade001");
            LocalizationService.SetPreserveUserText(device, true);
            var title = new TextBlock { Text = string.IsNullOrWhiteSpace(item.Title) ? PairedCloseText("UnknownMedia") : item.Title,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryShade001");
            LocalizationService.SetPreserveUserText(title, true);
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
            row.Children.Add(device);
            row.Children.Add(title);
            details.Children.Add(row);
        }

        var description = PairedCloseText("Interrupted");
        if (_tmdbSynchronizationInProgress) description += "\n\n" + PairedCloseText("Synchronization");
        var dialog = new ConfirmCloseDialog(PairedCloseText("Title"), PairedCloseText("Question"), description,
            PairedCloseText("Confirm"), destructive: true, requireExplicitConfirmation: true);
        dialog.SetCancelActionLabel(PairedCloseText("KeepOpen"));
        dialog.SetStructuredDetails(details, width: 620, maxHeight: 620);
        _confirmingPairedActivityClose = true;
        try { return ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this)) == true && dialog.Confirmed; }
        finally { _confirmingPairedActivityClose = false; }
    }
}
