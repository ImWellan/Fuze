using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace FusePlayer.Services;

internal enum BackgroundWorkPriority
{
    Interaction,
    Visible,
    ProbableNavigation,
    UserSynchronization,
    Offscreen,
    Maintenance,
    LocalDataCompletion,
    PlaybackCritical,
    PlaybackPrefetch
}

internal enum BackgroundResource
{
    Sql,
    Disk,
    Cpu,
    Image,
    Network,
    Playback,
    Coordination
}

internal enum SafeModeComponent
{
    AutomaticAnalysis,
    Synchronization,
    Preloading,
    TmdbAutomation,
    Maintenance
}

internal sealed record BackgroundQueueSnapshot(
    IReadOnlyDictionary<BackgroundWorkPriority, int> PendingByPriority,
    int Active, double OldestWaitMs, long Cancelled, long Deduplicated);

/// <summary>
/// Bounded priority queue for non-UI work. One slot per resource is reserved
/// for important work, so prefetch/maintenance cannot saturate a resource.
/// Callbacks must honour cancellation and marshal UI updates themselves.
/// </summary>
internal sealed partial class BackgroundTaskScheduler : IDisposable
{
    internal static BackgroundTaskScheduler Shared { get; } = new();
    private static readonly AsyncLocal<BackgroundWorkPriority?> ExecutingPriority = new();
    private static readonly BackgroundWorkPriority[] PriorityOrder =
        Enum.GetValues<BackgroundWorkPriority>().OrderBy(PriorityRank).ToArray();
    private static int PriorityRank(BackgroundWorkPriority priority) => priority switch
    {
        BackgroundWorkPriority.PlaybackCritical => -1,
        BackgroundWorkPriority.PlaybackPrefetch => 3,
        BackgroundWorkPriority.LocalDataCompletion => 10,
        BackgroundWorkPriority.Maintenance => 12,
        _ => (int)priority * 2
    };
    internal static bool IsAtOrBelowPriority(BackgroundWorkPriority priority, BackgroundWorkPriority threshold) =>
        PriorityRank(priority) >= PriorityRank(threshold);
    private static bool IsLowPriority(BackgroundWorkPriority priority) =>
        IsAtOrBelowPriority(priority, BackgroundWorkPriority.Offscreen);
    internal static BackgroundWorkPriority CurrentPriority =>
        ExecutingWork.Value?.AdmissionPriority ?? ExecutingPriority.Value ?? BackgroundWorkPriority.UserSynchronization;
    internal static Action<string, string?> Trace { get; set; } =
        BackgroundSchedulerTrace.Event;

    private static void Emit(string name, string? detail)
    {
        try { Trace(name, detail); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A diagnostic subscriber must never strand the completion source
            // or keep a scheduler resource locked after successful work.
            Debug.WriteLine($"SCHEDULER_TRACE_FAILED event={name} error={error}");
        }
    }
    private sealed class ResourceQueue(int capacity)
    {
        public int Capacity { get; } = capacity;
        public int Active;
        public int ActiveNonInteractive;
        public int ActiveLow;
        public LinkedList<Work>[] Pending { get; } =
            Enumerable.Range(0, Enum.GetValues<BackgroundWorkPriority>().Length).Select(_ => new LinkedList<Work>()).ToArray();
    }

    private abstract class Work
    {
        public string Id = Guid.NewGuid().ToString("N");
        public required string Kind;
        public required BackgroundResource Resource;
        public required BackgroundWorkPriority Priority;
        // A manual priority boost must not change admission/safety policy.
        public BackgroundWorkPriority? PriorityBeforeForceStart;
        public BackgroundWorkPriority AdmissionPriority => PriorityBeforeForceStart ?? Priority;
        public bool ForceStartRequested;
        public bool IsCritical;
        public required CancellationTokenSource Cancellation;
        public string? Key;
        public long QueuedAt = Stopwatch.GetTimestamp();
        public bool Started;
        public LinkedListNode<Work>? Node;
        public bool PlaybackYielded;
        public string DeferralReason = string.Empty;
        public string WaitReasonCode = "WaitingForSchedulerWakeup";
        public DateTime? NextAttemptUtc;
        public int Attempt;
        public Work? SchedulingParent;
        public Work? CancellationPredecessor;
        public Work? BorrowedSlotFrom;
        public Work? SlotBorrower;
        public bool SlotCounted, SlotNonInteractive, SlotLow;
        public Task? Runner;
        public DateTime QueuedUtc = DateTime.UtcNow;
        public DateTime? StartedUtc;
        public DateTime? FinishedUtc;
        private string _status = "Pending";
        public DateTime GroupEnteredUtc = DateTime.UtcNow;
        public long GroupArrivalOrder = BackgroundTaskStates.NextSequence();
        public string Status
        {
            get => _status;
            set
            {
                if (BackgroundTaskStates.Category(_status) != BackgroundTaskStates.Category(value))
                { GroupEnteredUtc = DateTime.UtcNow; GroupArrivalOrder = BackgroundTaskStates.NextSequence(); }
                _status = value;
            }
        }
        public string Error = string.Empty;
        public bool Paused;
        public bool CompletedSuccessfully;
        public string? ParentTaskId;
        public string Stage = string.Empty;
        public long? Completed;
        public long? Total;
        public string Unit = "éléments";
        public string CurrentItem = string.Empty;
        public BackgroundTaskElement? Element;
        public string Worker = string.Empty;
        public DateTime LastActivityUtc = DateTime.UtcNow;
        public DateTime LastProgressUtc = DateTime.UtcNow;
        public bool Stalled;
        public int WarningCount;
        public int Consumers;
        public List<CancellationTokenRegistration> ConsumerRegistrations { get; } = [];
        public void UnregisterConsumers()
        {
            foreach (var registration in ConsumerRegistrations)
                registration.Unregister();
            ConsumerRegistrations.Clear();
        }
        public abstract Task ExecuteAsync();
        public abstract void CancelQueued();
        public abstract void PublishCompletion();
        public abstract void FailInfrastructure(Exception error);
    }

