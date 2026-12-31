using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using System.ComponentModel;
using System.Globalization;
using System.Collections.ObjectModel;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class HealthCenterDialog : Window
{
    private readonly FuzeHealthCenterService _service;
    private readonly Func<MediaLibraryData[]> _libraries;
    private readonly Func<bool> _playlistsHidden;
    private readonly Func<FuzeHealthIssue, Task<bool>> _repair;
    private readonly Func<FuzeHealthIssue, Task> _association;
    private readonly Action<string?, Action> _openDuplicates;
    private readonly Func<FuzeHealthIssue[], Task<bool>> _deleteFiles;
    private readonly Func<FuzeHealthIssue[], Task<bool>> _removeEntries;
    private readonly Func<FuzeHealthIssue[], Task<bool>> _removeMetadata;
    private readonly Func<FuzeHealthIssue, string, Task<bool>> _relocateFile;
    private FuzeHealthScanResult? _result;
    private readonly ObservableCollection<FuzeHealthIssue> _visibleIssues = [];
    private FuzeHealthIssue[] _filteredIssues = [];
    private int _visibleLimit = 200;
    private int _taskUpdateQueued;
    private bool _closed;
    private bool _updatingResults;
    private bool _updatingFilters;
    private bool _actionInProgress;
    private string _sortProperty = "";
    private ListSortDirection _sortDirection;
    private int _refreshGeneration;
    private readonly Dictionary<string, double> _measuredWidths = new(StringComparer.Ordinal);
    private double _measuredDpi;

    internal HealthCenterDialog(FuzeHealthCenterService service,
        Func<MediaLibraryData[]> libraries,
        Func<bool> playlistsHidden,
        Func<FuzeHealthIssue, Task<bool>> repair,
        Func<FuzeHealthIssue, Task> association,
        Action<string?, Action> openDuplicates,
        Func<FuzeHealthIssue[], Task<bool>> deleteFiles,
        Func<FuzeHealthIssue[], Task<bool>> removeEntries,
        Func<FuzeHealthIssue, string, Task<bool>> relocateFile,
        Func<FuzeHealthIssue[], Task<bool>> removeMetadata)
    {
        _service = service;
        _playlistsHidden = playlistsHidden;
        _libraries = libraries;
        _repair = repair;
        _association = association;
        _openDuplicates = openDuplicates;
        _deleteFiles = deleteFiles;
        _removeEntries = removeEntries;
        _relocateFile = relocateFile;
        _removeMetadata = removeMetadata;
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);
        IssueList.ItemsSource = _visibleIssues;
        ProblemComboBox.Items.Add(new ComboBoxItem { Content = L("Tous les problèmes") });
        ProblemComboBox.SelectedIndex = 0;
        CategoryComboBox.Items.Add(new ComboBoxItem
        {
            Content = L("Tous"),
            Tag = null
        });
        foreach (var category in Enum.GetValues<FuzeHealthCategory>())
            CategoryComboBox.Items.Add(new ComboBoxItem
            {
                Content = CategoryLabel(category),
                Tag = category
            });
        CategoryComboBox.SelectedIndex = 0;
        _service.SetCompletenessLibraries(_libraries());
        _result = _service.LoadLastScan();
        Refresh();
        // Opening this window is presentation only. An analysis belongs to the
        // scheduler and continues even when the user closes or hides this view.
        _service.Scheduler.TasksChanged += AnalysisTasks_OnChanged;
        _service.ScanCompleted += Analysis_OnCompleted;
        UpdateAnalysisControls();
        Closed += (_, _) =>
        {
            _closed = true;
            _service.Scheduler.TasksChanged -= AnalysisTasks_OnChanged;
            _service.ScanCompleted -= Analysis_OnCompleted;
        };
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static string F(string text, params object?[] args) => LocalizationService.Format(text, args);

    private void AnalysisTasks_OnChanged()
    {
        if (_closed || Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _taskUpdateQueued, 1) != 0) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _taskUpdateQueued, 0);
            if (!_closed) UpdateAnalysisControls();
        }));
    }

    private void Analysis_OnCompleted(FuzeHealthScanResult result)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_closed) return;
            _result = _service.LatestScan ?? result;
            Refresh();
            UpdateAnalysisControls();
        }));
    }

    private BackgroundTaskView? CurrentControllableAnalysis() => _service.GetAnalyses()
        .Where(task => task.IsOperational && (task.CanPause || task.CanResume))
        .OrderBy(task => task.CanPause ? 0 : 1).ThenBy(task => task.QueuedUtc).FirstOrDefault();

    private void UpdateAnalysisControls()
    {
        var tasks = _service.GetAnalyses();
        var quick = tasks.FirstOrDefault(task => task.Kind == "health.scan.quick" && task.IsOperational);
        var deep = tasks.FirstOrDefault(task => task.Kind == "health.scan.deep" && task.IsOperational);
        // A deep scan already covers the quick rules; don't expose an extra
        // duplicate launch action beside Stop + Pause/Resume.
        QuickScanButton.Visibility = quick is null && deep is null ? Visibility.Visible : Visibility.Collapsed;
        QuickScanButton.IsEnabled = !_actionInProgress;
        DeepScanButton.Content = L(deep is null ? "Analyse approfondie" : "Arrêter");
        DeepScanButton.IsEnabled = !_actionInProgress && (deep is null || deep.CanCancel);
        var controlled = CurrentControllableAnalysis();
        TaskControlButton.Visibility = controlled is null ? Visibility.Collapsed : Visibility.Visible;
        TaskControlButton.Content = L(controlled?.CanPause == true ? "Pause" : "Reprendre");
        TaskControlButton.IsEnabled = !_actionInProgress;

        var current = tasks.Where(task => task.IsOperational)
            .OrderBy(task => task.Category).ThenBy(task => task.QueuedUtc).FirstOrDefault()
            ?? tasks.MaxBy(task => task.FinishedUtc ?? task.QueuedUtc);
        if (current is null)
        {
            ProgressText.Text = _result is null
                ? L("Aucune analyse disponible. Vous pouvez en demander une ci-dessous.")
                : F("Dernière analyse enregistrée le {0:g}.", _result.ScannedUtc.ToLocalTime());
            return;
        }
        ProgressText.Text = $"{BackgroundTaskDisplay.Name(current)} — {BackgroundTaskDisplay.State(current)}" +
            (current.Stage.Length == 0 ? "" : $" · {BackgroundTaskDisplay.Stage(current)}") +
            (current.Total is > 0 ? $" · {current.Completed ?? 0:N0} / {current.Total:N0}" : "") +
            (current.WaitReason.Length == 0 ? "" : $" · {L(current.WaitReason)}") +
            (current.Category != BackgroundTaskCategory.Error || current.Error.Length == 0 ? "" : $" · {current.Error}");
    }

    private void RequestScan(bool deep)
    {
        if (_closed || _actionInProgress) return;
        try
        {
            _service.RequestAnalysis(_libraries(), _playlistsHidden(), deep);
            UpdateAnalysisControls();
        }
        catch (Exception error)
        {
            ProgressText.Text = F("Analyse impossible : {0}", error.Message);
            UiPerformanceTrace.Event("HEALTH_SCAN_REQUEST_FAILED", error.ToString());
        }
    }

    private void Refresh()
    {
        if (IssueList is null || IssueDetailsText is null || TechnicalDetailsText is null) return;
        if (_result is null)
        {
            SummaryText.Text = L("Aucune analyse terminée.");
            _visibleIssues.Clear();
            _filteredIssues = [];
            SynchronizeAllButton.Visibility = Visibility.Collapsed;
            VisibleCountText.Text = string.Empty;
            ShowMoreButton.Visibility = Visibility.Collapsed;
            UpdateSelection();
            return;
        }
        SummaryText.Text = F("{0:N0} critiques  ·  {1:N0} avertissements  ·  {2:N0} informations  ·  {3:N0} réparations ciblées disponibles",
            _result.CriticalCount, _result.WarningCount, _result.InformationCount, _result.AutomaticRepairCount);
        var category = (CategoryComboBox.SelectedItem as ComboBoxItem)?.Tag
            is FuzeHealthCategory selected ? selected : (FuzeHealthCategory?)null;
        var showIgnored = ShowIgnoredCheckBox.IsChecked == true;
        var available = _result.Issues.Where(issue =>
                (!category.HasValue || issue.Category == category) &&
                (showIgnored || !_service.IsIgnored(issue)))
            .ToArray();
        var problem = (ProblemComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        _updatingFilters = true;
        try
        {
            ProblemComboBox.Items.Clear();
            ProblemComboBox.Items.Add(new ComboBoxItem { Content = L("Tous les problèmes") });
            // Retain the user's active problem filter even if the last issue
            // was resolved while the duplicate assistant was open. Zero
            // results is not a reason to silently switch back to "Tous".
            foreach (var label in available.Select(issue => issue.ProblemLabel)
                         .Concat(problem is null ? [] : new[] { problem })
                         .Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase))
                ProblemComboBox.Items.Add(new ComboBoxItem { Content = L(label), Tag = label });
            ProblemComboBox.SelectedItem = ProblemComboBox.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, problem)) ?? ProblemComboBox.Items[0];
            problem = (ProblemComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        }
        finally { _updatingFilters = false; }
        var filtered = available.Where(issue => problem is null || issue.ProblemLabel == problem)
            .OrderBy(issue => issue.Severity)
            .ThenBy(issue => issue.Category)
            .ThenBy(issue => issue.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        if (_sortProperty.Length > 0)
        {
            string Key(FuzeHealthIssue issue) => _sortProperty switch
            {
                "CategoryLabel" => issue.CategoryLabel,
                "ProblemLabel" => issue.ProblemLabel,
                "DisplayEntity" => issue.DisplayEntity,
                _ => issue.Path
            };
            filtered = (_sortDirection == ListSortDirection.Ascending
                ? filtered.OrderBy(Key, StringComparer.CurrentCultureIgnoreCase)
                : filtered.OrderByDescending(Key, StringComparer.CurrentCultureIgnoreCase)).ToArray();
        }
        var selectedIds = Selection().Select(issue => issue.Id).ToHashSet(StringComparer.Ordinal);
        _filteredIssues = filtered;
        var syncCount = FuzeHealthCenterService.SynchronizationTargetCount(filtered);
        SynchronizeAllButton.Visibility = syncCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        SynchronizeAllButton.Content = F("Tout synchroniser ({0:N0})", syncCount);
        SynchronizeAllButton.IsEnabled = !_actionInProgress;
        var scroll = FindScroll(IssueList);
        var vertical = scroll?.VerticalOffset ?? 0;
        var horizontal = scroll?.HorizontalOffset ?? 0;
        var generation = ++_refreshGeneration;
        var page = filtered.Take(_visibleLimit).ToArray();
        _updatingResults = true;
        try
        {
            // Keep the same collection and unaffected rows during a targeted
            // sync. A resolved finding is removed; only changed/new rows bind.
            var ids = page.Select(issue => issue.Id).ToHashSet(StringComparer.Ordinal);
            for (var index = _visibleIssues.Count - 1; index >= 0; index--)
                if (!ids.Contains(_visibleIssues[index].Id)) _visibleIssues.RemoveAt(index);
            for (var index = 0; index < page.Length; index++)
            {
                var existing = -1;
                for (var search = index; search < _visibleIssues.Count; search++)
                    if (_visibleIssues[search].Id == page[index].Id) { existing = search; break; }
                if (existing < 0) _visibleIssues.Insert(index, page[index]);
                else
                {
                    if (existing != index) _visibleIssues.Move(existing, index);
                    if (!Equals(_visibleIssues[index], page[index])) _visibleIssues[index] = page[index];
                }
            }
            // Explicit widths are measured from the entire loaded page, never
            // from realized rows. Virtualization cannot change the extent.
            SetColumnWidths(page);
            foreach (var column in IssueList.Columns)
                column.SortDirection = column.SortMemberPath == _sortProperty ? _sortDirection : null;
            foreach (var issue in page.Where(issue => selectedIds.Contains(issue.Id)))
                if (!IssueList.SelectedItems.Contains(issue)) IssueList.SelectedItems.Add(issue);
        }
        finally { _updatingResults = false; }
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || generation != _refreshGeneration) return;
            var current = FindScroll(IssueList);
            current?.ScrollToVerticalOffset(vertical);
            current?.ScrollToHorizontalOffset(horizontal);
        }));
        VisibleCountText.Text = F("{0:N0} sur {1:N0} résultat(s) affiché(s)",
            Math.Min(_visibleLimit, filtered.Length), filtered.Length);
        var hiddenBlockers = _result.Issues.Count(value => value.Rule == "local-data-completeness") -
            filtered.Count(value => value.Rule == "local-data-completeness");
        if (hiddenBlockers > 0) VisibleCountText.Text += " · " + F("{0:N0} cause(s) d’incomplétude hors des filtres actifs", hiddenBlockers);
        ShowMoreButton.Visibility = filtered.Length > _visibleLimit
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_updatingResults) return;
        var selected = Selection();
        var issue = selected.Length == 1 ? selected[0] : null;
        StartupDiagnosticButton.Visibility = issue?.Rule == "startup-recovery" ? Visibility.Visible : Visibility.Collapsed;
        RelocateButton.Visibility = selected.Length > 0 && selected.All(FuzeHealthCenterService.IsRelocationIssue) ? Visibility.Visible : Visibility.Collapsed;
        CompareRelocationButton.Visibility = issue?.RelocationCandidates is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        DeletedFileButton.Visibility = selected.Length > 0 && selected.All(FuzeHealthCenterService.IsMissingFileIssue) ? Visibility.Visible : Visibility.Collapsed;
        DeletedFileButton.Content = selected.Length > 1 ? F("Fichiers supprimés ({0})", selected.Length) : L("Fichier supprimé");
        RemoveEntryButton.Visibility = selected.Length > 0 && selected.All(FuzeHealthCenterService.IsObsoleteFileEntryIssue) ? Visibility.Visible : Visibility.Collapsed;
        RemoveEntryButton.Content = selected.Length > 1 ? F("Supprimer les entrées ({0})", selected.Length) : L("Supprimer l’entrée");
        RemoveMetadataButton.Visibility = selected.Length > 0 && selected.All(FuzeHealthCenterService.CanRemoveMetadata) &&
            !selected.All(FuzeHealthCenterService.IsObsoleteFileEntryIssue) ? Visibility.Visible : Visibility.Collapsed;
        RemoveMetadataButton.Content = selected.Length > 1 ? F("Supprimer les métadonnées ({0})", selected.Length) : L("Supprimer les métadonnées");
        RemoveMetadataButton.IsEnabled = !_actionInProgress;
        RelocateButton.IsEnabled = CompareRelocationButton.IsEnabled = DeletedFileButton.IsEnabled = RemoveEntryButton.IsEnabled = !_actionInProgress;
        RepairButton.Visibility = selected.Length > 0 && selected.All(CanRepair)
            ? Visibility.Visible : Visibility.Collapsed;
        RepairButton.Content = selected.Length > 1 ? F("Réparer la sélection ({0})", selected.Length) : L("Réparer");
        AssociationButton.Visibility = issue is not null &&
            issue.Category == FuzeHealthCategory.Associations &&
            issue.Rule != "duplicate-group" &&
            !string.IsNullOrWhiteSpace(issue.Path)
            ? Visibility.Visible : Visibility.Collapsed;
        DuplicateButton.Visibility = issue?.Rule == "duplicate-group"
            ? Visibility.Visible : Visibility.Collapsed;
        var canSync = selected.Length > 0 && selected.All(FuzeHealthCenterService.CanSynchronize);
        SynchronizeActorButton.Visibility = canSync
            ? Visibility.Visible : Visibility.Collapsed;
        SynchronizeActorButton.Content = selected.Length == 1 && issue?.Rule == "local-data-completeness" &&
            issue.LocalDataTargets is not { Count: > 0 } ? LocalizationService.GetKey("Settings.Health.Recheck") :
            selected.Length == 1 && issue?.PersonId is > 0
            ? LocalizationService.GetKey("Settings.Health.SyncRecord") : LocalizationService.GetKey("Settings.Health.Sync");
        SynchronizeActorButton.IsEnabled = !_actionInProgress;
        IgnoreButton.IsEnabled = selected.Length > 0 && !_actionInProgress &&
            selected.All(value => value.Rule != "local-data-completeness");
        IgnoreButton.Content = selected.Length > 0 && selected.All(_service.IsIgnored)
            ? LocalizationService.GetKey("Settings.Health.StopIgnoring")
            : LocalizationService.GetKey("Common.Ignore");
        IssueDetailsText.Text = selected.Length == 0
            ? L("Sélectionnez un problème pour voir les détails.")
            : (selected.Length > 1 ? F("{0:N0} problèmes sélectionnés", selected.Length) + "\n\n" : "") +
              string.Join("\n\n────────\n\n", selected.Select(value =>
                  $"{SeverityLabel(value.Severity)} · {value.DisplayCategoryLabel}\n" +
                  F("Problème : {0}", value.DisplayProblemLabel) + "\n" +
                  (value.VerifiedUtc == default ? "" : F("Dernière vérification : {0:g}", value.VerifiedUtc.ToLocalTime()) + "\n") +
                  (value.LibraryNames is { Count: > 0 } ? F("Médiathèque(s) : {0}", string.Join(", ", value.LibraryNames)) + "\n" :
                      value.Rule == "library-reference-orphan" ? L("Médiathèque : aucune médiathèque actuelle") + "\n" : "") +
                  (value.Association.Length == 0 ? "" : L("Association :") + "\n" +
                      FuzeHealthCenterService.DisplayAssociation(value) + "\n") +
                  (value.ActorName.Length == 0 ? "" : F("Acteur concerné : {0}", value.ActorName) + "\n") +
                  (value.CacheState.Length == 0 ? "" : F("État local : {0}", L(value.CacheState)) + "\n") +
                  (value.MissingData is { Count: > 0 } ? F("Données manquantes : {0}", string.Join(", ", value.MissingData.Select(L))) + "\n" : "") +
                  $"\n{value.Details}" +
                  (value.Path.Length == 0 ? "" : "\n" + F("Chemin : {0}", value.Path)) +
                  (value.ProposedPath.Length == 0 ? "" : "\n" + F("Chemin proposé : {0}", value.ProposedPath))));
        TechnicalDetailsText.Text = string.Join("\n\n", selected.Select(value =>
            string.Join("\n", value.DisplayEntity,
                LocalizationService.FormatKey("Settings.Health.EntityIdLine", value.EntityId),
                LocalizationService.FormatKey("Settings.Health.PlaylistIdLine", value.PlaylistId),
                LocalizationService.FormatKey("Settings.Health.PreviousMediaIdLine", value.ReferenceMediaId),
                LocalizationService.FormatKey("Settings.Health.RuleLine", value.Rule),
                LocalizationService.FormatKey("Settings.Health.SignatureLine", value.Id),
                value.TechnicalDetails)));
    }

    private FuzeHealthIssue[] Selection() => IssueList.SelectedItems.OfType<FuzeHealthIssue>().ToArray();

    private void StartupDiagnostic_OnClick(object sender, RoutedEventArgs e)
    {
        if (Selection() is not [var issue] || issue.Rule != "startup-recovery") return;
        try
        {
            if (!StartupDiagnosticStore.IsReportPath(issue.Path) || !System.IO.File.Exists(issue.Path))
            { IssueDetailsText.Text += "\n" + LocalizationService.GetKey("Settings.Health.DiagnosticExpired"); return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(issue.Path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is System.IO.IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { IssueDetailsText.Text += "\n" + LocalizationService.FormatKey("Settings.Health.DiagnosticOpenFailed", error.Message); }
    }
    private static bool CanRepair(FuzeHealthIssue issue) => issue.RepairKind is
        "sql-index" or "playlist-path" or "playlist-relation";
    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }
    private void SetColumnWidths(FuzeHealthIssue[] page)
    {
        var dpi = VisualTreeHelper.GetDpi(IssueList).PixelsPerDip;
        if (_measuredDpi != dpi || _measuredWidths.Count > 10000) _measuredWidths.Clear();
        _measuredDpi = dpi;
        var typeface = new Typeface(IssueList.FontFamily, IssueList.FontStyle, IssueList.FontWeight, IssueList.FontStretch);
        double Measure(string text)
        {
            if (!_measuredWidths.TryGetValue(text, out var width))
                _measuredWidths[text] = width = new FormattedText(text, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, IssueList.FontSize, IssueList.Foreground, dpi).WidthIncludingTrailingWhitespace;
            return width;
        }
        foreach (var column in IssueList.Columns)
        {
            IEnumerable<string> values = column.SortMemberPath switch
            {
                "CategoryLabel" => page.Select(issue => issue.CategoryLabel),
                "ProblemLabel" => page.Select(issue => issue.ProblemLabel),
                "DisplayEntity" => page.Select(issue => issue.DisplayEntity),
                _ => page.Select(issue => issue.Path)
            };
            column.Width = Math.Clamp(values.Append(column.Header.ToString() ?? "")
                .Distinct().Select(Measure).DefaultIfEmpty(80).Max() + 28, 90, 900);
        }
    }

    private void IssueList_OnSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        _sortProperty = e.Column.SortMemberPath;
        _sortDirection = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        Refresh();
    }
    private void SelectAll_OnClick(object sender, RoutedEventArgs e) => IssueList.SelectAll();
    private void DeselectAll_OnClick(object sender, RoutedEventArgs e) => IssueList.UnselectAll();

    private static string CategoryLabel(FuzeHealthCategory category) => L(FuzeHealthIssue.LabelForCategory(category));

    private static string SeverityLabel(FuzeHealthSeverity severity) => L(severity switch
    {
        FuzeHealthSeverity.Critical => "Critique",
        FuzeHealthSeverity.Warning => "Avertissement",
        _ => "Information"
    });

    private void QuickScan_OnClick(object sender, RoutedEventArgs e) =>
        RequestScan(deep: false);
    private void Relocate_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actionInProgress) return;
        _service.RequestRelocationSearch(_libraries(), _playlistsHidden());
        ProgressText.Text = L("Recherche approfondie et réconciliation dans les médiathèques concernées — tâche en arrière-plan.");
        UpdateAnalysisControls();
    }
    private async void DeletedFile_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        if (_actionInProgress || selected.Length == 0 || !selected.All(FuzeHealthCenterService.IsMissingFileIssue)) return;
        await RunFileActionAsync(() => _deleteFiles(selected));
    }
    private async void RemoveEntry_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        if (_actionInProgress || selected.Length == 0 || !selected.All(FuzeHealthCenterService.IsObsoleteFileEntryIssue)) return;
        await RunFileActionAsync(() => _removeEntries(selected));
    }
    private async void RemoveMetadata_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        if (_actionInProgress || selected.Length == 0 || !selected.All(FuzeHealthCenterService.CanRemoveMetadata)) return;
        await RunFileActionAsync(() => _removeMetadata(selected));
    }
    private async void CompareRelocation_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actionInProgress || Selection() is not [var issue] || issue.RelocationCandidates is not { Count: > 0 }) return;
        var compare = new FileRelocationDialog(issue);
        if (SecondaryWindowService.ShowDialog(compare, this) != true || compare.SelectedCandidate is not { } candidate) return;
        await RunFileActionAsync(() => _relocateFile(issue, candidate.Path));
    }
    private async Task RunFileActionAsync(Func<Task<bool>> action)
    {
        _actionInProgress = true; IssueList.IsEnabled = false; UpdateSelection();
        try
        {
            if (await action()) { _result = _service.LatestScan; Refresh(); }
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_FILE_ACTION_FAILED", error.ToString());
            FuzeMessageBox.Show(this, error.Message, "Catalogue inchangé", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _actionInProgress = false; IssueList.IsEnabled = true; UpdateSelection(); }
    }
    private async void SynchronizeActor_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        if (_actionInProgress || selected.Length == 0 || !selected.All(FuzeHealthCenterService.CanSynchronize)) return;
        try
        {
            _actionInProgress = true;
            UpdateSelection();
            await _service.SynchronizeSelectionAsync(selected, _libraries());
            if (_closed) return;
            ProgressText.Text = L("Synchronisation ciblée demandée — suivi disponible dans Tâches en arrière-plan.");
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_BULK_SYNC_REQUEST_FAILED", error.ToString());
            if (!_closed) FuzeMessageBox.Show(this, error.Message, "Synchronisation des fiches", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _actionInProgress = false; if (!_closed) UpdateSelection(); }
    }

    private async void SynchronizeAll_OnClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _actionInProgress) return;
        // The complete filtered result, deliberately independent of paging,
        // realization and selection. Capture it before workers update the view.
        var targets = _filteredIssues.Where(FuzeHealthCenterService.CanSynchronize).ToArray();
        if (targets.Length == 0) return;
        try
        {
            _actionInProgress = true;
            UpdateSelection();
            await _service.SynchronizeSelectionAsync(targets, _libraries(), wholeView: true);
            if (_closed) return;
            ProgressText.Text = L("Synchronisation de tous les résultats compatibles demandée — suivi dans Tâches en arrière-plan.");
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_BULK_SYNC_REQUEST_FAILED", error.ToString());
            if (!_closed) FuzeMessageBox.Show(this, error.Message, "Synchronisation impossible", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _actionInProgress = false; if (!_closed) UpdateSelection(); }
    }
    private void DeepScan_OnClick(object sender, RoutedEventArgs e)
    {
        var active = _service.GetAnalyses().FirstOrDefault(task => task.Kind == "health.scan.deep" && task.IsOperational);
        if (active is null) RequestScan(deep: true);
        else if (active.CanCancel) _service.Scheduler.RequestTaskCancel(active.Id);
        UpdateAnalysisControls();
    }
    private void TaskControl_OnClick(object sender, RoutedEventArgs e)
    {
        var task = CurrentControllableAnalysis();
        if (task?.CanPause == true) _service.Scheduler.RequestTaskPause(task.Id);
        else if (task?.CanResume == true) _service.Scheduler.RequestTaskResume(task.Id);
        UpdateAnalysisControls();
    }
    private void Filter_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingFilters) return;
        if (ReferenceEquals(sender, CategoryComboBox) && ProblemComboBox is not null)
        {
            _updatingFilters = true;
            try { ProblemComboBox.SelectedIndex = 0; }
            finally { _updatingFilters = false; }
        }
        _visibleLimit = 200;
        Refresh();
    }
    private void IssueList_OnSelectionChanged(object sender,
        SelectionChangedEventArgs e) => UpdateSelection();
    private void ShowMore_OnClick(object sender, RoutedEventArgs e)
    {
        _visibleLimit += 200;
        Refresh();
    }
    private void Ignore_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        if (selected.Length == 0 || _actionInProgress) return;
        try
        {
            var ignore = !selected.All(_service.IsIgnored);
            _service.SetIgnored(selected, ignore);
            Refresh();
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, error.Message, "Centre de santé",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Repair_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        if (_actionInProgress || selected.Length == 0 || !selected.All(CanRepair)) return;
        var backupNotice = LocalizationService.GetKey("Settings.Health.RepairPreview.Backup");
        var description = string.Join("\n\n────────\n\n", selected.Select(issue =>
        {
            if (issue.RepairKind == "sql-index")
                return LocalizationService.FormatKey("Settings.Health.RepairPreview.Index", issue.ProposedPath) +
                    "\n\n" + backupNotice;
            var lines = new List<string>
            {
                issue.DisplayEntity,
                LocalizationService.GetKey("Settings.Health.RepairPreview.Relation"),
                "",
                LocalizationService.FormatKey("Settings.Health.RepairPreview.Kept", issue.EntityId)
            };
            if (issue.RepairKind == "playlist-relation" && issue.ReferenceMediaId != issue.EntityId)
                lines.Add(LocalizationService.FormatKey("Settings.Health.RepairPreview.Identity",
                    issue.ReferenceMediaId.Length == 0 ? LocalizationService.GetKey("Common.Unknown") : issue.ReferenceMediaId,
                    issue.EntityId));
            lines.Add(LocalizationService.FormatKey("Settings.Health.RepairPreview.OldPath", issue.Path));
            lines.Add(LocalizationService.FormatKey("Settings.Health.RepairPreview.NewPath", issue.ProposedPath));
            lines.Add("");
            lines.Add(backupNotice);
            return string.Join("\n", lines);
        }));
        var preview = new ConfirmCloseDialog(LocalizationService.GetKey("Settings.Health.RepairPreview.Title"),
            LocalizationService.FormatKey("Settings.Health.RepairPreview.Count", selected.Length), description,
            "Réparer", destructive: true,
            expandForLongDescription: true);
        UiPerformanceTrace.Event("HEALTH_REPAIR_PREVIEW",
            $"count={selected.Length} ids={string.Join(',', selected.Select(issue => issue.Id))}");
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(preview, this) != true || !preview.Confirmed) return;
        RepairButton.IsEnabled = false;
        _actionInProgress = true;
        UpdateAnalysisControls();
        IssueList.IsEnabled = false;
        try
        {
            foreach (var issue in selected)
            {
                if (!await _repair(issue)) break;
                _service.RecordResolvedIssue(issue);
            }
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_REPAIR_FAILED", error.ToString());
            FuzeMessageBox.Show(this, error.Message, "Réparation impossible",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _actionInProgress = false;
            RepairButton.IsEnabled = true;
            IssueList.IsEnabled = true;
            _result = _service.LatestScan;
            Refresh();
            _service.RequestAnalysis(_libraries(), _playlistsHidden(), deep: false, userRequested: false);
        }
    }

    private async void Association_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actionInProgress || Selection().Length != 1 || IssueList.SelectedItem is not FuzeHealthIssue issue) return;
        Close();
        try { await _association(issue); }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_ASSOCIATION_OPEN_FAILED",
                error.ToString());
        }
    }

    private void Duplicate_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actionInProgress || Selection().Length != 1 || IssueList.SelectedItem is not FuzeHealthIssue issue ||
            issue.Rule != "duplicate-group") return;
        OpenDuplicates(issue.Id);
    }

    private void OpenDuplicateAssistant_OnClick(object sender,
        RoutedEventArgs e)
    {
        OpenDuplicates(null);
    }

    private void OpenDuplicates(string? groupId)
    {
        if (_actionInProgress) return;
        // Keep the same view instance: filters, current page, columns, scroll
        // and selected issue IDs survive the round trip without stale data.
        Hide();
        try { _openDuplicates(groupId, ReturnFromDuplicates); }
        catch (Exception error)
        {
            ReturnFromDuplicates();
            UiPerformanceTrace.Event("HEALTH_DUPLICATE_OPEN_FAILED", error.ToString());
        }
    }
    private void ReturnFromDuplicates()
    {
        if (_closed || Dispatcher.HasShutdownStarted || Owner is { IsVisible: false }) return;
        try { SecondaryWindowService.Show(this, Owner); Activate(); }
        catch (InvalidOperationException error)
        { UiPerformanceTrace.Event("HEALTH_CONTEXT_RESTORE_FAILED", error.ToString()); }
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Close();
        e.Handled = true;
    }
    private void TitleBar_OnMouseLeftButtonDown(object sender,
        MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        e.Handled = true;
    }
}
