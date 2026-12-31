using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Threading;

namespace FusePlayer.Services;

internal sealed record PlaybackStallContext(string MediaId, string Media, string Window,
    string Surface, double DpiX, double DpiY, double Width, double Height, DateTime CapturedUtc);

/// <summary>Passive watchdog: only one input-priority ping can be outstanding.
/// A pool timer detects a blocked dispatcher without waiting for it to recover.
/// Never calls mpv, WPF, SQL or scheduler mutations from the diagnostic thread.</summary>
internal sealed class PlaybackStallMonitor : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly BackgroundTaskScheduler _scheduler;
    private readonly Func<bool> _active;
    private readonly Func<string> _nativeSnapshot;
    private readonly Func<PlaybackStallContext> _sampleUi;
    private readonly Func<object> _flightSnapshot;
    private readonly Timer _timer;
    private readonly int _uiThread;
    private PlaybackStallContext? _context;
    private long _ping, _lastFrame, _lastReport;
    private double _completedStall;
    private int _threshold, _ticking, _disposed, _slowOperations;
    private readonly Dictionary<DispatcherOperation, long> _operations = [];
    private readonly object _gate = new();
    private string _operation = "idle";
    private long _gc0 = GC.CollectionCount(0), _gc1 = GC.CollectionCount(1), _gc2 = GC.CollectionCount(2);
    private TimeSpan _gcPause = GC.GetTotalPauseDuration();
    private readonly Process _process = Process.GetCurrentProcess();
    private TimeSpan _cpu;
    private long _cpuAt = Stopwatch.GetTimestamp();

    internal PlaybackStallMonitor(Dispatcher dispatcher, BackgroundTaskScheduler scheduler,
        Func<bool> active, Func<string> nativeSnapshot, Func<PlaybackStallContext> sampleUi,
        Func<object> flightSnapshot)
    {
        _dispatcher = dispatcher; _scheduler = scheduler; _active = active;
        _nativeSnapshot = nativeSnapshot; _sampleUi = sampleUi;
        _flightSnapshot = flightSnapshot;
        _uiThread = Environment.CurrentManagedThreadId;
        _cpu = _process.TotalProcessorTime;
        dispatcher.Hooks.OperationStarted += OperationStarted;
        dispatcher.Hooks.OperationCompleted += OperationCompleted;
        dispatcher.Hooks.OperationAborted += OperationAborted;
        CompositionTarget.Rendering += Rendering;
        _timer = new Timer(Tick, null, 250, 250);
    }

    private void Rendering(object? sender, EventArgs args)
    { if (_active()) Volatile.Write(ref _lastFrame, Stopwatch.GetTimestamp()); }

    private void OperationStarted(object? sender, DispatcherHookEventArgs e)
    {
        if (!_active()) return;
        lock (_gate)
        {
            _operations[e.Operation] = Stopwatch.GetTimestamp();
            _operation = $"dispatcher:{e.Operation.Priority}";
        }
    }
    private void OperationAborted(object? sender, DispatcherHookEventArgs e)
    { lock (_gate) _operations.Remove(e.Operation); }
    private void OperationCompleted(object? sender, DispatcherHookEventArgs e)
    {
        long start;
        lock (_gate)
        {
            if (!_operations.Remove(e.Operation, out start)) return;
            _operation = _operations.Count == 0 ? "idle" : "nested-dispatcher-operation";
        }
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        // A 500 ms operation can begin just before the next probe and finish
        // before its queue age reaches 500 ms. Still produce its report on
        // the pool timer, never synchronously from this dispatcher hook.
        if (ms >= 500 && _active()) Interlocked.Exchange(ref _completedStall, ms);
        if (ms >= 100 && _active() && Interlocked.Increment(ref _slowOperations) <= 30)
            UiPerformanceTrace.Event("PLAYBACK_UI_OPERATION_SLOW", $"duration_ms={ms:F1} priority={e.Operation.Priority}");
    }

    private void Tick(object? unused)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try
        {
            var completedStall = Interlocked.Exchange(ref _completedStall, 0);
            if (completedStall >= 500) ReportIfDue(completedStall);
            if (!_active()) { Volatile.Write(ref _ping, 0); return; }
            var pending = Volatile.Read(ref _ping);
            if (pending != 0)
            {
                var ms = Stopwatch.GetElapsedTime(pending).TotalMilliseconds;
                var level = ms >= 1000 ? 1000 : ms >= 500 ? 500 : ms >= 250 ? 250 : ms >= 100 ? 100 : 0;
                if (level > _threshold)
                {
                    _threshold = level;
                    UiPerformanceTrace.Event("PLAYBACK_UI_STALL", $"threshold_ms={level} duration_ms={ms:F1} ui_thread={_uiThread} native=[{_nativeSnapshot()}]");
                }
                if (ms >= 500) ReportIfDue(ms);
                return;
            }
            var sent = Stopwatch.GetTimestamp();
            Volatile.Write(ref _ping, sent);
            _threshold = 0;
            _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (Volatile.Read(ref _ping) != sent) return;
                try
                {
                    if (Volatile.Read(ref _disposed) == 0 && _active())
                    {
                        Volatile.Write(ref _context, _sampleUi());
                        var ms = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                        if (ms >= 100) UiPerformanceTrace.Event("PLAYBACK_UI_STALL_RECOVERED", $"queue_wait_ms={ms:F1}");
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { UiPerformanceTrace.Event("PLAYBACK_WATCHDOG_SAMPLE_FAILED", error.ToString()); }
                finally { Interlocked.CompareExchange(ref _ping, 0, sent); }
            }));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { UiPerformanceTrace.Event("PLAYBACK_WATCHDOG_FAILED", error.ToString()); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    private void ReportIfDue(double ms)
    {
        if (_lastReport != 0 && Stopwatch.GetElapsedTime(_lastReport).TotalSeconds < 30) return;
        _lastReport = Stopwatch.GetTimestamp();
        WriteReport(ms);
    }

    private void WriteReport(double ms)
    {
        string operation;
        lock (_gate) operation = _operation;
        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        var cpuWindow = Stopwatch.GetElapsedTime(_cpuAt).TotalMilliseconds;
        var cpuPercent = cpuWindow > 0 ? (cpu - _cpu).TotalMilliseconds * 100 / cpuWindow / Environment.ProcessorCount : 0;
        _cpu = cpu; _cpuAt = Stopwatch.GetTimestamp();
        var frame = Volatile.Read(ref _lastFrame);
        var id = $"PLAYBACK-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..39];
        var memory = GC.GetGCMemoryInfo();
        var ioAvailable = GetProcessIoCounters(_process.Handle, out var io);
        var report = new
        {
            Id = id,
            Category = "Playback UI Stall",
            TimestampUtc = DateTime.UtcNow,
            ProcessId = Environment.ProcessId,
            UiThread = _uiThread,
            DurationMilliseconds = ms,
            // Native video is not WPF Rendering: this age is only composition/UI evidence.
            WpfFrameAgeMilliseconds = frame == 0 ? -1 : Stopwatch.GetElapsedTime(frame).TotalMilliseconds,
            LastUiContext = Volatile.Read(ref _context),
            Native = _nativeSnapshot(),
            FlightRecorder = _flightSnapshot(),
            Operation = operation,
            NamedOperation = UiPerformanceTrace.CurrentUiOperation,
            LastUserAction = UiPerformanceTrace.LastInputDescription,
            Scheduler = _scheduler.PlaybackDiagnosticSnapshot(),
            CpuPercentSincePreviousReport = cpuPercent,
            WorkingSetBytes = _process.WorkingSet64,
            ManagedBytes = GC.GetTotalMemory(false),
            memory.HeapSizeBytes,
            memory.FragmentedBytes,
            Gc0 = GC.CollectionCount(0) - _gc0,
            Gc1 = GC.CollectionCount(1) - _gc1,
            Gc2 = GC.CollectionCount(2) - _gc2,
            GcPauseMilliseconds = (GC.GetTotalPauseDuration() - _gcPause).TotalMilliseconds,
            LastGcPauseDurationsMilliseconds = memory.PauseDurations.ToArray().Select(pause => pause.TotalMilliseconds).ToArray(),
            Io = ioAvailable ? $"read_bytes={io.ReadBytes};write_bytes={io.WriteBytes};read_ops={io.ReadOperations};write_ops={io.WriteOperations}" : "unavailable",
            GpuFrameTime = "not exposed by the wid backend; see native renderer warnings",
            RecentEvents = UiPerformanceTrace.RecentPlaybackEvents(),
            PerformanceLog = UiPerformanceTrace.FilePath,
            AutomaticRecovery = "none: no loadfile, seek, cursor override, renderer reset or display-mode change"
        };
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fuze", "PlaybackDiagnostics");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, id + ".json");
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, file, true);
        foreach (var old in new DirectoryInfo(directory).EnumerateFiles("PLAYBACK-*.json")
            .OrderByDescending(item => item.LastWriteTimeUtc).Skip(12)) old.Delete();
        _gc0 = GC.CollectionCount(0); _gc1 = GC.CollectionCount(1); _gc2 = GC.CollectionCount(2); _gcPause = GC.GetTotalPauseDuration();
        UiPerformanceTrace.Event("PLAYBACK_STALL_DIAGNOSTIC", $"id={id} path={file} duration_ms={ms:F1}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = ReleaseTimerAsync();
        _dispatcher.Hooks.OperationStarted -= OperationStarted;
        _dispatcher.Hooks.OperationCompleted -= OperationCompleted;
        _dispatcher.Hooks.OperationAborted -= OperationAborted;
        CompositionTarget.Rendering -= Rendering;
    }

    private async Task ReleaseTimerAsync()
    {
        try { await _timer.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { UiPerformanceTrace.Event("PLAYBACK_WATCHDOG_DISPOSE_FAILED", error.ToString()); }
        finally { _process.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
