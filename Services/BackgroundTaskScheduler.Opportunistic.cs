namespace FusePlayer.Services;

internal sealed partial class BackgroundTaskScheduler
{
    // Includes discovery and the intervals between two library workers. Do not
    // inspect UI-owned queue dictionaries from background threads.
    private int _catalogReservations;
    private long _deferBulkValidationUntil;

    internal void DeferBulkValidationUntil(long deadline) =>
        Volatile.Write(ref _deferBulkValidationUntil, deadline);
    private sealed class CatalogReservation(BackgroundTaskScheduler owner) : IDisposable
    {
        private BackgroundTaskScheduler? _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } scheduler)
                Interlocked.Decrement(ref scheduler._catalogReservations);
        }
    }

    internal IDisposable ReserveCatalogWork()
    {
        Interlocked.Increment(ref _catalogReservations);
        return new CatalogReservation(this);
    }

    private bool CatalogWorkLocked() => Volatile.Read(ref _catalogReservations) > 0 ||
        _operations.Values.Any(job => job.Kind == "tmdb.synchronization" &&
            job.State is "Pending" or "Running" or "PauseRequested" or "CancelRequested");

    internal bool HasCatalogWork
    {
        get { lock (_gate) return CatalogWorkLocked(); }
    }

    internal bool HasCatalogOrActorWork
    {
        get { lock (_gate) return CatalogWorkLocked() || ActorWorkLocked(); }
    }

    private bool ActorWorkLocked() => _operations.Values.Any(job =>
        job.Kind == "tmdb.actor-synchronization" && job.State is "Running" or "Pending");

    private TaskCompletionSource _completionBudgetChanged = NewBudgetSignal();
    private int _completionBudgetWaiters;
    private static TaskCompletionSource NewBudgetSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void PulseCompletionBudgetLocked()
    {
        if (_completionBudgetWaiters == 0) return;
        var previous = _completionBudgetChanged;
        _completionBudgetChanged = NewBudgetSignal();
        previous.TrySetResult();
    }

    private sealed class IndependentCompletionScope : IDisposable
    {
        private readonly BackgroundWorkPriority? _priority = ExecutingPriority.Value;
        private readonly Work? _work = ExecutingWork.Value;
        private readonly string? _parent = ExecutingParentTask.Value;
        internal IndependentCompletionScope()
        {
            ExecutingPriority.Value = BackgroundWorkPriority.LocalDataCompletion;
            ExecutingWork.Value = null;
            ExecutingParentTask.Value = null;
        }
        public void Dispose()
        {
            ExecutingPriority.Value = _priority;
            ExecutingWork.Value = _work;
            ExecutingParentTask.Value = _parent;
        }
    }
    internal static IDisposable EnterIndependentCompletionScope() => new IndependentCompletionScope();

    internal Task<T>? TryJoinCompletionRepair<T>(string key, BackgroundWorkPriority priority, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_disposed) throw new OperationCanceledException("Fermeture du planificateur.", cancellation);
            if (!_deduplicated.TryGetValue(key, out var existing) || existing is not Work<T> shared ||
                shared.Cancellation.IsCancellationRequested) return null;
            if (PriorityRank(priority) < PriorityRank(shared.AdmissionPriority))
            {
                PromoteDependencyTreeLocked(shared, priority);
                foreach (var queue in _queues.Values) DispatchLocked(queue);
            }
            AttachConsumerLocked(shared, cancellation);
            _deduplicatedCount++;
            Emit("BACKGROUND_TASK_DEDUPLICATED", $"id={shared.Id} key={key} priority={priority} source=field-repair");
            return shared.Completion.Task.WaitAsync(cancellation);
        }
    }

    // BETWEEN units only: no slot, transaction, target claim or library lock.
    internal async Task WaitForCompletionBudgetAsync(CancellationToken cancellation,
        Action<string, string>? state = null)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            Task changed;
            string code, reason;
            lock (_gate)
            {
                if (_disposed) throw new OperationCanceledException("Fermeture du planificateur.", cancellation);
                (code, reason) = CompletionWaitLocked();
                changed = _completionBudgetChanged.Task;
                if (code.Length > 0) _completionBudgetWaiters++;
            }
            if (code.Length == 0) { state?.Invoke(code, reason); return; }
            try
            {
                state?.Invoke(code, reason);
                await changed.WaitAsync(cancellation).ConfigureAwait(false);
            }
            finally { lock (_gate) _completionBudgetWaiters--; }
        }
    }

    private (string Code, string Reason) CompletionWaitLocked()
    {
        if (PlaybackModeLocked() == PlaybackPriorityMode.Active)
        {
            ArmCompletionPollLocked(1000);
            return ("WaitingForPlaybackIdle", "En attente — lecture active");
        }
        if (CatalogWorkLocked() || ActorWorkLocked())
        {
            ArmCompletionPollLocked(1000);
            return ("WaitingForCatalogSync", "La synchronisation de la médiathèque est prioritaire");
        }
        if (Environment.TickCount64 < Volatile.Read(ref _deferBulkValidationUntil))
        {
            ArmCompletionPollLocked(1000);
            return ("WaitingForCatalogQuiet", "Délai d’une minute après les associations TMDB");
        }
        if (InteractionBusyLocked())
        {
            ArmCompletionPollLocked(250);
            return ("WaitingForInteractionIdle", "En pause pour interaction utilisateur");
        }
        if (_all.Any(work => PriorityRank(work.AdmissionPriority) < PriorityRank(BackgroundWorkPriority.LocalDataCompletion) &&
                !work.Cancellation.IsCancellationRequested && (work.Started ||
                    !work.Paused && !SuspendedInSafeMode(work) && !DeferredByPlaybackLocked(work))))
            return ("WaitingForHigherPriorityTask", "En pause pour tâche prioritaire — reprise automatique");
        return ("", "");
    }
    private void ArmCompletionPollLocked(int milliseconds)
    {
        _playbackPollTimer ??= new Timer(_ => PollPlayback());
        _playbackPollTimer.Change(milliseconds, Timeout.Infinite);
    }

    private void PromoteDependencyTreeLocked(Work root, BackgroundWorkPriority priority)
    {
        var promoted = new HashSet<Work> { root };
        bool added;
        do
        {
            added = false;
            foreach (var work in _all)
                if (work.SchedulingParent is { } parent && promoted.Contains(parent)) added |= promoted.Add(work);
        } while (added);
        foreach (var work in promoted)
        {
            if (PriorityRank(work.AdmissionPriority) <= PriorityRank(priority)) continue;
            var old = work.AdmissionPriority;
            work.Node?.List?.Remove(work.Node);
            work.Node = null;
            if (work.ForceStartRequested) work.PriorityBeforeForceStart = priority;
            else work.Priority = priority;
            if (!work.Started) work.Node = _queues[work.Resource].Pending[(int)work.Priority].AddFirst(work);
            Emit("BACKGROUND_TASK_PRIORITY_CHANGED", $"id={work.Id} from={old} to={priority} shared_dependency={root.Id}");
        }
        NotifyTasksChangedLocked();
    }
}
