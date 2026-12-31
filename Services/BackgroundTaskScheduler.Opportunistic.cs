namespace FusePlayer.Services;

internal sealed partial class BackgroundTaskScheduler
{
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
