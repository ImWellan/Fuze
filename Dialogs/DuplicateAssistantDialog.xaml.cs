using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class DuplicateAssistantDialog : Window
{
    private readonly DuplicateAssistantService _service;
    private readonly Func<MediaLibraryData[]> _libraries;
    private string? _initialGroupId;
    private Action? _returnToHealth;
    private CancellationTokenSource? _scanCancellation;
    private IReadOnlyList<DuplicateGroup> _groups = [];

    internal DuplicateAssistantDialog(DuplicateAssistantService service,
        Func<MediaLibraryData[]> libraries, string? initialGroupId = null)
    {
        _service = service;
        _libraries = libraries;
        _initialGroupId = initialGroupId;
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);
        UpdateSelection();
        Loaded += (_, _) => _ = StartScanAsync(false);
        Closed += (_, _) =>
        {
            _scanCancellation?.Cancel();
            var restore = _returnToHealth;
            _returnToHealth = null;
            restore?.Invoke();
        };
    }

    internal void SetHealthReturn(Action restore, string? groupId)
    {
        _returnToHealth = restore;
        _initialGroupId = groupId;
        HealthBackButton.Visibility = Visibility.Visible;
        if (_groups.FirstOrDefault(group => group.Id == groupId) is { } selected)
        {
            GroupList.SelectedItem = selected;
            GroupList.ScrollIntoView(selected);
        }
    }
    private void HealthBack_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private async Task StartScanAsync(bool deep)
    {
        if (_scanCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _scanCancellation = cancellation;
        QuickScanButton.IsEnabled = false;
        DeepScanButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        ProgressText.Text = LocalizationService.Get(deep
            ? "Comparaison approfondie des candidats; les gros fichiers peuvent prendre du temps…"
            : "Analyse des identités, associations et fichiers…");
        try
        {
            _groups = await _service.ScanAsync(_libraries(), deep,
                cancellation.Token);
            if (!IsLoaded) return;
            var selectedId = (GroupList.SelectedItem as DuplicateGroup)?.Id ??
                _initialGroupId;
            GroupList.ItemsSource = _groups;
            GroupList.SelectedItem = _groups.FirstOrDefault(group =>
                group.Id == selectedId);
            RefreshSummary();
            ProgressText.Text = LocalizationService.Get(deep ? "Comparaison approfondie terminée." :
                "Analyse rapide terminée. La vérification des contenus est facultative.");
            UpdateSelection();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ProgressText.Text = LocalizationService.Get("Analyse arrêtée; le dernier résultat reste affiché.");
        }
        catch (Exception error)
        {
            ProgressText.Text = LocalizationService.Format("Analyse impossible : {0}", error.Message);
            UiPerformanceTrace.Event("DUPLICATE_SCAN_FAILED", error.ToString());
        }
        finally
        {
            _scanCancellation = null;
            QuickScanButton.IsEnabled = true;
            DeepScanButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSelection()
    {
        var group = GroupList.SelectedItem as DuplicateGroup;
        VersionButton.Visibility = EditionButton.Visibility = group?.Kind is
            DuplicateKind.SameWork or DuplicateKind.Probable && !group.IsMarked
            ? Visibility.Visible : Visibility.Collapsed;
        ReconsiderButton.Visibility = group?.Decision == "edition"
            ? Visibility.Visible : Visibility.Collapsed;
        PreviewButton.IsEnabled = group is { Items.Count: > 1 };
        OpenAButton.IsEnabled = group?.Items.Count > 0;
        OpenBButton.IsEnabled = group?.Items.Count > 1;
        DetailsText.Text = group is null ? LocalizationService.Get("Sélectionnez un groupe.") :
            group.Title + "\n\n" +
            LocalizationService.FormatKey("Library.Duplicates.KindLine", DuplicateDisplay.Kind(group.Kind)) + "\n" +
            LocalizationService.FormatKey("Library.Duplicates.ConfidenceLine", DuplicateDisplay.Confidence(group.Confidence)) + "\n\n" +
            LocalizationService.FormatKey("Library.Duplicates.EvidenceLine", group.Evidence) + "\n\n" +
            LocalizationService.FormatKey("Library.Duplicates.RecommendationLine", group.Recommendation) +
            (group.IsMarked ? "\n\n" + LocalizationService.FormatKey("Library.Duplicates.DecisionLine",
                DuplicateDisplay.Decision(group.Decision)) : "") +
            "\n\n" + string.Join("\n\n", group.Items.Select((item, index) =>
                LocalizationService.FormatKey("Library.Duplicates.Entry", (char)('A' + index)) + "\n" + item.Summary));
    }

    private void RefreshSummary() => SummaryText.Text = LocalizationService.Format(
        "{0:N0} groupe(s) à examiner · {1:N0} marqué(s) comme versions ou éditions",
        _groups.Count(group => !group.IsMarked), _groups.Count(group => group.IsMarked));

    private async Task MarkAsync(string decision)
    {
        if (GroupList.SelectedItem is not DuplicateGroup group) return;
        VersionButton.IsEnabled = EditionButton.IsEnabled = false;
        try
        {
            if (!await _service.MarkAsync(group, decision))
                throw new InvalidOperationException("La décision n’a pas été enregistrée.");
            var replacement = group with { Decision = decision };
            _groups = _groups.Select(item => item.Id == group.Id
                ? replacement : item).ToArray();
            GroupList.ItemsSource = _groups;
            GroupList.SelectedItem = replacement;
            RefreshSummary();
            UpdateSelection();
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, error.Message, LocalizationService.GetKey("Library.Duplicates.Open"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { VersionButton.IsEnabled = EditionButton.IsEnabled = true; }
    }

    private void OpenLocation(int index)
    {
        if (GroupList.SelectedItem is not DuplicateGroup group ||
            group.Items.Count <= index) return;
        var path = group.Items[index].Path;
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe",
                    $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(Path.GetDirectoryName(path)))
                Process.Start(new ProcessStartInfo("explorer.exe",
                    $"\"{Path.GetDirectoryName(path)}\"")
                    { UseShellExecute = true });
            else
                throw new DirectoryNotFoundException(
                    "Le dossier de ce fichier n’existe plus.");
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, error.Message, "Emplacement indisponible",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void QuickScan_OnClick(object sender, RoutedEventArgs e) =>
        _ = StartScanAsync(false);
    private async void Preview_OnClick(object sender, RoutedEventArgs e)
    {
        if (GroupList.SelectedItem is not DuplicateGroup group) return;
        PreviewButton.IsEnabled = false;
        try
        {
            var details = await _service.BuildMergePreviewAsync(group);
            UiPerformanceTrace.Event("DUPLICATE_MERGE_PREVIEW",
                $"group={group.Id} items={group.Items.Count}");
            var dialog = new DuplicateComparisonDialog(group.Title, details);
            FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this);
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, error.Message, "Comparaison impossible",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { PreviewButton.IsEnabled = true; }
    }
    private void DeepScan_OnClick(object sender, RoutedEventArgs e) =>
        _ = StartScanAsync(true);
    private void Cancel_OnClick(object sender, RoutedEventArgs e) =>
        _scanCancellation?.Cancel();
    private void GroupList_OnSelectionChanged(object sender,
        SelectionChangedEventArgs e) => UpdateSelection();
    private async void Version_OnClick(object sender, RoutedEventArgs e)
    {
        if (GroupList.SelectedItem is not DuplicateGroup group) return;
        VersionButton.IsEnabled = false;
        try
        {
            var preview = await _service.BuildVersionGroupingPreviewAsync(group);
            var confirm = new ConfirmCloseDialog("Regrouper les versions",
                group.Title, preview, "Regrouper", expandForLongDescription: true);
            if (FusePlayer.Services.SecondaryWindowService.ShowDialog(confirm, this) == true)
                await MarkAsync("version");
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, error.Message, "Regroupement impossible",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { VersionButton.IsEnabled = true; }
    }
    private async void Edition_OnClick(object sender, RoutedEventArgs e) =>
        await MarkAsync("edition");
    private void Reconsider_OnClick(object sender, RoutedEventArgs e)
    {
        if (GroupList.SelectedItem is not DuplicateGroup group) return;
        try
        {
            if (!_service.Reconsider(group))
                throw new InvalidOperationException(
                    "La décision a changé; relancez l’analyse.");
            var replacement = group with { Decision = "" };
            _groups = _groups.Select(item => item.Id == group.Id
                ? replacement : item).ToArray();
            GroupList.ItemsSource = _groups;
            GroupList.SelectedItem = replacement;
            RefreshSummary();
            UpdateSelection();
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(this, error.Message, LocalizationService.GetKey("Library.Duplicates.Open"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void OpenA_OnClick(object sender, RoutedEventArgs e) =>
        OpenLocation(0);
    private void OpenB_OnClick(object sender, RoutedEventArgs e) =>
        OpenLocation(1);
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