    private sealed class Work<T> : Work
    {
        public required Func<CancellationToken, Task<T>> Action;
        public TaskCompletionSource<T> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T _result = default!;
        private Exception? _failure;
        private bool _cancelled;
        public override async Task ExecuteAsync()
        {
            var previousPriority = ExecutingPriority.Value;
            var previousWork = ExecutingWork.Value;
            using var scope = EnterTaskScope(ParentTaskId ?? Id, Element ?? BackgroundTaskElementResolver.Fallback(Kind));
            ExecutingPriority.Value = AdmissionPriority;
            ExecutingWork.Value = this;
            Worker = $"{Environment.ProcessId} / thread {Environment.CurrentManagedThreadId}";
            try
            {
                Cancellation.Token.ThrowIfCancellationRequested();
                _result = await Action(Cancellation.Token).ConfigureAwait(false);
                CompletedSuccessfully = true;
                if (Total == 1 && Completed == 0 && Kind is "tmdb.json" or "tmdb.image-download" or "local-availability.media" or "local-availability.person")
                { Completed = 1; LastActivityUtc = LastProgressUtc = DateTime.UtcNow; }
                Status = WarningCount > 0 ? "CompletedWithWarnings" : "Completed";
            }
            catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
            {
                Status = "Cancelled";
                _cancelled = true;
            }
            catch (Exception error)
            {
                Status = "Failed";
                Error = error.Message;
                _failure = error;
                Emit("BACKGROUND_TASK_FAILED",
                    $"kind={Kind} key={Key} resource={Resource} error={error}");
            }
            finally
            {
                ExecutingPriority.Value = previousPriority;
                ExecutingWork.Value = previousWork;
            }
        }
        public override void CancelQueued() =>
            Completion.TrySetCanceled(Cancellation.Token);
        public override void PublishCompletion()
        {
            if (_failure is not null) Completion.TrySetException(_failure);
            else if (_cancelled) Completion.TrySetCanceled(Cancellation.Token);
            else Completion.TrySetResult(_result);
        }
        public override void FailInfrastructure(Exception error)
        { _failure = error; Error = error.Message; Status = "Failed"; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<BackgroundResource, ResourceQueue> _queues = new()
    {
        [BackgroundResource.Sql] = new(2),
        [BackgroundResource.Disk] = new(3),
        [BackgroundResource.Cpu] = new(3),
        [BackgroundResource.Image] = new(4),
        [BackgroundResource.Network] = new(3),
        [BackgroundResource.Playback] = new(2),
        // Async identity/deduplication only; never reserve a physical CPU,
        // SQL, disk or network worker across a field's awaits.
        [BackgroundResource.Coordination] = new(int.MaxValue)
    };
    private readonly Dictionary<string, Work> _deduplicated =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Work> _cancellingKeys = new(StringComparer.Ordinal);
    private readonly HashSet<Work> _all = [];
    private readonly Dictionary<object, CancellationTokenSource> _debounced = [];
    private Timer? _interactionTimer;
    private Timer? _playbackPollTimer;
    private readonly EventWaitHandle? _sharedPlaybackSignal =
        OpenActivitySignal(@"Local\Fuze.Background.Playback.v1");
    private readonly EventWaitHandle? _sharedInteractionSignal =
        OpenActivitySignal(@"Local\Fuze.Background.Interaction.v1");
    private long _lastInteractionTick;
    private bool _playbackActive;
    private bool _ownsPlaybackSignal;
    private bool _ownsInteractionSignal;
    private bool _disposed;
    private bool _safeMode;
    private readonly HashSet<SafeModeComponent> _safeModeReenabled = [];
    private long _lastMaintenanceActivityTick = Environment.TickCount64;
    private CancellationTokenSource _idleMaintenanceInterruption = new();
    private Task _idleMaintenanceCancellation = Task.CompletedTask;
    private long _cancelledCount;
    private long _deduplicatedCount;
    private long _lastBatteryCheckTick;
    private long _nextBatteryLowStartTick;
    private bool _onBattery;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private bool OnBatteryLocked()
    {
        if (Environment.TickCount64 - _lastBatteryCheckTick < 5000)
            return _onBattery;
        _lastBatteryCheckTick = Environment.TickCount64;
        try
        {
            _onBattery = GetSystemPowerStatus(out var status) &&
                status.ACLineStatus == 0;
        }
        catch (Exception error) when (error is DllNotFoundException or
                                      EntryPointNotFoundException)
        { _onBattery = false; }
        return _onBattery;
    }

    internal async Task WaitForOffscreenPermitAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool playback;
            bool battery;
            lock (_gate)
            {
                var policy = CacheProfileService.Current;
                playback = PlaybackBusyLocked();
                battery = policy.ReduceWorkOnBattery && OnBatteryLocked();
            }
            if (!playback)
            {
                if (battery) await Task.Delay(1200, token).ConfigureAwait(false);
                return;
            }
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }

