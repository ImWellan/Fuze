using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace FusePlayer.Services;

internal enum ApplicationStartupState
{
    Starting, LoadingCriticalServices, LoadingUserData, PreparingHome, FinalizingUi, Ready, Failed, Closing
}

/// <summary>UI-thread-owned readiness, not a duration-based splash timer.
/// Secondary work is released only after the input barrier has been removed.</summary>
internal sealed partial class StartupCoordinator : INotifyPropertyChanged, IDisposable
{
    private static readonly TimeSpan SlowPresentationDelay = TimeSpan.FromSeconds(35);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _watchdog;
    private readonly DispatcherTimer _slowPresentationTimer;
    private long _phaseStarted;
    private long _closeRequestedAt;
    private volatile bool _diagnosticsEnabled;
    private bool _stallReported;
    private bool _slow;
    private bool _interactive;
    private bool _visualsReady;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ConcurrentQueue<(string Name, string Detail)> _earlyDiagnostics = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private int _closeRequested;
    private int _shutdownStarted;
    private StartupResponsivenessMonitor? _responsiveness;
    private string _message = "Démarrage de Fuze…";
    private ApplicationStartupState _state;
    private readonly TaskCompletionSource _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Released => _released.Task;
    internal TimeSpan Elapsed => _clock.Elapsed;
    public ApplicationStartupState State => IsClosing ? ApplicationStartupState.Closing : _state;
    public bool IsReady => State == ApplicationStartupState.Ready;
    public bool IsInteractive => _interactive;
    public bool IsClosing => Volatile.Read(ref _closeRequested) != 0;
    public bool VisualsReady => _visualsReady;
    internal CancellationToken Cancellation => _cancellation.Token;
    public bool IsSlow => _slow;
    internal bool CriticalDataReady { get; set; }
    public bool HasFailed => State == ApplicationStartupState.Failed;
    public string Message => LocalizationService.Get(
        HasFailed || !_slow ? _message : "Fuze prend un peu plus de temps que prévu.");
    public event PropertyChangedEventHandler? PropertyChanged;

    internal StartupCoordinator()
    {
        // The recovery panel has its own grace period: keep the per-phase
        // watchdog independent, and don't wait for its next tick to show it.
        _slowPresentationTimer = new DispatcherTimer(DispatcherPriority.Background)
        { Interval = SlowPresentationDelay };
        _slowPresentationTimer.Tick += (_, _) =>
        {
            _slowPresentationTimer.Stop();
            if (IsReady || HasFailed || IsClosing) return;
            _slow = true;
            Log("STARTUP_SLOW_UI_SHOWN", $"phase={CurrentPhase}");
            CaptureSlowDiagnostic();
            Changed(nameof(IsSlow)); Changed(nameof(Message));
        };
        _watchdog = new DispatcherTimer(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(10) };
        _watchdog.Tick += (_, _) =>
        {
            if (IsClosing) return;
            if (!_stallReported && _clock.ElapsedMilliseconds - _phaseStarted >= 30_000)
            {
                _stallReported = true;
                Log("STARTUP_PHASE_SLOW",
                    $"phase={CurrentPhase} elapsed_ms={_clock.ElapsedMilliseconds - _phaseStarted} operation={Message} running=[{RunningPhaseDescription()}]");
            }
        };
        _slowPresentationTimer.Start();
        _watchdog.Start();
    }

    private void StopStartupTimers()
    {
        _watchdog.Stop();
        _slowPresentationTimer.Stop();
    }

    internal void EnableDiagnostics()
    {
        _diagnosticsEnabled = true;
        Log("STARTUP_BEGIN", $"windows_uptime_ms={Environment.TickCount64} new_process=true");
        FlushEarlyDiagnostics();
    }

    internal void PrepareVisuals(string source)
    {
        if (IsClosing) return;
        Diagnostic("STARTUP_ACCENT_READY", $"source={source} accent={ThemeService.Current.Effective.Accent}");
        _visualsReady = true;
        Changed(nameof(VisualsReady));
    }

