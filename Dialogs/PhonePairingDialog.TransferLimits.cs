using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

public partial class PhonePairingDialog
{
    private readonly DispatcherTimer _transferHistoryTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _refreshingTransferHistory;
    private sealed record TransferHistoryViewRow(string Name, string Rates, string Totals, string WaitDetails);

    private static string LimitsText(string key) => LocalizationService.GetKey("Settings.Devices.Limits." + key);

    private void InitializeTransferLimits()
    {
        void Attach(TextBox box, Func<int> fallback) =>
            _ = new FuzeNumericStepButtons(box, DeviceTransferLimits.MinimumRate, DeviceTransferLimits.MaximumRate, 1,
                () => fallback());

        Attach(TotalTransferRate, () => DeviceTransferLimits.Current.Total);
        Attach(DefaultDeviceTransferRate, () => DeviceTransferLimits.Current.PerDevice);
        Attach(DownloadTransferRate, () => DeviceTransferLimits.Current.Downloads);
        Attach(PlaybackTransferRate, () => DeviceTransferLimits.Current.PlaybackRate);
        Attach(WhileHostPlaysRate, () => DeviceTransferLimits.Current.HostPlaybackRate);
        Attach(DeviceTransferRate, () => _deviceAccess?.TransferMbps ?? DeviceTransferLimits.Current.PerDevice);

        var limits = DeviceTransferLimits.Current;
        TotalTransferRate.Text = FormatRate(limits.Total);
        DefaultDeviceTransferRate.Text = FormatRate(limits.PerDevice);
        DownloadTransferRate.Text = FormatRate(limits.Downloads);
        PlaybackTransferRate.Text = FormatRate(limits.PlaybackRate);
        WhileHostPlaysRate.Text = FormatRate(limits.HostPlaybackRate);
        _transferHistoryTimer.Tick += TransferHistory_OnTick;
        Closed += (_, _) => _transferHistoryTimer.Stop();
    }

