using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private readonly ObservableCollection<PerformanceEventRow> _performanceRows = [];
    private TextBox _performanceEventDetails = null!;
    private Button _performanceEventDetailsButton = null!, _performanceEventCopyButton = null!;
    private TextBlock _performanceEventCopyStatus = null!;
    private FrameworkElement? _performanceTipOwner;
    private ToolTip? _performanceTip;
    private ScrollViewer? _performanceTipViewport;
    private bool _updatingPerformanceRows;

    private void InitializePerformanceEvents(Panel content)
    {
        PerformanceEventsList = new ListBox
        {
            Style = (Style)FindResource("PerformanceEventListStyle"),
            ItemTemplate = (DataTemplate)FindResource("PerformanceEventRowTemplate"),
            ItemsSource = _performanceRows, Height = 220, FontSize = 11
        };
        PerformanceEventsList.SelectionChanged += (_, _) =>
        {
            if (!_updatingPerformanceRows) UpdatePerformanceEventSelection();
        };
        PerformanceEventsList.PreviewKeyDown += PerformanceEventList_OnPreviewKeyDown;
        PerformanceEventsList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0 || e.ViewportWidthChange != 0) ClosePerformanceEventToolTip();
        }));
        AutomationProperties.SetName(PerformanceEventsList, LocalizationService.Get("Événements de performance"));
        AutomationProperties.SetHelpText(PerformanceEventsList, LocalizationService.Get("Entrée : texte complet. Ctrl+C : copier l’événement."));

        _performanceEventDetailsButton = new Button
        {
            Content = LocalizationService.Get("Voir le texte complet"),
            Style = (Style)FindResource("FuseSettingsButton"), IsEnabled = false,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _performanceEventDetailsButton.Click += (_, _) => TogglePerformanceEventDetails();
        _performanceEventCopyButton = new Button
        {
            Content = LocalizationService.Get("Copier l’événement"),
            Style = (Style)FindResource("FuseSettingsButton"), IsEnabled = false
        };
        _performanceEventCopyButton.Click += (_, _) => CopySelectedPerformanceEvent();

        var eventActions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        eventActions.Children.Add(_performanceEventDetailsButton);
        eventActions.Children.Add(_performanceEventCopyButton);
        _performanceEventCopyStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        _performanceEventCopyStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_performanceEventCopyStatus, AutomationLiveSetting.Polite);
        _performanceEventDetails = new TextBox
        {
            Style = (Style)FindResource("FuseSettingsTextBox"),
            Height = 160, Margin = new Thickness(0, 6, 0, 0), IsReadOnly = true,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(_performanceEventDetails, LocalizationService.Get("Texte complet de l’événement"));
        var events = new StackPanel();
        events.Children.Add(PerformanceEventsList);
        events.Children.Add(eventActions);
        events.Children.Add(_performanceEventCopyStatus);
        events.Children.Add(_performanceEventDetails);
        content.Children.Add(new SettingItem
        {
            Title = "Événements de performance", IsStacked = true, Content = events,
            Description = "Les 250 événements récents correspondant aux filtres. Entrée : texte complet. Ctrl+C : copier l’événement."
        });
        PreviewMouseWheel += PerformanceEventToolTip_OnPreviewMouseWheel;
        Closed += (_, _) => ClosePerformanceEventToolTip();
    }

    private void UpdatePerformanceEventRows(PerformanceEvent[] next)
    {
        if (_performanceRows.Count == next.Length &&
            _performanceRows.Select(static row => row.Event).SequenceEqual(next)) return;

        // Keep the same ItemsSource, event identities and realized containers.
        // A normal timer tick adds only new rows and expires rows at the end.
        var selected = PerformanceEventsList.SelectedItem as PerformanceEventRow;
        var remaining = next.GroupBy(static item => item)
            .ToDictionary(static group => group.Key, static group => group.Count());
        _updatingPerformanceRows = true;
        try
        {
            for (var i = 0; i < _performanceRows.Count;)
            {
                var row = _performanceRows[i];
                if (remaining.TryGetValue(row.Event, out var count) && count > 0)
                {
                    remaining[row.Event] = count - 1;
                    i++;
                }
                else _performanceRows.RemoveAt(i);
            }
            for (var i = 0; i < next.Length; i++)
            {
                if (i < _performanceRows.Count && _performanceRows[i].Event == next[i]) continue;
                var existing = i + 1;
                while (existing < _performanceRows.Count && _performanceRows[existing].Event != next[i]) existing++;
                if (existing < _performanceRows.Count) _performanceRows.Move(existing, i);
                else _performanceRows.Insert(i, new PerformanceEventRow(next[i]));
            }
            if (selected is not null && !_performanceRows.Contains(selected))
                PerformanceEventsList.SelectedItem = _performanceRows.FirstOrDefault(row => row.Event == selected.Event);
        }
        finally { _updatingPerformanceRows = false; }
        if (!ReferenceEquals(selected, PerformanceEventsList.SelectedItem))
            UpdatePerformanceEventSelection();
    }

    private void UpdatePerformanceEventSelection()
    {
        var selected = PerformanceEventsList.SelectedItem as PerformanceEventRow;
        _performanceEventDetailsButton.IsEnabled = _performanceEventCopyButton.IsEnabled = selected is not null;
        _performanceEventCopyStatus.Visibility = Visibility.Collapsed;
        if (selected is null) ClosePerformanceEventDetails(restoreFocus: _performanceEventDetails.IsKeyboardFocusWithin);
        else if (_performanceEventDetails.Visibility == Visibility.Visible)
            SetPerformanceEventDetails(selected);
    }

    private void TogglePerformanceEventDetails()
    {
        if (PerformanceEventsList.SelectedItem is not PerformanceEventRow selected) return;
        if (_performanceEventDetails.Visibility == Visibility.Visible)
        {
            ClosePerformanceEventDetails(restoreFocus: true);
            return;
        }
        ClosePerformanceEventToolTip();
        _performanceEventDetails.Visibility = Visibility.Visible;
        _performanceEventDetailsButton.Content = LocalizationService.Get("Masquer le texte complet");
        SetPerformanceEventDetails(selected);
        _performanceEventDetails.Focus();
        _performanceEventDetails.BringIntoView();
    }

    private void SetPerformanceEventDetails(PerformanceEventRow selected)
    {
        _performanceEventDetails.Text = selected.FullText;
        _performanceEventDetails.CaretIndex = 0;
        _performanceEventDetails.ScrollToHome();
    }

    private void ClosePerformanceEventDetails(bool restoreFocus)
    {
        if (_performanceEventDetails.Visibility != Visibility.Visible) return;
        _performanceEventDetails.Visibility = Visibility.Collapsed;
        _performanceEventDetails.Clear();
        _performanceEventDetailsButton.Content = LocalizationService.Get("Voir le texte complet");
        if (restoreFocus && PerformanceEventsList.SelectedItem is { } selected &&
            PerformanceEventsList.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem item)
            item.Focus();
        else if (restoreFocus) PerformanceEventsList.Focus();
    }

    private void PerformanceEventList_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (PerformanceEventsList.SelectedItem is not PerformanceEventRow) return;
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            TogglePerformanceEventDetails();
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            CopySelectedPerformanceEvent();
        }
    }

    private void CopySelectedPerformanceEvent()
    {
        if (PerformanceEventsList.SelectedItem is not PerformanceEventRow selected) return;
        try
        {
            Clipboard.SetText(selected.FullText);
            _performanceEventCopyStatus.Text = LocalizationService.Get("Événement copié.");
        }
        catch (ExternalException)
        {
            _performanceEventCopyStatus.Text = LocalizationService.Get("Le presse-papiers est indisponible. Réessayez.");
        }
        _performanceEventCopyStatus.Visibility = Visibility.Visible;
    }

    private void PerformanceEventToolTip_OnOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is not Panel { DataContext: PerformanceEventRow row } owner ||
            !ReferenceEquals(e.OriginalSource, owner)) return;
        if (!row.PreviewCapped && !owner.Children.OfType<TextBlock>().Any(IsPerformancePreviewTrimmed))
        {
            e.Handled = true;
            return;
        }

        ClosePerformanceEventToolTip();
        var text = new TextBlock { Text = row.FullText, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var viewport = new ScrollViewer
        {
            Content = text, Focusable = false, CanContentScroll = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var hint = new TextBlock
        {
            Text = LocalizationService.Get("Maj+molette : défiler dans l’infobulle. Entrée : texte complet."),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 6, 0, 0)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(hint, Dock.Bottom);
        var body = new DockPanel();
        body.Children.Add(hint);
        body.Children.Add(viewport);
        // Use the common Fuse tooltip and its monitor/DPI constraints. Full
        // content only gets formatted when a genuinely clipped row is hovered.
        var tooltip = new ToolTip { Content = body };
        owner.ToolTip = tooltip;
        StableToolTipPlacementService.SetEnabled(owner, true);
        StableToolTipPlacementService.Prepare(owner);
        StableToolTipPlacementService.SetEnabled(owner, false);
        _performanceTipOwner = owner;
        _performanceTip = tooltip;
        _performanceTipViewport = viewport;
    }

    private static bool IsPerformancePreviewTrimmed(TextBlock preview)
    {
        if (preview.Tag as string != "Preview" || !preview.IsVisible || preview.Text.Length == 0 ||
            preview.ActualWidth <= 0 || preview.LineHeight <= 0) return false;
        var pixelsPerDip = VisualTreeHelper.GetDpi(preview).PixelsPerDip;
        var layout = new FormattedText(preview.Text, LocalizationService.CurrentCulture, preview.FlowDirection,
            new Typeface(preview.FontFamily, preview.FontStyle, preview.FontWeight, preview.FontStretch),
            preview.FontSize, preview.Foreground, pixelsPerDip)
        {
            MaxTextWidth = preview.ActualWidth, LineHeight = preview.LineHeight,
            MaxLineCount = (int)Math.Ceiling(preview.MaxHeight / preview.LineHeight) + 1,
            Trimming = TextTrimming.None
        };
        return layout.Height > preview.ActualHeight + 1 / pixelsPerDip ||
            layout.WidthIncludingTrailingWhitespace > preview.ActualWidth + 1 / pixelsPerDip;
    }

    private void PerformanceEventToolTip_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Shift || _performanceTip is not { IsOpen: true } ||
            _performanceTipOwner is not { IsMouseOver: true } ||
            _performanceTipViewport is not { ScrollableHeight: > 0 } viewport) return;
        viewport.ScrollToVerticalOffset(viewport.VerticalOffset - e.Delta / 120d * 48);
        e.Handled = true;
    }

    private void PerformanceEventToolTip_OnClosing(object sender, ToolTipEventArgs e)
    {
        if (ReferenceEquals(sender, _performanceTipOwner)) ClosePerformanceEventToolTip();
    }

    private void PerformanceEventRow_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _performanceTipOwner)) ClosePerformanceEventToolTip();
    }

    private void PerformanceEventRow_OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _performanceTipOwner)) ClosePerformanceEventToolTip();
    }

    private void ClosePerformanceEventToolTip()
    {
        var tip = _performanceTip;
        var owner = _performanceTipOwner;
        _performanceTip = null;
        _performanceTipOwner = null;
        _performanceTipViewport = null;
        if (tip is not null) tip.IsOpen = false;
        if (owner is not null) owner.ToolTip = "…";
    }

    private sealed class PerformanceEventRow(PerformanceEvent item)
    {
        private const int NameBudget = 512, DetailsBudget = 2048;
        public PerformanceEvent Event { get; } = item;
        public string NamePreview { get; } = CompactPreview(item.Name, NameBudget);
        public string DetailsPreview { get; } = CompactPreview(item.Details, DetailsBudget);
        public bool PreviewCapped => Event.Name.Length > NameBudget || Event.Details.Length > DetailsBudget;
        public string LocalTimestamp => Event.Timestamp.ToLocalTime().ToString("dd/MM HH:mm:ss", LocalizationService.CurrentCulture);
        public string Category => LocalizationService.Get(Event.Category);
        public string DurationPreview => Event.DurationMs > 0
            ? LocalizationService.Format("{0} ms", Event.DurationMs.ToString(
                Event.DurationMs >= 1_000_000 ? "G6" : "0.###", LocalizationService.CurrentCulture)) : "—";
        public string AccessibleName => $"{NamePreview} · {Category} · {LocalTimestamp} · {DurationPreview}";
        public string FullText => string.Join(Environment.NewLine,
            Event.Name,
            LocalizationService.Format("Date : {0}", Event.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)),
            LocalizationService.Format("Catégorie : {0}", Category),
            LocalizationService.Format("Durée : {0} ms", Event.DurationMs.ToString("R", LocalizationService.CurrentCulture)),
            LocalizationService.Format("Session : {0}", Event.Session),
            LocalizationService.Format("Anomalie : {0}", LocalizationService.Get(Event.Anomaly ? "Oui" : "Non")),
            "",
            Event.Details);

        private static string CompactPreview(string value, int budget)
        {
            if (value.Length <= budget) return value;
            if (char.IsHighSurrogate(value[budget - 1])) budget--;
            return value[..budget] + "…";
        }
    }
}