    internal BackgroundQueueSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var pending = Enum.GetValues<BackgroundWorkPriority>()
                .ToDictionary(priority => priority, priority =>
                    _queues.Values.Sum(queue => queue.Pending[(int)priority].Count));
            var oldest = _queues.Values.SelectMany(queue => queue.Pending)
                .Where(items => items.First is not null)
                .Select(items => Stopwatch.GetElapsedTime(items.First!.Value.QueuedAt)
                    .TotalMilliseconds)
                .DefaultIfEmpty(0).Max();
            return new BackgroundQueueSnapshot(pending,
                _queues.Values.Sum(queue => queue.Active), oldest,
                _cancelledCount, _deduplicatedCount);
        }
    }

    public void SetSafeMode(bool active)
    {
        lock (_gate)
        {
            _safeMode = active;
            if (!active) _safeModeReenabled.Clear();
            foreach (var queue in _queues.Values) DispatchLocked(queue);
        }
    }

    public void ReenableSafeModeComponent(SafeModeComponent component)
    {
        lock (_gate)
        {
            _safeModeReenabled.Add(component);
            foreach (var queue in _queues.Values) DispatchLocked(queue);
            WakePendingOperationsLocked();
        }
    }

    private bool SuspendedInSafeMode(Work work)
    {
        if (!_safeMode) return false;
        SafeModeComponent? component = work.Kind switch
        {
            "watcher" => SafeModeComponent.AutomaticAnalysis,
            "artwork.prefetch" => SafeModeComponent.Preloading,
            "home.snapshot-save" or "backup.scheduled" =>
                SafeModeComponent.Maintenance,
            "sql.maintenance" => SafeModeComponent.Maintenance,
            _ when work.Kind.StartsWith("tmdb.", StringComparison.Ordinal) &&
                   IsLowPriority(work.AdmissionPriority) =>
                SafeModeComponent.TmdbAutomation,
            _ => null
        };
        return component.HasValue && !_safeModeReenabled.Contains(component.Value);
    }

    private static EventWaitHandle? OpenActivitySignal(string name)
    {
        try
        {
            return new EventWaitHandle(false, EventResetMode.ManualReset, name);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      PlatformNotSupportedException)
        {
            return null;
        }
    }

    public Task<T> Schedule<T>(string kind, BackgroundWorkPriority priority,
        BackgroundResource resource, Func<CancellationToken, T> action,
        string? key = null, CancellationToken cancellationToken = default,
        bool awaitCancellationCompletion = false, BackgroundTaskElement? element = null) =>
        ScheduleAsync(kind, priority, resource,
            token => Task.FromResult(action(token)), key, cancellationToken, awaitCancellationCompletion, element);

    public Task Schedule(string kind, BackgroundWorkPriority priority,
        BackgroundResource resource, Action<CancellationToken> action,
        string? key = null, CancellationToken cancellationToken = default,
        bool awaitCancellationCompletion = false, BackgroundTaskElement? element = null) =>
        Schedule(kind, priority, resource, token =>
        {
            action(token);
            return true;
        }, key, cancellationToken, awaitCancellationCompletion, element);

    public Task ScheduleAsync(string kind, BackgroundWorkPriority priority,
        BackgroundResource resource, Func<CancellationToken, Task> action,
        string? key = null, CancellationToken cancellationToken = default, BackgroundTaskElement? element = null) =>
        ScheduleAsync(kind, priority, resource, async token =>
        {
            await action(token).ConfigureAwait(false);
            return true;
        }, key, cancellationToken, element: element);

    public Task<T> ScheduleAsync<T>(string kind, BackgroundWorkPriority priority,
        BackgroundResource resource, Func<CancellationToken, Task<T>> action,
        string? key = null, CancellationToken cancellationToken = default,
        bool awaitCancellationCompletion = false, BackgroundTaskElement? element = null)
    {
        // Shared helpers must not promote opportunistic completion descendants.
        if (CurrentPriority == BackgroundWorkPriority.LocalDataCompletion)
            priority = BackgroundWorkPriority.LocalDataCompletion;
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);
        Work<T> work;
        lock (_gate)
        {
            if (_disposed)
                return Task.FromCanceled<T>(new CancellationToken(true));
            if (!string.Equals(kind, "sql.maintenance",
                    StringComparison.Ordinal))
                InterruptIdleMaintenanceLocked();
            if (key is not null && _deduplicated.TryGetValue(key, out var stale) &&
                (!_all.Contains(stale) || stale.Runner?.IsCompleted == true))
            {
                _deduplicated.Remove(key);
                Emit("BackgroundSchedulerRecoveryTriggered", $"task={stale.Id} reason=StaleDeduplicationEntry");
            }
            if (key is not null && _deduplicated.TryGetValue(key, out var existing))
            {
                var seen = new HashSet<Work>();
                for (var ancestor = ExecutingWork.Value; ancestor is not null && seen.Add(ancestor); ancestor = ancestor.SchedulingParent)
                    if (ReferenceEquals(ancestor, existing))
                    {
                        Emit("BackgroundSchedulerStallDetected", $"task={existing.Id} reason=CyclicDeduplicationDependency");
                        return Task.FromException<T>(new InvalidOperationException("Une tâche ne peut pas attendre sa propre exécution ni celle d’un ancêtre."));
                    }
                if (existing is not Work<T> shared)
                    throw new InvalidOperationException($"Conflicting task type for {key}");
                if (element is not null) { shared.Element = element; NotifyTasksChangedLocked(); }
                if (PriorityRank(priority) < PriorityRank(shared.AdmissionPriority))
                {
                    PromoteDependencyTreeLocked(shared, priority);
                    foreach (var queue in _queues.Values) DispatchLocked(queue);
                }
                Emit("BACKGROUND_TASK_DEDUPLICATED",
                    $"kind={kind} key={key} priority={priority}");
                _deduplicatedCount++;
                AttachConsumerLocked(shared, cancellationToken);
                return cancellationToken.CanBeCanceled && !awaitCancellationCompletion
                    ? shared.Completion.Task.WaitAsync(cancellationToken)
                    : shared.Completion.Task;
            }
            var source = key is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();
            // These saves are fire-and-forget and outlive the sync that refreshed
            // the UI. Keep their own priority and errors, not a catalog dependency.
            var parentTaskId = ExecutingParentTask.Value ?? ExecutingWork.Value?.Id;
            if (parentTaskId?.StartsWith("tmdb-sync:", StringComparison.Ordinal) == true &&
                kind is "player.session-checkpoint" or "home.snapshot-save")
                parentTaskId = null;
            work = new Work<T>
            {
                Kind = kind, Priority = priority, Resource = resource,
                Action = action, Key = key, Cancellation = source,
                ParentTaskId = parentTaskId,
                SchedulingParent = ExecutingWork.Value,
                CancellationPredecessor = key is not null ? _cancellingKeys.GetValueOrDefault(key) : null,
                Element = element ?? BackgroundTaskElementResolver.ForWork(kind, ExecutingElement.Value ?? ExecutingWork.Value?.Element),
                Total = kind is "tmdb.json" or "tmdb.image-download" or "local-availability.media" or "local-availability.person" ? 1 : null,
                Completed = kind is "tmdb.json" or "tmdb.image-download" or "local-availability.media" or "local-availability.person" ? 0 : null,
                Unit = kind == "tmdb.image-download" ? "image" : kind == "tmdb.json" ? "requête" : "éléments"
            };
            _all.Add(work);
            var parentId = work.ParentTaskId;
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            while (parentId is not null && ancestors.Add(parentId) && _operations.TryGetValue(parentId, out var parent))
            {
                if (parent.IsCritical) work.IsCritical = true;
                parentId = parent.ParentTaskId;
            }
            EnsureTaskWatchdogLocked();
            Emit(work.ParentTaskId is null ? "TASK_PARENT_CREATED" : "TASK_CHILD_CREATED",
                $"id={work.Id} parent={work.ParentTaskId} kind={kind}");
            Emit("TASK_DISPLAY_NAME_RESOLVED", $"id={work.Id} internal={kind} display={FriendlyName(kind)}");
            Emit("BACKGROUND_TASK_CREATED",
                $"id={work.Id} kind={kind} priority={priority} resource={resource}");
            if (ShouldTraceLifecycle(kind))
                Emit("BACKGROUND_TASK_REGISTERED",
                    $"id={work.Id} kind={kind} source=queue");
            if (key is not null)
                _deduplicated[key] = work;
            work.Node = _queues[resource].Pending[(int)work.Priority].AddLast(work);
            Emit("BACKGROUND_TASK_QUEUED",
                $"kind={kind} key={key} priority={priority} resource={resource}");
            DispatchLocked(_queues[resource]);
            NotifyTasksChangedLocked();
            if (key is not null)
                AttachConsumerLocked(work, cancellationToken);
        }
        if (key is null && cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(() => Cancel(work));
            lock (_gate)
            {
                if (_all.Contains(work))
                    work.ConsumerRegistrations.Add(registration);
                else
                    registration.Unregister();
            }
        }
        // Checkpointed workflows must not publish Paused/Completed while an
        // atomic callback is still unwinding or flushing its checkpoint.
        return cancellationToken.CanBeCanceled && !awaitCancellationCompletion
            ? work.Completion.Task.WaitAsync(cancellationToken)
            : work.Completion.Task;
    }

    private void AttachConsumerLocked(Work work, CancellationToken token)
    {
        work.Consumers++;
        if (!token.CanBeCanceled)
            return;
        var registration = token.Register(() => ReleaseConsumer(work));
        if (_all.Contains(work))
            work.ConsumerRegistrations.Add(registration);
        else
            registration.Unregister();
    }

    private void ReleaseConsumer(Work work)
    {
        lock (_gate)
        {
            if (!_all.Contains(work))
                return;
            work.Consumers--;
            if (work.Consumers <= 0)
                Cancel(work);
        }
    }

    public void NotifyInteraction()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            InterruptIdleMaintenanceLocked();
            _lastInteractionTick = Environment.TickCount64;
            _ownsInteractionSignal = true;
            _sharedInteractionSignal?.Set();
            _interactionTimer ??= new Timer(_ => ResumeAfterInteraction());
            _interactionTimer.Change(250, Timeout.Infinite);
        }
    }

    private void ResumeAfterInteraction()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var remaining = 250 - (Environment.TickCount64 - _lastInteractionTick);
            if (remaining > 0)
            {
                _interactionTimer?.Change((int)Math.Min(remaining, 250),
                    Timeout.Infinite);
                return;
            }
            if (_ownsInteractionSignal)
                _sharedInteractionSignal?.Reset();
            foreach (var queue in _queues.Values)
                DispatchLocked(queue);
        }
    }

    public void SetPlaybackActive(bool active)
    {
        SetPlaybackMode(active ? PlaybackPriorityMode.Active : PlaybackPriorityMode.Stopped);
    }

    private void InterruptIdleMaintenanceLocked()
    {
        _lastMaintenanceActivityTick = Environment.TickCount64;
        if (!_idleMaintenanceInterruption.IsCancellationRequested)
            _idleMaintenanceCancellation = ObserveMaintenanceCancellationAsync(_idleMaintenanceInterruption.CancelAsync());
    }

    private static async Task ObserveMaintenanceCancellationAsync(Task cancellation)
    {
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception error) { Emit("MAINTENANCE_CANCELLATION_FAILED", error.ToString()); }
    }

    /// <summary>Admit SQL maintenance only after sustained inactivity. The
    /// token is cancelled on the next input, playback change or queued work.</summary>
    public bool TryAcquireIdleMaintenance(TimeSpan quietPeriod,
        out CancellationToken interruption)
    {
        lock (_gate)
        {
            interruption = new CancellationToken(true);
            if (_disposed || !_idleMaintenanceCancellation.IsCompleted || _safeMode &&
                !_safeModeReenabled.Contains(SafeModeComponent.Maintenance) ||
                Environment.TickCount64 - _lastMaintenanceActivityTick <
                    quietPeriod.TotalMilliseconds ||
                PlaybackBusyLocked() || InteractionBusyLocked() ||
                _all.Count != 0)
                return false;
            if (_idleMaintenanceInterruption.IsCancellationRequested)
            {
                _idleMaintenanceInterruption.Dispose();
                _idleMaintenanceInterruption = new CancellationTokenSource();
            }
            interruption = _idleMaintenanceInterruption.Token;
            return true;
        }
    }

    private bool PlaybackBusyLocked()
    {
        if (_playbackActive)
            return true;
        try
        {
            if (_sharedPlaybackSignal?.WaitOne(0) != true)
                return false;
            // An orphaned host must not retain a signaled event after Fuze
            // crashed. The check runs only while low work is waiting.
            if (!MainAppRunning())
            {
                _sharedPlaybackSignal.Reset();
                return false;
            }
            _playbackPollTimer ??= new Timer(_ => PollPlayback());
            _playbackPollTimer.Change(1000, Timeout.Infinite);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private bool InteractionBusyLocked()
    {
        if (Environment.TickCount64 - _lastInteractionTick < 250)
            return true;
        try
        {
            if (_sharedInteractionSignal?.WaitOne(0) != true)
                return false;
            if (!MainAppRunning())
            {
                _sharedInteractionSignal.Reset();
                return false;
            }
            _playbackPollTimer ??= new Timer(_ => PollPlayback());
            _playbackPollTimer.Change(250, Timeout.Infinite);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static long _mainAppCheckAt;
    private static bool _mainAppWasRunning;
    private static bool MainAppRunning()
    {
        // Cooperative checkpoints may run once per file. Do not enumerate
        // every process for each checkpoint while the named event is set.
        if (Environment.TickCount64 - _mainAppCheckAt < 2000) return _mainAppWasRunning;
        var processes = Process.GetProcessesByName("Fuze");
        var running = processes.Length > 0;
        foreach (var process in processes)
            process.Dispose();
        _mainAppWasRunning = running;
        _mainAppCheckAt = Environment.TickCount64;
        return running;
    }

    private void PollPlayback()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            PulseCompletionBudgetLocked();
            foreach (var queue in _queues.Values)
                DispatchLocked(queue);
        }
    }

    public void Debounce(object key, TimeSpan delay,
        BackgroundWorkPriority priority, Func<CancellationToken, Task> action)
    {
        CancellationTokenSource source;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_debounced.Remove(key, out var previous))
                previous.Cancel();
            source = new CancellationTokenSource();
            _debounced[key] = source;
        }
        _ = RunDebouncedAsync(key, delay, priority, action, source);
    }

    private async Task RunDebouncedAsync(object key, TimeSpan delay,
        BackgroundWorkPriority priority, Func<CancellationToken, Task> action,
        CancellationTokenSource source)
    {
        try
        {
            await Task.Delay(delay, source.Token).ConfigureAwait(false);
            await ScheduleAsync("watcher", priority, BackgroundResource.Disk,
                async token => { await action(token).ConfigureAwait(false); return true; },
                cancellationToken: source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            Emit("BACKGROUND_TASK_FAILED",
                $"kind=watcher key={key} error={error}");
        }
        finally
        {
            lock (_gate)
                if (_debounced.TryGetValue(key, out var current) &&
                    ReferenceEquals(current, source))
                    _debounced.Remove(key);
            source.Dispose();
        }
    }

    private void DispatchLocked(ResourceQueue queue)
    {
        // Scan even at capacity: a nested child may use its ancestor's existing
        // slot. It never competes with its own parent for the reserved slot.
        while (!_disposed)
        {
            Work? chosen = null;
            Work? lender = null;
            foreach (var priority in PriorityOrder)
            {
                foreach (var item in queue.Pending[(int)priority])
                {
                    var candidateLender = FindSlotLenderLocked(item);
                    var wait = AdmissionWaitLocked(item, queue, candidateLender);
                    SetWaitLocked(item, wait.Code, wait.Reason);
                    if (wait.Code.Length != 0) continue;
                    chosen = item;
                    lender = candidateLender;
                    break;
                }
                if (chosen is not null) break;
            }
            if (chosen is null) break;
            if (chosen.Node is not null)
            {
                queue.Pending[(int)chosen.Priority].Remove(chosen.Node);
                chosen.Node = null;
            }
            var admission = chosen.AdmissionPriority;
            var forced = chosen.ForceStartRequested;
            chosen.ForceStartRequested = false;
            chosen.Priority = admission;
            chosen.PriorityBeforeForceStart = null;
            chosen.Started = true;
            chosen.Status = "Running";
            chosen.StartedUtc = DateTime.UtcNow;
            chosen.LastActivityUtc = chosen.LastProgressUtc = DateTime.UtcNow;
            SetWaitLocked(chosen, "", "");
            if (lender is not null)
            {
                chosen.BorrowedSlotFrom = lender;
                lender.SlotBorrower = chosen;
                Emit("BACKGROUND_TASK_NESTED_SLOT", $"task={chosen.Id} parent={lender.Id} resource={chosen.Resource}");
            }
            else
            {
                chosen.SlotCounted = true;
                chosen.SlotNonInteractive = admission != BackgroundWorkPriority.Interaction && !IsPlaybackEssential(chosen);
                chosen.SlotLow = IsLowPriority(admission);
                queue.Active++;
                if (chosen.SlotNonInteractive) queue.ActiveNonInteractive++;
                if (chosen.SlotLow) queue.ActiveLow++;
            }
            if (IsLowPriority(admission) && CacheProfileService.Current.ReduceWorkOnBattery && OnBatteryLocked())
                _nextBatteryLowStartTick = Environment.TickCount64 + 2000;
            Emit("BackgroundTaskStarted", $"task={chosen.Id} kind={chosen.Kind} forced={forced} priority={admission}");
            Emit("BACKGROUND_TASK_STARTED", $"id={chosen.Id} kind={chosen.Kind} priority={admission}");
            if (ShouldTraceLifecycle(chosen.Kind))
                Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={chosen.Id} kind={chosen.Kind} state=Running");
            NotifyTasksChangedLocked();
            var selected = chosen;
            selected.Runner = Task.Run(async () =>
            {
                var started = Stopwatch.GetTimestamp();
                try { await selected.ExecuteAsync().ConfigureAwait(false); }
                catch (Exception error) { selected.FailInfrastructure(error); }
                finally
                {
                    lock (_gate)
                    {
                        selected.FinishedUtc = DateTime.UtcNow;
                        try { RememberFinishedLocked(selected); }
                        catch (Exception error) { Emit("BACKGROUND_TASK_SNAPSHOT_FAILED", $"task={selected.Id} {error}"); }
                        ReleaseSlotLocked(selected);
                        ForgetLocked(selected);
                        Emit(selected.Status == "Failed" ? "BackgroundTaskFailed" : selected.Status == "Cancelled" ? "BackgroundTaskCancelled" : "BackgroundTaskCompleted",
                            $"task={selected.Id} state={selected.Status} duration_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}");
                        Emit(selected.Status switch
                        {
                            "Failed" => "BACKGROUND_TASK_FAILED",
                            "Cancelled" => "BACKGROUND_TASK_CANCELLED",
                            "CompletedWithWarnings" => "TASK_COMPLETED_WITH_WARNINGS",
                            _ => "BACKGROUND_TASK_COMPLETED"
                        }, $"id={selected.Id} kind={selected.Kind} state={selected.Status}");
                        NotifyTasksChangedLocked();
                        // Completion can unblock a parent on any resource, not
                        // only another task in this child's resource queue.
                        foreach (var pendingQueue in _queues.Values) DispatchLocked(pendingQueue);
                        WakePendingOperationsLocked();
                    }
                    selected.UnregisterConsumers();
                    selected.PublishCompletion();
                    selected.Cancellation.Dispose();
                }
            });
        }
    }

    private void Cancel(Work work)
    {
        lock (_gate)
        {
            if (!_all.Contains(work))
                return;
            // Callbacks may take service locks or complete dependent work. Never
            // execute them synchronously while the scheduler lock is held.
            var cancellation = work.Cancellation.CancelAsync();
            if (work.Started)
            {
                _ = ObserveMaintenanceCancellationAsync(cancellation);
                work.Status = "CancelRequested";
                SetWaitLocked(work, "WaitingForCancellationAcknowledgement", "Annulation — attente de libération des ressources");
                Emit("BACKGROUND_TASK_CANCEL_REQUESTED",
                    $"id={work.Id} kind={work.Kind}");
                NotifyTasksChangedLocked();
                if (work.Key is not null &&
                    _deduplicated.TryGetValue(work.Key, out var current) &&
                    ReferenceEquals(current, work))
                {
                    _deduplicated.Remove(work.Key);
                    _cancellingKeys[work.Key] = work;
                }
                return;
            }
            if (work.Node is not null)
            {
                _queues[work.Resource].Pending[(int)work.Priority].Remove(work.Node);
                work.Node = null;
            }
            work.CancelQueued();
            work.Status = "Cancelled";
            work.FinishedUtc = DateTime.UtcNow;
            if (ShouldTraceLifecycle(work.Kind))
                Emit("BACKGROUND_TASK_STATE_CHANGED",
                    $"id={work.Id} kind={work.Kind} state=Cancelled");
            RememberFinishedLocked(work);
            ForgetLocked(work);
            NotifyTasksChangedLocked();
            work.UnregisterConsumers();
            Emit("BACKGROUND_TASK_CANCELLED",
                $"kind={work.Kind} key={work.Key} reason=queued-request-cancelled");
            _cancelledCount++;
            DispatchLocked(_queues[work.Resource]);
            WakePendingOperationsLocked();
            _ = DisposeQueuedCancellationAsync(work.Cancellation, cancellation);
        }
    }

    private static async Task DisposeQueuedCancellationAsync(CancellationTokenSource source, Task cancellation)
    {
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception error) { Emit("BACKGROUND_TASK_CANCELLATION_FAILED", error.ToString()); }
        finally { source.Dispose(); }
    }

    private void ForgetLocked(Work work)
    {
        _all.Remove(work);
        if (work.Key is not null && _cancellingKeys.TryGetValue(work.Key, out var cancelling) && ReferenceEquals(cancelling, work))
            _cancellingKeys.Remove(work.Key);
        if (work.Key is not null &&
            _deduplicated.TryGetValue(work.Key, out var current) &&
            ReferenceEquals(current, work))
            _deduplicated.Remove(work.Key);
    }

    public void CancelAll()
    {
        Work[] pending;
        lock (_gate)
        {
            pending = [.. _all];
        }
        CancelDebounced();
        foreach (var work in pending)
            Cancel(work);
    }

    public void CancelDebounced()
    {
        CancellationTokenSource[] pending;
        lock (_gate)
        {
            pending = [.. _debounced.Values];
            _debounced.Clear();
        }
        foreach (var source in pending)
            try { source.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        // Stop admission before cancelling the snapshot: cancellation of one
        // queued job must not start another job during application shutdown.
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        CancelAll();
        lock (_gate)
        {
            if (_ownsPlaybackSignal)
                _sharedPlaybackSignal?.Reset();
            if (_ownsPlaybackSignal) _sharedPlaybackPausedSignal?.Reset();
            _sharedPlaybackPausedSignal?.Dispose();
            if (_ownsInteractionSignal)
                _sharedInteractionSignal?.Reset();
            _sharedPlaybackSignal?.Dispose();
            _sharedInteractionSignal?.Dispose();
            _interactionTimer?.Dispose();
            _interactionTimer = null;
            _playbackPollTimer?.Dispose();
            _playbackPollTimer = null;
            _taskChangesTimer?.Dispose();
            _taskChangesTimer = null;
            _taskWatchdogTimer?.Dispose();
            _taskWatchdogTimer = null;
            TasksChanged = null;
            _ = DisposeQueuedCancellationAsync(_idleMaintenanceInterruption, _idleMaintenanceInterruption.CancelAsync());
        }
    }
}

