using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

// One state classification for scheduling, transport and every task-center filter.
internal enum BackgroundTaskCategory { Active, Pending, Paused, Error, Completed, Cancelled, Unknown }
internal static class BackgroundTaskStates
{
    private static long _sequence;
    internal static long NextSequence() => Interlocked.Increment(ref _sequence);
    internal static BackgroundTaskCategory Category(string state) => state switch
    {
        "Running" or "PauseRequested" or "CancelRequested" => BackgroundTaskCategory.Active,
        "Pending" or "Preparing" or "Starting" => BackgroundTaskCategory.Pending,
        "Paused" or "ResumeAvailable" => BackgroundTaskCategory.Paused,
        "Failed" or "Interrupted" => BackgroundTaskCategory.Error,
        "Completed" or "CompletedWithWarnings" => BackgroundTaskCategory.Completed,
        "Cancelled" => BackgroundTaskCategory.Cancelled,
        _ => BackgroundTaskCategory.Unknown
    };
}

internal sealed record BackgroundTaskView(
    string Id, string Name, string Kind, string State, string Priority,
    string Stage, long? Completed, long? Total,
    DateTime QueuedUtc, DateTime? StartedUtc, DateTime? FinishedUtc,
    string Error, string WaitReason, bool CanPause, bool CanCancel,
    bool CanResume, bool CanRetry, IReadOnlyList<BackgroundTaskView> Children)
{
    public bool CanForceStart { get; init; }
    public bool IsCritical { get; init; }
    public bool ForceStartRequested { get; init; }
    public string WaitReasonCode { get; init; } = "";
    public int Attempt { get; init; }
    public DateTime? NextAttemptUtc { get; init; }
    public DateTime GroupEnteredUtc { get; init; }
    public long GroupArrivalOrder { get; init; }
    public BackgroundTaskCategory Category => BackgroundTaskStates.Category(State);
    public bool IsSuccessful => Category == BackgroundTaskCategory.Completed;
    public bool IsFinal => IsSuccessful || Category == BackgroundTaskCategory.Cancelled;
    public bool IsOperational => Category is BackgroundTaskCategory.Active or BackgroundTaskCategory.Pending or
        BackgroundTaskCategory.Paused or BackgroundTaskCategory.Error;
    public bool IsActiveStep { get; init; }
    public string? ParentTaskId { get; init; }
    public string ChildTaskId => ParentTaskId is null ? string.Empty : Id;
    public IReadOnlyList<string> ChildTaskIds => Children.Select(child => child.Id).ToArray();
    public string InternalName { get; init; } = string.Empty;
    public string RequestId { get; init; } = string.Empty;
    public string Worker { get; init; } = string.Empty;
    public string CurrentItem { get; init; } = string.Empty;
    public BackgroundTaskElement? Element { get; init; }
    public string Role { get; init; } = "Required";
    public string Unit { get; init; } = "éléments";
    public DateTime? LastActivityUtc { get; init; }
    public DateTime? LastProgressUtc { get; init; }
    public bool IsStalled { get; init; }
    public int WarningCount { get; init; }
    public bool HasTotal => Total is >= 0;
    public bool HasChildren => Children.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasStage => !string.IsNullOrWhiteSpace(Stage);
    public bool ShowProgress => State is "Running" or "Pending" or "PauseRequested";
    public bool IsIndeterminate => State == "Running" && !HasTotal;
    public double Percentage => Total is > 0
        ? Math.Clamp(100d * (Completed ?? 0) / Total.Value, 0, 100) : 0;
    public string ProgressText => Total is >= 0
        ? $"{Completed ?? 0:N0} / {Total:N0} {Unit} — {Math.Max(0, Total.Value - (Completed ?? 0)):N0} restants"
        : State is "Running" or "Pending" ?
            Kind.Contains("dedup", StringComparison.Ordinal) || Kind.Contains("catalog", StringComparison.Ordinal)
                ? "Calcul du volume…" : "Analyse en cours" : string.Empty;
    public string TechnicalDetails => $"Task ID : {Id}\nParentTaskId : {ParentTaskId ?? "—"}\n" +
        $"Nom interne : {InternalName}\nRequest ID : {RequestId}\nWorker : {Worker}\n" +
        $"Rôle : {Role}\nDernière activité : {LastActivityUtc?.ToLocalTime():G}\n" +
        $"Dernière progression : {LastProgressUtc?.ToLocalTime():G}\nÉlément : {CurrentItem}\n" +
        $"Étape critique : {(IsCritical ? "Oui" : "Non")}\nPriorité forcée : {(ForceStartRequested ? "Oui" : "Non")}\n{Error}";
    public string StateLabel => State switch
    {
        "Pending" when ForceStartRequested => "Démarrage forcé demandé — " +
            (string.IsNullOrEmpty(WaitReason) ? "attente d’une ressource disponible" : WaitReason),
        "Pending" => string.IsNullOrEmpty(WaitReason) ? "En attente" :
            $"En attente — {WaitReason}",
        "Preparing" => "En préparation",
        "Starting" => "Démarrage…",
        "Running" when IsStalled => $"Semble bloquée — aucune progression depuis {Math.Max(1, (int)(DateTime.UtcNow - (LastProgressUtc ?? StartedUtc ?? QueuedUtc)).TotalMinutes)} min",
        "Running" => string.IsNullOrEmpty(WaitReason) ? "En cours" : $"En cours — {WaitReason}",
        "Paused" => "En pause",
        "PauseRequested" when IsStalled => "Pause différée — étape sans progression; examiner les détails",
        "PauseRequested" => "Mise en pause…",
        "CancelRequested" when IsStalled => "Annulation différée — opération système sans réponse",
        "CancelRequested" => "Annulation en cours…",
        "Completed" => "Terminée",
        "CompletedWithWarnings" => $"Terminée avec {Math.Max(1, WarningCount)} avertissement(s)",
        "Failed" => "Erreur",
        "Interrupted" => "Interrompue",
        "ResumeAvailable" => "Reprise disponible",
        "Cancelled" => "Annulée",
        _ => State
    };
    public string DurationText
    {
        get
        {
            var start = StartedUtc ?? QueuedUtc;
            var elapsed = (FinishedUtc ?? DateTime.UtcNow) - start;
            return elapsed.TotalMinutes >= 1
                ? $"{(int)elapsed.TotalMinutes} min {elapsed.Seconds:D2} s"
                : $"{Math.Max(0, elapsed.TotalSeconds):0} s";
        }
    }
}

/// <summary>Observable state and safe commands for scheduler-owned work.
/// External long-running workflows register their parent here while their
/// worker/checkpoint remains authoritative for actual resumability.</summary>
internal sealed partial class BackgroundTaskScheduler
{
    private static readonly AsyncLocal<string?> ExecutingParentTask = new();
    private static readonly AsyncLocal<Work?> ExecutingWork = new();
    private static readonly AsyncLocal<BackgroundTaskElement?> ExecutingElement = new();
    private static readonly TimeSpan StallThreshold = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ActiveButNoProgressThreshold = TimeSpan.FromMinutes(8);
    private sealed class TaskScope(string? previous, BackgroundTaskElement? previousElement) : IDisposable
    {
        public void Dispose() { ExecutingParentTask.Value = previous; ExecutingElement.Value = previousElement; }
    }
    internal static IDisposable EnterTaskScope(string id, BackgroundTaskElement? element = null)
    {
        var previous = ExecutingParentTask.Value;
        var previousElement = ExecutingElement.Value;
        ExecutingParentTask.Value = id;
        ExecutingElement.Value = element ?? previousElement;
        return new TaskScope(previous, previousElement);
    }

    private sealed class ElementScope(BackgroundTaskElement? previous) : IDisposable
    { public void Dispose() => ExecutingElement.Value = previous; }
    internal static IDisposable EnterElementScope(BackgroundTaskElement element)
    {
        var previous = ExecutingElement.Value;
        ExecutingElement.Value = element;
        return new ElementScope(previous);
    }

