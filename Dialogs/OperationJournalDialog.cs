using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed class OperationJournalDialog : Window
{
    private readonly FuzeOperationJournal _journal;
    private readonly Func<string, Task<bool>> _undo;
    private readonly ListBox _entries;
    private readonly TextBlock _details;
    private readonly Button _undoButton;

    public OperationJournalDialog(FuzeOperationJournal journal,
        Func<string, Task<bool>> undo)
    {
        _journal = journal;
        _undo = undo;
        Title = LocalizationService.GetKey("Settings.Diagnostics.OperationLog");
        Width = 720;
        Height = 560;
        MinWidth = 460;
        MinHeight = 320;

        Background = global::FusePlayer.Services.ThemeService.Brush("BackgroundSecondaryShade016");
        Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade003");
        FontFamily = new FontFamily("Segoe UI");

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new TextBlock
        {
            Text = Title,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        root.Children.Add(heading);

        _entries = new ListBox
        {
            Background = global::FusePlayer.Services.ThemeService.Brush("BackgroundPrimaryShade001"),
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade003"),
            BorderBrush = global::FusePlayer.Services.ThemeService.Brush("BorderDefaultShade054"),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetRow(_entries, 1);
        root.Children.Add(_entries);
        _entries.SelectionChanged += (_, _) => UpdateSelection();

        _details = new TextBlock
        {
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade051"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 12)
        };
        Grid.SetRow(_details, 2);
        root.Children.Add(_details);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _undoButton = new Button
        {
            Content = LocalizationService.GetKey("Settings.Diagnostics.Journal.Undo"),
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 0),
            Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade056"),
            BorderBrush = global::FusePlayer.Services.ThemeService.Brush("IconAccentBrush"),
            Foreground = global::FusePlayer.Services.ThemeService.Brush("IconAccentBrush")
        };
        _undoButton.Click += Undo_OnClick;
        actions.Children.Add(_undoButton);
        var close = new Button
        {
            Content = LocalizationService.GetKey("Common.Close"),
            Padding = new Thickness(12, 7, 12, 7),
            Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade056"),
            BorderBrush = global::FusePlayer.Services.ThemeService.Brush("BorderDefaultShade056"),
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade003")
        };
        close.Click += (_, _) => Close();
        actions.Children.Add(close);
        Grid.SetRow(actions, 3);
        root.Children.Add(actions);
        Content = root;
        Refresh();
    }

    private void Refresh()
    {
        _entries.Items.Clear();
        IReadOnlyList<FuzeJournalEntry> recent;
        try
        {
            recent = _journal.Recent(200);
        }
        catch (Exception error)
        {
            _undoButton.IsEnabled = false;
            _details.Text = LocalizationService.FormatKey("Settings.Diagnostics.Journal.Unavailable", error.Message);
            UiPerformanceTrace.Event("OPERATION_JOURNAL_READ_FAILED",
                error.ToString());
            return;
        }
        foreach (var entry in recent)
        {
            _entries.Items.Add(new ListBoxItem
            {
                Content = LocalizationService.FormatKey("Settings.Diagnostics.Journal.Row",
                    entry.CreatedUtc.ToLocalTime(), OperationJournalDisplay.Description(entry), Label(entry.State)),
                Tag = entry.Id,
                Padding = new Thickness(8, 6, 8, 6)
            });
        }
        if (_entries.Items.Count > 0) _entries.SelectedIndex = 0;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        FuzeJournalEntry? entry;
        try
        {
            entry = _entries.SelectedItem is ListBoxItem { Tag: string id }
                ? _journal.Get(id) : null;
        }
        catch (Exception error)
        {
            _undoButton.IsEnabled = false;
            _details.Text = LocalizationService.FormatKey("Settings.Diagnostics.Journal.ReadFailed", error.Message);
            UiPerformanceTrace.Event("OPERATION_JOURNAL_READ_FAILED",
                error.ToString());
            return;
        }
        _undoButton.IsEnabled = entry is not null && FuzeOperationJournal.CanUndo(entry);
        _details.Text = entry is null ? LocalizationService.GetKey("Settings.Diagnostics.Journal.Empty") :
            string.Join("\n",
                LocalizationService.FormatKey("Settings.Diagnostics.Journal.IdLine", entry.Id),
                LocalizationService.FormatKey("Settings.Diagnostics.Journal.TypeLine", OperationJournalDisplay.Type(entry.Type)),
                LocalizationService.FormatKey("Settings.Diagnostics.Journal.StateLine", Label(entry.State))) +
            (_undoButton.IsEnabled ? "\n" + LocalizationService.FormatKey("Settings.Diagnostics.Journal.UndoUntil",
                entry.CreatedUtc.AddDays(FuzeBackupService.LoadPreferences().UndoRetentionDays).ToLocalTime()) : string.Empty) +
            (string.IsNullOrWhiteSpace(entry.BackupId) ? string.Empty :
                "\n" + LocalizationService.FormatKey("Settings.Diagnostics.Journal.BackupLine", entry.BackupId)) +
            (string.IsNullOrWhiteSpace(entry.Error) ? string.Empty :
                "\n" + LocalizationService.FormatKey("Settings.Diagnostics.Journal.ErrorLine", entry.Error));
    }

    private async void Undo_OnClick(object sender, RoutedEventArgs e)
    {
        if (_entries.SelectedItem is not ListBoxItem { Tag: string id }) return;
        _undoButton.IsEnabled = false;
        try { await _undo(id); }
        finally { Refresh(); }
    }

    private static string Label(FuzeOperationState state) => state switch
    {
        FuzeOperationState.Pending => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.Pending"),
        FuzeOperationState.InProgress => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.InProgress"),
        FuzeOperationState.Completed => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.Completed"),
        FuzeOperationState.UndoAvailable => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.UndoAvailable"),
        FuzeOperationState.UndoInProgress => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.UndoInProgress"),
        FuzeOperationState.Undone => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.Undone"),
        FuzeOperationState.Failed => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.Failed"),
        _ => LocalizationService.GetKey("Settings.Diagnostics.Journal.State.RecoveryRequired")
    };

}
