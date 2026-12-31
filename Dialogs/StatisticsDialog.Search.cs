using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class StatisticsDialog
{
    private readonly StatisticsSearchFilter _statisticsSearch = new();
    private readonly Dictionary<string, Grid> _searchTableHosts = [];
    private readonly Dictionary<string, TextBlock> _searchEmptyLabels = [];
    private bool _statisticsSearchReady, _statisticsSearchScopeChanging, _statisticsSearchComposing;

    public static readonly DependencyProperty ActiveSearchPlaceholderProperty = DependencyProperty.Register(
        nameof(ActiveSearchPlaceholder), typeof(string), typeof(StatisticsDialog), new PropertyMetadata(""));
    public string ActiveSearchPlaceholder
    {
        get => (string)GetValue(ActiveSearchPlaceholderProperty);
        private set => SetValue(ActiveSearchPlaceholderProperty, value);
    }

    private void InitializeStatisticsSearch()
    {
        _statisticsSearchReady = true;
        ActivateStatisticsSearch(clearQuery: true);
        // Escape belongs to the IME while composing, not to the dialog/clear action.
        TextCompositionManager.AddPreviewTextInputStartHandler(StatisticsSearchBox, (_, _) => _statisticsSearchComposing = true);
        TextCompositionManager.AddPreviewTextInputHandler(StatisticsSearchBox, (_, _) => _statisticsSearchComposing = false);
        StatisticsSearchBox.PreviewKeyUp += (_, args) =>
        {
            if (args.Key == Key.Escape) _statisticsSearchComposing = false;
        };
        StatisticsSearchBox.LostKeyboardFocus += (_, _) => _statisticsSearchComposing = false;
        LocalizationService.LanguageChanged += StatisticsSearch_OnLanguageChanged;
        Closed += (_, _) => LocalizationService.LanguageChanged -= StatisticsSearch_OnLanguageChanged;
    }

    private object StatisticsTableContent(string id, string title, string count, bool showTime, bool showShare)
    {
        CreateGrid(id, title, count, showTime, showShare);
        return _searchTableHosts[id];
    }

    private void WrapStatisticsSearchTable(string id, DataGrid table)
    {
        var empty = new TextBlock
        {
            Text = LocalizationService.Get("Aucun résultat"),
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16),
            TextWrapping = TextWrapping.Wrap,
            IsHitTestVisible = false
        };
        empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var host = new Grid();
        host.Children.Add(table); host.Children.Add(empty);
        _searchTableHosts[id] = host; _searchEmptyLabels[id] = empty;
    }

    private string SelectedStatisticsTable() => (DetailsTabs.SelectedItem as TabItem)?.Tag is string id
        ? id == "evolution" ? "evolution." + _settings.EvolutionScale : id : "";

    private void ActivateStatisticsSearch(bool clearQuery)
    {
        if (!_statisticsSearchReady) return;
        var previous = _statisticsSearch.ActiveTable;
        var next = SelectedStatisticsTable();
        _statisticsSearch.SelectTable(next, clearQuery);
        _statisticsSearchScopeChanging = true;
        try { if (clearQuery) StatisticsSearchBox.Clear(); }
        finally { _statisticsSearchScopeChanging = false; }
        UpdateStatisticsSearchPlaceholder();
        // Remove the old tab's filter as well: no invisible retained query.
        if (previous != next) RefreshStatisticsSearchTable(previous);
        if (clearQuery || previous != next) RefreshStatisticsSearchTable(next);
    }

    private void UpdateStatisticsSearchPlaceholder() => ActiveSearchPlaceholder = LocalizationService.Get(
        (DetailsTabs.SelectedItem as TabItem)?.Tag switch
        {
            "evolution" => "Rechercher une période",
            "genres" => "Rechercher un genre",
            "actors" => "Rechercher un acteur",
            "rewatches" => "Rechercher un média",
            "libraries" => "Rechercher une médiathèque",
            _ => "Rechercher dans cet onglet"
        });

    private void StatisticsSearch_OnTextChanged(object sender, TextChangedEventArgs args)
    {
        if (!_statisticsSearchReady || _statisticsSearchScopeChanging || _closed) return;
        _statisticsSearch.SetQuery(StatisticsSearchBox.Text);
        RefreshStatisticsSearchTable(_statisticsSearch.ActiveTable);
    }

    private void RefreshStatisticsSearchTable(string id)
    {
        if (_tables.TryGetValue(id, out var table) && table.ItemsSource is ListCollectionView view)
        {
            if (id == "actors") ApplySort(table); // Match category + unchanged selected metric/direction.
            else view.Refresh();
        }
        UpdateStatisticsSearchEmptyState(id);
    }

    private void UpdateStatisticsSearchEmptyState(string id)
    {
        if (_searchEmptyLabels.TryGetValue(id, out var label))
            label.Visibility = id == _statisticsSearch.ActiveTable && _statisticsSearch.HasQuery &&
                _tables[id].ItemsSource is ListCollectionView { IsEmpty: true }
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StatisticsSearch_OnLanguageChanged(object? sender, EventArgs args)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closed) return;
            foreach (var (id, rows) in _renderedRows)
                _statisticsSearch.PrepareRows(id, rows, LocalizationService.CurrentCulture);
            foreach (var label in _searchEmptyLabels.Values) label.Text = LocalizationService.Get("Aucun résultat");
            UpdateStatisticsSearchPlaceholder();
            RefreshStatisticsSearchTable(_statisticsSearch.ActiveTable);
        }));
    }
}
