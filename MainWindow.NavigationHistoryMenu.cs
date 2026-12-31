using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private ContextMenu? _navigationHistoryMenu;
    private bool _navigationHistoryMenuInUse;
    private readonly Dictionary<NavigationDestinationKey, MenuItem> _navigationHistoryItems = [];
    private MenuItem? _navigationHistoryActiveItem;
    private long _navigationHistoryContentVersion = -1;
    private double _navigationHistoryVerticalOffset;

    private void OpenNavigationHistoryMenu()
    {
        if (_isClosing || _navigationService.IsRestoring) return;
        _navigationService.PruneExpiredRecentPages();
        if (_navigationService.Recent.Count == 0)
        {
            UpdateNavigationHistoryAvailability();
            return;
        }
        if (_navigationHistoryMenuInUse)
        {
            // Closed may be delivered after IsOpen becomes false. Never stack
            // a second popup/capture while the previous one is being removed.
            if (_navigationHistoryMenu is { IsOpen: true } existing) existing.IsOpen = false;
            return;
        }
        PushCurrentLibraryNavigationState();
        var menu = EnsureNavigationHistoryMenu();
        menu.MinWidth = 280;
        menu.MaxWidth = Math.Max(280, Math.Min(560, ActualWidth - 32));
        menu.MaxHeight = Math.Max(200, Math.Min(560, ActualHeight - 120));
        AutomationProperties.SetName(menu, LocalizationService.Get("Historique"));
        SynchronizeNavigationHistoryMenu();
        _navigationHistoryMenuInUse = true;
        // A popup has its own presentation source. Also guard wheel input that
        // still routes through the owner, outside the popup or at its limits.
        AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(NavigationHistory_OnMouseWheel), true);
        LibraryNavigationHistoryButton.Unloaded += NavigationHistoryTarget_OnUnloaded;
        try
        {
            // Shared lifetime/z-order protection prevents background library
            // refresh or playback overlays from replacing the pointer target.
            OpenContextMenu(menu, LibraryNavigationHistoryButton, PlacementMode.Bottom);
            if (!menu.IsOpen) NavigationHistory_OnClosed(menu, new RoutedEventArgs());
        }
        catch
        {
            if (menu.IsOpen) menu.IsOpen = false;
            NavigationHistory_OnClosed(menu, new RoutedEventArgs());
            throw;
        }
    }

    private ContextMenu EnsureNavigationHistoryMenu()
    {
        if (_navigationHistoryMenu is not null) return _navigationHistoryMenu;
        var menu = CreateFuzeContextMenu();
        menu.Style = (Style)FindResource("FuzeHistoryMenuStyle");
        menu.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(NavigationHistory_OnMouseWheel), true);
        menu.Opened += (_, _) => HistoryScrollViewer(menu)?.ScrollToVerticalOffset(_navigationHistoryVerticalOffset);
        menu.Closed += NavigationHistory_OnClosed;
        _navigationHistoryMenu = menu;
        return menu;
    }

    private static ScrollViewer? HistoryScrollViewer(ContextMenu menu) =>
        menu.Template?.FindName("PART_HistoryScrollViewer", menu) as ScrollViewer;

    // Called by navigation-state updates. Version equality bypasses all Items
    // operations: selection only touches the old/new active MenuItem instances.
    private void SynchronizeNavigationHistoryMenu()
    {
        if (_navigationHistoryMenu is not { } menu) return;
        var pages = _navigationService.Recent;
        // Existing destinations keep their committed position throughout the
        // visit. Only departure finalizes recency; selection is active-state only.
        // Also never move rows while WPF dispatches this popup's interaction.
        if (!_navigationHistoryMenuInUse &&
            _navigationHistoryContentVersion != _navigationService.RecentContentVersion)
        {
            SynchronizeNavigationHistoryRows(menu, pages);
            _navigationHistoryContentVersion = _navigationService.RecentContentVersion;
        }
        var next = _navigationService.ActiveRecentIdentity is { } identity
            ? _navigationHistoryItems.GetValueOrDefault(identity) : null;
        if (ReferenceEquals(next, _navigationHistoryActiveItem)) return;
        if (_navigationHistoryActiveItem is { } old)
        {
            old.IsChecked = false;
            AutomationProperties.SetItemStatus(old, "");
        }
        _navigationHistoryActiveItem = next;
        if (next is not null)
        {
            next.IsChecked = true;
            AutomationProperties.SetItemStatus(next, LocalizationService.Get("Page active"));
        }
        UiPerformanceTrace.Event("NAV_HISTORY_ACTIVE_CHANGED", $"content_version={_navigationHistoryContentVersion}");
    }

    private void SynchronizeNavigationHistoryRows(ContextMenu menu, IReadOnlyList<RecentNavigationPage> pages)
    {
        var viewer = HistoryScrollViewer(menu);
        var before = menu.Items.OfType<MenuItem>().ToArray();
        var row = before.FirstOrDefault();
        var rowHeight = row?.ActualHeight > 0 ? row.ActualHeight
            : row is not null && double.IsFinite(row.Height) && row.Height > 0 ? row.Height : 35;
        var offset = menu.IsOpen ? viewer?.VerticalOffset ?? _navigationHistoryVerticalOffset : _navigationHistoryVerticalOffset;
        var first = before.Length > 0 ? Math.Clamp((int)(offset / rowHeight), 0, before.Length - 1) : 0;
        var withinRow = offset - first * rowHeight;
        var wanted = pages.Select(page => page.Identity).ToHashSet();
        // Keep the first visible surviving destination at the same viewport
        // position, even when a real revisit moves another row ahead of it.
        var anchor = before.Skip(first).Concat(before.Take(first).Reverse())
            .FirstOrDefault(item => item.Tag is NavigationDestinationKey key && wanted.Contains(key));
        var focused = Keyboard.FocusedElement as MenuItem;
        var restoreKeyboardFocus = focused is not null && before.Contains(focused) && InputFocusService.Current.IsKeyboardNavigation;
        var structureChanged = false;
        foreach (var key in _navigationHistoryItems.Keys.Where(key => !wanted.Contains(key)).ToArray())
        {
            var removed = _navigationHistoryItems[key];
            removed.Click -= NavigationHistoryItem_OnClick;
            menu.Items.Remove(removed);
            _navigationHistoryItems.Remove(key);
            structureChanged = true;
        }
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            if (!_navigationHistoryItems.TryGetValue(page.Identity, out var item))
            {
                item = new MenuItem
                {
                    Tag = page.Identity, IsCheckable = false,
                    Style = (Style)FindResource("FuzeHistoryMenuItemStyle")
                };
                item.Click += NavigationHistoryItem_OnClick;
                _navigationHistoryItems.Add(page.Identity, item);
            }
            var title = GetNavigationHistoryDisplayTitle(page.State);
            if (!Equals(item.Header, title)) item.Header = title;
            var tooltip = title + "\n" + page.VisitedUtc.ToLocalTime().ToString("HH:mm:ss");
            if (!Equals(item.ToolTip, tooltip)) item.ToolTip = tooltip;
            if (menu.Items.IndexOf(item) == index) continue;
            menu.Items.Remove(item);
            menu.Items.Insert(index, item);
            structureChanged = true;
        }
        if (!structureChanged) return;
        var anchorIndex = anchor is not null ? menu.Items.IndexOf(anchor) : -1;
        _navigationHistoryVerticalOffset = Math.Max(0, anchorIndex >= 0 ? anchorIndex * rowHeight + withinRow : offset);
        viewer?.ScrollToVerticalOffset(_navigationHistoryVerticalOffset);
        if (restoreKeyboardFocus && focused is not null && menu.IsOpen && menu.Items.Contains(focused)) focused.Focus();
        UiPerformanceTrace.Event("NAV_HISTORY_ROWS_RECONCILED", $"pages={pages.Count} reused={before.Count(menu.Items.Contains)}");
    }

    // Keep the existing stored titles and destination identity untouched. Only
    // replace the exact caption pieces added by navigation for known page types.
    private static string GetNavigationHistoryDisplayTitle(LibraryNavigationState state)
    {
        var title = state.Title;
        if (state.Page == NavigationPage.Home)
            return LocalizationService.Get("Accueil");
        if (state.Page == NavigationPage.Playlists)
            return LocalizationService.Get("Playlists");
        const string personSuffix = " — Acteur";
        if (state.Page == NavigationPage.Person && title.EndsWith(personSuffix, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.History.Person", title[..^personSuffix.Length]);
        if (state.Page == NavigationPage.Season)
        {
            var prefix = $"Saison {state.SeasonNumber} — ";
            if (title.StartsWith(prefix, StringComparison.Ordinal))
                return LocalizationService.FormatKey("Library.History.Season", state.SeasonNumber, title[prefix.Length..]);
        }
        if (state.Page == NavigationPage.Episode)
        {
            var prefix = $"Épisode {state.EpisodeNumber} — ";
            if (title.StartsWith(prefix, StringComparison.Ordinal))
                return LocalizationService.FormatKey("Library.History.Episode", state.EpisodeNumber, title[prefix.Length..]);
        }
        return title;
    }

    private async void NavigationHistoryItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { Tag: NavigationDestinationKey identity })
            await NavigateHistoryAsync(0, recentIdentity: identity);
    }

    private void NavigationHistory_OnMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || _navigationHistoryMenu is not { IsOpen: true } menu) return;
        args.Handled = true; // Also consume short lists and both scroll limits.
        if (HistoryScrollViewer(menu) is not { } viewer ||
            viewer.ScrollableHeight <= 0 || SystemParameters.WheelScrollLines == 0) return;
        var lineHeight = menu.Items.OfType<MenuItem>().FirstOrDefault()?.ActualHeight ?? 0;
        var distance = SystemParameters.WheelScrollLines < 0 ? viewer.ViewportHeight
            : SystemParameters.WheelScrollLines * Math.Max(1, lineHeight);
        // Pixel scrolling retains high-resolution wheel/touchpad deltas rather
        // than discarding everything below one 120-unit detent.
        viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset - args.Delta / 120d * distance,
            0, viewer.ScrollableHeight));
    }

    private void NavigationHistoryTarget_OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (_navigationHistoryMenu is { IsOpen: true } menu) menu.IsOpen = false;
    }

    private void NavigationHistory_OnClosed(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu || !ReferenceEquals(_navigationHistoryMenu, menu) ||
            !_navigationHistoryMenuInUse) return;
        if (HistoryScrollViewer(menu) is { } viewer) _navigationHistoryVerticalOffset = viewer.VerticalOffset;
        RemoveHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(NavigationHistory_OnMouseWheel));
        LibraryNavigationHistoryButton.Unloaded -= NavigationHistoryTarget_OnUnloaded;
        _navigationHistoryMenuInUse = false;
        // Closing the popup NEVER finalizes a visit. With no real content/order
        // change this only synchronizes the old/new active indicators.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,
            new Action(() => { if (!_isClosing) SynchronizeNavigationHistoryMenu(); }));
    }
}
