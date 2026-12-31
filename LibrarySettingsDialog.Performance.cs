using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private readonly DispatcherTimer _performanceTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private PerformanceSnapshot? _performanceSnapshot;
    private bool _performanceRefreshRunning, _performanceRefreshPending, _performanceVisible;
    private long _performanceRevision;
    private CancellationTokenSource? _performanceRead;
    private string? _performanceSnapshotPeriod, _performanceLastFailure;
    private bool _performanceInitialized;
    private TextBlock PerformanceSummaryText = null!, PerformanceQueueText = null!;
    private TextBlock PerformancePreferenceStatus = null!;
    private ComboBox PerformancePeriodComboBox = null!, PerformanceCategoryComboBox = null!;
    private TextBox PerformancePageFilterTextBox = null!;
    private CheckBox PerformanceAnomaliesOnlyCheckBox = null!;
    private ListBox PerformanceEventsList = null!;
    private Button CreateDiagnosticReportButton = null!;

    private void InitializePerformanceEditor()
    {
        var content = PerformanceDiagnosticsContent;
        var summary = new StackPanel();
        PerformanceSummaryText = new TextBlock { Text = LocalizationService.Get("Les mesures seront chargées à l’ouverture."), TextWrapping = TextWrapping.Wrap };
        PerformanceSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        PerformanceQueueText = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap, FontSize = 11.5 };
        PerformanceQueueText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        PerformancePreferenceStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        PerformancePreferenceStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(PerformancePreferenceStatus, AutomationLiveSetting.Polite);
        summary.Children.Add(PerformanceSummaryText); summary.Children.Add(PerformanceQueueText);
        summary.Children.Add(PerformancePreferenceStatus);
        content.Children.Add(new SettingItem { Title = "Résumé des mesures", IsStacked = true, Description = "Temps de réponse pour la période choisie et état actuel des tâches en arrière-plan.", Content = summary });
        ComboBox Combo(string title, string description, params (string Label, string Tag)[] choices)
        {
            var combo = new ComboBox { Style = (Style)FindResource("SettingsComboBox"), Width = 230, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var choice in choices) combo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Tag });
            combo.SelectedIndex = 0;
            content.Children.Add(new SettingItem { Title = title, Description = description, Content = combo });
            return combo;
        }
        PerformancePeriodComboBox = Combo("Période des mesures", "Choisit la période des événements de performance.", ("Dernière session", "Session"), ("24 heures", "Jour"), ("Semaine", "Semaine"));
        var (savedPeriod, readFailed) = PerformanceViewPreferences.Load();
        PerformancePeriodComboBox.SelectedItem = PerformancePeriodComboBox.Items.OfType<ComboBoxItem>()
            .First(item => string.Equals(item.Tag as string, savedPeriod, StringComparison.Ordinal));
        if (readFailed) ShowPerformancePreferenceStatus("La période enregistrée est illisible. La période par défaut est utilisée.");
        PerformanceCategoryComboBox = Combo("Catégorie des mesures", "Filtre les événements par famille de diagnostic.",
            ("Toutes les catégories", "Toutes"), ("Navigation", "Navigation"), ("Menus", "Menus"), ("SQL", "SQL"),
            ("Frames", "Frames"), ("Images", "Images"), ("Thread UI", "Thread UI"), ("Mémoire", "Mémoire"), ("Tâches", "Tâches"), ("Cartes", "Cartes"));
        PerformancePageFilterTextBox = new TextBox { Style = (Style)FindResource("FuseSettingsTextBox"), Width = 230, HorizontalAlignment = HorizontalAlignment.Left };
        content.Children.Add(new SettingItem { Title = "Page ou composant", Description = "Limite les événements aux pages ou composants contenant ce texte.", Content = PerformancePageFilterTextBox });
        PerformanceAnomaliesOnlyCheckBox = new CheckBox { Style = (Style)FindResource("FuseSettingsToggle") };
        content.Children.Add(new SettingItem { Title = "Afficher uniquement les anomalies", Description = "Masque les mesures qui ne présentent pas d’anomalie.", Content = PerformanceAnomaliesOnlyCheckBox });
        InitializePerformanceEvents(content);
        var actions = new WrapPanel();
        var refresh = new Button { Content = "Actualiser", Style = (Style)FindResource("FuseSettingsButton"), Margin = new Thickness(0, 0, 8, 0) };
        refresh.Click += PerformanceRefresh_OnClick;
        CreateDiagnosticReportButton = new Button { Content = "Créer un rapport de diagnostic", Style = (Style)FindResource("FuseSettingsButton") };
        CreateDiagnosticReportButton.Click += CreateDiagnosticReport_OnClick;
        actions.Children.Add(refresh); actions.Children.Add(CreateDiagnosticReportButton); content.Children.Add(actions);
        PerformancePeriodComboBox.SelectionChanged += PerformancePeriod_OnChanged;
        PerformanceCategoryComboBox.SelectionChanged += PerformanceFilter_OnChanged;
        PerformancePageFilterTextBox.TextChanged += PerformanceFilter_OnChanged;
        PerformanceAnomaliesOnlyCheckBox.Checked += PerformanceFilter_OnChanged;
        PerformanceAnomaliesOnlyCheckBox.Unchecked += PerformanceFilter_OnChanged;
        _performanceTimer.Tick += (_, _) => RequestPerformanceRefresh();
        _performanceInitialized = true;
        Loaded += (_, _) => UpdatePerformanceSectionVisibility();
        PerformanceDiagnosticsPanel.IsVisibleChanged += (_, _) => UpdatePerformanceSectionVisibility();
        StateChanged += (_, _) => UpdatePerformanceSectionVisibility();
        Closed += (_, _) =>
        {
            _performanceInitialized = false;
            _performanceVisible = false;
            _performanceRefreshPending = false;
            _performanceTimer.Stop();
            _performanceRead?.Cancel();
        };
    }

    private void UpdatePerformanceSectionVisibility()
    {
        var shouldRead = _performanceInitialized && IsLoaded && PerformanceDiagnosticsPanel.IsVisible &&
            WindowState != WindowState.Minimized;
        if (_performanceVisible == shouldRead) return;
        _performanceVisible = shouldRead;
        if (shouldRead)
        {
            _performanceTimer.Start();
            RequestPerformanceRefresh(supersede: true);
        }
        else
        {
            _performanceTimer.Stop();
            ++_performanceRevision;
            _performanceRefreshPending = false;
            _performanceRead?.Cancel();
        }
    }

    private string SelectedPerformancePeriod => (PerformancePeriodComboBox.SelectedItem as ComboBoxItem)?.Tag as string
        ?? PerformanceViewPreferences.DefaultPeriod;

    private void RequestPerformanceRefresh(bool supersede = false)
    {
        if (!_performanceVisible || !supersede && _performanceRefreshRunning) return;
        if (supersede)
        {
            ++_performanceRevision;
            _performanceRead?.Cancel();
            if (_performanceSnapshotPeriod != SelectedPerformancePeriod)
            {
                _performanceSnapshot = null;
                _performanceSnapshotPeriod = null;
                UpdatePerformanceEventRows([]);
                PerformanceSummaryText.Text = LocalizationService.Get("Chargement des mesures pour la période choisie…");
            }
        }
        _performanceRefreshPending = true;
        if (!_performanceRefreshRunning) _ = RefreshPerformanceAsync();
    }

    private async Task RefreshPerformanceAsync()
    {
        // The dispatcher owns requests and publication. One bounded reader
        // drains the latest request, even when the previous one was cancelled.
        _performanceRefreshRunning = true;
        try
        {
            while (_performanceVisible && _performanceRefreshPending)
            {
                _performanceRefreshPending = false;
                var revision = _performanceRevision;
                var period = SelectedPerformancePeriod;
                using var cancellation = new CancellationTokenSource();
                _performanceRead = cancellation;
                try
                {
                    var snapshot = await Task.Run(() =>
                    {
                        var queue = BackgroundTaskScheduler.Shared.GetSnapshot();
                        UiPerformanceTrace.Event("TASK_QUEUE_STATS",
                            $"active={queue.Active} pending={queue.PendingByPriority.Values.Sum()} " +
                            $"oldest_wait_ms={queue.OldestWaitMs:0} cancelled={queue.Cancelled} deduplicated={queue.Deduplicated}");
                        return PerformanceDiagnosticsService.Read(period, queue, cancellation.Token);
                    }, cancellation.Token);
                    if (!_performanceVisible || revision != _performanceRevision) continue;
                    _performanceSnapshot = snapshot;
                    _performanceSnapshotPeriod = period;
                    ShowPerformanceSummary(period, snapshot);
                    ApplyPerformanceFilter();
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (!_performanceVisible || revision != _performanceRevision) continue;
                    NotePerformanceReadFailure(period, error.GetType().Name);
                    PerformanceSummaryText.Text = LocalizationService.Get(_performanceSnapshot is null
                        ? "Lecture des mesures impossible. Cliquez sur Actualiser pour réessayer."
                        : "Actualisation impossible. Les dernières mesures affichées sont conservées.");
                    if (_performanceSnapshot is not null)
                        PerformanceSummaryText.Text += "\n" + FormatPerformanceSummary(_performanceSnapshot.Summary);
                }
                finally { _performanceRead = null; }
            }
        }
        finally { _performanceRefreshRunning = false; }
    }

    private void ShowPerformanceSummary(string period, PerformanceSnapshot snapshot)
    {
        var summary = snapshot.Summary.Samples == 0
            ? LocalizationService.Get(period == "Session" && !UiPerformanceTrace.IsEnabled
                ? "La collecte des mesures est désactivée pour cette session."
                : "Aucune mesure disponible pour la période choisie.")
            : FormatPerformanceSummary(snapshot.Summary);
        if (snapshot.FailedSources > 0)
        {
            NotePerformanceReadFailure(period, $"unreadable_sources={snapshot.FailedSources}");
            summary += "\n" + LocalizationService.Get("Certaines sources de mesures sont illisibles. Le résumé peut être partiel.");
        }
        else _performanceLastFailure = null;
        if (PerformanceSummaryText.Text != summary) PerformanceSummaryText.Text = summary;
        var queueText = LocalizationService.Format("Files : {0}",
            string.Join(" · ", snapshot.Queue.PendingByPriority.Select(item => $"{item.Key} {item.Value}"))) + "\n" +
            LocalizationService.Format(
            "Actives : {0}   •   Plus ancienne attente : {1:0} ms   •   Annulées : {2}   •   Dédupliquées : {3}",
            snapshot.Queue.Active, snapshot.Queue.OldestWaitMs, snapshot.Queue.Cancelled, snapshot.Queue.Deduplicated);
        if (PerformanceQueueText.Text != queueText) PerformanceQueueText.Text = queueText;
    }

    private static string FormatPerformanceSummary(PerformanceMeasurementSummary summary)
    {
        var navigation = summary.AverageNavigationMs is { } average && summary.SlowestNavigationMs is { } slowest
            ? LocalizationService.Format("Navigation moyenne : {0:0} ms   •   Plus lente : {1:0} ms", average, slowest)
            : LocalizationService.Get("Aucun temps de navigation disponible pour cette période.");
        return navigation + "\n" + LocalizationService.Format(
            "Menus lents : {0}   •   SQL lentes : {1}   •   Blocages UI : {2}   •   Frames lentes : {3}",
            summary.SlowMenus, summary.SlowSql, summary.UiBlocks, summary.SlowFrames);
    }

    private void NotePerformanceReadFailure(string period, string reason)
    {
        var key = $"period={period} reason={reason}";
        if (_performanceLastFailure == key) return;
        _performanceLastFailure = key;
        UiPerformanceTrace.Event("PERFORMANCE_SUMMARY_READ_FAILED", key);
    }

    private void ShowPerformancePreferenceStatus(string? message)
    {
        PerformancePreferenceStatus.Text = message is null ? string.Empty : LocalizationService.Get(message);
        PerformancePreferenceStatus.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyPerformanceFilter()
    {
        if (_performanceSnapshot is null || PerformanceEventsList is null)
            return;
        var category = (PerformanceCategoryComboBox.SelectedItem as ComboBoxItem)?.Tag
            as string ?? "Toutes";
        var anomaliesOnly = PerformanceAnomaliesOnlyCheckBox.IsChecked == true;
        var page = PerformancePageFilterTextBox.Text.Trim();
        UpdatePerformanceEventRows(_performanceSnapshot.Events
            .Where(item => (category == "Toutes" || item.Category == category) &&
                (!anomaliesOnly || item.Anomaly) &&
                (page.Length == 0 || item.Details.Contains(page,
                    StringComparison.CurrentCultureIgnoreCase) ||
                    item.Name.Contains(page, StringComparison.CurrentCultureIgnoreCase)))
            .Take(250).ToArray());
    }

    private void PerformancePeriod_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_performanceInitialized || PerformancePeriodComboBox.SelectedItem is not ComboBoxItem) return;
        var period = SelectedPerformancePeriod;
        UiPerformanceTrace.Event("PERFORMANCE_PERIOD_CHANGED", $"period={period}");
        ShowPerformancePreferenceStatus(PerformanceViewPreferences.Save(period) ? null
            : "La période s’applique maintenant, mais n’a pas pu être enregistrée.");
        RequestPerformanceRefresh(supersede: true);
    }

    private void PerformanceFilter_OnChanged(object sender, RoutedEventArgs e) =>
        ApplyPerformanceFilter();

    private void PerformanceRefresh_OnClick(object sender, RoutedEventArgs e) =>
        RequestPerformanceRefresh(supersede: true);

    private async void CreateDiagnosticReport_OnClick(object sender, RoutedEventArgs e)
    {
        var preview = LocalizationService.Get("Le rapport inclura les événements de performance, un résumé des logs, l’état des files, de SQL et du Centre de santé. Les chemins complets, noms de médias, secrets, paramètres bruts et fichiers vidéo seront exclus. Continuer ?");
        var confirmation = new DiagnosticReportDialog(preview);
        if (SecondaryWindowService.ShowDialog(confirmation, this) != true || !confirmation.Confirmed)
            return;
        var save = new SaveFileDialog
        {
            Title = LocalizationService.Get("Créer un rapport de diagnostic Fuze"),
            FileName = LocalizationService.Get("Rapport de diagnostic Fuze.zip"),
            Filter = LocalizationService.Get("Archive ZIP (*.zip)|*.zip"),
            DefaultExt = ".zip",
            AddExtension = true
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(save, this) != true) return;
        CreateDiagnosticReportButton.IsEnabled = false;
        try
        {
            var snapshot = _performanceSnapshot ?? await Task.Run(() =>
                PerformanceDiagnosticsService.Read("Jour",
                    BackgroundTaskScheduler.Shared.GetSnapshot()));
            await Task.Run(() => PerformanceDiagnosticsService.CreateReport(save.FileName,
                snapshot));
            FuzeMessageBox.Show(this, LocalizationService.Format("Rapport créé : {0}", save.FileName),
                "Rapport de diagnostic Fuze", MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, LocalizationService.Format("Impossible de créer le rapport : {0}", error.Message),
                "Rapport de diagnostic Fuze", MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally { CreateDiagnosticReportButton.IsEnabled = true; }
    }
}
