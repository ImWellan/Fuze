using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _libraryHomeCardLayoutPending;
    private string? _libraryHomeAppliedCardLayout;
    private string _libraryHomeCardResizeSource = "unspecified";

    private bool CanApplyLibraryHomeCardLayout =>
        _initialized && !_isClosing && IsLibraryHomePageVisible();

    private bool TryGetLibraryHomeViewportWidth(out double width)
    {
        // ViewportWidth is in WPF DIPs and already excludes the actual vertical
        // scrollbar. Never commit the generic 1200-DIP fallback to Home cards.
        var host = LibraryHomeSectionsScrollViewer;
        width = host?.ViewportWidth ?? 0d;
        return host is { IsLoaded: true, IsVisible: true } &&
            double.IsFinite(width) && width > 1d;
    }

    private static (double Width, double PosterHeight) GetLibraryHomeCardDimensions(
        int columns, double viewportWidth)
    {
        var count = Math.Clamp(columns, LibraryGridColumnsMinimum,
            LibraryGridColumnsMaximum);
        // Each horizontal slot includes its trailing margin. Do not reserve a
        // second scrollbar/padding which would reveal part of an extra card.
        var width = Math.Max(24d, viewportWidth / count - LibraryPosterHorizontalGap);
        return (width, Math.Round(width * 1.5d));
    }

    private string GetLibraryHomeCardLayoutKey(double viewportWidth)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return FormattableString.Invariant(
            $"{_libraryGridColumns}|{viewportWidth:R}|{dpi.DpiScaleX:R}|{dpi.DpiScaleY:R}") +
            "|" + string.Join("|", _homeSections.Select(section =>
                section.Id + ":" + section.CardSize));
    }

    private void QueueLibraryHomeCardResize(string source = "home_columns_changed")
    {
        if (!CanApplyLibraryHomeCardLayout || Dispatcher.HasShutdownStarted)
            return;
        _libraryHomeCardResizeSource = source;
        if (_libraryHomeCardResizeQueued)
            return;
        _libraryHomeCardResizeQueued = true;
        // Loaded runs after WPF's pending Measure/Arrange and before the next
        // stable presentation. No LayoutUpdated hook, polling timer or SQL work.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _libraryHomeCardResizeQueued = false;
            if (!CanApplyLibraryHomeCardLayout ||
                !TryGetLibraryHomeViewportWidth(out var width))
                return; // Loaded / SizeChanged / viewport change will retry.
            if (!_libraryHomeCardLayoutPending &&
                GetLibraryHomeCardLayoutKey(width) == _libraryHomeAppliedCardLayout)
                return;
            if (_libraryHomeLastRenderedSections is { Length: > 0 } sections)
                RenderLibraryHomeSections(sections);
        }));
    }

    private void LibraryHomeSectionsScrollViewer_OnLoaded(object sender,
        RoutedEventArgs e) => QueueLibraryHomeCardResize("home_loaded");

    private void LibraryHomeSectionsScrollViewer_OnScrollChanged(object sender,
        ScrollChangedEventArgs e)
    {
        // Ignore horizontal carousels bubbling through this vertical owner, as
        // well as scrolling/content-height changes which do not change width.
        if (ReferenceEquals(e.OriginalSource, LibraryHomeSectionsScrollViewer) &&
            Math.Abs(e.ViewportWidthChange) > 0.01d)
            QueueLibraryHomeCardResize("home_viewport_width");
    }

    private void TraceLibraryHomeCardLayout(double viewportWidth, string key)
    {
        if (key == _libraryHomeAppliedCardLayout)
            return;
        var dimensions = GetLibraryHomeCardDimensions(_libraryGridColumns, viewportWidth);
        UiPerformanceTrace.Event("HOME_CARD_SIZE",
            FormattableString.Invariant(
                $"source={_libraryHomeCardResizeSource} columns={_libraryGridColumns} control={LibraryCardSizeSlider?.Value} viewport={viewportWidth:0.##} width={dimensions.Width:0.##} gap={LibraryPosterHorizontalGap:0.##}"));
    }
}
