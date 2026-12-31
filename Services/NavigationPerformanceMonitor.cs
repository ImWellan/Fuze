using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FusePlayer.Services;

/// <summary>
/// Échantillonnage léger des gestes de navigation. Les frames sont agrégées :
/// aucune écriture ni construction de contrôle n'est faite pendant le scroll.
/// </summary>
internal sealed class NavigationPerformanceMonitor : IDisposable
{
    private readonly Window _window;
    private readonly Func<string?> _screen;
    private readonly Timer? _uiQueueTimer;
    private long _activeUntil;
    private long _scrollUntil;
    private long _lastFrame;
    private long _sampleStarted;
    private int _frames;
    private int _over16;
    private int _over33;
    private int _over50;
    private int _dropped;
    private int _scrollEvents;
    private int _wheelEvents;
    private double _frameTimeMs;
    private double _maxFrameMs;
    private int _gc0;
    private int _gc1;
    private int _gc2;
    private TimeSpan _gcPause;
    private long _managedBytesAtStart;
    private (long Cards, long Unloaded, long Recycled, long Metadata,
        long Images, long ImageHits, long Layouts) _countersAtStart;
    private int _pingPending;
    private bool _renderingAttached;
    private bool _disposed;

    internal NavigationPerformanceMonitor(Window window, Func<string?> screen)
    {
        _window = window;
        _screen = screen;
        if (!UiPerformanceTrace.IsEnabled)
            return;
        window.AddHandler(Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnMouseDown), true);
        window.AddHandler(Mouse.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnMouseWheel), true);
        window.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(OnScrollChanged), true);
        _uiQueueTimer = new Timer(PingUiQueue, null, 250, 250);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var screen = _screen();
        if (screen is null)
            return;
        UiPerformanceTrace.RecordInput(e.ChangedButton.ToString(), screen);
        Volatile.Write(ref _activeUntil,
            Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency);
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var screen = _screen();
        if (screen is null)
            return;
        UiPerformanceTrace.RecordInput("wheel", screen);
        _wheelEvents++;
        MarkScroll();
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_screen() is null ||
            (e.VerticalChange == 0 && e.HorizontalChange == 0))
            return;
        _scrollEvents++;
        MarkScroll();
    }

    private void MarkScroll()
    {
        var now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _activeUntil, now + 5 * Stopwatch.Frequency);
        Volatile.Write(ref _scrollUntil,
            now + (long)(0.9 * Stopwatch.Frequency));
        if (_sampleStarted != 0)
            return;
        CompositionTarget.Rendering += OnRendering;
        _renderingAttached = true;
        _sampleStarted = now;
        _lastFrame = 0;
        _gc0 = GC.CollectionCount(0);
        _gc1 = GC.CollectionCount(1);
        _gc2 = GC.CollectionCount(2);
        _gcPause = GC.GetTotalPauseDuration();
        _managedBytesAtStart = GC.GetTotalMemory(false);
        _countersAtStart = UiPerformanceTrace.Counters;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_sampleStarted == 0)
            return;
        var now = Stopwatch.GetTimestamp();
        if (now <= Volatile.Read(ref _scrollUntil))
        {
            if (_lastFrame != 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
                _frames++;
                _frameTimeMs += elapsed;
                if (elapsed > 16.7) _over16++;
                if (elapsed > 33) _over33++;
                if (elapsed > 50)
                {
                    _over50++;
                    UiPerformanceTrace.Event("FRAME",
                        $"screen={_screen()} duration_ms={elapsed:F1}");
                }
                if (elapsed > _maxFrameMs) _maxFrameMs = elapsed;
                _dropped += Math.Max(0, (int)Math.Floor(elapsed / 16.7) - 1);
            }
            _lastFrame = now;
        }
        if (Stopwatch.GetElapsedTime(_sampleStarted, now) < TimeSpan.FromSeconds(2) &&
            now <= Volatile.Read(ref _scrollUntil))
            return;
        FlushScrollSample(now);
    }

    private void FlushScrollSample(long now)
    {
        if (_sampleStarted == 0)
            return;
        var duration = Stopwatch.GetElapsedTime(_sampleStarted, now).TotalSeconds;
        var counters = UiPerformanceTrace.Counters;
        UiPerformanceTrace.Event("SCROLL_SAMPLE",
            $"screen={_screen()} duration_ms={duration * 1000:F1} " +
            $"fps={(_frames > 0 && _frameTimeMs > 0 ? _frames * 1000 / _frameTimeMs : 0):F1} " +
            $"frames={_frames} gt16={_over16} gt33={_over33} gt50={_over50} " +
            $"dropped_estimate={_dropped} max_frame_ms={_maxFrameMs:F1} " +
            $"wheel={_wheelEvents} scroll_changed={_scrollEvents} " +
            $"gc0={GC.CollectionCount(0) - _gc0} " +
            $"gc1={GC.CollectionCount(1) - _gc1} " +
            $"gc2={GC.CollectionCount(2) - _gc2} " +
            $"gc_pause_ms={(GC.GetTotalPauseDuration() - _gcPause).TotalMilliseconds:F1} " +
            $"cards_created={counters.Cards - _countersAtStart.Cards} " +
            $"cards_unloaded={counters.Unloaded - _countersAtStart.Unloaded} " +
            $"cards_recycled={counters.Recycled - _countersAtStart.Recycled} " +
            $"metadata_requests={counters.Metadata - _countersAtStart.Metadata} " +
            $"image_decode_attempts={counters.Images - _countersAtStart.Images} " +
            $"image_cache_hits={counters.ImageHits - _countersAtStart.ImageHits} " +
            $"layout_passes={counters.Layouts - _countersAtStart.Layouts}");
        if (_over33 > 0)
            UiPerformanceTrace.Event("UI_FRAME_DROP",
                $"screen={_screen()} duration_ms={_maxFrameMs:F1} " +
                $"gt16={_over16} gt33={_over33} gt50={_over50} " +
                $"dropped_estimate={_dropped}");
        var pauseMs = (GC.GetTotalPauseDuration() - _gcPause).TotalMilliseconds;
        if (pauseMs >= 20)
            UiPerformanceTrace.Event("GC_PAUSE",
                $"screen={_screen()} duration_ms={pauseMs:F1} " +
                $"gc0={GC.CollectionCount(0) - _gc0} gc1={GC.CollectionCount(1) - _gc1} " +
                $"gc2={GC.CollectionCount(2) - _gc2} " +
                $"managed_before_bytes={_managedBytesAtStart} " +
                $"managed_after_bytes={GC.GetTotalMemory(false)}");
        var created = counters.Cards - _countersAtStart.Cards;
        if (created >= 50)
            UiPerformanceTrace.Event("CARD_REBUILD_STATS",
                $"screen={_screen()} cards_created={created} " +
                $"cards_unloaded={counters.Unloaded - _countersAtStart.Unloaded} " +
                $"cards_recycled={counters.Recycled - _countersAtStart.Recycled} " +
                $"duration_ms={duration * 1000:F1}");
        _sampleStarted = 0;
        if (_renderingAttached)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingAttached = false;
        }
        _lastFrame = 0;
        _frames = _over16 = _over33 = _over50 = _dropped = 0;
        _wheelEvents = _scrollEvents = 0;
        _frameTimeMs = 0;
        _maxFrameMs = 0;
    }

    private void PingUiQueue(object? state)
    {
        if (_disposed ||
            Stopwatch.GetTimestamp() > Volatile.Read(ref _activeUntil) ||
            Interlocked.CompareExchange(ref _pingPending, 1, 0) != 0)
            return;
        var started = Stopwatch.GetTimestamp();
        try
        {
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                var waited = UiPerformanceTrace.Elapsed(started);
                if (waited >= 50)
                {
                    UiPerformanceTrace.Event("UI_BLOCK",
                        $"queue_wait_ms={waited:F1} screen={_screen()}");
                    UiPerformanceTrace.Event("UI_THREAD_BLOCK",
                        $"duration_ms={waited:F1} screen={_screen()} source=dispatcher_queue");
                }
                if (_sampleStarted != 0 &&
                    Stopwatch.GetTimestamp() > Volatile.Read(ref _scrollUntil))
                    FlushScrollSample(Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref _pingPending, 0);
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _pingPending, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _uiQueueTimer?.Dispose();
        if (UiPerformanceTrace.IsEnabled)
        {
            _window.RemoveHandler(Mouse.PreviewMouseDownEvent,
                new MouseButtonEventHandler(OnMouseDown));
            _window.RemoveHandler(Mouse.PreviewMouseWheelEvent,
                new MouseWheelEventHandler(OnMouseWheel));
            _window.RemoveHandler(ScrollViewer.ScrollChangedEvent,
                new ScrollChangedEventHandler(OnScrollChanged));
            FlushScrollSample(Stopwatch.GetTimestamp());
        }
    }
}