/// <summary>Buffered diagnostics for the separate library host/worker processes.</summary>
internal static class BackgroundSchedulerTrace
{
    private static readonly ConcurrentQueue<string> Lines = new();
    private static readonly string PathToLog = Path.Combine(
        StorageRootService.LogsRoot, $"background-tasks-{Environment.ProcessId}.log");
    private static readonly Timer FlushTimer = new(_ => Flush(), null, 1000, 1000);
    private static int _flushing;
    private static int _queued;

    static BackgroundSchedulerTrace()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        ThreadPool.QueueUserWorkItem(_ => RetainRecentLogs());
    }

    private static void RetainRecentLogs()
    {
        try
        {
            var directory = Path.GetDirectoryName(PathToLog)!;
            if (!Directory.Exists(directory)) return;
            var files = new DirectoryInfo(directory)
                .EnumerateFiles("background-tasks-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
            foreach (var old in files.Skip(14).Concat(files.Take(14).Where(
                         file => file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14))))
                if (!string.Equals(old.FullName, PathToLog,
                        StringComparison.OrdinalIgnoreCase)) old.Delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Diagnostic cleanup is never critical work.
        }
    }

    internal static void Event(string name, string? detail)
    {
        if (Interlocked.Increment(ref _queued) > 20000)
        {
            Interlocked.Decrement(ref _queued);
            return;
        }
        Lines.Enqueue($"{DateTime.UtcNow:O} {name} {detail}");
    }

    private static void Flush()
    {
        if (Interlocked.Exchange(ref _flushing, 1) != 0)
            return;
        try
        {
            if (Lines.IsEmpty)
                return;
            var batch = new StringBuilder();
            while (Lines.TryDequeue(out var line))
            {
                Interlocked.Decrement(ref _queued);
                batch.AppendLine(line);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(PathToLog)!);
            File.AppendAllText(PathToLog, batch.ToString(), Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must never affect scheduling or playback.
        }
        finally
        {
            Volatile.Write(ref _flushing, 0);
        }
    }
}