    // Names may become known only after metadata has loaded. This updates
    // presentation, not activity/progress, admission or task identity.
    internal void ReportCurrentElement(BackgroundTaskElement element)
    {
        ExecutingElement.Value = element;
        lock (_gate)
        {
            if (ExecutingWork.Value is { } work) work.Element = element;
            NotifyTasksChangedLocked();
        }
    }

    // Callbacks report only actual work/IO, not a timer heartbeat. A heartbeat
    // must never hide a stalled counter. This API also works in the worker.
    internal void ReportCurrentWork(string stage, long? completed = null,
        long? total = null, string unit = "éléments", string item = "")
    {
        lock (_gate)
        {
            if (ExecutingWork.Value is not { } work) return;
            var now = DateTime.UtcNow;
            var changed = work.Completed != completed || work.Total != total || work.Stage != stage;
            work.Stage = stage; work.Completed = completed;
            if (total is >= 0 && work.Total != total)
                Emit("TASK_VOLUME_RESOLVED", $"id={work.Id} total={total} unit={unit}");
            if (total is >= 0) work.Total = total;
            work.Unit = unit;
            if (!string.IsNullOrWhiteSpace(item)) work.CurrentItem = item;
            work.LastActivityUtc = now;
            if (changed) work.LastProgressUtc = now;
            NotifyTasksChangedLocked();
        }
    }

    internal void WarnCurrentWork(string message)
    {
        lock (_gate)
        {
            if (ExecutingWork.Value is not { } work) return;
            work.WarningCount++;
            work.Error = message;
            Emit("TASK_ITEM_FAILED", $"id={work.Id} item={work.CurrentItem} error={message}");
        }
    }

    internal void ReportParentStage(string stage, long completed, long total, string? unit = null)
    {
        if (ExecutingParentTask.Value is { } id) ReportOperation(id, stage, completed, total, unit);
    }
    internal void WarnParentOperation(string message)
    {
        if (ExecutingParentTask.Value is { } id) WarnOperation(id, message);
    }
    internal event Action? TasksChanged;
    private Timer? _taskChangesTimer;
    private bool _taskChangesPending;

    // Scheduler mutations hold _gate. Publish only a coalesced signal and let
    // subscribers request a fresh snapshot after the lock is released.
    private void NotifyTasksChangedLocked()
    {
        PulseCompletionBudgetLocked();
        if (_disposed || TasksChanged is null || _taskChangesPending) return;
        _taskChangesPending = true;
        _taskChangesTimer ??= new Timer(_ =>
        {
            Action? subscribers;
            lock (_gate)
            {
                _taskChangesPending = false;
                subscribers = _disposed ? null : TasksChanged;
            }
            try { subscribers?.Invoke(); }
            catch (Exception error)
            {
                Emit("BACKGROUND_TASK_CENTER_NOTIFY_FAILED", error.ToString());
            }
        });
        _taskChangesTimer.Change(75, Timeout.Infinite);
    }

    private sealed class Operation
    {
        public required string Id;
        public required string Kind;
        public required string Name;
        public required BackgroundWorkPriority Priority;
        private string _state = "Running";
        public DateTime GroupEnteredUtc = DateTime.UtcNow;
        public long GroupArrivalOrder = BackgroundTaskStates.NextSequence();
        public string State
        {
            get => _state;
            set
            {
                if (BackgroundTaskStates.Category(_state) != BackgroundTaskStates.Category(value))
                { GroupEnteredUtc = DateTime.UtcNow; GroupArrivalOrder = BackgroundTaskStates.NextSequence(); }
                _state = value;
            }
        }
        public string Stage = string.Empty;
        public long? Completed;
        public long? Total;
        public string Error = string.Empty;
        public DateTime QueuedUtc = DateTime.UtcNow;
        public DateTime? StartedUtc = DateTime.UtcNow;
        public DateTime? FinishedUtc;
        public Action? Pause;
        public Action? Cancel;
        public Action? Resume;
        public Action? Retry;
        public Action? PendingExecution;
        public bool IsCritical;
        public bool ForceStartRequested;
        public bool ResumePending;
        public long? StartRequestedTick;
        public bool AutomaticRestartResume;
        public bool CheckpointAvailable;
        public Func<string?>? ResumeBlockReason;
        public string WaitReason = string.Empty;
        public string WaitReasonCode = string.Empty;
        public Dictionary<string, BackgroundTaskView> Children = [];
        public bool CreateStageRows = true;
        public long LastProgressTraceTick;
        public string? ParentTaskId;
        public DateTime LastActivityUtc = DateTime.UtcNow;
        public DateTime LastProgressUtc = DateTime.UtcNow;
        public bool Stalled;
        public int Warnings;
        public int RemoteWarnings;
        public string Unit = "éléments";
        public BackgroundTaskElement? Element;
    }

