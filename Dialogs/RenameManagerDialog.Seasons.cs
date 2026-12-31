using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private DataGridTextColumn? _seasonColumn;
    private StackPanel? _seasonSelector;
    private Button? _seasonPicker;
    private readonly TextBlock _seasonPickerText = new(), _seasonNote = new(), _seasonCount = new();
    private readonly UniformGrid _seasonTiles = new() { Columns = 5 };
    private readonly Popup _seasonPopup = new() { StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.None };
    private Border? _seasonSurface;
    private ScrollViewer? _seasonScroll;
    private readonly Dictionary<int, ToggleButton> _seasonButtons = [];
    private readonly Dictionary<string, MediaRenameCandidate> _knownSeasonSidecars = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsSeriesSource(MediaRenameCandidate source) => !source.IsDirectory &&
        string.Equals(source.MediaType, "episode", StringComparison.OrdinalIgnoreCase);

    private FrameworkElement BuildSeasonSelector()
    {
        _seasonSelector = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0) };
        _seasonPicker = CompactButton("Choisir les saisons");
        _seasonPicker.MinWidth = 160;
        var trigger = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trigger.Children.Add(_seasonPickerText);
        trigger.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        _seasonPicker.Content = trigger;
        _seasonPicker.Click += (_, _) => ToggleSeasonPicker();
        _seasonPicker.IsVisibleChanged += (_, args) => { if (args.NewValue is false) CloseSeasonPicker(); };
        _seasonSelector.Children.Add(_seasonPicker);
        _seasonNote.FontSize = 11; _seasonNote.Margin = new Thickness(0, 4, 4, 0);
        _seasonNote.TextTrimming = TextTrimming.CharacterEllipsis; _seasonNote.MaxWidth = 200;
        _seasonNote.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _seasonSelector.Children.Add(_seasonNote);

        // Reuse the shared opaque floating surface, theme and monitor/DPI placement.
        _seasonSurface = new Border { Width = 318 };
        _seasonSurface.SetResourceReference(StyleProperty, "FuseTaskHelpSurface");
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _seasonSurface.Child = panel;
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = Label("Choisir les saisons", 14); title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        _seasonCount.FontSize = 11; _seasonCount.VerticalAlignment = VerticalAlignment.Center;
        _seasonCount.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(_seasonCount, Dock.Right); heading.Children.Add(_seasonCount); heading.Children.Add(title); panel.Children.Add(heading);
        _seasonScroll = new ScrollViewer { Content = _seasonTiles, MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(_seasonScroll, 1); panel.Children.Add(_seasonScroll);
        var actions = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var done = CompactButton("Terminé"); done.SetResourceReference(StyleProperty, "FuseAccentButton");
        done.Click += (_, _) => CloseSeasonPicker(restoreFocus: true);
        DockPanel.SetDock(done, Dock.Right); actions.Children.Add(done);
        var bulk = new StackPanel { Orientation = Orientation.Horizontal };
        var all = CompactButton("Toutes"); var none = CompactButton("Aucune");
        all.Click += (_, _) => SelectSeasons(_seasonButtons.Keys.ToArray(), true);
        none.Click += (_, _) => SelectSeasons(_seasonButtons.Keys.ToArray(), false);
        bulk.Children.Add(all); bulk.Children.Add(none); actions.Children.Add(bulk);
        Grid.SetRow(actions, 2); panel.Children.Add(actions);
        _seasonPopup.Child = _seasonSurface;
        KeyboardNavigation.SetTabNavigation(_seasonSurface, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(_seasonTiles, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(_seasonSurface, L("Saisons incluses dans le renommage"));
        _seasonSurface.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true; CloseSeasonPicker(restoreFocus: true);
        };
        _seasonPopup.Closed += (_, _) =>
        {
            if (_seasonPopup.IsOpen) return;
            _seasonPopup.PlacementTarget = null; _seasonPopup.CustomPopupPlacementCallback = null;
        };
        _seasonPopup.Opened += (_, _) =>
        {
            if (_seasonPopup.IsOpen) _seasonButtons.Values.FirstOrDefault(button => button.IsEnabled)?.Focus();
        };
        LocationChanged += (_, _) => CloseSeasonPicker();
        SizeChanged += (_, _) => CloseSeasonPicker();
        Deactivated += (_, _) => CloseSeasonPicker();
        return _seasonSelector;
    }

    private void ToggleSeasonPicker()
    {
        if (_seasonPopup.IsOpen) { CloseSeasonPicker(restoreFocus: true); return; }
        if (_closed || _seasonPicker is null || _seasonSurface is null || _seasonScroll is null) return;
        RefreshSeasonSelection();
        if (_seasonSelector?.Visibility != Visibility.Visible || _seasonButtons.Count == 0) return;
        if (!StableToolTipPlacementService.PrepareClickPopup(_seasonPopup, _seasonPicker, _seasonSurface)) return;
        // Keep header/actions outside the scroll area on short high-DPI monitors.
        _seasonSurface.MaxHeight = Math.Min(310, _seasonSurface.MaxHeight);
        _seasonScroll.MaxHeight = Math.Max(38, Math.Min(190, _seasonSurface.MaxHeight - 110));
        _seasonPopup.IsOpen = true;
    }

    private void CloseSeasonPicker(bool restoreFocus = false)
    {
        _seasonPopup.IsOpen = false;
        _seasonPopup.PlacementTarget = null; _seasonPopup.CustomPopupPlacementCallback = null;
        if (restoreFocus && !_closed && _seasonPicker?.IsVisible == true) _seasonPicker.Focus();
    }

    private void SelectSeasons(IEnumerable<int> seasons, bool include)
    {
        if (_closed || _initializing) return;
        var selected = seasons.ToHashSet();
        var sources = CurrentSources().Where(source => IsSeriesSource(source) &&
            source.Season is >= 0 && selected.Contains(source.Season.Value)).ToArray();
        var paths = sources.Select(source => source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Sidecar provenance comes from the actual plan, never a filename guess.
        var sidecars = _knownSeasonSidecars.Values.Where(source => paths.Contains(source.ParentPath));
        foreach (var source in sources.Concat(sidecars))
        {
            if (include && !source.MissingSource && !_unavailable.Contains(source.Path)) _excluded.Remove(source.Path);
            else _excluded.Add(source.Path);
        }
        InvalidatePreview();
    }

    private void RefreshSeasonSelection()
    {
        if (_seasonSelector is null || _seasonPicker is null || _seasonColumn is null) return;
        var series = CurrentSources().Where(IsSeriesSource).ToArray();
        _seasonColumn.Visibility = series.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var groups = series.Where(source => source.Season is >= 0).GroupBy(source => source.Season!.Value)
            .OrderBy(group => group.Key).ToArray();
        _seasonSelector.Visibility = groups.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (groups.Length == 0) { CloseSeasonPicker(); return; }
        if (!_seasonButtons.Keys.Order().SequenceEqual(groups.Select(group => group.Key)))
        {
            _seasonTiles.Children.Clear(); _seasonButtons.Clear();
            foreach (var group in groups)
            {
                var season = group.Key;
                var button = new ToggleButton { MinWidth = 38, MinHeight = 38, Margin = new Thickness(3), FontSize = 12 };
                button.SetResourceReference(StyleProperty, "FuseCalendarButton");
                button.Click += (_, _) =>
                {
                    var eligible = CurrentSources().Where(source => IsSeriesSource(source) && source.Season == season && !source.MissingSource).ToArray();
                    SelectSeasons([season], !eligible.All(source => !_excluded.Contains(source.Path)));
                };
                _seasonButtons.Add(season, button); _seasonTiles.Children.Add(button);
            }
        }
        var selectedCount = 0; var partialCount = 0; var excluded = new List<int>();
        foreach (var group in groups)
        {
            var eligible = group.Where(source => !source.MissingSource).ToArray();
            var included = eligible.Count(source => !_excluded.Contains(source.Path));
            var partial = included > 0 && included < eligible.Length;
            if (included > 0) selectedCount++; else excluded.Add(group.Key);
            if (partial) partialCount++;
            var button = _seasonButtons[group.Key];
            button.IsEnabled = eligible.Length > 0;
            button.IsChecked = included == 0 ? false : partial ? null : true;
            button.Content = group.Key.ToString("D2", CultureInfo.CurrentCulture) + (partial ? " ·" : "");
            var label = group.Key == 0 ? L("Saison 0 · Épisodes spéciaux") : LocalizationService.Format("Saison {0}", group.Key);
            label += " · " + LocalizationService.Format("{0} / {1} fichiers sélectionnés", included, group.Count());
            if (partial) label += " · " + L("Sélection partielle");
            if (eligible.Length == 0) label += " · " + L("Fichiers introuvables — exclus");
            button.ToolTip = label; AutomationProperties.SetName(button, label);
        }
        _seasonPickerText.Text = LocalizationService.Format("Saisons : {0} / {1}", selectedCount, groups.Length);
        _seasonCount.Text = LocalizationService.Format("{0} sélectionnée(s)", selectedCount);
        var excludedText = string.Join(", ", excluded);
        _seasonNote.Text = excluded.Count == 0 ? L("Toutes les saisons") : excluded.Count <= 4
            ? L("Exclues : ") + excludedText : LocalizationService.Format("{0} saisons exclues", excluded.Count);
        if (partialCount > 0) _seasonNote.Text += " · " + LocalizationService.Format("{0} partielle(s)", partialCount);
        var description = _seasonPickerText.Text + "\n" + (excluded.Count == 0 ? L("Toutes les saisons") : L("Saisons exclues : ") + excludedText);
        if (partialCount > 0) description += "\n" + L("Un point indique une saison partiellement sélectionnée.");
        if (series.Any(source => source.Season is null or < 0)) description += "\n" + L("Les fichiers sans saison renseignée se sélectionnent dans la liste.");
        _seasonNote.ToolTip = description; _seasonPicker.ToolTip = description;
        AutomationProperties.SetName(_seasonPicker, description);
    }
}
