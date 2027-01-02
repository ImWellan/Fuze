using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    // This is recoverable analysis state, never a second catalogue. Current
    // repository rows are read and checked before completed stages are reused.
    private sealed record AnalysisCheckpoint(int Version, string TaskId, bool Deep,
        DateTime CreatedUtc, string SourceFingerprint, string[] CompletedStages,
        FuzeHealthIssue[] Issues, Dictionary<string, string> PlaylistLabels,
        Dictionary<string, VerifiedStage>? Stages = null, bool Finished = false,
        DateTime UpdatedUtc = default, string ActiveStage = "", int CompletedUnits = 0, int TotalUnits = 0,
        string SourceRevision = "", string LibrarySource = "", long AssetRevision = -1);

    private sealed class AnalysisJob(AnalysisCheckpoint checkpoint,
        IReadOnlyList<MediaLibraryData> libraries, bool playlistsHidden)
    {
        public AnalysisCheckpoint Checkpoint = checkpoint;
        public readonly IReadOnlyList<MediaLibraryData> Libraries = libraries;
        public readonly bool PlaylistsHidden = playlistsHidden;
        public CancellationTokenSource? Cancellation;
        public Task? Execution;
        public bool ForceRefresh;
        public volatile bool YieldForAssociation;
        public AnalysisJournal? Journal;
        public DiagnosticContext? Context;
        public int MediaCount;
        public Dictionary<string, string> FileSources = [];
        public long ActorGeneration, MediaGeneration;
        public int FileGeneration;
        public DateTime SourceCapturedUtc;
        public Dictionary<string, int> StageTotals = [];
    }

    private readonly object _analysisGate = new();
    private readonly Dictionary<bool, AnalysisJob> _analyses = [];
    private int _startupAnalysesRegistered;
    private int _analysisExecuting;
    private int _analysisStopping;
    private const int CheckpointVersion = 2;
    private AnalysisCheckpoint? _lastQuickCheckpoint;

    internal BackgroundTaskScheduler Scheduler => scheduler;
    internal event Action<FuzeHealthScanResult>? ScanCompleted;
    private static string AnalysisKind(bool deep) => deep ? "health.scan.deep" : "health.scan.quick";
    private static string AnalysisName(bool deep) => deep
        ? "Analyse approfondie du Centre de santé" : "Analyse rapide du Centre de santé";
    private static string CheckpointPath(bool deep) => Path.Combine(StateDirectory,
        deep ? "analysis-deep.json" : "analysis-quick.json");

    internal IReadOnlyList<BackgroundTaskView> GetAnalyses() =>
        scheduler.GetOperationsSnapshot("health.scan.quick", "health.scan.deep");

    internal async Task StartBackgroundAnalysesAsync(IReadOnlyList<MediaLibraryData> libraries,
        bool playlistsHidden)
    {
        SetCompletenessLibraries(libraries);
        if (Interlocked.Exchange(ref _startupAnalysesRegistered, 1) != 0) return;
        try
        {
            // Cached findings are ready before any resumed worker is admitted.
            await scheduler.Schedule("health.restore-visible-cache",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
                _ => LoadLastScan()).ConfigureAwait(false);
            var saved = await scheduler.Schedule("health.restore-analysis",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Disk, token =>
                {
                    var records = new List<AnalysisCheckpoint>();
                    foreach (var deep in new[] { false, true })
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var value = ReadState<AnalysisCheckpoint>(CheckpointPath(deep));
                            if (value is null) continue;
                            if (value is null || value.Version is < 1 or > CheckpointVersion || value.Deep != deep ||
                                value.TaskId is null || !value.TaskId.StartsWith("health-scan:", StringComparison.Ordinal) ||
                                value.CompletedStages is null || value.Issues is null ||
                                value.PlaylistLabels is null || value.SourceFingerprint is null ||
                                value.CompletedStages.Any(string.IsNullOrWhiteSpace) ||
                                value.CreatedUtc == default)
                                throw new JsonException("Checkpoint d’analyse incompatible.");
                            var stages = (value.Stages ?? []).Where(p => p.Value is
                            {
                                Source: not null, TaskId: not null,
                                Issues: not null, Units: not null
                            } && !p.Value.Issues.Any(i => !ValidStoredIssue(i)))
                                .ToDictionary(p => p.Key, p => p.Value with
                                {
                                    Units = p.Value.Units.Where(u => u.Value is { Source: not null, TaskId: not null, Issues: not null } &&
                                        !u.Value.Issues.Any(i => !ValidStoredIssue(i))).ToDictionary(u => u.Key, u => u.Value)
                                }, StringComparer.Ordinal);
                            records.Add(HydrateCheckpoint(value with
                            {
                                Version = CheckpointVersion,
                                Stages = stages,
                                Issues = value.Issues.Where(ValidStoredIssue).ToArray()
                            }));
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException)
                        {
                            UiPerformanceTrace.Event("HEALTH_SCAN_CHECKPOINT_INVALID", error.ToString());
                        }
                    }
                    return records;
                }).ConfigureAwait(false);
            foreach (var checkpoint in saved)
            {
                if (Volatile.Read(ref _analysisStopping) != 0) return;
                RestoreCheckpointFindings(checkpoint);
                if (checkpoint.Finished)
                {
                    if (!checkpoint.Deep) _lastQuickCheckpoint = checkpoint;
                    continue; // A completed deep scan is never automatically rerun.
                }
                var job = new AnalysisJob(checkpoint, libraries, playlistsHidden);
                lock (_analysisGate)
                {
                    // A manual request may have arrived before startup recovery.
                    if (!_analyses.TryAdd(checkpoint.Deep, job)) continue;
                }
                RegisterAnalysis(job);
                UiPerformanceTrace.Event("HEALTH_SCAN_CHECKPOINT_RESTORED",
                    $"task={checkpoint.TaskId} stages={checkpoint.CompletedStages.Length} auto_resume=true");
            }
            if (Volatile.Read(ref _analysisStopping) == 0)
                await RestoreActorSynchronizationsAsync(libraries).ConfigureAwait(false);
            if (Volatile.Read(ref _analysisStopping) == 0)
                RequestAnalysis(libraries, playlistsHidden, deep: false, userRequested: false);
        }
        catch (OperationCanceledException) { /* Scheduler shutdown; saved checkpoints remain intact. */ }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_STARTUP_ANALYSIS_FAILED", error.ToString());
        }
    }

    internal void RequestAnalysis(IReadOnlyList<MediaLibraryData> libraries,
        bool playlistsHidden, bool deep, bool userRequested = true)
    {
        if (Volatile.Read(ref _analysisStopping) != 0) return;
        if (!userRequested && !deep && AssociationWaitReason() is not null)
        {
            Volatile.Write(ref _refreshDirty, 1);
            return;
        }
        var current = GetAnalyses().LastOrDefault(task => task.Kind == AnalysisKind(deep) && !task.IsFinal);
        if (current is not null)
        {
            if (userRequested)
            {
                if (current.CanResume) scheduler.RequestTaskResume(current.Id);
                else if (current.CanRetry) scheduler.RequestTaskRetry(current.Id);
                else if (current.CanForceStart) scheduler.RequestTaskForceStart(current.Id);
            }
            return;
        }
        AnalysisJob job;
        lock (_analysisGate)
        {
            // A queued registration has a stable identity even before the first
            // scheduler notification. Parallel requests never create a second job.
            if (_analyses.TryGetValue(deep, out var previous) && previous.Execution is not { IsCompleted: true })
                return;
            job = new AnalysisJob(new AnalysisCheckpoint(CheckpointVersion,
                $"health-scan:{Guid.NewGuid():N}", deep, DateTime.UtcNow, "", [], [], []),
                libraries, playlistsHidden)
            { ForceRefresh = userRequested };
            if (!userRequested && !deep && _lastQuickCheckpoint is { } cached)
                job.Checkpoint = job.Checkpoint with
                {
                    Stages = cached.Stages,
                    Issues = cached.Issues,
                    PlaylistLabels = cached.PlaylistLabels,
                    CompletedStages = cached.CompletedStages,
                    CompletedUnits = cached.CompletedUnits,
                    TotalUnits = cached.TotalUnits,
                    ActiveStage = "Actualisation des résultats",
                    SourceRevision = cached.SourceRevision,
                    LibrarySource = cached.LibrarySource,
                    AssetRevision = cached.AssetRevision
                };
            // Persist before admitting any work. A crash in the first stage is
            // recoverable too, including manually paused analyses.
            WriteAnalysisCheckpoint(job.Checkpoint);
            _analyses[deep] = job;
        }
        RegisterAnalysis(job);
        if (userRequested) scheduler.RequestTaskForceStart(job.Checkpoint.TaskId);
    }

    private string? AnalysisResumeBlockReason()
    {
        // Scheduler invokes this under its own lock: no UI access or service
        // lock acquisition here, and no bypass of playback/safe-mode admission.
        if (Volatile.Read(ref _analysisStopping) != 0) return "Fermeture de Fuze — checkpoint conservé";
        if (AssociationWaitReason() is { } reason) return reason;
        return Volatile.Read(ref _analysisExecuting) != 0 ? "Une autre analyse du Centre de santé est en cours" : null;
    }

    private void YieldAutomaticScanToAssociation()
    {
        if (Volatile.Read(ref _analysisExecuting) == 0) return;
        lock (_analysisGate)
        {
            if (_analyses.GetValueOrDefault(false) is not { ForceRefresh: false, Cancellation: { } source } job)
                return;
            job.YieldForAssociation = true;
            // Cooperative stop: let the current resource owner unwind without
            // blocking the UI or discarding the scan's verified checkpoints.
            _ = source.CancelAsync();
        }
    }

    private void RegisterAnalysis(AnalysisJob job) => scheduler.RegisterResumableOperation(
        job.Checkpoint.TaskId, AnalysisKind(job.Checkpoint.Deep), AnalysisName(job.Checkpoint.Deep),
        BackgroundWorkPriority.Maintenance, resume: () => ExecuteAnalysis(job),
        stage: job.Checkpoint.ActiveStage.Length > 0 ? "Reprise — " + job.Checkpoint.ActiveStage :
            job.Checkpoint.CompletedStages.LastOrDefault() ?? "Préparation de l’analyse",
        autoResumeOnRestart: true, resumeBlockReason: AnalysisResumeBlockReason,
        retry: () => ExecuteAnalysis(job), cancel: () => InterruptAnalysis(job),
        queuedUtc: job.Checkpoint.CreatedUtc, completed: job.Checkpoint.CompletedUnits,
        total: Math.Max(job.Checkpoint.CompletedUnits, job.Checkpoint.TotalUnits), element: BackgroundTaskElementResolver.Health);

    private void InterruptAnalysis(AnalysisJob job)
    {
        CancellationTokenSource? source;
        lock (_analysisGate) source = job.Cancellation;
        if (source is not null)
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException) { /* Atomic stage has just finished. */ }
            return;
        }
        // A not-yet-started or paused job owns no resources to unwind.
        DeleteCheckpoint(job);
        new BackgroundTaskScheduler.OperationHandle(scheduler, job.Checkpoint.TaskId).Cancelled();
        lock (_analysisGate)
            if (_analyses.GetValueOrDefault(job.Checkpoint.Deep) == job)
                _analyses.Remove(job.Checkpoint.Deep);
    }

    private void ExecuteAnalysis(AnalysisJob job)
    {
        var id = job.Checkpoint.TaskId;
        if (!scheduler.IsOperationPending(id)) return;
        if (AnalysisResumeBlockReason() is { } reason)
        {
            scheduler.DeferTaskExecution(id, reason);
            return;
        }
        if (Interlocked.CompareExchange(ref _analysisExecuting, 1, 0) != 0)
        {
            scheduler.DeferTaskExecution(id, "Une autre analyse du Centre de santé est en cours");
            return;
        }
        lock (_analysisGate)
        {
            if (Volatile.Read(ref _analysisStopping) != 0)
            {
                Volatile.Write(ref _analysisExecuting, 0);
                return;
            }
            var source = new CancellationTokenSource();
            job.YieldForAssociation = false;
            job.Cancellation = source;
            job.Execution = Task.Run(() => RunAnalysisAsync(job, source));
        }
    }

    private async Task RunAnalysisAsync(AnalysisJob job, CancellationTokenSource source)
    {
        // Never block the scheduler's watchdog (or a button click) with analysis.
        await Task.Yield();
        BackgroundTaskScheduler.OperationHandle? operation = null;
        try
        {
            if (AssociationWaitReason() is { } reason)
            {
                scheduler.DeferTaskExecution(job.Checkpoint.TaskId, reason);
                return;
            }
            operation = scheduler.BeginOperation(job.Checkpoint.TaskId, AnalysisKind(job.Checkpoint.Deep),
                AnalysisName(job.Checkpoint.Deep), BackgroundWorkPriority.Maintenance,
                pause: () => InterruptAnalysis(job), cancel: () => InterruptAnalysis(job),
                resume: () => ExecuteAnalysis(job), retry: () => ExecuteAnalysis(job),
                resumeBlockReason: AnalysisResumeBlockReason, queuedUtc: job.Checkpoint.CreatedUtc,
                requirePending: true, element: BackgroundTaskElementResolver.Health);
            operation.SetCheckpointAvailable(true);
            if (!job.Checkpoint.Deep && !job.ForceRefresh)
            {
                lock (_associationGate)
                {
                    source.Token.ThrowIfCancellationRequested();
                    if (AssociationWaitReason() is not null)
                    {
                        // An association won the race between admission and BeginOperation.
                        job.YieldForAssociation = true;
                        _ = source.CancelAsync();
                        source.Token.ThrowIfCancellationRequested();
                    }
                    Interlocked.Exchange(ref _refreshDirty, 0);
                    Volatile.Write(ref _lastAutomaticRefreshTick, Environment.TickCount64);
                }
            }
            operation.Report(job.Checkpoint.ActiveStage.Length > 0 ? "Reprise — " + job.Checkpoint.ActiveStage : "Préparation",
                job.Checkpoint.CompletedUnits, Math.Max(job.Checkpoint.TotalUnits, job.Checkpoint.CompletedUnits));
            using var scope = operation.EnterScope();
            var progress = new AnalysisProgress(value =>
            {
                scheduler.ReportCurrentWork(value.Stage, value.Completed, value.Total);
                operation.Report(value.Stage, value.Completed, value.Total);
            });
            var result = await ScanAsync(job.Libraries, job.PlaylistsHidden, job.Checkpoint.Deep,
                progress, source.Token, job).ConfigureAwait(false);
            source.Token.ThrowIfCancellationRequested();
            var finished = job.Checkpoint with { Finished = true, UpdatedUtc = DateTime.UtcNow };
            WriteAnalysisCheckpoint(finished);
            job.Checkpoint = finished;
            if (!finished.Deep) _lastQuickCheckpoint = finished;
            if (result.Issues.Any(i => i.Rule is "catalog-unreadable" or "scan-stage-error"))
                operation.Warn("Certains contrôles n’ont pas pu être confirmés; les derniers résultats valides sont conservés.");
            operation.Complete();
            try { ScanCompleted?.Invoke(result); }
            catch (Exception error) { UiPerformanceTrace.Event("HEALTH_RESULT_NOTIFICATION_FAILED", error.ToString()); }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // The scheduler state, not a parallel UI boolean, distinguishes a
            // user pause, cancellation and safe process shutdown.
            if (job.YieldForAssociation && Volatile.Read(ref _analysisStopping) == 0 &&
                scheduler.TryRequeueRunningCheckpoint(job.Checkpoint.TaskId))
            {
                UiPerformanceTrace.Event("HEALTH_SCAN_DEFERRED_FOR_TMDB", $"task={job.Checkpoint.TaskId}");
                return;
            }
            var state = GetAnalyses().FirstOrDefault(task => task.Id == job.Checkpoint.TaskId)?.State;
            var finishingOperation = operation ?? new BackgroundTaskScheduler.OperationHandle(scheduler, job.Checkpoint.TaskId);
            if (state == "CancelRequested")
                CompleteCancellation(job, finishingOperation);
            else if (Volatile.Read(ref _analysisStopping) != 0)
            {
                finishingOperation.Interrupted();
                UiPerformanceTrace.Event("HEALTH_SCAN_SHUTDOWN_CHECKPOINT", $"task={job.Checkpoint.TaskId}");
            }
            else if (state == "PauseRequested")
            {
                finishingOperation.Paused();
                UiPerformanceTrace.Event("HEALTH_SCAN_PAUSED", $"task={job.Checkpoint.TaskId} stages={job.Checkpoint.CompletedStages.Length}");
            }
            else
            {
                CompleteCancellation(job, finishingOperation);
            }
        }
        catch (OperationCanceledException) when (operation is null)
        {
            UiPerformanceTrace.Event("HEALTH_SCAN_ADMISSION_CANCELLED", $"task={job.Checkpoint.TaskId}");
        }
        catch (Exception error)
        {
            // Keep the last complete checkpoint for a central Resume/Retry.
            operation?.Fail(error.Message);
            UiPerformanceTrace.Event("HEALTH_SCAN_FAILED", error.ToString());
        }
        finally
        {
            try { job.Journal?.Flush(); }
            catch (Exception error) { UiPerformanceTrace.Event("HEALTH_SCAN_CHECKPOINT_WRITE_FAILED", error.ToString()); }
            lock (_analysisGate) job.Cancellation = null;
            source.Dispose();
            Volatile.Write(ref _analysisExecuting, 0);
        }
    }

    private static void CompleteCancellation(AnalysisJob job, BackgroundTaskScheduler.OperationHandle? operation)
    {
        try
        {
            DeleteCheckpoint(job);
            operation?.Cancelled();
        }
        catch (Exception error)
        {
            operation?.Fail("L’annulation n’a pas pu retirer le checkpoint : " + error.Message);
            UiPerformanceTrace.Event("HEALTH_SCAN_CANCEL_FAILED", error.ToString());
        }
    }

    private sealed class AnalysisProgress(Action<FuzeHealthScanProgress> report) : IProgress<FuzeHealthScanProgress>
    {
        // Synchronous progress from the worker, no UI-bound Progress<T> queued
        // callbacks that could update an already paused or finished task.
        public void Report(FuzeHealthScanProgress value) => report(value);
    }

    private void PrepareCheckpoint(AnalysisJob job, string sourceFingerprint)
    {
        if (job.Checkpoint.SourceFingerprint == sourceFingerprint) return;
        // Stages/units validate their individual dependencies against current
        // repository rows. A changed global revision is not a reset signal.
        var next = job.Checkpoint with
        {
            SourceFingerprint = sourceFingerprint,
            Version = CheckpointVersion
        };
        WriteAnalysisCheckpoint(next);
        job.Checkpoint = next;
    }

    private static void DeleteCheckpoint(AnalysisJob job)
    {
        // Only two explicit, service-owned recoverable state files are removed.
        // Never touch catalogue rows, media files or previous scan results.
        var path = CheckpointPath(job.Checkpoint.Deep);
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
    }

    internal async Task ShutdownAnalysesAsync(bool waitForWorkers = true)
    {
        Volatile.Write(ref _analysisStopping, 1);
        StopAutomaticRefresh();
        _completenessCancellation.Cancel();
        _completenessRepair.Stop();
        var localCompletion = _completenessRepair.StopAsync();
        AnalysisJob[] jobs;
        BulkSyncJob[] actorJobs;
        lock (_analysisGate)
        {
            jobs = _analyses.Values.ToArray();
            actorJobs = _syncJobs.Values.ToArray();
        }
        foreach (var job in jobs)
        {
            try { job.Cancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        foreach (var job in actorJobs)
            try { job.Cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        // The durable last stage is already on disk. A cooperative read-only
        // worker is given time to release resources, without hanging app exit.
        if (waitForWorkers) try
            {
                await Task.WhenAll(jobs.Select(job => job.Execution ?? Task.CompletedTask)
                    .Concat(actorJobs.Select(job => job.Execution ?? Task.CompletedTask)).Append(localCompletion))
                    .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception error) { UiPerformanceTrace.Event("HEALTH_SCAN_SHUTDOWN_WAIT", error.ToString()); }
        FlushHealthResults();
    }
}
