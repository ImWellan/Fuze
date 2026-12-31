using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Read-only presentation. Sources and disposable aggregates live in
/// MediaRepository; the page neither owns business state nor performs SQL.</summary>
public partial class StatisticsDialog : Window
{
    private readonly MediaRepository _repository;
    private readonly Func<MediaLibraryData[]> _libraries;
    private readonly DispatcherTimer _refreshTimer;
    private readonly Dictionary<string, WatchStatisticsSnapshot> _recent = [];
    private readonly StatisticsViewSettings _settings;
    private readonly Action<StatisticsViewSettings> _saveSettings;
    private readonly Dictionary<string, DataGrid> _tables = [];
    private readonly Dictionary<string, IReadOnlyList<StatisticsRow>> _renderedRows = [];
    private readonly Dictionary<DataGridColumn, string> _columnIds = [];
    private readonly List<(DataGridColumn Column, DependencyPropertyDescriptor Descriptor, EventHandler Handler)> _widthObservers = [];
    private static readonly string[] PeriodIds = ["all", "year", "previous-year", "month", "last-30", "custom"];
    private static readonly string[] ScaleIds = ["day", "month", "year"];
    private readonly ContentControl _evolutionContent = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private static readonly DependencyProperty RelativeMaximumProperty = DependencyProperty.RegisterAttached(
        "RelativeMaximum", typeof(double), typeof(StatisticsDialog), new PropertyMetadata(1d));
    private WatchStatisticsSnapshot? _snapshot;
    private CancellationTokenSource? _loading;
    private bool _ready, _closed, _dirty, _actorsDirty;
    private int _generation;
    private bool _restoringLayout;
    private DateTime _date = DateTime.Today;

