using System.Diagnostics;

namespace FusePlayer.Services;

internal sealed record BackgroundForceStartResult(bool Accepted, string State, string Reason)
{
    internal string Message => State switch
    {
        "Started" => "Démarrée",
        "AlreadyRunning" => "Déjà en cours",
        "Queued" => "Mise en tête de file — " + Reason,
        _ => "Impossible actuellement — " + Reason
    };
}

internal sealed record BackgroundSchedulerIncident(DateTime ObservedUtc, string Details);

internal sealed partial class BackgroundTaskScheduler
{
    private BackgroundSchedulerIncident? _schedulerIncident;
    internal BackgroundSchedulerIncident? SchedulerIncident => Volatile.Read(ref _schedulerIncident);
    private long _lastQueueProgressTick = Environment.TickCount64;
    private int _schedulerRecoveries;
    private long _incidentTick;

    private void RecordSchedulerIncidentLocked(string details)
    {
        _schedulerIncident = new(DateTime.UtcNow, details);
        _incidentTick = Environment.TickCount64;
    }

    private void WakePendingOperationsLocked()
    {
        if (_operations.Values.Any(operation => operation.ResumePending && operation.State == "Pending"))
            _taskWatchdogTimer?.Change(TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    private static void MarkOperationStartRequestedLocked(Operation operation)
    {
        operation.StartRequestedTick = Environment.TickCount64;
        operation.WaitReason = "Démarrage du checkpoint — attente de confirmation";
    }

    private void SetWaitLocked(Work work, string code, string reason)
    {
        if (work.WaitReasonCode == code && work.DeferralReason == reason) return;
        work.WaitReasonCode = code;
        work.DeferralReason = reason;
        Emit("BackgroundTaskWaitReasonChanged", $"task={work.Id} code={code} reason={reason} resource={work.Resource} " +
            $"element={work.Element?.Type}:{work.Element?.Identity} request={work.Key}");
        NotifyTasksChangedLocked();
    }

    private Work? FindSlotLenderLocked(Work work)
    {
        var seen = new HashSet<Work>();
        for (var parent = work.SchedulingParent; parent is not null && seen.Add(parent); parent = parent.SchedulingParent)
            if (parent.Resource == work.Resource && _all.Contains(parent) && parent.Started &&
                !parent.Cancellation.IsCancellationRequested && parent.SlotBorrower is null &&
                (parent.SlotCounted || parent.BorrowedSlotFrom is not null)) return parent;
        return null;
    }

    private (string Code, string Reason) AdmissionWaitLocked(Work item, ResourceQueue queue, Work? lender)
    {
        if (item.Cancellation.IsCancellationRequested) return ("CancellationRequested", "Annulation demandée");
        if (item.CancellationPredecessor is { } previous && _all.Contains(previous))
            return ("WaitingForCancellationAcknowledgement", $"Libération de la précédente tâche {previous.Id}");
        if (item.Paused) return ("WaitingForUserResume", "Mise en pause");
        if (SuspendedInSafeMode(item)) return ("WaitingForSafeModePermission", "Mode sans échec");
        if (DeferredByPlaybackLocked(item)) return ("WaitingForPlaybackIdle", "Lecture active");
        if (item.Kind == "tmdb.actor-prefetch" && item.AdmissionPriority == BackgroundWorkPriority.Offscreen &&
            CatalogWorkLocked())
        {
            ArmCompletionPollLocked(500);
            return ("WaitingForCatalogSync", "La synchronisation de la médiathèque est prioritaire");
        }
        if (item.AdmissionPriority == BackgroundWorkPriority.LocalDataCompletion && lender is null &&
            _all.Any(work => work.Resource == item.Resource && work.Started && work.SlotCounted &&
                work.AdmissionPriority == BackgroundWorkPriority.LocalDataCompletion))
            return ("WaitingForConcurrencySlot", "Complétion opportuniste — une seule unité par ressource");
        var admission = item.AdmissionPriority;
        var essential = IsPlaybackEssential(item);
        var urgent = essential || item.ForceStartRequested || admission == BackgroundWorkPriority.Interaction;
        var low = IsLowPriority(admission);
        if (!urgent && low && InteractionBusyLocked()) return ("WaitingForInteractionIdle", "Interaction utilisateur");
        if (!urgent && low && CacheProfileService.Current.ReduceWorkOnBattery && OnBatteryLocked() &&
            (admission == BackgroundWorkPriority.Maintenance || Environment.TickCount64 < _nextBatteryLowStartTick))
        {
            _playbackPollTimer ??= new Timer(_ => PollPlayback());
            _playbackPollTimer.Change(2000, Timeout.Infinite);
            return ("WaitingForBatteryBudget", "Budget batterie");
        }
        // One bounded extra admission is for playback only. Maintenance may
        // be parked at a checkpoint while still owning its ordinary slot.
        var capacity = essential && HasPlaybackReserve(item.Resource) ? queue.Capacity + 1 : queue.Capacity;
        if (lender is null && (queue.Active >= capacity || !urgent &&
            (queue.ActiveNonInteractive >= queue.Capacity - 1 || PlaybackCapacityBusyLocked(queue, item) ||
             low && queue.ActiveLow >= queue.Capacity - 1)))
            return ("WaitingForConcurrencySlot", $"Ressource {item.Resource} occupée ({queue.Active}/{capacity})");
        return ("", "");
    }

    // A child can share ONE slot with its actual execution ancestor, not an
    // arbitrary operation label. Transfer ownership if a fire-and-forget parent
    // finishes first. Never release a live writer's resource on mere cancellation.
    private void ReleaseSlotLocked(Work work)
    {
        var borrower = work.SlotBorrower;
        var parent = work.BorrowedSlotFrom;
        if (borrower is not null)
        {
            borrower.BorrowedSlotFrom = parent;
            if (parent is not null) parent.SlotBorrower = borrower;
            if (work.SlotCounted)
            {
                borrower.SlotCounted = true;
                borrower.SlotNonInteractive = work.SlotNonInteractive;
                borrower.SlotLow = work.SlotLow;
            }
        }
        else
        {
            if (parent is not null) parent.SlotBorrower = null;
            if (work.SlotCounted)
            {
                var queue = _queues[work.Resource];
                queue.Active--;
                if (work.SlotNonInteractive) queue.ActiveNonInteractive--;
                if (work.SlotLow) queue.ActiveLow--;
            }
        }
        work.SlotCounted = false;
        work.SlotBorrower = work.BorrowedSlotFrom = null;
        _lastQueueProgressTick = Environment.TickCount64;
    }

    private void RecoverQueuesLocked()
    {
        var repairs = new List<string>();
        foreach (var work in _all.ToArray())
        {
            if (work.Started && work.Runner?.IsCompleted == true)
            {
                // The callback already exited: do not replay its side effects.
                if (!work.CompletedSuccessfully) work.FailInfrastructure(new InvalidOperationException("Scheduler runner exited without finalization."));
                work.FinishedUtc = DateTime.UtcNow;
                try { RememberFinishedLocked(work); }
                catch (Exception error) { Emit("BACKGROUND_TASK_SNAPSHOT_FAILED", error.ToString()); }
                ReleaseSlotLocked(work);
                ForgetLocked(work);
                work.UnregisterConsumers();
                work.PublishCompletion();
                work.Cancellation.Dispose();
                repairs.Add($"OrphanRunner:{work.Id}");
            }
            else if (!work.Started && work.Node?.List != _queues[work.Resource].Pending[(int)work.Priority])
            {
                work.Node?.List?.Remove(work.Node);
                work.Node = _queues[work.Resource].Pending[(int)work.Priority].AddFirst(work);
                repairs.Add($"LostQueueNode:{work.Id}");
            }
        }
        foreach (var pair in _deduplicated.Where(pair => !_all.Contains(pair.Value)).ToArray())
        { _deduplicated.Remove(pair.Key); repairs.Add($"OrphanDeduplication:{pair.Value.Id}"); }
        foreach (var pair in _cancellingKeys.Where(pair => !_all.Contains(pair.Value)).ToArray())
        { _cancellingKeys.Remove(pair.Key); repairs.Add($"OrphanCancellation:{pair.Value.Id}"); }
        foreach (var pair in _queues)
        {
            var owners = _all.Where(work => work.Resource == pair.Key && work.Started && work.SlotCounted).ToArray();
            var queue = pair.Value;
            if (queue.Active != owners.Length || queue.ActiveNonInteractive != owners.Count(work => work.SlotNonInteractive) ||
                queue.ActiveLow != owners.Count(work => work.SlotLow))
            {
                queue.Active = owners.Length;
                queue.ActiveNonInteractive = owners.Count(work => work.SlotNonInteractive);
                queue.ActiveLow = owners.Count(work => work.SlotLow);
                repairs.Add($"SlotOwnerMismatch:{pair.Key}");
            }
        }
        foreach (var queue in _queues.Values) DispatchLocked(queue);
        foreach (var operation in _operations.Values.Where(operation => operation.State == "Pending" &&
                     !operation.ResumePending && operation.StartRequestedTick is { } tick &&
                     Environment.TickCount64 - tick > TimeSpan.FromMinutes(2).TotalMilliseconds))
        {
            const string reason = "Le point de reprise n’a pas confirmé son démarrage — voir le Centre de santé";
            if (operation.WaitReason == reason) continue;
            operation.WaitReason = reason;
            var details = $"task={operation.Id}; kind={operation.Kind}; WaitingForCallbackAcknowledgement; " +
                $"stage={operation.Stage}; pending={_all.Count(work => !work.Started)}";
            // Never replay an opaque callback: it may already be preparing a
            // non-idempotent write. Diagnose its missing acknowledgement instead.
            RecordSchedulerIncidentLocked(details);
            Emit("BackgroundSchedulerStallDetected", details);
            NotifyTasksChangedLocked();
        }
        if (repairs.Count > 0)
        {
            _schedulerRecoveries++;
            var details = $"repairs={string.Join(';', repairs)} pending={_all.Count(work => !work.Started)} playback={PlaybackModeLocked()}";
            Emit("BackgroundSchedulerStallDetected", details);
            Emit("BackgroundSchedulerRecoveryTriggered", details);
            if (_schedulerRecoveries >= 3) RecordSchedulerIncidentLocked(details);
            NotifyTasksChangedLocked();
        }
        else if (PlaybackModeLocked() != PlaybackPriorityMode.Active &&
                 _all.Any(work => !work.Started && work.WaitReasonCode == "WaitingForConcurrencySlot") &&
                 Environment.TickCount64 - _lastQueueProgressTick > TimeSpan.FromMinutes(8).TotalMilliseconds &&
                 _all.Where(work => work.Started && work.SlotBorrower is null).All(work => work.Stalled && work.WaitReasonCode.Length == 0))
        {
            var details = $"WaitingForConcurrencySlot; pending={_all.Count(work => !work.Started)}; " +
                string.Join(';', _all.Where(work => work.Started).Select(work => $"{work.Id}:{work.Kind}:{work.LastActivityUtc:O}"));
            if (_schedulerIncident is null)
            { RecordSchedulerIncidentLocked(details); Emit("BackgroundSchedulerStallDetected", details); }
        }
        if (_schedulerIncident is not null && Environment.TickCount64 - _incidentTick > 120000 &&
            !_operations.Values.Any(operation => operation.State == "Pending" && !operation.ResumePending &&
                operation.StartRequestedTick is { } tick && Environment.TickCount64 - tick > 120000) &&
            !_all.Any(work => work.Stalled) && (_all.Count == 0 || _lastQueueProgressTick > _incidentTick))
        {
            _schedulerIncident = null;
            _schedulerRecoveries = 0;
            Emit("BackgroundSchedulerRecoveryTriggered", "Incident resolved after healthy progress");
            NotifyTasksChangedLocked();
        }
    }

    private sealed class WaitScope(BackgroundTaskScheduler owner, Work work, string oldCode, string oldReason,
        DateTime? oldRetry) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                if (owner._all.Contains(work))
                {
                    owner.SetWaitLocked(work, work.Cancellation.IsCancellationRequested ? "WaitingForCancellationAcknowledgement" : oldCode,
                        work.Cancellation.IsCancellationRequested ? "Annulation — attente de libération des ressources" : oldReason);
                    work.NextAttemptUtc = oldRetry;
                    work.LastActivityUtc = DateTime.UtcNow;
                }
        }
    }

    internal static IDisposable? EnterExternalWait(string code, string reason, TimeSpan? delay = null)
    {
        if (ExecutingWork.Value is not { } work) return null;
        var owner = Shared;
        lock (owner._gate)
        {
            var scope = new WaitScope(owner, work, work.WaitReasonCode, work.DeferralReason, work.NextAttemptUtc);
            owner.SetWaitLocked(work, code, reason);
            work.NextAttemptUtc = delay.HasValue ? DateTime.UtcNow + delay.Value : null;
            work.LastActivityUtc = DateTime.UtcNow;
            return scope;
        }
    }

    internal static void ReportNetworkAttempt(int attempt)
    {
        if (ExecutingWork.Value is not { } work) return;
        lock (Shared._gate) { work.Attempt = attempt; work.LastActivityUtc = DateTime.UtcNow; Shared.NotifyTasksChangedLocked(); }
    }
}