    internal void RequestClose(string source)
    {
        // This latch/cancellation is input-thread-safe, BEFORE dispatching any
        // UI cleanup. A busy Home/constructor cannot lose the original click.
        if (Interlocked.Exchange(ref _closeRequested, 1) != 0) return;
        _closeRequestedAt = _clock.ElapsedMilliseconds;
        Diagnostic("STARTUP_CLOSE_CLICK_RECEIVED", $"source={source} phase={_state} interactive={_interactive}");
        _cancellation.Cancel();
        _released.TrySetCanceled(_cancellation.Token);
        void ApplyClosingState()
        {
            _state = ApplicationStartupState.Closing;
            _interactive = false;
            StopStartupTimers();
            _responsiveness?.Dispose();
            Changed(nameof(State)); Changed(nameof(IsClosing)); Changed(nameof(IsInteractive));
        }
        if (_dispatcher.CheckAccess()) ApplyClosingState();
        else if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(ApplyClosingState));
    }

    internal void ShutdownStarted()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        var elapsed = _clock.ElapsedMilliseconds - _closeRequestedAt;
        Diagnostic(elapsed > 50 ? "STARTUP_SHUTDOWN_DISPATCH_SLOW" : "STARTUP_SHUTDOWN_STARTED",
            $"click_to_shutdown_ms={elapsed} phase={State} non_cancelable_ui_operation_may_be_finishing={elapsed > 50}");
    }

    internal void CloseCompleted() => Log("APPLICATION_CLOSE_COMPLETED",
        $"close_ms={_clock.ElapsedMilliseconds - _closeRequestedAt}");

    internal void Phase(ApplicationStartupState state, string message)
    {
        if (HasFailed || IsClosing) return;
        Log("STARTUP_PHASE_READY",
            $"phase={State} phase_ms={_clock.ElapsedMilliseconds - _phaseStarted}");
        _state = state;
        _message = message;
        _phaseStarted = _clock.ElapsedMilliseconds;
        _stallReported = false;
        Changed(nameof(State)); Changed(nameof(Message)); Changed(nameof(IsReady));
        if (state is ApplicationStartupState.Ready or ApplicationStartupState.Failed)
            StopStartupTimers();
        Log("STARTUP_PHASE", $"phase={state} operation={message}");
    }

    internal void Fail(Exception error)
    {
        if (HasFailed || IsClosing) return;
        _interactive = false;
        _responsiveness?.Dispose();
        Changed(nameof(IsInteractive));
        Log("STARTUP_CRITICAL_FAILED", $"phase={State} error={error}");
        BeginFailureDiagnostic(error);
        Phase(ApplicationStartupState.Failed, "Fuze n’a pas pu terminer son démarrage. " + _failureSummary);
        Changed(nameof(HasFailed));
        _cancellation.Cancel(); // no later critical phase after a global UI failure
        _released.TrySetCanceled();
    }

    internal void Release(bool recoveryOnly = false)
    {
        if (!IsReady || HasFailed || IsClosing) return;
        _interactive = true;
        Changed(nameof(IsInteractive));
        _responsiveness?.Revealed();
        Log("APPLICATION_READY", recoveryOnly ? "mode=recovery input_enabled=true catalogue_read_only=true background_services=false" :
            "critical_services=true home_stable=true input_enabled=true");
        _released.TrySetResult();
    }

    internal void BeginFinalValidation(System.Windows.Threading.Dispatcher dispatcher)
    {
        if (UiPerformanceTrace.IsEnabled) _responsiveness ??= new(dispatcher);
    }

    private void Log(string name, string detail)
    {
        RememberEvent(name, detail);
        if (_diagnosticsEnabled)
            UiPerformanceTrace.Event(name, $"total_ms={_clock.ElapsedMilliseconds} {detail}");
    }
    internal void Diagnostic(string name, string detail)
    {
        RememberEvent(name, detail);
        _earlyDiagnostics.Enqueue((name, $"total_ms={_clock.ElapsedMilliseconds} {detail}"));
        if (_diagnosticsEnabled) FlushEarlyDiagnostics();
    }
    private void FlushEarlyDiagnostics()
    {
        while (_earlyDiagnostics.TryDequeue(out var entry)) UiPerformanceTrace.Event(entry.Name, entry.Detail);
    }
    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    public void Dispose()
    {
        StopStartupTimers();
        _responsiveness?.Dispose();
        _cancellation.Cancel();
        _released.TrySetCanceled();
    }
}