    internal StatisticsDialog(MediaRepository repository, Func<MediaLibraryData[]> libraries,
        StatisticsViewSettings settings, Action<StatisticsViewSettings> saveSettings)
    {
        _repository = repository; _libraries = libraries;
        _settings = settings.ValidatedCopy(); _saveSettings = saveSettings;
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);
        PeriodCombo.ItemsSource = new[] { "Tout le temps", "Cette année", "Année précédente", "Ce mois", "30 derniers jours", "Plage personnalisée" }.Select(L).ToArray();
        PeriodCombo.SelectedIndex = Array.IndexOf(PeriodIds, _settings.Period);
        FromPicker.SelectedDate = _settings.From ?? DateTime.Today.AddDays(-29);
        ThroughPicker.SelectedDate = _settings.Through ?? DateTime.Today;
        if (ThroughPicker.SelectedDate < FromPicker.SelectedDate)
        {
            FromPicker.SelectedDate = DateTime.Today.AddDays(-29);
            ThroughPicker.SelectedDate = DateTime.Today;
        }
        _settings.From = FromPicker.SelectedDate; _settings.Through = ThroughPicker.SelectedDate;
        InitializeTables();
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += (_, _) =>
        {
            if (_date != DateTime.Today) { _date = DateTime.Today; _dirty = true; }
            if (_dirty && _loading is null) { _dirty = false; _ = RefreshAsync(); }
            else if (_actorsDirty && _loading is null) { _actorsDirty = false; _ = RefreshActorsAsync(); }
        };
        _repository.WatchHistoryChanged += MarkDirty;
        _repository.Changed += Repository_OnChanged;
        _repository.PersonChanged += MarkActorsDirty;
        Loaded += async (_, _) =>
        {
            _ready = true; _refreshTimer.Start();
            UiPerformanceTrace.Event("STATISTICS_PAGE_OPENED", "local_only=true");
            await RefreshAsync();
        };
        Closed += (_, _) =>
        {
            CaptureAllLayouts(); SavePreferences();
            _closed = true; _loading?.Cancel(); _refreshTimer.Stop();
            foreach (var observer in _widthObservers)
                observer.Descriptor.RemoveValueChanged(observer.Column, observer.Handler);
            _widthObservers.Clear();
            _repository.WatchHistoryChanged -= MarkDirty;
            _repository.Changed -= Repository_OnChanged;
            _repository.PersonChanged -= MarkActorsDirty;
        };
    }

    private void Repository_OnChanged(object? sender, MediaRepositoryChange change)
    {
        if (change.Kind is "playlist" or "duplicate_decision" ||
            change.Kind.StartsWith("user_state:", StringComparison.Ordinal)) return;
        MarkDirty();
    }

    private void Window_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_closed || e.Handled || e.Delta == 0 || StatisticsScroll is not { IsLoaded: true }) return;
        // Intercept the tunneling event before DataGrid / its inner ScrollViewer.
        // Only the main viewer receives the bubbling event. Preserve the device,
        // timestamp and delta, letting WPF use the configured wheel behaviour;
        // no pixel offsets, synthetic input, focus changes or duplicate scroll.
        // Direct scrollbar gestures and horizontal scrollbar commands do not
        // use this vertical wheel route and retain their existing behaviour.
        e.Handled = true;
        StatisticsScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent,
            Source = StatisticsScroll
        });
    }

    private void MarkDirty()
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        { _recent.Clear(); _dirty = true; }));
    }

    private void MarkActorsDirty(int personId)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        { _recent.Clear(); _actorsDirty = true; }));
    }

    private async Task RefreshActorsAsync()
    {
        if (!_ready || _closed || Period() is not { } period) return;
        var generation = _generation;
        using var cancellation = new CancellationTokenSource(); _loading = cancellation;
        try
        {
            var actors = await BackgroundTaskScheduler.Shared.Schedule("Actualisation des statistiques des acteurs",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                token => _repository.ReadActorWatchStatistics(period, token), cancellationToken: cancellation.Token);
            if (!_closed && generation == _generation) RenderActors(actors.Rows, actors.DistinctActors);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { UiPerformanceTrace.Event("ACTOR_STATS_REFRESH_FAILED", error.ToString()); }
        finally { if (ReferenceEquals(_loading, cancellation)) _loading = null; }
    }

    private void RenderActors(IReadOnlyList<StatisticsRow> rows, int distinctActors)
    {
        SetRows("actors", rows);
        if (DetailsTabs.Items.Cast<TabItem>().FirstOrDefault(tab => Equals(tab.Tag, "actors")) is { } actorsTab)
        {
            var header = F("Acteurs ({0:N0})", distinctActors);
            if (!Equals(actorsTab.Header, header)) actorsTab.Header = header;
            var explanation = F("{0:N0} acteurs distincts liés aux lectures mesurées de la période ; liste complète.", distinctActors);
            if (actorsTab.ToolTip is ToolTip tip)
            {
                if (!Equals(tip.Content, explanation)) tip.SetCurrentValue(ContentControl.ContentProperty, explanation);
            }
            else if (!Equals(actorsTab.ToolTip, explanation)) actorsTab.ToolTip = explanation;
        }
    }

    private StatisticsPeriod? Period()
    {
        var now = DateTime.Today;
        switch (PeriodCombo.SelectedIndex)
        {
            case 1: return new(new DateTime(now.Year, 1, 1), now);
            case 2: return new(new DateTime(now.Year - 1, 1, 1), new DateTime(now.Year - 1, 12, 31));
            case 3: return new(new DateTime(now.Year, now.Month, 1), now);
            case 4: return new(now.AddDays(-29), now);
            case 5:
                if (FromPicker.HasValidationError || ThroughPicker.HasValidationError ||
                    FromPicker.SelectedDate is not { } from || ThroughPicker.SelectedDate is not { } through || through < from)
                { StatusText.Text = L("Choisissez une plage de dates valide (début avant la fin)."); return null; }
                return new(from.Date, through.Date);
            default: return new(null, null);
        }
    }

    private async Task RefreshAsync()
    {
        if (!_ready || _closed || Period() is not { } period) return;
        _actorsDirty = false; // This read also refreshes actors; newer events can set it again.
        _loading?.Cancel();
        var generation = ++_generation;
        var cancellation = new CancellationTokenSource(); _loading = cancellation;
        var libraries = _libraries(); // small configuration snapshot, not media copies
        try
        {
            if (_recent.TryGetValue(period.Key, out var memory)) Render(memory);
            else
            {
                var cached = await BackgroundTaskScheduler.Shared.Schedule("Dernières statistiques locales",
                    BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                    _ => _repository.ReadCachedWatchStatistics(period), cancellationToken: cancellation.Token);
                if (_closed || generation != _generation) return;
                if (cached is not null) Render(cached);
            }
            StatusText.Text = L("Actualisation locale en arrière-plan… Le dernier résultat reste affiché.");
            var result = await BackgroundTaskScheduler.Shared.Schedule("Calcul des statistiques locales",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                token => _repository.ReadWatchStatistics(period, libraries, token), cancellationToken: cancellation.Token);
            if (_closed || generation != _generation) return;
            _recent[period.Key] = result;
            if (_recent.Count > 12) _recent.Remove(_recent.Keys.First());
            Render(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_closed && generation == _generation)
                StatusText.Text = L("Impossible d’actualiser les statistiques. Le dernier état valide est conservé.");
            UiPerformanceTrace.Event("WATCH_STATS_READ_FAILED", error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_loading, cancellation)) _loading = null;
            cancellation.Dispose();
        }
    }

    private static void Card(Panel target, string title, string value, string? detail = null)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = L(title), Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade012"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = value, Foreground = global::FusePlayer.Services.ThemeService.Brush("IconAccentBrush"), FontSize = 23, Margin = new Thickness(0, 6, 0, 3) });
        if (detail is not null) stack.Children.Add(new TextBlock { Text = L(detail), Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade054"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
        var card = new Border { Child = stack, Width = 224, MinHeight = 94, Padding = new Thickness(13),
            Margin = new Thickness(0, 0, 10, 10), Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade057") };
        ThemeService.BindCorner(card, "ControlCornerRadius");
        target.Children.Add(card);
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static string F(string text, params object?[] args) => LocalizationService.Format(text, args);

    private void Render(WatchStatisticsSnapshot snapshot)
    {
        _snapshot = snapshot;
        MeasuredCards.Children.Clear(); CatalogueCards.Children.Clear();
        Card(MeasuredCards, "Temps réellement regardé", WatchStatisticsFormat.Duration(snapshot.TotalMilliseconds));
        Card(MeasuredCards, "Films terminés · mesurés", snapshot.MeasuredMoviesCompleted.ToString("N0"), "Films uniques dans la période");
        Card(MeasuredCards, "Épisodes terminés · mesurés", snapshot.MeasuredEpisodesCompleted.ToString("N0"), "Épisodes uniques dans la période");
        Card(MeasuredCards, "Visionnements complets", snapshot.CompletedViewings.ToString("N0"), F("Dont {0:N0} visionnements de films", snapshot.CompletedMovieViewings));
        Card(MeasuredCards, "Revisionnements", snapshot.Rewatches.ToString("N0"), "Nouveaux visionnements complets mesurés");
        Card(MeasuredCards, "Plus longue session", WatchStatisticsFormat.Duration(snapshot.LongestMilliseconds), "Interruption courte exclue du temps");
        AllTimeText.Text = F("Repères hors filtre : total {0} · cette année {1} · ce mois {2}",
            WatchStatisticsFormat.Duration(snapshot.AllTimeMilliseconds), WatchStatisticsFormat.Duration(snapshot.YearMilliseconds), WatchStatisticsFormat.Duration(snapshot.MonthMilliseconds));
        Card(CatalogueCards, "Films uniques terminés", snapshot.CompletedMovies.ToString("N0"), "État Vu actuel, y compris les anciens états");
        Card(CatalogueCards, "Épisodes uniques vus", snapshot.WatchedEpisodes.ToString("N0"), "Sans doubler les versions d’un épisode");
        Card(CatalogueCards, "Séries terminées", snapshot.CompletedSeries.ToString("N0"), "Tous les épisodes locaux connus sont vus");
        Card(CatalogueCards, "Médias commencés", snapshot.StartedMedia.ToString("N0"), "Films + épisodes, sans recompter leur série");
        Card(CatalogueCards, "Durée restante estimée", WatchStatisticsFormat.Duration(snapshot.RemainingMilliseconds),
            snapshot.UnknownDurations > 0 ? F("Partielle : {0} durées inconnues", snapshot.UnknownDurations) : "Contenus commencés, durées locales connues");
        if (snapshot.Libraries.FirstOrDefault() is { } library)
            Card(MeasuredCards, "Médiathèque la plus utilisée", library.Name, F("Temps regardé : {0}", library.Time));
        HistoryNotice.Text = (snapshot.FirstMeasuredDay.Length == 0
            ? L("Aucune durée mesurée disponible pour le moment. Les nouvelles lectures alimenteront cette page.")
            : F("Historique mesuré disponible depuis le {0}. Les durées antérieures inconnues ne sont pas inventées.", snapshot.FirstMeasuredDay)) +
            " " + L("Marquer manuellement Vu n’ajoute aucun temps ni revisionnement.") +
            (snapshot.IncompleteMetadata > 0 ? " " + F("{0} fiches locales absentes ou incomplètes : classements partiels.", snapshot.IncompleteMetadata) : "");
        ShowEvolution();
        SetRows("genres", snapshot.Genres);
        RenderActors(snapshot.Actors, snapshot.DistinctActors);
        SetRows("rewatches", snapshot.MostRewatched);
        SetRows("libraries", snapshot.Libraries);
        StatusText.Text = F("Calcul local : {0:g} · aucun service externe", snapshot.CalculatedUtc.ToLocalTime());
    }

    private void InitializeTables()
    {
        var evolution = new Grid();
        evolution.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        evolution.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var scale = new ComboBox { ItemsSource = new[] { "Jour", "Mois", "Année" }.Select(L).ToArray(), Width = 130,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(8),
            Style = (Style)FindResource("SecondaryDialogComboBox") };
        scale.SelectionChanged += (_, _) =>
        {
            if (scale.SelectedIndex < 0) return;
            _settings.EvolutionScale = ScaleIds[scale.SelectedIndex];
            ShowEvolution(); SavePreferences();
        };
        foreach (var scaleId in ScaleIds)
            CreateGrid("evolution." + scaleId, "Période", "Lectures complètes", true, false, evolution: true);
        Grid.SetRow(_evolutionContent, 1);
        evolution.Children.Add(scale); evolution.Children.Add(_evolutionContent);
        scale.SelectedIndex = Array.IndexOf(ScaleIds, _settings.EvolutionScale);
        DetailsTabs.Items.Add(new TabItem { Header = L("Évolution"), Tag = "evolution", Content = evolution });
        AddTab("genres", "Genres", "Genre", "Médias", showShare: true);
        AddTab("actors", "Acteurs", "Personne", "Médias vus", showShare: true);
        AddTab("rewatches", "Revus", "Média", "Revisionnements", showTime: false);
        AddTab("libraries", "Médiathèques", "Médiathèque", "Médias", showShare: true);
        DetailsTabs.SelectedItem = DetailsTabs.Items.Cast<TabItem>()
            .FirstOrDefault(tab => Equals(tab.Tag, _settings.SelectedTab)) ?? DetailsTabs.Items[0];
        DetailsTabs.SelectionChanged += (_, args) =>
        {
            if (!ReferenceEquals(args.Source, DetailsTabs) || DetailsTabs.SelectedItem is not TabItem tab) return;
            _settings.SelectedTab = (string)tab.Tag;
            ActivateStatisticsSearch(clearQuery: true);
            SavePreferences();
        };
        InitializeStatisticsSearch();
    }

    private DataGrid CreateGrid(string id, string title, string count, bool showTime, bool showShare, bool evolution = false)
    {
        var grid = new DataGrid { Tag = id, AutoGenerateColumns = false, IsReadOnly = true,
            CanUserAddRows = false, CanUserDeleteRows = false, EnableRowVirtualization = true,
            CanUserSortColumns = true, CanUserReorderColumns = true, CanUserResizeColumns = true,
            EnableColumnVirtualization = true,
            GridLinesVisibility = DataGridGridLinesVisibility.None, HeadersVisibility = DataGridHeadersVisibility.Column,
            BorderThickness = new Thickness(0), Margin = new Thickness(8), SelectionMode = DataGridSelectionMode.Single };
        grid.SetResourceReference(FrameworkElement.StyleProperty, "FuseStatisticsDataGrid");
        VirtualizingPanel.SetIsVirtualizing(grid, true);
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(grid, true);
        void Column(string key, string label, string display, string sort, DataGridLength width)
        {
            var column = new DataGridTextColumn { Header = L(label), Binding = new Binding(display) { Mode = BindingMode.OneWay },
                SortMemberPath = sort, Width = width, MinWidth = 60 };
            _columnIds[column] = key; grid.Columns.Add(column);
        }
        Column("name", title, nameof(StatisticsRow.Name), evolution ? nameof(StatisticsRow.PeriodStart) : nameof(StatisticsRow.Name),
            new DataGridLength(1, DataGridLengthUnitType.Star));
        if (showTime) Column("time", "Temps mesuré", nameof(StatisticsRow.Time), nameof(StatisticsRow.Milliseconds), 145);
        Column("count", count, nameof(StatisticsRow.CountText), nameof(StatisticsRow.Count), 130);
        if (showShare) Column("percentage", "Détail", nameof(StatisticsRow.Detail), nameof(StatisticsRow.Percentage), 260);
        if (evolution)
        {
            var template = new DataTemplate();
            var bar = new FrameworkElementFactory(typeof(ProgressBar));
            bar.SetBinding(ProgressBar.ValueProperty, new Binding(nameof(StatisticsRow.Milliseconds)) { Mode = BindingMode.OneWay });
            bar.SetValue(FrameworkElement.HeightProperty, 10d);
            bar.SetValue(FrameworkElement.MarginProperty, new Thickness(8));
            bar.SetResourceReference(FrameworkElement.StyleProperty, "FuseStatisticsBar");
            bar.SetBinding(ProgressBar.MaximumProperty, new Binding { Path = new PropertyPath("(0)", RelativeMaximumProperty),
                  RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(DataGrid), 1), Mode = BindingMode.OneWay });
            template.VisualTree = bar;
            var column = new DataGridTemplateColumn { Header = L("Temps relatif"), CellTemplate = template,
                SortMemberPath = nameof(StatisticsRow.Milliseconds), Width = 160, MinWidth = 60 };
            _columnIds[column] = "relative"; grid.Columns.Add(column);
        }
        _tables[id] = grid;
        if (!_settings.Tables.TryGetValue(id, out var preferences))
            _settings.Tables[id] = preferences = new StatisticsTableSettings
            { SortColumn = evolution ? "name" : showTime ? "time" : "count", Descending = true };
        if (!grid.Columns.Any(column => _columnIds[column] == preferences.SortColumn))
        {
            // An older width/order-only configuration keeps its layout and gains the existing default sort.
            preferences.SortColumn = evolution ? "name" : showTime ? "time" : "count";
            preferences.Descending = true;
        }
        RestoreLayout(grid, preferences);
        grid.Sorting += Grid_OnSorting;
        grid.ColumnReordered += (_, _) => { if (CaptureLayout(grid)) SavePreferences(); };
        foreach (var column in grid.Columns)
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn));
            if (descriptor is null) continue;
            EventHandler handler = (_, _) => { if (_ready && !_restoringLayout && CaptureLayout(grid)) SavePreferences(); };
            descriptor.AddValueChanged(column, handler); _widthObservers.Add((column, descriptor, handler));
        }
        WrapStatisticsSearchTable(id, grid);
        return grid;
    }

    private void AddTab(string id, string header, string title, string count,
        bool showTime = true, bool showShare = false) => DetailsTabs.Items.Add(new TabItem
    { Header = L(header), Tag = id, Content = StatisticsTableContent(id, title, count, showTime, showShare) });

    private void ShowEvolution()
    {
        var id = "evolution." + _settings.EvolutionScale;
        if (_snapshot is { } snapshot)
            SetRows(id, _settings.EvolutionScale switch { "day" => snapshot.Days, "year" => snapshot.Years, _ => snapshot.Months });
        _evolutionContent.Content = _searchTableHosts[id];
        if (_statisticsSearchReady && DetailsTabs.SelectedItem is TabItem { Tag: "evolution" })
            ActivateStatisticsSearch(clearQuery: false);
    }

    private void SetRows(string id, IReadOnlyList<StatisticsRow> rows)
    {
        if (id is "genres" or "actors" or "libraries")
            rows = rows.Select(row => row.Detail.Length == 0 ? row :
                row with { Detail = F("{0:0.#}% du temps", row.Percentage) }).ToArray();
        // Keep unchanged tables/cells (and their hover/focus) alive. Actor-only
        // changes never rebuild the genre/evolution/other table visuals.
        if (_renderedRows.TryGetValue(id, out var existing) && existing.SequenceEqual(rows)) return;
        _renderedRows[id] = rows;
        _statisticsSearch.PrepareRows(id, rows, LocalizationService.CurrentCulture);
        var grid = _tables[id];
        grid.SetValue(RelativeMaximumProperty, Math.Max(1, rows.Select(row => row.Milliseconds).DefaultIfEmpty().Max()));
        grid.ItemsSource = new ListCollectionView(rows.ToList())
        {
            Filter = item => item is StatisticsRow row && _statisticsSearch.Matches(id, row)
        };
        ApplySort(grid);
        UpdateStatisticsSearchEmptyState(id);
    }

    private void ApplySort(DataGrid grid)
    {
        var preferences = _settings.Tables[(string)grid.Tag];
        var column = grid.Columns.FirstOrDefault(column => _columnIds[column] == preferences.SortColumn) ?? grid.Columns[0];
        preferences.SortColumn = _columnIds[column];
        var direction = preferences.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var other in grid.Columns) other.SortDirection = ReferenceEquals(other, column) ? direction : null;
        if (grid.ItemsSource is ListCollectionView view)
            using (view.DeferRefresh())
            {
                view.CustomSort = null;
                view.SortDescriptions.Clear();
                if (Equals(grid.Tag, "actors") && _statisticsSearch.ActiveTable == "actors" && _statisticsSearch.HasQuery)
                    view.CustomSort = new StatisticsSearchRowComparer(_statisticsSearch, column.SortMemberPath,
                        preferences.Descending, view.Culture, _renderedRows["actors"]);
                else view.SortDescriptions.Add(new SortDescription(column.SortMemberPath, direction));
            }
    }

    private void Grid_OnSorting(object sender, DataGridSortingEventArgs args)
    {
        args.Handled = true;
        var grid = (DataGrid)sender;
        var preferences = _settings.Tables[(string)grid.Tag];
        var id = _columnIds[args.Column];
        preferences.Descending = preferences.SortColumn == id ? !preferences.Descending : false;
        preferences.SortColumn = id;
        ApplySort(grid); SavePreferences(); // local typed sort; no repository or scheduler work
    }

    private void RestoreLayout(DataGrid grid, StatisticsTableSettings preferences)
    {
        _restoringLayout = true;
        try
        {
            foreach (var column in grid.Columns)
                if (preferences.Columns.TryGetValue(_columnIds[column], out var saved))
                    column.Width = new DataGridLength(saved.Width, saved.WidthUnit switch
                    { "star" => DataGridLengthUnitType.Star, "auto" => DataGridLengthUnitType.Auto,
                      "cells" => DataGridLengthUnitType.SizeToCells, "header" => DataGridLengthUnitType.SizeToHeader,
                      _ => DataGridLengthUnitType.Pixel });
            var ordered = grid.Columns.OrderBy(column => preferences.Columns.TryGetValue(_columnIds[column], out var saved)
                ? saved.DisplayIndex : column.DisplayIndex).ToArray();
            for (var i = 0; i < ordered.Length; i++) ordered[i].DisplayIndex = i;
            ApplySort(grid);
        }
        finally { _restoringLayout = false; }
    }

    private bool CaptureLayout(DataGrid grid)
    {
        if (!_ready || _restoringLayout) return false;
        var preferences = _settings.Tables[(string)grid.Tag];
        var changed = false;
        foreach (var column in grid.Columns)
        {
            var id = _columnIds[column];
            var width = column.Width;
            var unit = width.UnitType switch { DataGridLengthUnitType.Star => "star", DataGridLengthUnitType.Auto => "auto",
                DataGridLengthUnitType.SizeToCells => "cells", DataGridLengthUnitType.SizeToHeader => "header", _ => "pixel" };
            if (preferences.Columns.TryGetValue(id, out var previous) && previous.Width == width.Value &&
                previous.WidthUnit == unit && previous.DisplayIndex == column.DisplayIndex) continue;
            preferences.Columns[id] = new StatisticsColumnSettings { Width = width.Value, WidthUnit = unit, DisplayIndex = column.DisplayIndex };
            changed = true;
        }
        return changed;
    }

    private void CaptureAllLayouts() { foreach (var grid in _tables.Values) CaptureLayout(grid); }
    private void SavePreferences()
    {
        if (!_ready || _closed) return;
        try { _saveSettings(_settings.ValidatedCopy()); }
        catch (Exception error) { UiPerformanceTrace.Event("STATISTICS_PREFERENCES_SAVE_FAILED", error.ToString()); }
    }

    private async void Period_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomPeriodPanel is not null)
            CustomPeriodPanel.Visibility = PeriodCombo.SelectedIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
        if (!_ready || PeriodCombo.SelectedIndex < 0) return;
        _settings.Period = PeriodIds[PeriodCombo.SelectedIndex];
        SavePreferences(); await RefreshAsync();
    }
    private void Date_OnChanged(object sender, RoutedEventArgs args)
    {
        if (!_ready) return;
        if (FromPicker.SelectedDate is not { } from || ThroughPicker.SelectedDate is not { } through || through < from) return;
        _settings.From = from.Date; _settings.Through = through.Date; SavePreferences();
    }
    private async void Apply_OnClick(object sender, RoutedEventArgs e)
    {
        // Commit both fields even if one is invalid so each has its own diagnostic.
        var fromValid = FromPicker.CommitText(); var throughValid = ThroughPicker.CommitText();
        if (!fromValid || !throughValid || Period() is null)
        { StatusText.Text = L("Choisissez une plage de dates valide (début avant la fin)."); return; }
        Date_OnChanged(sender, e); await RefreshAsync();
    }
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _statisticsSearchComposing) return;
        e.Handled = true;
        if (StatisticsSearchBox.IsKeyboardFocusWithin && StatisticsSearchBox.Text.Length > 0)
        { StatisticsSearchBox.Clear(); StatisticsSearchBox.Focus(); }
        else Close();
    }
}
