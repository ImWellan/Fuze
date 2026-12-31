using System.Diagnostics;

namespace FusePlayer.Services;

internal enum PlaybackPriorityMode { Stopped, Paused, Active }

internal sealed partial class BackgroundTaskScheduler
{
    private PlaybackPriorityMode _playbackMode;
    private readonly EventWaitHandle? _sharedPlaybackPausedSignal =
        OpenActivitySignal(@"Local\Fuze.Background.PlaybackPaused.v1");

    internal PlaybackPriorityMode PlaybackMode
    {
        get { lock (_gate) return PlaybackModeLocked(); }
    }

    public void SetPlaybackMode(PlaybackPriorityMode mode)
    {
        lock (_gate)
        {
            if (_disposed || _ownsPlaybackSignal && _playbackMode == mode) return;
            InterruptIdleMaintenanceLocked();
            _playbackMode = mode;
            _playbackActive = mode == PlaybackPriorityMode.Active;
            _ownsPlaybackSignal = true;
            if (_playbackActive) _sharedPlaybackSignal?.Set();
            else _sharedPlaybackSignal?.Reset();
            if (mode == PlaybackPriorityMode.Paused) _sharedPlaybackPausedSignal?.Set();
            else _sharedPlaybackPausedSignal?.Reset();
            Emit("PLAYBACK_PRIORITY_MODE", $"mode={mode} pid={Environment.ProcessId}");
            PulseCompletionBudgetLocked();
            foreach (var queue in _queues.Values) DispatchLocked(queue);
            WakePendingOperationsLocked();
        }
    }

    private PlaybackPriorityMode PlaybackModeLocked()
    {
        if (_ownsPlaybackSignal) return _playbackMode;
        if (PlaybackBusyLocked()) return PlaybackPriorityMode.Active;
        try
        {
            return _sharedPlaybackPausedSignal?.WaitOne(0) == true
                ? PlaybackPriorityMode.Paused : PlaybackPriorityMode.Stopped;
        }
        catch (ObjectDisposedException) { return PlaybackPriorityMode.Stopped; }
    }

    private static bool IsHealthWork(Work work) => work.Kind.StartsWith("health.", StringComparison.Ordinal);

    private static bool IsPlaybackEssential(Work work) => !IsHealthWork(work) &&
        (work.AdmissionPriority == BackgroundWorkPriority.PlaybackCritical || work.Resource == BackgroundResource.Playback ||
        work.Kind is "player.session-checkpoint" or "Checkpoint historique de lecture" or
            "Persistance du checkpoint de lecture");

    // These lanes already serve the player or do not own a physical worker.
    private static bool HasPlaybackReserve(BackgroundResource resource) =>
        resource is not (BackgroundResource.Playback or BackgroundResource.Coordination);

    // Admission cannot be overridden by a task-centre priority boost or a cache profile.
    private bool DeferredByPlaybackLocked(Work work) => !IsPlaybackEssential(work) &&
        (IsHealthWork(work) || IsAtOrBelowPriority(work.AdmissionPriority, BackgroundWorkPriority.ProbableNavigation)) &&
        PlaybackModeLocked() == PlaybackPriorityMode.Active;

    private bool PlaybackCapacityBusyLocked(ResourceQueue queue, Work work) =>
        work.AdmissionPriority != BackgroundWorkPriority.Interaction && !IsPlaybackEssential(work) &&
        work.AdmissionPriority != BackgroundWorkPriority.PlaybackPrefetch &&
        work.Resource is not (BackgroundResource.Sql or BackgroundResource.Coordination) && PlaybackModeLocked() != PlaybackPriorityMode.Stopped &&
        (work.AdmissionPriority == BackgroundWorkPriority.LocalDataCompletion ? queue.ActiveNonInteractive :
            _all.Count(active => active.Resource == work.Resource && active.Started && active.SlotCounted &&
                active.SlotNonInteractive && active.AdmissionPriority != BackgroundWorkPriority.LocalDataCompletion)) >= 1;

    /// <summary>Checkpoint BETWEEN units of work, never while holding a SQL transaction,
    /// file handle, application lock, or the UI dispatcher. Running jobs keep their
    /// checkpoint and resume; playback never cancels or restarts a user's job.</summary>
    internal async Task WaitForPlaybackBudgetAsync(CancellationToken cancellation,
        BackgroundWorkPriority? priority = null)
    {
        var waiting = false;
        try
        {
            while (ShouldYieldToPlayback(priority))
            {
                if (!waiting) { waiting = true; SetPlaybackYielded(true); }
                await Task.Delay(250, cancellation).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
        }
        finally { if (waiting) SetPlaybackYielded(false); }
    }

    private bool ShouldYieldToPlayback(BackgroundWorkPriority? priority)
    {
        var work = ExecutingWork.Value;
        if (work is not null && IsPlaybackEssential(work)) return false;
        return (work is not null && IsHealthWork(work) ||
            IsAtOrBelowPriority(priority ?? CurrentPriority, BackgroundWorkPriority.ProbableNavigation)) &&
            PlaybackMode == PlaybackPriorityMode.Active;
    }

    // Synchronous filesystem/thumbnail APIs are used only by pool workers. A
    // cooperative wait here must NEVER be imported onto a WPF/event-loop thread.
    internal void YieldToPlayback(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Thread.CurrentThread.IsThreadPoolThread || SynchronizationContext.Current is not null) return;
        var waiting = false;
        try
        {
            while (ShouldYieldToPlayback(null))
            {
                if (!waiting) { waiting = true; SetPlaybackYielded(true); }
                if (cancellation.WaitHandle.WaitOne(250)) cancellation.ThrowIfCancellationRequested();
            }
        }
        finally { if (waiting) SetPlaybackYielded(false); }
    }

    private void SetPlaybackYielded(bool waiting)
    {
        if (ExecutingWork.Value is not { } work) return;
        lock (_gate)
        {
            work.PlaybackYielded = waiting;
            SetWaitLocked(work, waiting ? "WaitingForPlaybackIdle" : "",
                waiting ? "Lecture en cours — travail différé" : string.Empty);
            work.Stalled = false;
            work.LastActivityUtc = DateTime.UtcNow;
            NotifyTasksChangedLocked();
        }
    }

    // Watchdog must not wait behind the scheduler lock it is diagnosing, and
    // must not build the expensive, nested task-centre view.
    internal string PlaybackDiagnosticSnapshot()
    {
        if (!Monitor.TryEnter(_gate)) return "scheduler-lock-busy";
        try
        {
            var active = _all.Where(work => work.Started).Take(12)
                .Select(work => $"{work.Kind}/{work.Resource}/{work.AdmissionPriority}/yielded={work.PlaybackYielded}/" +
                    $"{(work.StartedUtc.HasValue ? (DateTime.UtcNow - work.StartedUtc.Value).TotalSeconds : 0):F1}s");
            var operations = _operations.Values.Where(operation => operation.State == "Running").Take(8)
                .Select(operation => $"{operation.Kind}:{operation.Stage}");
            return $"mode={_playbackMode} active=[{string.Join(';', active)}] operations=[{string.Join(';', operations)}] " +
                $"pending={_all.Count(work => !work.Started)}";
        }
        finally { Monitor.Exit(_gate); }
    }
}
