using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private sealed record ActorSyncCheckpoint(int Version, int PersonId, string Name, string Language,
        string TaskId, bool MetadataSaved = false);

    internal void SynchronizeActor(FuzeHealthIssue issue, IReadOnlyList<MediaLibraryData> libraries) =>
        SynchronizeSelection([issue], libraries);

    private async Task RestoreActorSynchronizationsAsync(IReadOnlyList<MediaLibraryData> libraries)
    {
        var saved = await scheduler.Schedule("health.restore-actor-sync", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, token =>
            {
                var records = new List<BulkSyncCheckpoint>();
                if (!Directory.Exists(StateDirectory)) return records;
                foreach (var path in Directory.EnumerateFiles(StateDirectory, "health-bulk-sync-*.json", SearchOption.TopDirectoryOnly))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var record = ReadState<BulkSyncCheckpoint>(path);
                        if (record is null || record.Version is not (1 or 2) || record.TaskId is null ||
                            !record.TaskId.StartsWith("health-bulk-sync:", StringComparison.Ordinal) ||
                            !Guid.TryParseExact(record.TaskId["health-bulk-sync:".Length..], "N", out _) ||
                            record.Targets is null || record.Targets.Length == 0 || record.Targets.Any(target =>
                                target is null || target.PersonId < 0 || target.MediaId is null || target.PersonId == 0 && target.MediaId.Length == 0 ||
                                target.Name is null || target.Language is null || target.Outcome is not ("" or "Success" or "Unavailable" or "NotApplicable" or "Failed")) ||
                            record.Targets.DistinctBy(target => target.Key).Count() != record.Targets.Length ||
                            !Path.GetFullPath(path).Equals(BulkCheckpointPath(record.TaskId), StringComparison.OrdinalIgnoreCase))
                            throw new JsonException("Checkpoint de synchronisation ciblée invalide.");
                        RestoreSyncBatches(record);
                        records.Add(record);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                    { UiPerformanceTrace.Event("HEALTH_ACTOR_CHECKPOINT_INVALID", error.ToString()); }
                }
                return records;
            });
        foreach (var record in saved.OrderBy(record => record.CreatedUtc))
        {
            if (Volatile.Read(ref _analysisStopping) != 0) return;
            BulkSyncJob? job = null;
            lock (_analysisGate)
            {
                if (_syncJobs.ContainsKey(record.TaskId)) continue;
                var claimed = _syncJobs.Values.SelectMany(active => active.Checkpoint.Targets)
                    .Where(target => target.Outcome.Length == 0).Select(target => target.Key).ToHashSet(StringComparer.Ordinal);
                if (record.Targets.Any(target => target.Outcome.Length == 0 && claimed.Contains(target.Key)))
                {
                    // A manual request may have preceded startup recovery.
                    // Its own durable checkpoint already owns those IDs; keep
                    // restoring the other targets instead of stranding a batch.
                    var remaining = record.Targets.Where(target => target.Outcome.Length > 0 || !claimed.Contains(target.Key)).ToArray();
                    UiPerformanceTrace.Event("HEALTH_SYNC_RECOVERY_DEDUPLICATED", $"task={record.TaskId} remaining={remaining.Length}");
                    if (remaining.Length == 0) { File.Delete(BulkCheckpointPath(record.TaskId)); continue; }
                    // Reindexing makes old sidecar offsets invalid. Commit the
                    // merged state in the legacy full manifest before resuming.
                    var adjusted = record with { Version = 1, Targets = remaining };
                    WriteAtomically(BulkCheckpointPath(record.TaskId), JsonSerializer.Serialize(adjusted));
                    job = new(adjusted, libraries);
                }
                else job = new(record, libraries);
                _syncJobs.Add(job.Id, job);
            }
            RegisterBulkSynchronization(job);
        }
        // Migrate the previous one-person checkpoints without losing their
        // committed metadata phase. New requests use the same bulk pipeline.
        if (!Directory.Exists(StateDirectory)) return;
        foreach (var path in Directory.EnumerateFiles(StateDirectory, "actor-sync-*.json", SearchOption.TopDirectoryOnly))
        {
            if (Volatile.Read(ref _analysisStopping) != 0) return;
            try
            {
                var old = JsonSerializer.Deserialize<ActorSyncCheckpoint>(File.ReadAllText(path));
                if (old is null || old.Version != 1 || old.PersonId <= 0 || old.Name is null || old.Language is null ||
                    !Path.GetFileName(path).Equals($"actor-sync-{old.PersonId}.json", StringComparison.Ordinal))
                    throw new JsonException("Ancien checkpoint acteur invalide.");
                QueueSynchronization([new SyncTarget(old.PersonId, "", old.Name,
                    TmdbMetadataService.ResolveLanguage(old.Language), old.MetadataSaved)], libraries);
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            { UiPerformanceTrace.Event("HEALTH_ACTOR_CHECKPOINT_INVALID", error.ToString()); }
        }
    }

    private async Task<FuzeHealthIssue[]> RefreshActorDiagnosticAsync(int personId,
        IReadOnlyList<MediaLibraryData> libraries, CancellationToken token,
        BackgroundWorkPriority priority = BackgroundWorkPriority.UserSynchronization)
    {
        var data = await scheduler.Schedule("health.actor-context", priority,
            BackgroundResource.Sql, ct => repository.CaptureHealthSnapshot(true, ct, personId),
            cancellationToken: token, awaitCancellationCompletion: true);
        var issues = await scheduler.Schedule("health.actor-diagnostic", priority,
            BackgroundResource.Disk, ct =>
            {
                var scoped = HealthLibraryScope.Build(data, libraries, ct).Data;
                var context = new DiagnosticContext(scoped, libraries);
                return BuildActorDiagnostics(scoped, libraries, ct).Concat(BuildActorIntegrityDiagnostics(scoped, ct))
                    .DistinctBy(issue => issue.Id).Select(context.Enrich).ToArray();
            }, cancellationToken: token, awaitCancellationCompletion: true);
        issues = issues.Select(issue => issue with { VerifiedUtc = DateTime.UtcNow,
            CheckStage = LegacyIssueStage(issue.Rule), CheckUnit = issue.Rule == "actor-local-state" ? "person:" + personId :
                "portrait:" + personId + ":" + issue.PersonLanguage }).ToArray();
        await scheduler.Schedule("health.actor-result", priority, BackgroundResource.Disk, ct =>
        {
            ct.ThrowIfCancellationRequested();
            lock (_resultGate)
            {
                var generation = Interlocked.Increment(ref _actorRefreshGeneration);
                _actorCorrections[personId] = (generation, issues);
                var current = LoadLastScanLocked();
                if (current is null) return;
                var refreshed = ApplyActorCorrection(current, personId, issues);
                foreach (var issue in current.Issues.Where(issue => issue.PersonId == personId && !refreshed.Issues.Any(item => item.Id == issue.Id)))
                    UiPerformanceTrace.Event("HEALTH_ISSUE_RESOLVED", $"person={personId} issue={issue.Id}");
                StoreResultLocked(refreshed, persist: DateTime.UtcNow - _lastResultWrittenUtc >= TimeSpan.FromSeconds(2));
            }
        }, cancellationToken: token, awaitCancellationCompletion: true);
        NotifyHealthCorrection();
        return issues;
    }

    private int _healthNotificationQueued;
    private void NotifyHealthCorrection()
    {
        if (Interlocked.Exchange(ref _healthNotificationQueued, 1) != 0) return;
        _ = NotifyHealthCorrectionBatchAsync();
    }

    private async Task NotifyHealthCorrectionBatchAsync()
    {
        await Task.Delay(400).ConfigureAwait(false);
        Interlocked.Exchange(ref _healthNotificationQueued, 0);
        if (LatestScan is not { } result) return;
        try { ScanCompleted?.Invoke(result); }
        catch (Exception error) { UiPerformanceTrace.Event("HEALTH_RESULT_NOTIFICATION_FAILED", error.ToString()); }
    }
}
