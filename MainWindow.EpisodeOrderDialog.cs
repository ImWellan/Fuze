using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed class EpisodeOrderDialog : Window
    {
        private readonly MainWindow _main;
        private readonly List<OrderSeries> _catalog;
        private readonly OrderSeries _current;
        private readonly string? _initial;
        private readonly EpisodeLink[] _all;
        private readonly EpisodeLink[] _related;
        private readonly ComboBox _links = Picker(), _from = Picker(), _season = Picker(), _episode = Picker(),
            _to = Picker(), _destination = Picker(), _after = Picker(), _policy = Picker();
        private readonly TextBox _search = new();
        private readonly StackPanel _group = new(), _preview = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly TextBlock _message = Label(""), _help = Label("");
        private readonly CheckBox _enabled = new() { IsChecked = true };
        private readonly List<LocalSeriesEntry> _items = [];
        private readonly Button _remove, _save;
        private EpisodeLink? _editing;
        private bool _loading;
        internal EpisodeLink[]? Result { get; private set; }

        internal EpisodeOrderDialog(MainWindow main, List<OrderSeries> catalog, OrderSeries current,
            string? path, EpisodeLink[] all)
        {
            _main = main; _catalog = catalog; _current = current; _initial = path; _all = all;
            var local = Entries(current).Select(x => x.Path).ToHashSet(LinkPaths);
            _related = all.Where(l => local.Contains(l.After.Path) || l.Sources.Any(s => local.Contains(s.Path))).ToArray();
            Title = OrderText("Title"); Width = 795; Height = 685; MinWidth = 620; MinHeight = 460;
            SecondaryWindowService.SetAdaptiveContent(this, true);
            var shell = new DockPanel { Margin = new Thickness(18, 12, 18, 14) };
            SecondaryWindowFrame.Attach(this, shell);
            var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(footer, Dock.Bottom); shell.Children.Add(footer);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right); footer.Children.Add(actions); footer.Children.Add(_message);
            _remove = Action(OrderText("Remove"), Remove);
            actions.Children.Add(_remove);
            var cancel = Action(LocalizationService.Get("Annuler"), () => DialogResult = false);
            cancel.IsCancel = true; actions.Children.Add(cancel);
            _save = Action(OrderText("Save"), Save); _save.SetResourceReference(StyleProperty, "FuseAccentButton");
            actions.Children.Add(_save);
            var body = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            shell.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            _links.Items.Add(OrderText("New"));
            foreach (var link in _related)
                _links.Items.Add($"{link.Sources[0].Series} · {link.Sources[0].Number} → {link.After.Series} · {link.After.Number}");
            _enabled.SetResourceReference(StyleProperty, "FuseSettingsToggle");
            body.Children.Add(Row(("Links", _links, 4), ("Enabled", _enabled, 1)));
            body.Children.Add(Row(("Source", _from, 2), ("Season", _season, 1.25), ("Episode", _episode, 2),
                ("", Action(OrderText("Add"), Add), 1)));
            body.Children.Add(_group);
            _search.SetResourceReference(StyleProperty, "FuseSettingsTextBox");
            body.Children.Add(Row(("Search", _search, 1.4), ("Destination", _to, 2.2),
                ("Season", _destination, 1.15), ("After", _after, 1.7)));
            _preview.Margin = new Thickness(0, 15, 0, 2); body.Children.Add(_preview);
            body.Children.Add(Row(("Policy", _policy, 2), ("", _help, 3)));
            _policy.ItemsSource = Enum.GetValues<OriginalPlayback>().Select(m => OrderText(m.ToString())).ToArray();
            _links.SelectionChanged += (_, _) => LoadLink();
            _from.SelectionChanged += (_, _) => { if (!_loading) { _items.Clear(); FillSide(false); ShowItems(); } };
            _to.SelectionChanged += (_, _) => { if (!_loading) FillSide(true); };
            _season.SelectionChanged += (_, _) => { if (!_loading) FillEpisodes(false); };
            _destination.SelectionChanged += (_, _) => { if (!_loading) FillEpisodes(true); };
            _after.SelectionChanged += (_, _) => { if (!_loading) Preview(); };
            _search.TextChanged += (_, _) => { if (!_loading) Filter(); };
            _policy.SelectionChanged += (_, _) => _help.Text = OrderText("Hint" + (OriginalPlayback)_policy.SelectedIndex);
            _links.SelectedIndex = path is null ? 0 : Array.FindIndex(_related,
                l => l.Sources.Any(s => LinkPaths.Equals(s.Path, path))) + 1;
        }

        private static TextBlock Label(string text)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryShade035");
            return t;
        }
        private static ComboBox Picker()
        {
            var box = new ComboBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            box.SetResourceReference(StyleProperty, "SecondaryDialogComboBox"); return box;
        }
        private static Button Action(string caption, Action click)
        {
            var b = new Button { Content = caption, Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(4, 0, 0, 0),
                MinWidth = 0, MinHeight = 32 };
            b.SetResourceReference(StyleProperty, "FuseButton");
            b.Click += (_, _) => click(); return b;
        }
        private static Grid Row(params (string Key, FrameworkElement Control, double Weight)[] fields)
        {
            var row = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            foreach (var (key, control, weight) in fields)
            {
                var col = row.ColumnDefinitions.Count;
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
                var text = Label(key == "" ? "" : OrderText(key));
                text.Margin = new Thickness(0, 0, 4, 5);
                Grid.SetColumn(text, col); row.Children.Add(text);
                control.Margin = new Thickness(0, 0, 7, 0);
                Grid.SetColumn(control, col); Grid.SetRow(control, 1); row.Children.Add(control);
            }
            return row;
        }
        private IReadOnlyList<LocalSeriesEntry> Entries(OrderSeries show) =>
            _main.GetLocalSeriesEntries(show.SeriesId, show.Anchor, show.Library);
        private OrderSeries? Find(EpisodeAddress address) => _catalog.FirstOrDefault(c =>
            c.Library == _main.OrderLibrary(address) &&
            LinkPaths.Equals(GetLibrarySeriesDisplayGroupKey(c.Anchor, _main.GetLibraryCardMetadata(c.Anchor, c.Library), true, c.Library),
                GetLibrarySeriesDisplayGroupKey(address.Path, _main.GetLibraryCardMetadata(address.Path, c.Library), true, c.Library)));

        private void LoadLink()
        {
            _loading = true;
            _editing = _links.SelectedIndex > 0 ? _related[_links.SelectedIndex - 1] : null;
            _remove.Visibility = _editing is null ? Visibility.Collapsed : Visibility.Visible;
            _enabled.IsChecked = _editing?.Enabled ?? true;
            _search.Clear();
            _from.ItemsSource = _catalog; _to.ItemsSource = _catalog;
            _from.SelectedItem = _editing is null ? _current : Find(_editing.Sources[0]);
            _to.SelectedItem = _editing is null ? _current : Find(_editing.After);
            _policy.SelectedIndex = (int)(_editing?.Policy ?? OriginalPlayback.SkipWatched);
            _items.Clear();
            _loading = false;
            FillSide(false, _editing?.Sources[0].Path ?? _initial);
            FillSide(true, _editing?.After.Path);
            if (_editing is not null && _from.SelectedItem is OrderSeries show)
            {
                var files = Entries(show);
                foreach (var item in _editing.Sources)
                    if (files.FirstOrDefault(f => LinkPaths.Equals(f.Path, item.Path)) is { } found) _items.Add(found);
            }
            else if (_editing is null && _initial is not null && Selected(false) is { } selected &&
                LinkPaths.Equals(_initial, selected.Path)) _items.Add(selected);
            if (Selected(false) is { } first && _items.Contains(first))
                while (_episode.SelectedIndex + 1 < _episode.Items.Count &&
                    Selected(false) is { } added && _items.Contains(added))
                    _episode.SelectedIndex++;
            ShowItems();
            if (_editing is not null && (_items.Count != _editing.Sources.Length || Selected(true) is null))
            {
                _message.Text = OrderText("Unavailable");
                _save.IsEnabled = false;
            }
        }
        private void Filter()
        {
            var name = _search.Text.Trim();
            var filtered = _catalog.Where(c => c.ToString().Contains(name, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            var previous = _to.SelectedItem as OrderSeries;
            _loading = true;
            _to.ItemsSource = filtered;
            _to.SelectedItem = filtered.FirstOrDefault(c => c == previous) ?? filtered.FirstOrDefault();
            _loading = false;
            if (previous != _to.SelectedItem as OrderSeries) FillSide(true);
        }
        private void FillSide(bool destination, string? file = null)
        {
            var combo = destination ? _destination : _season;
            var show = (destination ? _to : _from).SelectedItem as OrderSeries;
            var groups = show is null ? [] : Entries(show).GroupBy(e => e.SeasonNumber).ToArray();
            _loading = true;
            combo.ItemsSource = groups.Select(g => g.First().SeasonName).ToArray();
            int index = Array.FindIndex(groups, g => file is null ? g.Key > 0 && !g.First().CustomSeason :
                g.Any(e => LinkPaths.Equals(e.Path, file)));
            combo.SelectedIndex = index < 0 && groups.Length > 0 && file is null ? 0 : index;
            _loading = false;
            FillEpisodes(destination, file);
        }
        private sealed record Choice(LocalSeriesEntry Item)
        {
            public override string ToString() => $"{OrderNumber(Item)} · {OrderName(Item)}";
        }
        private LocalSeriesEntry? Selected(bool destination) =>
            ((destination ? _after : _episode).SelectedItem as Choice)?.Item;
        private void FillEpisodes(bool destination, string? file = null)
        {
            var show = (destination ? _to : _from).SelectedItem as OrderSeries;
            var index = (destination ? _destination : _season).SelectedIndex;
            var box = destination ? _after : _episode;
            Choice[] rows = show is null || index < 0 ? [] : Entries(show).GroupBy(e => e.SeasonNumber)
                .ElementAt(index).Select(e => new Choice(e)).ToArray();
            _loading = true;
            box.ItemsSource = rows;
            box.SelectedIndex = file is null && rows.Length > 0 ? 0 : Array.FindIndex(rows, c => LinkPaths.Equals(c.Item.Path, file));
            _loading = false;
            Preview();
        }
        private void Add()
        {
            if (Selected(false) is not { } entry || _items.Any(e => LinkPaths.Equals(e.Path, entry.Path))) return;
            _items.Add(entry);
            if (_episode.SelectedIndex + 1 < _episode.Items.Count) _episode.SelectedIndex++;
            ShowItems();
        }
        private void ShowItems()
        {
            _group.Children.Clear();
            foreach (var item in _items)
            {
                var row = new DockPanel { Margin = new Thickness(0, 5, 6, 0) };
                var controls = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(controls, Dock.Right); row.Children.Add(controls);
                var up = Action("↑", () =>
                {
                    int i = _items.IndexOf(item);
                    if (i > 0) { _items.RemoveAt(i); _items.Insert(i - 1, item); ShowItems(); }
                });
                up.IsEnabled = item != _items[0]; up.ToolTip = OrderText("Up"); controls.Children.Add(up);
                var remove = Action("×", () => { _items.Remove(item); ShowItems(); });
                remove.ToolTip = OrderText("Drop"); controls.Children.Add(remove);
                row.Children.Add(Label(new Choice(item).ToString()));
                _group.Children.Add(row);
            }
            Preview();
        }
        private void Preview()
        {
            _preview.Children.Clear(); _message.Text = ""; _save.IsEnabled = false;
            if (_items.Count == 0) { _message.Text = OrderText("Choose"); return; }
            if (Selected(true) is not { } anchor || _from.SelectedItem is not OrderSeries src ||
                _to.SelectedItem is not OrderSeries dst) { _message.Text = OrderText("Unavailable"); return; }
            if (_items.Any(e => LinkPaths.Equals(e.Path, anchor.Path) || src == dst && e.SeasonNumber == anchor.SeasonNumber))
            { _message.Text = OrderText("Same"); return; }
            if (_all.Any(l => l != _editing && l.Sources.Any(s => _items.Any(e => LinkPaths.Equals(e.Path, s.Path)))))
            { _message.Text = OrderText("Duplicate"); return; }
            if (_all.Any(l => l != _editing && LinkPaths.Equals(l.After.Path, anchor.Path) &&
                l.Sources.Any(s => Entries(src).Any(e => LinkPaths.Equals(e.Path, s.Path)))))
            { _message.Text = OrderText("ExistingGroup"); return; }
            void Tile(OrderSeries show, LocalSeriesEntry item, bool linked)
            {
                if (_preview.Children.Count > 0)
                    _preview.Children.Add(new TextBlock { Text = "→", FontSize = 20, Margin = new Thickness(8),
                        Foreground = ThemeService.Brush("IconAccentBrush"), VerticalAlignment = VerticalAlignment.Center });
                var tile = new StackPanel { Width = 150 };
                var image = new Grid();
                image.Children.Add(_main.CreateSeriesImage(item.DisplayMetadata.EpisodeStillLocalPath,
                    150, 78, OrderNumber(item), allowSeriesFallback: false));
                if (linked)
                {
                    var icon = new Border { Child = ChainMark(), Padding = new Thickness(4), Margin = new Thickness(4),
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    icon.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush"); image.Children.Add(icon);
                }
                tile.Children.Add(image);
                tile.Children.Add(new TextBlock { Text = show.Title, FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeService.Brush("TextPrimaryShade023"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = show.Title });
                tile.Children.Add(Label(OrderNumber(item) + (linked && _items.Count > 1 ? $"  +{_items.Count - 1}" : "")));
                var border = new Border { Child = tile, Padding = new Thickness(4), BorderThickness = new Thickness(1) };
                border.SetResourceReference(Border.BorderBrushProperty, linked ? "IconAccentBrush" : "BorderBrush");
                _preview.Children.Add(border);
            }
            Tile(dst, anchor, false);
            Tile(src, _items[0], true);
            if (_after.SelectedIndex + 1 < _after.Items.Count && _after.Items[_after.SelectedIndex + 1] is Choice next)
                Tile(dst, next.Item, false);
            _save.IsEnabled = true;
        }
        private void Save()
        {
            if (!_save.IsEnabled || Selected(true) is not { } anchor || _from.SelectedItem is not OrderSeries src ||
                _to.SelectedItem is not OrderSeries dst || _items.Count == 0) return;
            var updated = new EpisodeLink(_editing?.Id ?? Guid.NewGuid(), dst.Address(anchor),
                _items.Select(src.Address).ToArray(), (OriginalPlayback)_policy.SelectedIndex, _enabled.IsChecked == true);
            if (_main.ResolveOrderEntry(updated.After) is null || updated.Sources.Any(x => _main.ResolveOrderEntry(x) is null))
            { _message.Text = OrderText("Unavailable"); return; }
            Result = _editing is null ? [.. _all, updated] : _all.Select(l => l == _editing ? updated : l).ToArray();
            DialogResult = true;
        }
        private void Remove()
        {
            if (_editing is null) return;
            Result = _all.Where(l => l != _editing).ToArray();
            DialogResult = true;
        }
    }
}
