using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

internal enum LocalAvailabilityDialogAction
{
    None,
    OpenTasks
}

/// <summary>
/// Presentation only: displays the same result as the open detail view.
/// No availability evaluation, repository reads, downloads or polling here.
/// </summary>
public partial class LocalAvailabilityDialog : Window
{
    private readonly Func<IReadOnlyList<LocalAvailabilityTarget>, Task> _synchronize;
    private bool _requestPending;
    private bool _closed;

    internal LocalAvailabilityResult Result { get; private set; }
    internal LocalAvailabilityDialogAction RequestedAction { get; private set; }

    internal LocalAvailabilityDialog(LocalAvailabilityResult result,
        string entityName, Func<IReadOnlyList<LocalAvailabilityTarget>, Task> synchronize)
    {
        Result = result;
        _synchronize = synchronize;
        InitializeComponent();
        LocalizationService.SetPreserveUserText(EntityText, true);
        EntityText.Text = entityName;
        EntityText.Visibility = string.IsNullOrWhiteSpace(entityName)
            ? Visibility.Collapsed : Visibility.Visible;
        UpdateResult(result);
        LocalizationService.ApplyToWindow(this);
        Closed += (_, _) => _closed = true;
    }

    internal void UpdateResult(LocalAvailabilityResult result)
    {
        VerifyAccess();
        if (_closed) return;
        var itemsChanged = AvailabilityItems.ItemsSource is null ||
            !Result.Items.SequenceEqual(result.Items);
        Result = result;
        StatusText.Text = result.Label;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, result.State switch
        {
            LocalAvailabilityState.Complete => "Success",
            LocalAvailabilityState.Error => "Error",
            LocalAvailabilityState.Stale => "Warning",
            _ => "IconAccentBrush"
        });
        ExplanationText.Text = result.DisplayExplanation;
        ExplanationPanel.Visibility = string.IsNullOrWhiteSpace(result.Explanation)
            ? Visibility.Collapsed : Visibility.Visible;
        // Bind the service's items themselves, not a separately calculated list.
        if (itemsChanged) AvailabilityItems.ItemsSource = result.Items;
        TasksButton.Visibility = result.State == LocalAvailabilityState.Downloading
            ? Visibility.Visible : Visibility.Collapsed;
        var running = _requestPending || result.State == LocalAvailabilityState.Downloading;
        SyncButton.Content = running ? LocalizationService.Get("Synchronisation en cours…") : result.SynchronizableCount > 0
            ? LocalizationService.Format("Synchroniser les données manquantes ({0:N0})", result.SynchronizableCount)
            : LocalizationService.Format("Vérifier la disponibilité à la source ({0:N0})", result.VerificationTargets?.Count ?? 0);
        SyncButton.IsEnabled = !running;
        SyncButton.Visibility = running || result.SynchronizableCount > 0 || result.VerificationTargets is { Count: > 0 }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Tasks_OnClick(object sender, RoutedEventArgs e)
    {
        if (Result.State != LocalAvailabilityState.Downloading) return;
        RequestedAction = LocalAvailabilityDialogAction.OpenTasks;
        DialogResult = true;
    }

    private async void Sync_OnClick(object sender, RoutedEventArgs e)
    {
        if (_requestPending || Result.State == LocalAvailabilityState.Downloading) return;
        var targets = (Result.SynchronizationTargets ?? []).Concat(Result.VerificationTargets ?? []).DistinctBy(t => t.Key).ToArray();
        if (targets.Length == 0)
        {
            UpdateResult(Result with { Explanation = "Toutes les données disponibles sont déjà présentes localement." });
            return;
        }
        _requestPending = true;
        UpdateResult(Result);
        try { await _synchronize(targets); }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("LOCAL_DATA_ERROR", error.ToString());
            if (!_closed) UpdateResult(Result with { Explanation = error.Message });
        }
        finally
        {
            _requestPending = false;
            if (!_closed) UpdateResult(Result);
        }
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogResult = false;
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        e.Handled = true;
    }
}
