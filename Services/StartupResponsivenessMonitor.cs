using System.Diagnostics;
using System.Windows.Threading;

namespace FusePlayer.Services;

/// <summary>Bounded passive diagnostics. Never forces a cursor, reload, GC,
/// frame or input. Captures startup finalization and ten seconds after reveal.</summary>
internal sealed class StartupResponsivenessMonitor : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<DispatcherOperation, long> _operations = [];
    private readonly object _operationGate = new();
    private readonly Timer _timer;
    private readonly long _gc0 = GC.CollectionCount(0), _gc1 = GC.CollectionCount(1), _gc2 = GC.CollectionCount(2);
    private readonly TimeSpan _gcPause = GC.GetTotalPauseDuration();
    private readonly (long Cards, long Unloaded, long Recycled, long Metadata, long Images, long ImageHits, long Layouts) _initial = UiPerformanceTrace.Counters;
    private long _revealedAt = -1;
    private int _pingPending, _disposed;
    private double _worstQueueMs, _worstOperationMs;
    private int _slowOperations;
    internal StartupResponsivenessMonitor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        dispatcher.Hooks.OperationStarted += Started;
        dispatcher.Hooks.OperationCompleted += Completed;
        dispatcher.Hooks.OperationAborted += Aborted;
        _timer = new Timer(Ping, null, 250, 250);
    }
    internal void Revealed()
    {
        _revealedAt = _clock.ElapsedMilliseconds;
        UiPerformanceTrace.Event("STARTUP_REVEAL", "monitor_window_ms=10000");
    }
    private void Started(object? sender, DispatcherHookEventArgs e)
    { lock (_operationGate) _operations[e.Operation] = Stopwatch.GetTimestamp(); }
    private void Aborted(object? sender, DispatcherHookEventArgs e)
    { lock (_operationGate) _operations.Remove(e.Operation); }
    private void Completed(object? sender, DispatcherHookEventArgs e)
    {
        long started;
        lock (_operationGate) if (!_operations.Remove(e.Operation, out started)) return;
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _worstOperationMs = Math.Max(_worstOperationMs, ms);
        if (ms < 50) return;
        _slowOperations++;
        if (_slowOperations <= 20)
            UiPerformanceTrace.Event("STARTUP_UI_OPERATION_SLOW",
                $"after_reveal_ms={(_revealedAt < 0 ? -1 : _clock.ElapsedMilliseconds - _revealedAt)} priority={e.Operation.Priority} duration_ms={ms:F1}");
    }
    private void Ping(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _pingPending, 1) != 0) return;
        var start = Stopwatch.GetTimestamp();
        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                Interlocked.Exchange(ref _pingPending, 0);
                if (Volatile.Read(ref _disposed) != 0) return;
                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                _worstQueueMs = Math.Max(_worstQueueMs, ms);
                if (ms >= 50)
                    UiPerformanceTrace.Event("STARTUP_UI_QUEUE_SLOW", $"queue_wait_ms={ms:F1}");
                if (_revealedAt >= 0 && _clock.ElapsedMilliseconds - _revealedAt >= 10_000) Dispose();
            }));
        }
        catch (InvalidOperationException) { _timer.Dispose(); }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
        _dispatcher.Hooks.OperationStarted -= Started;
        _dispatcher.Hooks.OperationCompleted -= Completed;
        _dispatcher.Hooks.OperationAborted -= Aborted;
        lock (_operationGate) _operations.Clear();
        var current = UiPerformanceTrace.Counters;
        UiPerformanceTrace.Event("STARTUP_INTERACTIVE_SAMPLE",
            $"worst_queue_ms={_worstQueueMs:F1} worst_operation_ms={_worstOperationMs:F1} slow_operations={_slowOperations} " +
            $"gc0={GC.CollectionCount(0) - _gc0} gc1={GC.CollectionCount(1) - _gc1} gc2={GC.CollectionCount(2) - _gc2} gc_pause_ms={(GC.GetTotalPauseDuration() - _gcPause).TotalMilliseconds:F1} " +
            $"cards={current.Cards - _initial.Cards} metadata_requests={current.Metadata - _initial.Metadata} images={current.Images - _initial.Images} layouts={current.Layouts - _initial.Layouts}");
    }
}