    internal sealed class OperationHandle(BackgroundTaskScheduler owner, string id)
    {
        public string Id => id;
        public IDisposable EnterScope()
        {
            lock (owner._gate)
                return EnterTaskScope(id, owner._operations.GetValueOrDefault(id)?.Element);
        }
        public void SetElement(BackgroundTaskElement element)
        {
            lock (owner._gate)
                if (owner._operations.TryGetValue(id, out var operation))
                { operation.Element = element; owner.NotifyTasksChangedLocked(); }
        }
        // Preparation can be cancelled, but cannot be resumed before the
        // caller has persisted its scope and enabled a checkpoint.
        public void SetPauseAction(Action pause)
        {
            lock (owner._gate)
                if (owner._operations.TryGetValue(id, out var operation) && operation.State == "Running")
                { operation.Pause = pause; owner.NotifyTasksChangedLocked(); }
        }
        public void Report(string stage, long? completed = null,
            long? total = null, BackgroundTaskElement? element = null) => owner.ReportOperation(id, stage, completed, total, element: element);
        internal void SetBudgetWait(string code, string reason)
        {
            lock (owner._gate)
                if (owner._operations.TryGetValue(id, out var operation))
                {
                    if (operation.WaitReasonCode == code && operation.WaitReason == reason) return;
                    operation.State = code.Length == 0 ? "Running" : "Pending";
                    operation.WaitReasonCode = code;
                    operation.WaitReason = reason;
                    operation.LastActivityUtc = DateTime.UtcNow;
                    Emit("BackgroundTaskWaitReasonChanged", $"task={id} code={code} reason={reason}");
                    owner.NotifyTasksChangedLocked();
                }
        }
        public void ReportSynchronization(string text, string? libraryName = null)
        {
            // Bare file names are diagnostic context, not a new phase. Keep
            // the counted phase published by the service instead of erasing it.
            if (!text.Contains("acteur", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("épisode", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("miniature", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("image", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("affiche", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("vérification", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("analyse", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("métadonn", StringComparison.OrdinalIgnoreCase)) return;
            var stage = text.Contains("Optimisation", StringComparison.OrdinalIgnoreCase) ? "Optimisation du cache des acteurs" :
                text.Contains("acteur", StringComparison.OrdinalIgnoreCase) ? "Acteurs" :
                text.Contains("épisode", StringComparison.OrdinalIgnoreCase) ? "Épisodes" :
                text.Contains("miniature", StringComparison.OrdinalIgnoreCase) ? "Miniatures" :
                text.Contains("image", StringComparison.OrdinalIgnoreCase) || text.Contains("affiche", StringComparison.OrdinalIgnoreCase) ? "Images" :
                text.Contains("vérification", StringComparison.OrdinalIgnoreCase) || text.Contains("analyse", StringComparison.OrdinalIgnoreCase) ? "Vérification" :
                text.Contains("métadonn", StringComparison.OrdinalIgnoreCase) ? "Métadonnées" : "Synchronisation";
            var match = Regex.Match(text, @"(?<done>\d[\d\s\u00A0]*)\s*/\s*(?<total>\d[\d\s\u00A0]*)");
            static long? Parse(string value) => long.TryParse(value.Replace(" ", "").Replace("\u00A0", ""),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;
            Report(libraryName is null ? stage : $"{libraryName} — {stage}",
                match.Success ? Parse(match.Groups["done"].Value) : null,
                match.Success ? Parse(match.Groups["total"].Value) : null);
        }
        public void Complete() => owner.FinishOperation(id, "Completed", "");
        public void Warn(string message) => owner.WarnOperation(id, message);
        public void ImportChildren(IReadOnlyList<BackgroundTaskView> children, int warnings = 0) => owner.ImportOperationChildren(id, children, warnings);
        public void Fail(string message) => owner.FinishOperation(id, "Failed", message);
        public void Paused() => owner.FinishOperation(id, "Paused", "");
        public void Interrupted() => owner.FinishOperation(id, "Interrupted", "");
        public void Cancelled() => owner.FinishOperation(id, "Cancelled", "");
        public void SetCheckpointAvailable(bool available)
        {
            lock (owner._gate)
                if (owner._operations.TryGetValue(id, out var operation))
                { operation.CheckpointAvailable = available; owner.NotifyTasksChangedLocked(); }
        }
    }

    private readonly Dictionary<string, Operation> _operations =
        new(StringComparer.Ordinal);
    private readonly List<BackgroundTaskView> _recentTasks = [];
    private Timer? _taskWatchdogTimer;
    private static readonly TimeSpan TaskRetention = TimeSpan.FromMinutes(30);

    internal OperationHandle BeginOperation(string id, string kind, string name,
        BackgroundWorkPriority priority, Action? pause = null,
        Action? cancel = null, Action? resume = null, Action? retry = null,
        bool isCritical = false, Func<string?>? resumeBlockReason = null,
        DateTime? queuedUtc = null, bool requirePending = false, bool createStageRows = true,
        BackgroundTaskElement? element = null)
    {
        if (CurrentPriority == BackgroundWorkPriority.LocalDataCompletion)
            priority = BackgroundWorkPriority.LocalDataCompletion;
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BackgroundTaskScheduler));
            // Admission and cancellation must be atomic. A resumable workflow
            // cannot recreate a job cancelled between the watchdog and entry.
            if (requirePending && (!_operations.TryGetValue(id, out var pending) || pending.State != "Pending"))
                throw new OperationCanceledException("L’opération n’est plus en attente de démarrage.");
            EnsureTaskWatchdogLocked();
            _recentTasks.RemoveAll(item => item.Id == id);
            var forced = !isCritical && _operations.TryGetValue(id, out var previous) &&
                previous.State == "Pending" && previous.ForceStartRequested;
            _operations[id] = new Operation
            {
                Id = id, Kind = kind, Name = name,
                Element = element ?? ExecutingElement.Value,
                QueuedUtc = queuedUtc ?? DateTime.UtcNow,
                Priority = priority,
                ForceStartRequested = false,
                Pause = pause, Cancel = cancel, Resume = resume, Retry = retry,
                IsCritical = isCritical || ExecutingParentTask.Value is { } parentId &&
                    _operations.TryGetValue(parentId, out var parent) && parent.IsCritical,
                ResumeBlockReason = resumeBlockReason,
                CreateStageRows = createStageRows,
                ParentTaskId = ExecutingParentTask.Value
            };
            Emit(ExecutingParentTask.Value is null ? "TASK_PARENT_CREATED" : "TASK_CHILD_CREATED",
                $"id={id} parent={ExecutingParentTask.Value} kind={kind}");
            Emit("BACKGROUND_TASK_CREATED", $"id={id} kind={kind} priority={priority}");
            Emit("BACKGROUND_TASK_REGISTERED", $"id={id} kind={kind} source=operation");
            Emit("BACKGROUND_TASK_STARTED", $"id={id} kind={kind}");
            if (forced) Emit("BackgroundTaskStarted", $"task={id} forced_request_consumed=true");
            Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=Running");
            NotifyTasksChangedLocked();
        }
        return new OperationHandle(this, id);
    }

    internal void RegisterResumableOperation(string id, string kind,
        string name, BackgroundWorkPriority priority, Action resume,
        string stage = "Checkpoint enregistré", bool autoResumeOnRestart = false,
        Func<string?>? resumeBlockReason = null, bool checkpointAvailable = true,
        Action? retry = null, Action? cancel = null,
        DateTime? queuedUtc = null, long? completed = null, long? total = null,
        BackgroundTaskElement? element = null)
    {
        lock (_gate)
        {
            if (_disposed || _operations.ContainsKey(id)) return;
            _operations[id] = new Operation
            {
                Id = id, Kind = kind, Name = name, Priority = priority,
                Element = element ?? ExecutingElement.Value,
                QueuedUtc = queuedUtc ?? DateTime.UtcNow, Completed = completed, Total = total,
                State = !checkpointAvailable ? "Interrupted" : autoResumeOnRestart ? "Pending" : "ResumeAvailable",
                Stage = stage, Resume = resume, Retry = retry, Cancel = cancel,
                ResumePending = autoResumeOnRestart, AutomaticRestartResume = autoResumeOnRestart,
                CheckpointAvailable = checkpointAvailable,
                ResumeBlockReason = resumeBlockReason,
                WaitReason = autoResumeOnRestart ? "En attente de reprise depuis le checkpoint" : string.Empty,
                StartedUtc = null
            };
            EnsureTaskWatchdogLocked();
            if (autoResumeOnRestart)
                _taskWatchdogTimer!.Change(TimeSpan.Zero, TimeSpan.FromSeconds(10));
            Emit("BACKGROUND_TASK_REGISTERED", $"id={id} kind={kind} state=ResumeAvailable");
            NotifyTasksChangedLocked();
        }
    }

    internal void ForgetOperation(string id)
    {
        lock (_gate)
        {
            _operations.Remove(id);
            _recentTasks.RemoveAll(item => item.Id == id);
        }
    }

    internal bool IsOperationPending(string id)
    {
        lock (_gate) return !_disposed && _operations.TryGetValue(id, out var operation) && operation.State == "Pending";
    }

    // Called after a resumable worker has yielded its resources. Never
    // overwrite an explicit pause/cancel that arrived while it was unwinding.
    internal bool TryRequeueRunningCheckpoint(string id)
    {
        lock (_gate)
        {
            if (_disposed || !_operations.TryGetValue(id, out var operation) ||
                operation.State != "Running" || !operation.CheckpointAvailable || operation.Resume is null)
                return false;
            operation.State = "Pending";
            operation.AutomaticRestartResume = true;
            operation.ResumePending = true;
            operation.StartRequestedTick = null;
            operation.WaitReason = ResumeWaitReasonLocked(operation);
            NotifyTasksChangedLocked();
            WakePendingOperationsLocked();
            return true;
        }
    }

    internal void DeferTaskExecution(string id, string reason)
    {
        lock (_gate)
            if (!_disposed && _operations.TryGetValue(id, out var operation) && operation.State == "Pending")
            {
                operation.ResumePending = true;
                operation.StartRequestedTick = null;
                operation.WaitReason = reason;
                NotifyTasksChangedLocked();
                WakePendingOperationsLocked();
            }
    }

    internal void ResetResumeAvailable(string id, string stage = "Checkpoint enregistré")
    {
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation) ||
                operation.Resume is null || operation.State != "Pending") return;
            // An automatically restored pause stays queued until its required
            // conditions become valid; an explicit resume remains user-controlled.
            // Initialization/mandatory-backup failure requires explicit recovery,
            // not repeated automatic dialogs every watchdog tick.
            operation.AutomaticRestartResume = false;
            operation.ResumePending = false;
            operation.State = operation.CheckpointAvailable ? "ResumeAvailable" : "Interrupted";
            operation.WaitReason = stage;
            operation.Stage = stage;
            Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=ResumeAvailable");
            NotifyTasksChangedLocked();
        }
    }

    internal void SetOperationCancelable(string id, bool cancelable)
    {
        lock (_gate)
            if (_operations.TryGetValue(id, out var operation) && !cancelable)
            {
                operation.Cancel = null;
                operation.IsCritical = true;
                NotifyTasksChangedLocked();
            }
    }

    private void WarnOperation(string id, string message)
    {
        lock (_gate)
            if (_operations.TryGetValue(id, out var operation))
            {
                operation.Warnings++;
                operation.Error = message;
                Emit("TASK_ITEM_FAILED", $"id={id} error={message}");
                NotifyTasksChangedLocked();
            }
    }

    private void ImportOperationChildren(string id, IReadOnlyList<BackgroundTaskView> children, int warnings)
    {
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation)) return;
            operation.RemoteWarnings = Math.Max(operation.RemoteWarnings, warnings);
            foreach (var child in children.Take(100))
            {
                if (child.ParentTaskId != id) continue;
                // Synthetic stage IDs are shared across processes, so a
                // transported stage updates rather than duplicates the UI row.
                var key = child.Id == $"{id}:{child.Name}" ? child.Name : child.Id;
                operation.Children[key] = child with
                { CanPause = false, CanCancel = false, CanResume = false, CanRetry = false, CanForceStart = false };
            }
            var newest = children.MaxBy(child => child.LastActivityUtc);
            if (newest?.LastActivityUtc > operation.LastActivityUtc)
                operation.LastActivityUtc = newest.LastActivityUtc.Value;
            if (children.Any(child => child.LastProgressUtc > operation.LastProgressUtc))
                operation.LastProgressUtc = children.Max(child => child.LastProgressUtc)!.Value;
            NotifyTasksChangedLocked();
        }
    }

    private static bool DetectStall(string id, string state, DateTime activity,
        DateTime progress, bool previous, DateTime now)
    {
        var stalled = state is "Running" or "CancelRequested" or "PauseRequested" &&
            (now - activity >= StallThreshold || now - progress >= ActiveButNoProgressThreshold);
        if (stalled != previous)
            Emit(stalled ? "TASK_PROGRESS_STALLED" : "TASK_STALL_RECOVERED",
                $"id={id} state={state} last_activity={activity:O} last_progress={progress:O}");
        return stalled;
    }

    private void EnsureTaskWatchdogLocked() => _taskWatchdogTimer ??= new Timer(_ =>
    {
        List<(string Id, Action Resume)> ready = [];
        try
        {
        lock (_gate)
        {
            if (_disposed) return;
            var now = DateTime.UtcNow;
            var changed = false;
            foreach (var operation in _operations.Values)
            {
                if (operation.ResumePending && operation.State == "Pending" &&
                    (operation.PendingExecution ?? operation.Resume) is { } pendingExecution)
                {
                    var previousWait = operation.WaitReason;
                    operation.WaitReason = ResumeWaitReasonLocked(operation);
                    changed |= previousWait != operation.WaitReason;
                    if (operation.WaitReason.Length == 0)
                    {
                        operation.ResumePending = false;
                        MarkOperationStartRequestedLocked(operation);
                        ready.Add((operation.Id, pendingExecution));
                    }
                }
                RefreshChildActivityLocked(operation);
                var stalled = DetectStall(operation.Id, operation.State, operation.LastActivityUtc, operation.LastProgressUtc, operation.Stalled, now);
                changed |= stalled != operation.Stalled; operation.Stalled = stalled;
                foreach (var key in operation.Children.Keys.ToArray())
                {
                    var child = operation.Children[key];
                    if (key == operation.Stage && child.Id == $"{operation.Id}:{operation.Stage}")
                        child = child with { LastActivityUtc = operation.LastActivityUtc,
                            LastProgressUtc = operation.LastProgressUtc };
                    var childStalled = DetectStall(child.Id, child.State,
                        child.LastActivityUtc ?? child.StartedUtc ?? child.QueuedUtc,
                        child.LastProgressUtc ?? child.StartedUtc ?? child.QueuedUtc, child.IsStalled, now);
                    if (childStalled != child.IsStalled) changed = true;
                    operation.Children[key] = child with { IsStalled = childStalled };
                }
            }
            foreach (var work in _all)
            {
                var stalled = !work.PlaybackYielded &&
                    !(work.AdmissionPriority == BackgroundWorkPriority.LocalDataCompletion && PlaybackModeLocked() == PlaybackPriorityMode.Active) &&
                    DetectStall(work.Id, work.Status, work.LastActivityUtc, work.LastProgressUtc, work.Stalled, now);
                changed |= stalled != work.Stalled; work.Stalled = stalled;
            }
            RecoverQueuesLocked();
            if (changed || ready.Count > 0) NotifyTasksChangedLocked();
        }
        // Checkpoint callbacks (often UI dispatchers) never run under the queue lock.
        foreach (var item in ready)
            try { if (IsOperationPending(item.Id)) item.Resume(); }
            catch (Exception error) { FinishOperation(item.Id, "Failed", error.Message); }
        }
        catch (Exception error) { Emit("BACKGROUND_SCHEDULER_WATCHDOG_FAILED", error.ToString()); }
    }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

    private void RefreshChildActivityLocked(Operation operation)
    {
        var children = operation.Children.Values.Select(child =>
                (Activity: child.LastActivityUtc, Progress: child.LastProgressUtc))
            .Concat(_all.Where(work => work.ParentTaskId == operation.Id).Select(work =>
                (Activity: (DateTime?)work.LastActivityUtc, Progress: (DateTime?)work.LastProgressUtc)))
            .Concat(_operations.Values.Where(child => child.ParentTaskId == operation.Id).Select(child =>
                (Activity: (DateTime?)child.LastActivityUtc, Progress: (DateTime?)child.LastProgressUtc)));
        foreach (var child in children)
        {
            if (child.Activity > operation.LastActivityUtc) operation.LastActivityUtc = child.Activity.Value;
            if (child.Progress > operation.LastProgressUtc) operation.LastProgressUtc = child.Progress.Value;
        }
    }

    private void ReportOperation(string id, string stage, long? completed,
        long? total, string? unit = null, BackgroundTaskElement? element = null)
    {
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation) ||
                operation.State is not ("Running" or "Pending")) return;
            if (operation.State == "Pending")
            {
                operation.State = "Running";
                operation.StartedUtc ??= DateTime.UtcNow;
                Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=Running");
            }
            var changedStage = !string.Equals(operation.Stage, stage,
                StringComparison.Ordinal);
            if (changedStage && operation.Stage.Length > 0 &&
                operation.Children.TryGetValue(operation.Stage, out var previous))
                operation.Children[operation.Stage] = previous with
                { State = "Completed", FinishedUtc = DateTime.UtcNow };
            var nowUtc = DateTime.UtcNow;
            if (changedStage || completed is not null && operation.Completed != completed)
                operation.LastProgressUtc = nowUtc;
            operation.LastActivityUtc = nowUtc;
            operation.Stage = stage;
            if (unit is not null || changedStage)
                operation.Unit = unit ?? (stage.Contains("acteur", StringComparison.OrdinalIgnoreCase) ? "acteurs" :
                    stage.Contains("Vérification", StringComparison.OrdinalIgnoreCase) ? "fichiers / médias" : "éléments");
            // Text-only progress reports must not erase a previously resolved
            // volume in the same stage (the old UI did exactly that).
            if (changedStage || completed is not null) operation.Completed = completed;
            if (changedStage || total is not null) operation.Total = total is >= 0 ? total : null;
            if (total is >= 0 && (changedStage || !operation.Children.TryGetValue(stage, out var previousVolume) || previousVolume.Total != total))
                Emit("TASK_VOLUME_RESOLVED", $"id={id} stage={stage} total={total}");
            if (operation.CreateStageRows && !operation.Children.ContainsKey(stage))
            {
                operation.Children[stage] = new BackgroundTaskView(
                    $"{id}:{stage}", stage, operation.Kind, "Running",
                    PriorityLabel(operation.Priority), "", completed, operation.Total,
                    DateTime.UtcNow, DateTime.UtcNow, null, "", "",
                    false, false, false, false, [])
                { ParentTaskId = id, LastActivityUtc = nowUtc, LastProgressUtc = nowUtc, InternalName = stage, Unit = operation.Unit,
                    Element = BackgroundTaskElementResolver.Stage(element ?? operation.Element, operation.Kind, stage),
                    CurrentItem = BackgroundTaskElementResolver.Display(operation.Kind,
                        BackgroundTaskElementResolver.Stage(element ?? operation.Element, operation.Kind, stage)) };
                Emit("TASK_CHILD_CREATED", $"id={id}:{stage} parent={id} stage={stage}");
            }
            else if (operation.CreateStageRows)
                operation.Children[stage] = operation.Children[stage] with
                { State = "Running", FinishedUtc = null, Completed = operation.Completed, Total = operation.Total,
                    LastActivityUtc = nowUtc, LastProgressUtc = operation.LastProgressUtc, Unit = operation.Unit,
                    Element = BackgroundTaskElementResolver.Stage(element ?? operation.Element, operation.Kind, stage),
                    CurrentItem = BackgroundTaskElementResolver.Display(operation.Kind,
                        BackgroundTaskElementResolver.Stage(element ?? operation.Element, operation.Kind, stage)) };
            var now = Environment.TickCount64;
            if (changedStage || now - operation.LastProgressTraceTick >= 1000)
            {
                operation.LastProgressTraceTick = now;
                Emit("BACKGROUND_TASK_PROGRESS",
                    $"id={id} stage={stage} completed={completed?.ToString() ?? "unknown"} " +
                    $"total={total?.ToString() ?? "unknown"}");
            }
            NotifyTasksChangedLocked();
        }
    }

    private void FinishOperation(string id, string state, string error)
    {
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation)) return;
            // Preserve completed steps inside their authoritative parent before
            // ordinary recent-task retention expires during a long sync.
            foreach (var finishedChild in _recentTasks.Where(child => child.ParentTaskId == id))
                operation.Children[finishedChild.Id] = finishedChild;
            if (state == "Completed")
            {
                operation.Warnings = Math.Max(operation.RemoteWarnings, operation.Warnings +
                    _recentTasks.Where(child => child.ParentTaskId == id).Sum(child => child.WarningCount));
                if (operation.Warnings > 0 && operation.Error.Length == 0)
                    operation.Error = "Certaines ressources secondaires nécessitent une nouvelle tentative. Voir les étapes et les détails.";
                // Cache maintenance is noncritical; required unfinished work
                // must never be silently declared complete.
                var unfinished = operation.Children.Values.Where(child => child.Role == "Required" &&
                    child.State is "Running" or "Pending").ToArray();
                if (unfinished.Any(child => child.Id != $"{id}:{operation.Stage}"))
                { state = "Failed"; error = "Une étape obligatoire n’est pas terminée. Examiner les détails."; }
                else if (_all.Any(work => work.ParentTaskId == id && work.Kind != "tmdb.actor-cache-dedup" &&
                                      work.Status is "Running" or "Pending"))
                { state = "Failed"; error = "Une tâche obligatoire est encore active."; }
                else if (operation.Warnings > 0 || operation.Children.Values.Any(child =>
                             child.State is "Failed" or "CompletedWithWarnings"))
                    state = "CompletedWithWarnings";
            }
            operation.State = state;
            if (!string.IsNullOrEmpty(error)) operation.Error = error;
            operation.FinishedUtc = DateTime.UtcNow;
            Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state={state}");
            if (operation.Stage.Length > 0 &&
                operation.Children.TryGetValue(operation.Stage, out var child))
                operation.Children[operation.Stage] = child with
                { State = state, FinishedUtc = operation.FinishedUtc };
            Emit(state switch
            {
                "Completed" => "BACKGROUND_TASK_COMPLETED",
                "CompletedWithWarnings" => "TASK_COMPLETED_WITH_WARNINGS",
                "Failed" => "BACKGROUND_TASK_FAILED",
                "Paused" => "BACKGROUND_TASK_PAUSED",
                "Cancelled" => "BACKGROUND_TASK_CANCELLED",
                _ => "BACKGROUND_TASK_INTERRUPTED"
            }, $"id={id} kind={operation.Kind} stage={operation.Stage}");
            WakePendingOperationsLocked();
            if (state is "Paused" or "ResumeAvailable" ||
                state == "Failed" && (operation.Retry is not null || operation.Resume is not null))
            {
                NotifyTasksChangedLocked();
                return;
            }
            _recentTasks.Add(ToView(operation));
            _operations.Remove(id);
            PruneRecentLocked();
            NotifyTasksChangedLocked();
            WakePendingOperationsLocked();
        }
    }

    internal IReadOnlyList<BackgroundTaskView> GetOperationsSnapshot(params string[] kinds)
    {
        lock (_gate)
        {
            PruneRecentLocked();
            // Simplified views need authoritative operation state, not the
            // task center's capped, grouped/flattened visual hierarchy.
            return _operations.Values.Where(operation => kinds.Contains(operation.Kind, StringComparer.Ordinal))
                .Select(ToView).Concat(_recentTasks.Where(task => kinds.Contains(task.Kind, StringComparer.Ordinal)))
                .ToArray();
        }
    }

    internal IReadOnlyList<BackgroundTaskView> GetTasksSnapshot()
    {
        lock (_gate)
        {
            PruneRecentLocked();
            var now = DateTime.UtcNow;
            foreach (var operation in _operations.Values)
            {
                RefreshChildActivityLocked(operation);
                operation.Stalled = DetectStall(operation.Id, operation.State,
                    operation.LastActivityUtc, operation.LastProgressUtc, operation.Stalled, now);
            }
            foreach (var work in _all)
                work.Stalled = !work.PlaybackYielded && DetectStall(work.Id, work.Status,
                    work.LastActivityUtc, work.LastProgressUtc, work.Stalled, now);
            var flat = _operations.Values.Select(ToView)
                .Concat(_all.Where(work => IsVisible(work, now)).Select(ToView))
                .Concat(_recentTasks).ToArray();
            // Only a category transition assigns a new arrival sequence.
            var byId = flat.GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.Last());
            BackgroundTaskView Group(BackgroundTaskView parent, HashSet<string> ancestors)
            {
                if (!ancestors.Add(parent.Id)) return parent with { Children = [] };
                var children = parent.Children.Concat(flat.Where(child => child.ParentTaskId == parent.Id))
                    .Where(child => !parent.IsFinal || child.IsFinal || child.Category == BackgroundTaskCategory.Error)
                    .GroupBy(child => child.Id).Select(group => group.Last())
                    .OrderBy(child => child.QueuedUtc).Select(child => Group(child, ancestors)).ToArray();
                ancestors.Remove(parent.Id);
                var active = children.Where(child => child.State == "Running")
                    .OrderBy(child => child.Role == "PostSyncMaintenance" ? 1 : 0)
                    .ThenByDescending(child => child.LastActivityUtc).FirstOrDefault();
                children = children.Select(child => child with
                    { IsActiveStep = parent.Category == BackgroundTaskCategory.Active && child.Id == active?.Id &&
                        !child.Children.Any(step => step.Category == BackgroundTaskCategory.Active) }).ToArray();
                return parent.State == "Running" && active is not null
                    ? parent with { Children = children, Stage = active.Name, Completed = active.Completed, Total = active.Total, Unit = active.Unit }
                    : parent with { Children = children };
            }
            var roots = flat.Where(item => item.ParentTaskId is null || !byId.TryGetValue(item.ParentTaskId, out var parent) ||
                parent.IsFinal && item.Category is BackgroundTaskCategory.Active or BackgroundTaskCategory.Pending or BackgroundTaskCategory.Paused)
                .OrderBy(item => item.Category).ThenBy(item => item.GroupArrivalOrder)
                .ThenBy(item => item.GroupEnteredUtc).Take(100).Select(item => Group(item, [])).ToList();
            // Never blend successful checks into an active root in the All view.
            var availability = roots.Where(item => item.IsSuccessful &&
                item.Kind.StartsWith("local-availability.", StringComparison.Ordinal)).ToArray();
            if (availability.Length > 1)
            {
                var first = availability[0];
                var finished = availability.Count(item => item.State is "Completed" or "CompletedWithWarnings" or "Failed" or "Cancelled");
                var warnings = availability.Count(item => item.State is "Failed" or "CompletedWithWarnings");
                var aggregate = first with { Id = "local-availability:group", Name = "Vérifications de disponibilité locale récentes",
                    Completed = finished, Total = availability.Length, Unit = "vérifications", Children = [], WarningCount = warnings,
                    State = warnings > 0 ? "CompletedWithWarnings" : "Completed",
                    GroupEnteredUtc = availability.Max(item => item.GroupEnteredUtc),
                    GroupArrivalOrder = availability.Max(item => item.GroupArrivalOrder),
                    CanForceStart = false, CanPause = false, CanCancel = false, CanResume = false, CanRetry = false };
                aggregate = aggregate with { Children = availability.Select(child => child with { ParentTaskId = aggregate.Id }).ToArray() };
                roots.RemoveAll(item => availability.Contains(item));
                roots.Add(aggregate);
            }
            return roots.OrderBy(item => item.Category).ThenBy(item => item.GroupArrivalOrder)
                .ThenBy(item => item.GroupEnteredUtc).ToArray();
        }
    }

    private string ResumeWaitReasonLocked(Operation operation)
    {
        if (operation.AutomaticRestartResume && _safeMode)
            return "Mode sans échec — reprise automatique suspendue";
        if (operation.Kind.StartsWith("health.", StringComparison.Ordinal) && PlaybackModeLocked() == PlaybackPriorityMode.Active)
            return "Lecture en cours";
        if (operation.AutomaticRestartResume && PlaybackBusyLocked()) return "Lecture en cours";
        if (operation.AutomaticRestartResume && InteractionBusyLocked()) return "Interaction utilisateur";
        try { return operation.ResumeBlockReason?.Invoke() ?? string.Empty; }
        catch (Exception error)
        {
            Emit("BACKGROUND_TASK_RESUME_DEFERRED", $"id={operation.Id} error={error.Message}");
            return "Vérification du checkpoint indisponible";
        }
    }

    internal bool RequestTaskForceStart(string id) => ForceStart(id).Accepted;

    internal BackgroundForceStartResult ForceStart(string id)
    {
        Emit("BackgroundTaskForceStartRequested", $"task={id}");
        var result = ForceStartCore(id);
        Emit(result.State is "Started" or "AlreadyRunning" ? "BackgroundTaskForceStartDecision" : "BackgroundTaskForceStartBlocked",
            $"task={id} decision={result.State} reason={result.Reason}");
        return result;
    }

    private BackgroundForceStartResult ForceStartCore(string id)
    {
        Action? execute = null;
        BackgroundForceStartResult result;
        lock (_gate)
        {
            if (_disposed) return new(false, "Blocked", "Planificateur en fermeture");
            if (_operations.TryGetValue(id, out var operation))
            {
                if (operation.State == "Running") return new(true, "AlreadyRunning", "");
                if (operation.IsCritical || operation.State != "Pending" || !operation.ResumePending)
                    return new(false, "Blocked", "Étape critique ou checkpoint indisponible");
                var previous = operation.Priority;
                var before = operation.WaitReason;
                operation.ForceStartRequested = true;
                operation.Priority = BackgroundWorkPriority.Interaction;
                operation.WaitReason = ResumeWaitReasonLocked(operation);
                if (operation.WaitReason.Length == 0)
                {
                    execute = operation.PendingExecution ?? operation.Resume;
                    if (execute is null) return new(false, "Blocked", "Point de reprise absent");
                    operation.ResumePending = false;
                    MarkOperationStartRequestedLocked(operation);
                }
                WakePendingOperationsLocked();
                result = new(true, "Queued", operation.WaitReason);
                Emit("BackgroundTaskForceStartDecision",
                    $"task={id} old_priority={previous} wait_before={before} wait_after={operation.WaitReason} playback={PlaybackModeLocked()} decision={result.State}");
            }
            else
            {
                var work = _all.FirstOrDefault(item => item.Id == id);
                if (work is null) return new(false, "Blocked", "Tâche absente ou déjà terminée");
                if (work.Started) return new(true, "AlreadyRunning", work.DeferralReason);
                if (work.IsCritical || work.Paused || work.Cancellation.IsCancellationRequested)
                    return new(false, "Blocked", work.Paused ? "Reprendre d’abord la tâche en pause" : "Étape critique ou annulation demandée");
                var previous = work.Priority;
                var before = work.WaitReasonCode;
                var queue = _queues[work.Resource];
                if (work.Node is not null) queue.Pending[(int)work.Priority].Remove(work.Node);
                work.PriorityBeforeForceStart ??= work.Priority;
                work.Priority = BackgroundWorkPriority.Interaction;
                work.ForceStartRequested = true;
                work.Node = queue.Pending[(int)work.Priority].AddFirst(work);
                foreach (var pending in _queues.Values) DispatchLocked(pending);
                result = work.Started ? new(true, "Started", "") : new(true, "Queued", work.DeferralReason);
                Emit("BackgroundTaskForceStartDecision",
                    $"task={id} old_priority={previous} wait_before={before} wait_after={work.WaitReasonCode} " +
                    $"slots={queue.Active}/{queue.Capacity} playback={PlaybackModeLocked()} parent={work.SchedulingParent?.Id} decision={result.State}");
            }
            if (result.State != "Started") Emit("BackgroundTaskForceStartBlocked", $"task={id} reason={result.Reason}");
            NotifyTasksChangedLocked();
        }
        // No service/UI callback runs while the scheduler lock is held.
        if (execute is not null)
            try
            {
                if (IsOperationPending(id)) execute();
                lock (_gate)
                    result = _operations.TryGetValue(id, out var operation) && operation.State == "Running"
                        ? new(true, "Started", "") : new(true, "Queued", operation?.WaitReason ?? "Préparation du checkpoint");
            }
            catch (Exception error) { FinishOperation(id, "Failed", error.Message); result = new(false, "Blocked", error.Message); }
        return result;
    }

    private static bool CanForceWork(Work work) => !work.IsCritical && !work.Started &&
        !work.Paused && !work.ForceStartRequested && work.Status == "Pending";

    internal bool RequestTaskPause(string id)
    {
        Action? callback = null;
        lock (_gate)
        {
            if (_operations.TryGetValue(id, out var operation) &&
                !operation.IsCritical && operation.State == "Running" &&
                operation.Pause is not null && operation.Resume is not null)
            {
                operation.State = "PauseRequested";
                callback = operation.Pause;
                Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=PauseRequested");
                NotifyTasksChangedLocked();
            }
            else
            {
                // Atomic queued callbacks do not have a durable restart
                // descriptor/checkpoint. Do not promise a persistent pause.
                return false;
            }
        }
        if (callback is null) return false;
        try { callback(); return true; }
        catch (Exception error)
        {
            lock (_gate)
                if (_operations.TryGetValue(id, out var operation) && operation.State == "PauseRequested")
                {
                    operation.State = "Running";
                    operation.Error = "La pause n’a pas pu être enregistrée : " + error.Message;
                    operation.Warnings++;
                    NotifyTasksChangedLocked();
                }
            Emit("BACKGROUND_TASK_PAUSE_FAILED", $"id={id} error={error.Message}");
            return false;
        }
    }

    internal bool RequestTaskResume(string id)
    {
        Action? callback = null;
        lock (_gate)
        {
            if (_operations.TryGetValue(id, out var operation) &&
                !operation.IsCritical && (operation.State is "Paused" or "ResumeAvailable" or "Failed" or "Interrupted") &&
                operation.Resume is not null && operation.CheckpointAvailable)
            {
                operation.State = "Pending";
                operation.AutomaticRestartResume = false;
                operation.PendingExecution = operation.Resume;
                operation.WaitReason = ResumeWaitReasonLocked(operation);
                operation.ResumePending = operation.WaitReason.Length > 0;
                callback = operation.ResumePending ? null : operation.Resume;
                if (callback is not null) MarkOperationStartRequestedLocked(operation);
                else WakePendingOperationsLocked();
                Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=Pending");
                NotifyTasksChangedLocked();
                Emit("BACKGROUND_TASK_RESUMED", $"id={id} kind={operation.Kind}");
                if (operation.ResumePending) return true;
            }
            else
            {
                var work = _all.FirstOrDefault(item => item.Id == id);
                if (work is null || !work.Paused || !CanControlWork(work)) return false;
                work.Paused = false;
                work.Status = "Pending";
                Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=Pending");
                NotifyTasksChangedLocked();
                Emit("BACKGROUND_TASK_RESUMED", $"id={id} kind={work.Kind}");
                DispatchLocked(_queues[work.Resource]);
                return true;
            }
        }
        if (callback is null) return false;
        try { callback(); return true; }
        catch (Exception error)
        {
            FinishOperation(id, "Failed", error.Message);
            return false;
        }
    }

    internal bool RequestTaskCancel(string id)
    {
        Action? callback = null;
        Work? work = null;
        lock (_gate)
        {
            if (_operations.TryGetValue(id, out var operation) &&
                !operation.IsCritical && (operation.State is "Running" or "Pending" or "Paused" or "ResumeAvailable") &&
                operation.Cancel is not null)
            {
                operation.State = "CancelRequested";
                callback = operation.Cancel;
                Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=CancelRequested");
                NotifyTasksChangedLocked();
            }
            else
            {
                work = _all.FirstOrDefault(item => item.Id == id);
                if (work is null || !CanControlWork(work) || work.Status is not ("Pending" or "Running" or "Paused")) return false;
            }
            Emit("BACKGROUND_TASK_CANCEL_REQUESTED", $"id={id}");
        }
        if (work is not null) { Cancel(work); return true; }
        if (callback is null) return false;
        try { callback(); return true; }
        catch (Exception error)
        {
            FinishOperation(id, "Failed", error.Message);
            return false;
        }
    }

    internal bool RequestTaskRetry(string id)
    {
        Action? callback;
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation) ||
                operation.IsCritical || operation.State is not ("Failed" or "Interrupted") ||
                operation.Resume is not null && operation.CheckpointAvailable || operation.Retry is null) return false;
            callback = operation.Retry;
            operation.State = "Pending";
            operation.AutomaticRestartResume = false;
            operation.PendingExecution = operation.Retry;
            operation.WaitReason = ResumeWaitReasonLocked(operation);
            operation.ResumePending = operation.WaitReason.Length > 0;
            if (operation.ResumePending) callback = null;
            else MarkOperationStartRequestedLocked(operation);
            WakePendingOperationsLocked();
            Emit("BACKGROUND_TASK_STATE_CHANGED", $"id={id} state=Pending");
            NotifyTasksChangedLocked();
            Emit("BACKGROUND_TASK_RETRY", $"id={id} kind={operation.Kind}");
            if (operation.ResumePending) return true;
        }
        if (callback is null) return false;
        try { callback(); return true; }
        catch (Exception error)
        {
            FinishOperation(id, "Failed", error.Message);
            return false;
        }
    }

    private static bool CanControlWork(Work work) => !work.IsCritical && (work.Kind is
        "sql.maintenance" or "health.catalog-snapshot" or "health.validate" or
        "artwork.prefetch" or "tmdb.actor-cache-dedup");

    private static bool IsImportantKind(string kind) =>
        kind.StartsWith("health.", StringComparison.Ordinal) ||
        kind.StartsWith("storage.", StringComparison.Ordinal) ||
        kind.StartsWith("catalog.", StringComparison.Ordinal) ||
        kind.StartsWith("tmdb.", StringComparison.Ordinal) ||
        kind.StartsWith("backup.", StringComparison.Ordinal) ||
        kind.StartsWith("duplicate.", StringComparison.Ordinal) ||
        kind is "sql.maintenance" or
            "library.worker-request" or "watcher";

    private static bool ShouldTraceLifecycle(string kind) =>
        IsImportantKind(kind) && kind != "tmdb.actor-prefetch";

    private static bool IsVisible(Work work, DateTime now)
    {
        if (work.Kind is "tmdb.json" or "tmdb.image-download" or "tmdb.actor-prefetch" or "tmdb.checkpoint-read")
            return work.Status == "Failed" || work.Stalled;
        if (work.Kind.EndsWith("-work", StringComparison.Ordinal))
            return false; // This work is already represented by its parent operation.
        if (work.Kind is "main-window" or "artwork.visible" or
            "artwork.prefetch" or "library.drive-pulse")
            return work.Status == "Failed" ||
                work.Status == "Running" && work.StartedUtc is { } started &&
                now - started >= TimeSpan.FromSeconds(1);
        var important = IsImportantKind(work.Kind);
        var elapsed = now - (work.StartedUtc ?? work.QueuedUtc);
        if (important && work.FinishedUtc is null && work.Status is "Completed" or "CompletedWithWarnings")
            return true; // Keep the row during the resource-release boundary.
        if (work.Status is "Running" or "Pending" or "Paused" or
            "CancelRequested")
            return important || elapsed >= TimeSpan.FromSeconds(1);
        return work.Status == "Failed" ||
            work.StartedUtc is { } start && work.FinishedUtc is { } finish &&
            finish - start >= TimeSpan.FromSeconds(2);
    }

    private void RememberFinishedLocked(Work work)
    {
        if (!IsVisible(work, DateTime.UtcNow) && work.Status != "Failed") return;
        _recentTasks.Add(ToView(work));
        PruneRecentLocked();
    }

    private void PruneRecentLocked()
    {
        var cutoff = DateTime.UtcNow - TaskRetention;
        bool Protected(BackgroundTaskView item) => item.HasChildren &&
            item.ParentTaskId is { } parent && _operations.ContainsKey(parent);
        _recentTasks.RemoveAll(item => item.FinishedUtc < cutoff && !Protected(item));
        while (_recentTasks.Count > 40)
        {
            var removable = _recentTasks.FindIndex(item => !Protected(item));
            if (removable < 0) break;
            _recentTasks.RemoveAt(removable);
        }
    }

    private static BackgroundTaskView ToView(Work work) => new(
        work.Id, FriendlyName(work.Kind), work.Kind, work.Status,
        PriorityLabel(work.Priority), work.Stage, work.Completed, work.Total,
        work.QueuedUtc, work.StartedUtc, work.FinishedUtc, work.Error,
        work.Status == "Pending" && work.ForceStartRequested && work.DeferralReason.Length == 0
            ? "Ressource occupée — les verrous et transactions restent obligatoires" : work.DeferralReason,
        false,
        CanControlWork(work) && (work.Status is "Pending" or "Running" or "Paused"),
        work.Paused, false, [])
    { ParentTaskId = work.ParentTaskId, InternalName = work.Kind, RequestId = work.Key ?? "",
        WaitReasonCode = work.WaitReasonCode, Attempt = work.Attempt, NextAttemptUtc = work.NextAttemptUtc,
        CanForceStart = CanForceWork(work), IsCritical = work.IsCritical, ForceStartRequested = work.ForceStartRequested,
        GroupEnteredUtc = work.GroupEnteredUtc, GroupArrivalOrder = work.GroupArrivalOrder,
        Worker = work.Worker, Element = BackgroundTaskElementResolver.Resolved(work.Kind, work.Element, work.CurrentItem),
        CurrentItem = BackgroundTaskElementResolver.Display(work.Kind, work.Element, work.CurrentItem), Unit = work.Unit,
        LastActivityUtc = work.LastActivityUtc, LastProgressUtc = work.LastProgressUtc,
        IsStalled = work.Stalled, WarningCount = work.WarningCount,
        Role = work.Kind == "tmdb.actor-cache-dedup" ? "PostSyncMaintenance" : "Required" };

    private static BackgroundTaskView ToView(Operation operation) => new(
        operation.Id, operation.Name, operation.Kind, operation.State,
        PriorityLabel(operation.Priority), operation.Stage,
        operation.Completed, operation.Total,
        operation.QueuedUtc, operation.StartedUtc, operation.FinishedUtc,
        operation.Error, operation.WaitReason,
        !operation.IsCritical && operation.State == "Running" && operation.Pause is not null && operation.Resume is not null,
        !operation.IsCritical && (operation.State is "Running" or "Pending" or "Paused" or "ResumeAvailable") && operation.Cancel is not null,
        !operation.IsCritical && (operation.State is "Paused" or "ResumeAvailable" or "Failed" or "Interrupted") &&
            operation.Resume is not null && operation.CheckpointAvailable,
        !operation.IsCritical && (operation.State is "Failed" or "Interrupted") &&
            (!operation.CheckpointAvailable || operation.Resume is null) && operation.Retry is not null,
        operation.Children.Values.ToArray())
    { ParentTaskId = operation.ParentTaskId, InternalName = operation.Kind,
        WaitReasonCode = operation.WaitReasonCode.Length > 0 ? operation.WaitReasonCode : operation.State == "Pending" ?
            operation.WaitReason.Contains("Lecture", StringComparison.OrdinalIgnoreCase) ? "WaitingForPlaybackIdle" :
            operation.ResumePending ? "WaitingForDependency" : "WaitingForCallbackAcknowledgement" : "",
        CanForceStart = !operation.IsCritical && operation.State == "Pending" && operation.ResumePending && !operation.ForceStartRequested,
        IsCritical = operation.IsCritical, ForceStartRequested = operation.ForceStartRequested,
        GroupEnteredUtc = operation.GroupEnteredUtc, GroupArrivalOrder = operation.GroupArrivalOrder,
        Unit = operation.Unit,
        Element = BackgroundTaskElementResolver.Resolved(operation.Kind, operation.Element),
        CurrentItem = BackgroundTaskElementResolver.Display(operation.Kind, operation.Element),
        Worker = $"processus {Environment.ProcessId}",
        LastActivityUtc = operation.LastActivityUtc, LastProgressUtc = operation.LastProgressUtc,
        IsStalled = operation.Stalled, WarningCount = Math.Max(operation.Warnings, operation.RemoteWarnings) };

    internal static string FriendlyName(string kind) => kind switch
    {
        "sql.maintenance" => "Maintenance SQL",
        "health.catalog-snapshot" => "Centre de santé — lecture du catalogue",
        "health.file-sources" => "Centre de santé — préparation des fichiers",
        "health.validate" => "Centre de santé — analyse",
        "health.store-result" => "Centre de santé — enregistrement",
        "health.actor-context" => "Lecture des associations locales de l’acteur",
        "health.actor-scope" => "Vérification des médiathèques de l’acteur",
        "health.actor-download" => "Récupération de la fiche acteur",
        "health.actor-verify" => "Vérification de la fiche enregistrée",
        "health.actor-diagnostic" => "Vérification des données locales de l’acteur",
        "health.actor-result" => "Actualisation du diagnostic de l’acteur",
        "health.media-context" => "Lecture de la fiche média locale",
        "health.media-download" => "Récupération des données du média",
        "health.media-save" => "Enregistrement de la fiche média",
        "health.media-diagnostic" => "Vérification des données locales du média",
        "health.media-result" => "Actualisation du diagnostic du média",
        "health.sync-source-result" => "Vérification des données disponibles à la source",
        "health.sync-checkpoint-verify" => "Vérification du point de reprise de la fiche",
        "health.sync-local-images" => "Lecture des images de la fiche",
        "health.sync-thumbnails" => "Préparation des miniatures de la fiche",
        "tmdb.actor-prefetch" => "Préchargement d’une fiche d’acteur",
        "tmdb.actor-cache-dedup" => "Optimisation du cache des acteurs",
        "tmdb.json" => "Récupération des informations TMDB",
        "tmdb.image-download" => "Téléchargement des images",
        "tmdb.synchronization" => "Synchronisation des métadonnées TMDB",
        "tmdb.episode-names" => "Vérification des titres d’épisodes",
        "tmdb.episode-stills" => "Téléchargement des images d’épisodes",
        "library.worker-request" => "Mise à jour de la médiathèque",
        "library.baseline-load" => "Lecture de la référence des fichiers",
        "library.baseline-analyze" => "Analyse des changements de fichiers",
        "library.baseline-save" => "Enregistrement de la référence des fichiers",
        "library.baseline-relocate" => "Réassociation des fichiers déplacés",
        "local-availability.media" => "Vérification des données locales des médias",
        "local-availability.person" => "Vérification des données locales des personnes",
        "local-data.commit" => "Enregistrement des données récupérées",
        "local-data.thumbnails" => "Préparation des miniatures manquantes",
        "local-availability.catalog" or "local-availability.batch" => "Vérification de la disponibilité locale",
        "worker.sync-thumbnails" or "catalog.thumbnails" => "Préparation des miniatures",
        "artwork.prefetch" => "Préchargement d’image",
        "artwork.visible" => "Image visible",
        "backup.scheduled" => "Sauvegarde automatique",
        "watcher" => "Analyse automatique de médiathèque",
        _ => kind.StartsWith("storage.", StringComparison.Ordinal) ? "Gestion du stockage" :
            kind.StartsWith("health.", StringComparison.Ordinal) ? "Analyse du Centre de santé" :
            kind.StartsWith("player.", StringComparison.Ordinal) ? "Préparation du lecteur" :
            kind.StartsWith("tmdb.", StringComparison.Ordinal) ? "Préparation des données TMDB" :
            kind.StartsWith("backup.", StringComparison.Ordinal) ? "Sauvegarde des données Fuze" :
            kind.StartsWith("duplicate.", StringComparison.Ordinal) ? "Analyse des doublons" :
            kind.StartsWith("catalog.", StringComparison.Ordinal) || kind.StartsWith("worker.", StringComparison.Ordinal) ? "Préparation du catalogue" :
            "Traitement en arrière-plan"
    };

    private static string PriorityLabel(BackgroundWorkPriority priority) =>
        priority switch
        {
            BackgroundWorkPriority.Interaction => "Interaction utilisateur",
            BackgroundWorkPriority.PlaybackCritical => "Lecture — prioritaire",
            BackgroundWorkPriority.PlaybackPrefetch => "Lecture — prochain épisode",
            BackgroundWorkPriority.Visible => "Contenu visible",
            BackgroundWorkPriority.ProbableNavigation => "Navigation probable",
            BackgroundWorkPriority.UserSynchronization => "Synchronisation utilisateur",
            BackgroundWorkPriority.Offscreen => "Préchargement",
            BackgroundWorkPriority.LocalDataCompletion => "Complétion locale — très basse priorité",
            _ => "Maintenance"
        };
}
