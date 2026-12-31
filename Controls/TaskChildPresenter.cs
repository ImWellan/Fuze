using System.Windows;
using System.Windows.Controls;

namespace FusePlayer.Controls;

/// <summary>Local layout boundary for a single task row. Template construction
/// is deferred by WPF until measure, so a click-handler catch is not sufficient.</summary>
public sealed class TaskChildPresenter : ContentControl
{
    private BackgroundTaskRow? _row;
    private bool _failed;
    private bool _renderStarted;
    private bool _renderCompleted;

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        if (newContent is BackgroundTaskRow row && !ReferenceEquals(row, _row))
        {
            _row = row;
            _failed = _renderStarted = _renderCompleted = false;
        }
        try { base.OnContentChanged(oldContent, newContent); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Isolate(error); }
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (!_renderStarted && _row is not null)
        {
            _renderStarted = true;
            _row.Trace("TASK_GROUP_CHILD_RENDER_START", DescribeRow());
        }
        try
        {
            var size = base.MeasureOverride(constraint);
            if (!_failed && !_renderCompleted && _row is not null)
            {
                _renderCompleted = true;
                _row.Trace("TASK_GROUP_CHILD_RENDER_COMPLETE", DescribeRow());
            }
            return size;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Isolate(error);
            try { return base.MeasureOverride(constraint); }
            catch (Exception fallbackError) when (fallbackError is not OutOfMemoryException)
            {
                _row?.Trace("TASK_GROUP_EXPAND_FAILED", DescribeRow() + $" fallback_exception={fallbackError}");
                return new Size(double.IsFinite(constraint.Width) ? Math.Max(0, constraint.Width) : 260, 36);
            }
        }
    }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        try { return base.ArrangeOverride(arrangeBounds); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Isolate(error);
            return arrangeBounds;
        }
    }

    private string DescribeRow() => _row?.DescribeRender() ??
        $"row=unavailable thread={Environment.CurrentManagedThreadId}";

    private void Isolate(Exception error)
    {
        if (_failed) return;
        _failed = true;
        try
        {
            _row?.ReportRenderFailure(error);
            // No template and no binding in the fallback: it cannot repeat
            // the original read-only-property/template construction failure.
            ContentTemplate = null;
            ContentTemplateSelector = null;
            Content = new TextBlock
            {
                Text = FusePlayer.Services.LocalizationService.Get("Sous-tâche indisponible — voir les diagnostics."),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 5, 0, 5)
            };
        }
        catch (Exception fallbackError) when (fallbackError is not OutOfMemoryException)
        {
            _row?.Trace("TASK_GROUP_EXPAND_FAILED", DescribeRow() + $" exception={error} fallback_exception={fallbackError}");
        }
    }
}