    private void TransferHistory_OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
        {
            _transferHistoryTimer.Stop();
            return;
        }
        if (TransferHistoryRows is null) return;
        _transferHistoryTimer.Start();
        TransferHistory_OnTick(sender, EventArgs.Empty);
    }

    private async void TransferHistory_OnTick(object? sender, EventArgs e)
    {
        if (_refreshingTransferHistory || _closed) return;
        _refreshingTransferHistory = true;
        try
        {
            var snapshot = await DeviceTransferHistory.ReadAsync();
            if (_closed || !TransferHistoryRows.IsVisible) return;
            var hasTraffic = snapshot.Readings.Any(row => row.Bytes > 0 || row.Waits > 0);
            TransferHistoryStatus.Text = snapshot.StorageError ? LimitsText("UsageStorageError") :
                hasTraffic ? "" : LimitsText("UsageEmpty");
            TransferHistoryStatus.Visibility = TransferHistoryStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            TransferHistoryRows.ItemsSource = snapshot.Readings.Select(row => new TransferHistoryViewRow(
                LimitsText(row.Kind switch
                {
                    DeviceTransferHistory.Operation.Download => "UsageDownload",
                    DeviceTransferHistory.Operation.Cast => "UsageCast",
                    _ => "UsagePlayback"
                }),
                LocalizationService.FormatKey("Settings.Devices.Limits.UsageRates",
                    FormatMeasuredRate(row.CurrentMbps), FormatMeasuredRate(row.AverageMbps), FormatMeasuredRate(row.PeakMbps)),
                LocalizationService.FormatKey("Settings.Devices.Limits.UsageTotals", row.Bytes / 1_000_000d, row.Waits),
                FormatWaitDetails(row))).ToArray();
        }
        finally { _refreshingTransferHistory = false; }
    }

    private static string FormatWaitDetails(DeviceTransferHistory.Reading row)
    {
        if (row.WaitDetails is not { Blocks: > 0 } details)
            return row.Waits > 0 ? LimitsText("UsageWaitUnmeasured") : "";

        var recent = row.RecentWaitDetails.GetValueOrDefault();
        var recentLine = LocalizationService.FormatKey("Settings.Devices.Limits.UsageWaitRecent",
            recent.Blocks, recent.Blocks > 0 ? FormatWaitDuration(recent.MaxMs) : "—");
        var summary = LocalizationService.FormatKey("Settings.Devices.Limits.UsageWaitSummary",
            details.Blocks, FormatWaitDuration((double)details.TotalMs / details.Blocks), FormatWaitDuration(details.MaxMs));
        var causesFor = recent.Blocks > 0 ? recent : details;
        (string Key, long Count)[] reasons =
        [
            ("UsageWaitDevice", causesFor.DeviceLimit),
            ("UsageWaitTotal", causesFor.TotalLimit),
            ("UsageWaitPlayback", causesFor.PlaybackLimit),
            ("UsageWaitDownload", causesFor.DownloadLimit),
            ("UsageWaitHost", causesFor.HostLimit),
            ("UsageWaitOwner", causesFor.OwnerPriority)
        ];
        var causes = string.Join(" · ", reasons.Where(reason => reason.Count > 0).OrderByDescending(reason => reason.Count)
            .Select(reason => LocalizationService.FormatKey("Settings.Devices.Limits." + reason.Key, reason.Count)));
        return recentLine + "\n" +
            LocalizationService.FormatKey(recent.Blocks > 0 ? "Settings.Devices.Limits.UsageWaitRecentCauses" :
                "Settings.Devices.Limits.UsageWaitCauses", causes) + "\n" + summary;
    }

    private static string FormatWaitDuration(double milliseconds) =>
        milliseconds < 1000 ? LocalizationService.FormatKey("Settings.Devices.Limits.UsageWaitMs", milliseconds) :
            LocalizationService.FormatKey("Settings.Devices.Limits.UsageWaitSeconds", milliseconds / 1000);

    private static string FormatMeasuredRate(double? value) =>
        value is { } rate ? LocalizationService.FormatKey("Settings.Devices.Limits.UsageMbps", rate) : "—";

    private static string FormatRate(int rate) => rate.ToString(LocalizationService.CurrentCulture);

    private static bool TryReadRate(TextBox box, out int rate) =>
        int.TryParse(box.Text, NumberStyles.Integer, LocalizationService.CurrentCulture, out rate) &&
        DeviceTransferLimits.ValidRate(rate);

    private async void SaveDeviceLimits_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is null) return;
        if (!TryReadRate(TotalTransferRate, out var total) || !TryReadRate(DefaultDeviceTransferRate, out var perDevice) ||
            !TryReadRate(DownloadTransferRate, out var downloads) || !TryReadRate(PlaybackTransferRate, out var playback) ||
            !TryReadRate(WhileHostPlaysRate, out var whileHostPlays) ||
            perDevice > total || downloads > total || playback > total || whileHostPlays > total)
        {
            StatusText.Text = LimitsText("InvalidGlobal");
            return;
        }
        var limits = new DeviceTransferLimits.Settings(total, perDevice, downloads, playback, whileHostPlays);
        await RunAsync(async () =>
        {
            await Task.Run(() => DeviceTransferLimits.Save(limits));
            if (_closed) return;
            if (_deviceAccess is not null && DeviceCustomTransfer.IsChecked != true)
                DeviceTransferRate.Text = FormatRate(limits.PerDevice);
            UpdateDeviceActions();
            StatusText.Text = LimitsText("Saved");
        }, LimitsText("Saving"), saving: true);
    }

    private bool TryReadDeviceTransferRate(out int? rate)
    {
        rate = null;
        if (DeviceCustomTransfer.IsChecked != true) return true;
        if (!TryReadRate(DeviceTransferRate, out var value)) return false;
        rate = value;
        return true;
    }

    private void DeviceRate_OnTextChanged(object sender, TextChangedEventArgs e) => DeviceEdit_OnChanged(sender, e);

    private void UpdateDeviceTransferHint(bool valid, int? customRate)
    {
        if (!valid) { DeviceTransferHint.Text = LimitsText("InvalidDevice"); return; }
        var limits = DeviceTransferLimits.Current;
        DeviceTransferHint.Text = LocalizationService.FormatKey("Settings.Devices.Limits.DeviceHint",
            limits.PerDevice, Math.Min(customRate ?? limits.PerDevice, limits.Total));
    }
}
