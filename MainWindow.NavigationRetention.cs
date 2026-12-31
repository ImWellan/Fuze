using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private BigInteger _navigationHistoryRetentionDays = BigInteger.One;
    private DispatcherTimer? _navigationHistoryExpiryTimer;

    private void InitializeNavigationHistoryRetention()
    {
        _navigationHistoryExpiryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _navigationHistoryExpiryTimer.Tick += NavigationHistoryExpiry_OnTick;
        _navigationService.RecentPagesChanged += NavigationRecentPages_OnChanged;
        Activated += NavigationHistory_OnActivated;
        Closed += (_, _) =>
        {
            _navigationHistoryExpiryTimer.Stop();
            _navigationService.RecentPagesChanged -= NavigationRecentPages_OnChanged;
            Activated -= NavigationHistory_OnActivated;
        };
        UpdateNavigationHistoryAvailability();
        ScheduleNavigationHistoryExpiry();
    }

    private void NavigationHistoryExpiry_OnTick(object? sender, EventArgs args)
    {
        _navigationHistoryExpiryTimer?.Stop();
        if (_isClosing || _startupCloseRequested) return;
        _navigationService.PruneExpiredRecentPages();
        ScheduleNavigationHistoryExpiry();
    }

    private void NavigationHistory_OnActivated(object? sender, EventArgs args)
    {
        if (_isClosing || _startupCloseRequested) return;
        // Covers sleep/resume and wall-clock changes without frequent polling.
        _navigationService.PruneExpiredRecentPages();
        ScheduleNavigationHistoryExpiry();
    }

    private void ScheduleNavigationHistoryExpiry()
    {
        if (_navigationHistoryExpiryTimer is not { } timer) return;
        timer.Stop();
        if (_isClosing || _startupCloseRequested || _navigationService.NextRecentExpirationUtc is not { } deadline) return;
        // A single one-shot deadline, never a timer per row/click. The daily cap
        // handles wall-clock corrections/very distant dates; 0/empty means stopped.
        var delay = deadline - DateTime.UtcNow + TimeSpan.FromMilliseconds(1);
        timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 1, TimeSpan.FromDays(1).TotalMilliseconds));
        timer.Start();
    }

    private void NavigationRecentPages_OnChanged(IReadOnlyList<NavigationDestinationKey> expired)
    {
        if (_isClosing || _startupCloseRequested) return;
        // Mutations occur on the UI dispatcher after the initial off-thread load.
        VerifyAccess();
        UpdateNavigationHistoryAvailability();
        if (expired.Count > 0 && _navigationHistoryMenuInUse && _navigationHistoryMenu is { IsOpen: true } menu)
        {
            // Expiration removes rows only. Do not reorder/add other rows while
            // the user is interacting with the popup (241–245).
            var remaining = _navigationService.Recent.ToDictionary(page => page.Identity);
            var rows = menu.Items.OfType<MenuItem>()
                .Select(item => item.Tag is NavigationDestinationKey key ? remaining.GetValueOrDefault(key) : null)
                .OfType<RecentNavigationPage>().ToArray();
            SynchronizeNavigationHistoryRows(menu, rows);
        }
        SynchronizeNavigationHistoryMenu();
        ScheduleNavigationHistoryExpiry();
    }

    private void UpdateNavigationHistoryAvailability()
    {
        if (LibraryNavigationHistoryButton is not { } button) return;
        var hasEntries = _navigationService.Recent.Count > 0;
        var available = hasEntries && !_navigationService.IsRestoring;
        button.IsEnabled = available;
        // Use the existing neutral disabled token, not a dimmed active accent.
        // The startup barrier can temporarily disable the parent: do not use
        // inherited IsEnabled as the persisted choice of foreground resource.
        button.SetResourceReference(Control.ForegroundProperty, available ? "IconAccentBrush" : "ButtonDisabledForeground");
        button.ToolTip = LocalizationService.Get(hasEntries ? "Historique" : "Aucun historique récent");
        if (!hasEntries && _navigationHistoryMenu is { IsOpen: true } menu) menu.IsOpen = false;
    }
}
