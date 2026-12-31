using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

public partial class BackgroundTasksDialog
{
    private Button? _technicalHelpAnchor;

    private void InitializeTechnicalHelp()
    {
        TaskList.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(TechnicalHelpOwner_OnScrollChanged), true);
        TaskList.SelectionChanged += TechnicalHelpOwner_OnSelectionChanged;
        LocationChanged += TechnicalHelpOwner_OnGeometryChanged;
        SizeChanged += TechnicalHelpOwner_OnSizeChanged;
        DpiChanged += TechnicalHelpOwner_OnDpiChanged;
        Deactivated += TechnicalHelpOwner_OnGeometryChanged;
    }

    private void DisposeTechnicalHelp()
    {
        CloseTechnicalHelp();
        TaskList.RemoveHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(TechnicalHelpOwner_OnScrollChanged));
        TaskList.SelectionChanged -= TechnicalHelpOwner_OnSelectionChanged;
        LocationChanged -= TechnicalHelpOwner_OnGeometryChanged;
        SizeChanged -= TechnicalHelpOwner_OnSizeChanged;
        DpiChanged -= TechnicalHelpOwner_OnDpiChanged;
        Deactivated -= TechnicalHelpOwner_OnGeometryChanged;
    }

    private void TechnicalDetails_OnExpanded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, e.OriginalSource) &&
            sender is Expander { Content: ItemsControl fields, DataContext: BackgroundTaskRow row })
            fields.ItemsSource = row.TechnicalFields; // Lazy; retained on collapse.
    }

    private void TechnicalDetails_OnCollapsed(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, e.OriginalSource)) CloseTechnicalHelp();
    }

    private void TechnicalFields_OnDataContextChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (sender is not ItemsControl fields) return;
        // A recycled container must never retain the previous task's fields.
        fields.ItemsSource = fields.IsVisible && e.NewValue is BackgroundTaskRow row
            ? row.TechnicalFields : null;
    }

    private void TechnicalFields_OnIsVisibleChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        // Includes re-realization of a recycled, already expanded task.
        if (e.NewValue is true &&
            sender is ItemsControl { DataContext: BackgroundTaskRow row } fields)
            fields.ItemsSource = row.TechnicalFields;
    }

    private void TechnicalHelp_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // Help is not a task selection/control command.
        if (sender is not Button { DataContext: BackgroundTaskTechnicalField field } button)
            return;
        if (ReferenceEquals(_technicalHelpAnchor, button) && TechnicalHelpPopup.IsOpen)
        {
            CloseTechnicalHelp();
            return;
        }
        CloseTechnicalHelp();
        TechnicalHelpPopup.DataContext = field.Presentation;
        if (!StableToolTipPlacementService.PrepareClickPopup(
                TechnicalHelpPopup, button, TechnicalHelpSurface))
        {
            CloseTechnicalHelp();
            return;
        }
        _technicalHelpAnchor = button;
        button.Unloaded += TechnicalHelpAnchor_OnUnloaded;
        button.IsVisibleChanged += TechnicalHelpAnchor_OnIsVisibleChanged;
        try
        {
            TechnicalHelpPopup.IsOpen = true;
            _trace("TASK_TECHNICAL_HELP_OPEN", $"field={field.Id}");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CloseTechnicalHelp();
            UiPerformanceTrace.Event("TASK_TECHNICAL_HELP_FAILED", error.ToString());
        }
    }

    private void CloseTechnicalHelp()
    {
        if (_technicalHelpAnchor is { } button)
        {
            _technicalHelpAnchor = null;
            button.Unloaded -= TechnicalHelpAnchor_OnUnloaded;
            button.IsVisibleChanged -= TechnicalHelpAnchor_OnIsVisibleChanged;
        }
        if (TechnicalHelpPopup is null) return; // XAML construction/abort.
        TechnicalHelpPopup.IsOpen = false;
        TechnicalHelpPopup.PlacementTarget = null;
        TechnicalHelpPopup.CustomPopupPlacementCallback = null;
        TechnicalHelpPopup.DataContext = null;
    }

    private void TechnicalHelpPopup_OnClosed(object? sender, EventArgs e)
    {
        // An old native close notification must not close newly opened help.
        if (!TechnicalHelpPopup.IsOpen) CloseTechnicalHelp();
    }

    private void TechnicalHelp_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseTechnicalHelp();
        e.Handled = true;
    }

    private void TechnicalHelpButton_OnDataContextChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _technicalHelpAnchor)) CloseTechnicalHelp();
    }

    private void TechnicalHelpAnchor_OnUnloaded(object sender, RoutedEventArgs e) =>
        CloseTechnicalHelp();

    private void TechnicalHelpAnchor_OnIsVisibleChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) CloseTechnicalHelp();
    }

    private void TechnicalHelpOwner_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.HorizontalChange != 0 ||
            e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0 ||
            e.ExtentHeightChange != 0 || e.ExtentWidthChange != 0)
            CloseTechnicalHelp(); // Never leave help anchored to a moved line.
    }

    private void TechnicalHelpOwner_OnSelectionChanged(object sender,
        SelectionChangedEventArgs e) => CloseTechnicalHelp();
    private void TechnicalHelpOwner_OnGeometryChanged(object? sender, EventArgs e) =>
        CloseTechnicalHelp();
    private void TechnicalHelpOwner_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        CloseTechnicalHelp();
    private void TechnicalHelpOwner_OnDpiChanged(object sender, DpiChangedEventArgs e) =>
        CloseTechnicalHelp();
}
