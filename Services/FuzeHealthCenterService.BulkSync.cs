using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private sealed record SyncTarget(int PersonId, string MediaId, string Name, string Language,
        bool Saved = false, string Outcome = "", string Error = "")
    {
        public string Key => PersonId > 0 ? "person:" + PersonId : "media:" + MediaId;
    }
    private sealed record BulkSyncCheckpoint(int Version, string TaskId, SyncTarget[] Targets, DateTime CreatedUtc, bool WholeView = false);
    private sealed record SyncBatchCheckpoint(int Start, SyncTarget[] Targets);
    private const int SyncBatchSize = 25;
    private readonly SemaphoreSlim _bulkExecutionGate = new(1, 1);
    private sealed class BulkSyncJob(BulkSyncCheckpoint checkpoint, IReadOnlyList<MediaLibraryData> libraries)
    {
        public BulkSyncCheckpoint Checkpoint = checkpoint;
        public readonly IReadOnlyList<MediaLibraryData> Libraries = libraries;
        public CancellationTokenSource? Cancellation;
        public Task? Execution;
        public string Id => Checkpoint.TaskId;
    }
    private readonly Dictionary<string, BulkSyncJob> _syncJobs = [];
    private static string BulkCheckpointPath(string id) => Path.Combine(StateDirectory, id.Replace(':', '-') + ".json");

    // These are repairable data rules, not guessed action capabilities based
    // on a displayed title. Missing associations require an explicit choice.
    internal static bool CanSynchronize(FuzeHealthIssue issue) => issue.Rule == CompletenessRule
        ? issue.LocalDataLibraryKey.Length > 0 && (issue.LocalDataTargets is { Count: > 0 } ||
            issue.Category != FuzeHealthCategory.Associations)
        : issue.PersonId is > 0
        ? issue.SourceVerifiedAvailable && (issue.Rule == "actor-local-state" || IsActorIntegrityRule(issue.Rule))
        : issue.ReferenceMediaId.Length > 0 && (issue.Rule == "media-source-state" ||
            issue.Rule is "image-missing" or "image-empty" or "image-corrupt" or "image-unreadable");

    internal void SynchronizeSelection(IReadOnlyList<FuzeHealthIssue> issues, IReadOnlyList<MediaLibraryData> libraries)
        => SynchronizeTargets(issues, libraries, false);

    internal void SynchronizeAll(IReadOnlyList<FuzeHealthIssue> issues, IReadOnlyList<MediaLibraryData> libraries)
        => SynchronizeTargets(issues.Where(CanSynchronize).ToArray(), libraries, true);

    internal static int SynchronizationTargetCount(IEnumerable<FuzeHealthIssue> issues) => issues.Where(CanSynchronize)
        .SelectMany(issue => issue.Rule == CompletenessRule
            ? issue.LocalDataTargets is { Count: > 0 } targets ? targets.Select(t => t.ObjectKey) : ["library:" + issue.LocalDataLibraryKey]
            : [issue.PersonId is > 0 ? "person:" + issue.PersonId : "media:" + issue.ReferenceMediaId]).Distinct().Count();

    private void SynchronizeTargets(IReadOnlyList<FuzeHealthIssue> issues, IReadOnlyList<MediaLibraryData> libraries, bool wholeView)
    {
        if (issues.Count == 0 || !issues.All(CanSynchronize) || Volatile.Read(ref _analysisStopping) != 0) return;
        var targets = issues.Select(issue => new SyncTarget(issue.PersonId ?? 0, issue.ReferenceMediaId,
                issue.PersonId is > 0 ? issue.ActorName : issue.DisplayEntity,
                TmdbMetadataService.ResolveLanguage(issue.PersonLanguage)))
            .DistinctBy(target => target.Key).ToArray();
        UiPerformanceTrace.Event("HEALTH_BULK_ACTION_RESOLVED", $"selected={issues.Count} unique={targets.Length} action=Synchroniser");
        QueueSynchronization(targets, libraries, wholeView);
    }

    private void QueueSynchronization(SyncTarget[] targets, IReadOnlyList<MediaLibraryData> libraries, bool wholeView = false)
    {
        BulkSyncJob? job = null;
        string[] existing;
        lock (_analysisGate)
        {
            var claims = _syncJobs.Values.SelectMany(active => active.Checkpoint.Targets
                .Where(target => target.Outcome.Length == 0).Select(target => (target.Key, active.Id)))
                .ToLookup(pair => pair.Key, pair => pair.Id, StringComparer.Ordinal);
            existing = targets.SelectMany(target => claims[target.Key]).Distinct().ToArray();
            targets = targets.Where(target => !claims.Contains(target.Key)).ToArray();
            if (targets.Length > 0)
            {
                var checkpoint = new BulkSyncCheckpoint(2, "health-bulk-sync:" + Guid.NewGuid().ToString("N"), targets, DateTime.UtcNow, wholeView);
                WriteAtomically(BulkCheckpointPath(checkpoint.TaskId), JsonSerializer.Serialize(checkpoint));
                job = new(checkpoint, libraries);
                _syncJobs.Add(job.Id, job);
            }
        }
        foreach (var id in existing)
        {
            var task = scheduler.GetOperationsSnapshot("health.bulk-sync").FirstOrDefault(task => task.Id == id);
            if (task?.CanResume == true) scheduler.RequestTaskResume(id);
            else if (task?.CanForceStart == true) scheduler.RequestTaskForceStart(id);
        }
        if (job is null) return;
        RegisterBulkSynchronization(job);
        scheduler.RequestTaskForceStart(job.Id);
    }

    private static string BulkName(BulkSyncJob job)
    {
        var targets = job.Checkpoint.Targets;
        if (job.Checkpoint.WholeView) return $"Synchronisation Centre de santé — {targets.Length:N0} éléments";
        if (targets.Length == 1) return targets[0].PersonId > 0
            ? "Synchronisation fiche acteur — " + targets[0].Name : "Synchronisation fiche média — " + targets[0].Name;
        return targets.All(target => target.PersonId > 0) ? $"Synchronisation de {targets.Length} fiches acteurs"
            : targets.All(target => target.PersonId == 0) ? $"Synchronisation de {targets.Length} fiches médias"
            : $"Synchronisation de {targets.Length} fiches";
    }
    private void RegisterBulkSynchronization(BulkSyncJob job) => scheduler.RegisterResumableOperation(
        job.Id, "health.bulk-sync", BulkName(job), BackgroundWorkPriority.UserSynchronization,
        () => ExecuteBulkSynchronization(job), autoResumeOnRestart: true,
        cancel: () => InterruptBulkSynchronization(job),
        retry: () => ExecuteBulkSynchronization(job),
        resumeBlockReason: () => Volatile.Read(ref _analysisStopping) != 0 ? "Fermeture de Fuze" : null,
        queuedUtc: job.Checkpoint.CreatedUtc, completed: job.Checkpoint.Targets.Count(target => target.Outcome.Length > 0),
        total: job.Checkpoint.Targets.Length, element: BackgroundTaskElementResolver.Health);

    private void ExecuteBulkSynchronization(BulkSyncJob job)
    {
        if (!scheduler.IsOperationPending(job.Id)) return;
        var deferred = false;
        lock (_analysisGate)
        {
            if (Volatile.Read(ref _analysisStopping) != 0 || job.Execution is { IsCompleted: false }) deferred = true;
            else
            {
                var source = new CancellationTokenSource();
                job.Cancellation = source;
                job.Execution = Task.Run(() => RunBulkSynchronizationAsync(job, source));
            }
        }
        if (deferred) scheduler.DeferTaskExecution(job.Id, "Attente de la fin de l’unité de synchronisation en cours");
    }
    private void InterruptBulkSynchronization(BulkSyncJob job)
    {
        CancellationTokenSource? source;
        lock (_analysisGate) source = job.Cancellation;
        if (source is not null) { try { source.Cancel(); } catch (ObjectDisposedException) { } }
        else
        {
            DeleteBulkCheckpoint(job);
            new BackgroundTaskScheduler.OperationHandle(scheduler, job.Id).Cancelled();
            lock (_analysisGate) _syncJobs.Remove(job.Id);
        }
    }
    private void SaveSyncTarget(BulkSyncJob job, int index, SyncTarget target)
    {
        if (job.Checkpoint.Version >= 2)
        {
            var start = index / SyncBatchSize * SyncBatchSize;
            var batch = job.Checkpoint.Targets.Skip(start).Take(SyncBatchSize).ToArray();
            batch[index - start] = target;
            WriteAtomically(SyncBatchPath(job.Id, start), JsonSerializer.Serialize(new SyncBatchCheckpoint(start, batch)));
            lock (_analysisGate) job.Checkpoint.Targets[index] = target;
            return;
        }
        var targets = job.Checkpoint.Targets.ToArray();
        targets[index] = target;
        var next = job.Checkpoint with { Targets = targets };
        // Metadata writes are already committed before this checkpoint. If a
        // crash falls between the two, a retry is idempotent by stable identity.
        WriteAtomically(BulkCheckpointPath(job.Id), JsonSerializer.Serialize(next));
        lock (_analysisGate) job.Checkpoint = next;
    }
    private static string SyncBatchPath(string id, int start) => Path.Combine(BulkCheckpointPath(id) + ".items", $"batch-{start:D8}.json");
    private static void RestoreSyncBatches(BulkSyncCheckpoint checkpoint)
    {
        if (checkpoint.Version < 2) return;
        for (var start = 0; start < checkpoint.Targets.Length; start += SyncBatchSize)
        {
            var batch = ReadState<SyncBatchCheckpoint>(SyncBatchPath(checkpoint.TaskId, start));
            if (batch is null) continue;
            if (batch.Start != start || batch.Targets is null || batch.Targets.Length != Math.Min(SyncBatchSize, checkpoint.Targets.Length - start) ||
                batch.Targets.Where((target, offset) => target is null || target.Key != checkpoint.Targets[start + offset].Key ||
                    target.Name is null || target.Error is null || target.Language != checkpoint.Targets[start + offset].Language ||
                    target.Outcome is not ("" or "Success" or "Unavailable" or "NotApplicable" or "Failed")).Any())
            { UiPerformanceTrace.Event("HEALTH_ACTOR_CHECKPOINT_INVALID", $"task={checkpoint.TaskId} batch={start}"); continue; }
            Array.Copy(batch.Targets, 0, checkpoint.Targets, start, batch.Targets.Length);
        }
    }
    private static void DeleteBulkCheckpoint(BulkSyncJob job)
    {
        File.Delete(BulkCheckpointPath(job.Id));
        File.Delete(BulkCheckpointPath(job.Id) + ".bak");
        for (var start = 0; start < job.Checkpoint.Targets.Length; start += SyncBatchSize)
        {
            File.Delete(SyncBatchPath(job.Id, start)); File.Delete(SyncBatchPath(job.Id, start) + ".bak");
        }
        var directory = BulkCheckpointPath(job.Id) + ".items";
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }
    private async Task RunBulkSynchronizationAsync(BulkSyncJob job, CancellationTokenSource source)
    {
        BackgroundTaskScheduler.OperationHandle? parent = null;
        var token = source.Token;
        var finished = false;
        var gateEntered = false;
        try
        {
            parent = scheduler.BeginOperation(job.Id, "health.bulk-sync", BulkName(job), BackgroundWorkPriority.UserSynchronization,
                pause: () => InterruptBulkSynchronization(job), cancel: () => InterruptBulkSynchronization(job),
                resume: () => ExecuteBulkSynchronization(job), retry: () => ExecuteBulkSynchronization(job),
                queuedUtc: job.Checkpoint.CreatedUtc, requirePending: true, createStageRows: false,
                element: BackgroundTaskElementResolver.Health);
            parent.SetCheckpointAvailable(true);
            using var scope = parent.EnterScope();
            parent.Report("Attente des ressources de synchronisation", job.Checkpoint.Targets.Count(item => item.Outcome.Length > 0), job.Checkpoint.Targets.Length);
            await _bulkExecutionGate.WaitAsync(token).ConfigureAwait(false);
            gateEntered = true;
            using var responses = metadataService.BeginTargetedSynchronizationScope();
            UiPerformanceTrace.Event("HEALTH_BULK_SYNC_STARTED", $"task={job.Id} targets={job.Checkpoint.Targets.Length}");
            BackgroundTaskScheduler.OperationHandle? activeBatch = null;
            var activeBatchStart = -1;
            for (var index = 0; index < job.Checkpoint.Targets.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var target = job.Checkpoint.Targets[index];
                if (target.Outcome.Length > 0) continue;
                ReportBulkProgress(parent, job, "Synchronisation — " + target.Name);
                var batchStart = index / SyncBatchSize * SyncBatchSize;
                var batchCount = Math.Min(SyncBatchSize, job.Checkpoint.Targets.Length - batchStart);
                if (batchStart != activeBatchStart)
                {
                    activeBatch?.Complete();
                    activeBatchStart = batchStart;
                    activeBatch = scheduler.BeginOperation(job.Id + ":batch:" + batchStart, "health.sync-batch",
                        $"Lot {batchStart / SyncBatchSize + 1} — fiches {batchStart + 1} à {batchStart + batchCount}", BackgroundWorkPriority.UserSynchronization,
                        createStageRows: false);
                }
                var child = activeBatch!;
                var displayElement = target.PersonId > 0 ? BackgroundTaskElementResolver.Person(target.PersonId, target.Name)
                    : BackgroundTaskElementResolver.Media(target.MediaId, target.Name);
                child.SetElement(displayElement);
                using var childScope = child.EnterScope();
                void Step(string stage, int step) => child.Report(target.Name + " — " + stage,
                    (index - batchStart) * 3 + step, batchCount * 3);
                try
                {
                    Step("Vérification des données locales", 0);
                    var before = target.PersonId > 0
                        ? await RefreshActorDiagnosticAsync(target.PersonId, job.Libraries, token)
                        : await RefreshMediaDiagnosticAsync(target.MediaId, job.Libraries, token);
                    if (!before.Any(CanSynchronize))
                    {
                        var unavailableBefore = await scheduler.Schedule("health.sync-source-result", BackgroundWorkPriority.UserSynchronization,
                            BackgroundResource.Sql, _ => HasUnavailableData(target), cancellationToken: token, awaitCancellationCompletion: true);
                        SaveSyncTarget(job, index, target with { Outcome = unavailableBefore ? "Unavailable" : "NotApplicable" });
                        Step("Données déjà prêtes ou non disponibles à la source", 3);
                        ReportBulkProgress(parent, job, "Synchronisation");
                        UiPerformanceTrace.Event("HEALTH_ISSUE_NOT_APPLICABLE", $"target={target.Key} remote_request=false");
                        continue;
                    }
                    if (!metadataService.IsConfigured) throw new InvalidOperationException("Configurez TMDB pour synchroniser ces fiches.");
                    if (target.Saved)
                    {
                        var present = await scheduler.Schedule("health.sync-checkpoint-verify", BackgroundWorkPriority.UserSynchronization,
                            BackgroundResource.Sql, _ => target.PersonId > 0
                                ? repository.LoadPerson(target.PersonId, target.Language)?.Person.SourceData is { Count: > 0 }
                                : repository.LoadForFiles([repository.FindPath(target.MediaId) ?? ""]).Values.FirstOrDefault()?.SourceData is { Count: > 0 },
                            cancellationToken: token, awaitCancellationCompletion: true);
                        if (!present) { target = target with { Saved = false }; SaveSyncTarget(job, index, target); }
                    }
                    if (!target.Saved)
                    {
                        Step("Récupération et enregistrement des données disponibles", 1);
                        await SynchronizeWithRetryAsync(target, job.Libraries, token);
                        target = target with { Saved = true };
                        SaveSyncTarget(job, index, target);
                    }
                    // This local, reconstructible phase is rerun after a pause
                    // without fetching metadata again. It uses the existing
                    // thumbnail pipeline, scoped to this one persisted object.
                    await PrepareSyncImagesAsync(target, token);
                    Step("Vérification du résultat et actualisation du diagnostic", 2);
                    var remaining = target.PersonId > 0
                        ? await RefreshActorDiagnosticAsync(target.PersonId, job.Libraries, token)
                        : await RefreshMediaDiagnosticAsync(target.MediaId, job.Libraries, token);
                    if (remaining.Any(CanSynchronize)) throw new IOException("Des données récupérables restent manquantes ou n’ont pas pu être téléchargées.");
                    var unavailable = await scheduler.Schedule("health.sync-source-result", BackgroundWorkPriority.UserSynchronization,
                        BackgroundResource.Sql, _ => HasUnavailableData(target), cancellationToken: token, awaitCancellationCompletion: true);
                    SaveSyncTarget(job, index, target with { Outcome = unavailable ? "Unavailable" : "Success" });
                    Step(unavailable ? "Fiche prête — certaines données ne sont pas fournies par TMDB" : "Fiche synchronisée", 3);
                    ReportBulkProgress(parent, job, "Synchronisation");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { child.Cancelled(); throw; }
                catch (Exception error)
                {
                    SaveSyncTarget(job, index, target with { Outcome = "Failed", Error = error.Message });
                    child.Warn(target.Name + " : " + error.Message);
                    Step("Échec de cette fiche — poursuite du lot", 3);
                    ReportBulkProgress(parent, job, "Synchronisation");
                    UiPerformanceTrace.Event(target.PersonId > 0 ? "PERSON_SYNC_FAILED" : "HEALTH_MEDIA_SYNC_FAILED", $"target={target.Key} error={error}");
                }
            }
            activeBatch?.Complete();
            var errors = job.Checkpoint.Targets.Count(target => target.Outcome == "Failed");
            var unavailableCount = job.Checkpoint.Targets.Count(target => target.Outcome == "Unavailable");
            var succeeded = job.Checkpoint.Targets.Count(target => target.Outcome == "Success");
            var alreadyReady = job.Checkpoint.Targets.Count(target => target.Outcome == "NotApplicable");
            if (errors > 0) parent.Warn($"Terminée avec {errors} erreur(s) et {unavailableCount} fiche(s) sans donnée supplémentaire disponible.");
            parent.Report($"Terminée — {succeeded:N0} synchronisées · {alreadyReady:N0} déjà prêtes · {unavailableCount:N0} indisponibles à la source · {errors:N0} erreurs",
                job.Checkpoint.Targets.Length, job.Checkpoint.Targets.Length);
            token.ThrowIfCancellationRequested();
            DeleteBulkCheckpoint(job);
            parent.Complete();
            finished = true;
            UiPerformanceTrace.Event("HEALTH_BULK_SYNC_COMPLETED", $"task={job.Id} success={succeeded} ready={alreadyReady} errors={errors} unavailable={unavailableCount}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var handle = parent ?? new BackgroundTaskScheduler.OperationHandle(scheduler, job.Id);
            var state = scheduler.GetOperationsSnapshot("health.bulk-sync").FirstOrDefault(task => task.Id == job.Id)?.State;
            if (state == "CancelRequested")
            {
                DeleteBulkCheckpoint(job); handle.Cancelled(); finished = true;
            }
            else if (Volatile.Read(ref _analysisStopping) != 0) handle.Interrupted();
            else if (state == "PauseRequested") handle.Paused();
            else handle.Interrupted();
        }
        catch (OperationCanceledException) when (parent is null) { }
        catch (Exception error) { parent?.Fail(error.Message); UiPerformanceTrace.Event("HEALTH_BULK_SYNC_FAILED", error.ToString()); }
        finally
        {
            FlushHealthResults();
            if (gateEntered) _bulkExecutionGate.Release();
            lock (_analysisGate)
            {
                job.Cancellation = null;
                if (finished) _syncJobs.Remove(job.Id);
            }
            source.Dispose();
        }
    }

    private static void ReportBulkProgress(BackgroundTaskScheduler.OperationHandle parent, BulkSyncJob job, string stage)
    {
        var targets = job.Checkpoint.Targets;
        var completed = targets.Count(target => target.Outcome.Length > 0);
        parent.Report($"{stage} · {targets.Count(t => t.Outcome == "Success"):N0} réussies · " +
            $"{targets.Count(t => t.Outcome == "Unavailable"):N0} indisponibles à la source · " +
            $"{targets.Count(t => t.Outcome == "Failed"):N0} erreurs · {targets.Length - completed:N0} restantes", completed, targets.Length);
    }

    private async Task SynchronizeWithRetryAsync(SyncTarget target, IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (target.PersonId > 0) await SynchronizePersonDataAsync(target, token).ConfigureAwait(false);
                else await SynchronizeMediaDataAsync(target, libraries, token).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (attempt < 2 && !token.IsCancellationRequested &&
                (error is System.Net.Http.HttpRequestException http && ((int?)http.StatusCode is 429 or >= 500) || error is IOException))
            {
                scheduler.ReportCurrentWork($"Réessai {attempt + 1}/2 — attente temporaire de la source");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << attempt)), token).ConfigureAwait(false);
            }
        }
    }

    private async Task SynchronizePersonDataAsync(SyncTarget target, CancellationToken token)
    {
        UiPerformanceTrace.Event("PERSON_SYNC_STARTED", $"person={target.PersonId} language={target.Language}");
        var started = DateTime.UtcNow;
        // TMDB queues each real request itself. Do not hold a network slot
        // while waiting for another queued network slot (nested starvation).
        await metadataService.LoadPersonAsync(target.PersonId, target.Language, token,
            requirePortrait: true, forceRefresh: true).ConfigureAwait(false);
        var saved = await scheduler.Schedule("health.actor-verify", BackgroundWorkPriority.UserSynchronization,
            BackgroundResource.Sql, _ => repository.LoadPerson(target.PersonId, target.Language),
            cancellationToken: token, awaitCancellationCompletion: true);
        var sourceStatus = repository.LoadPersonSourceEvidence(target.PersonId, "Profile", target.Language);
        if (SourceData.IsVerified(sourceStatus) && sourceStatus!.Availability == SourceDataAvailability.Unavailable) return;
        if (saved is null || saved.Value.UpdatedUtc < started || saved.Value.Person.TmdbId != target.PersonId)
            throw new IOException("La source n’a pas actualisé la fiche. Les anciennes données et le diagnostic ont été conservés.");
    }
    private bool HasUnavailableData(SyncTarget target)
    {
        var evidence = target.PersonId > 0 ? repository.LoadPerson(target.PersonId, target.Language)?.Person.SourceData
            : repository.LoadForFiles([repository.FindPath(target.MediaId) ?? ""]).Values.FirstOrDefault()?.SourceData;
        if (target.PersonId > 0)
            foreach (var field in new[] { "Profile", "Portrait" })
                if (repository.LoadPersonSourceEvidence(target.PersonId, field, target.Language) is { } source &&
                    SourceData.IsVerified(source) && source.Availability == SourceDataAvailability.Unavailable) return true;
        return evidence?.Any(pair => pair.Key != "Birthday" && SourceData.IsUnavailable(evidence, pair.Key)) == true;
    }

    private async Task PrepareSyncImagesAsync(SyncTarget target, CancellationToken token)
    {
        if (target.PersonId > 0)
        {
            var available = await scheduler.Schedule("health.sync-image-source", BackgroundWorkPriority.UserSynchronization,
                BackgroundResource.Sql, _ => repository.LoadPersonSourceEvidence(target.PersonId, "Profile", target.Language),
                cancellationToken: token, awaitCancellationCompletion: true);
            if (SourceData.IsVerified(available) && available!.Availability == SourceDataAvailability.Unavailable) return;
        }
        var images = await scheduler.Schedule("health.sync-local-images", BackgroundWorkPriority.UserSynchronization,
            BackgroundResource.Sql, _ => target.PersonId > 0
                ? new TmdbMediaMetadata
                {
                    Cast = [new() { TmdbId = target.PersonId,
                    ProfileLocalPath = repository.LoadPerson(target.PersonId, target.Language)?.Person.ProfileLocalPath }]
                }
                : repository.LoadForFiles([repository.FindPath(target.MediaId) ?? ""]).Values.FirstOrDefault(),
            cancellationToken: token, awaitCancellationCompletion: true);
        if (images is null) return;
        await scheduler.Schedule("health.sync-thumbnails", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Disk,
            ct => LibraryThumbnailStore.PrepareMetadata([images], cancellationToken: ct, includeProfiles: target.PersonId > 0),
            cancellationToken: token, awaitCancellationCompletion: true);
    }
}
