using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    internal sealed record ActorReconciliationReport(int Actors, int PortraitsAvailable, int ThumbnailsRebuilt,
        int UnavailableAtSource, int RemainingIssues, int ResolvedIssues, IReadOnlyDictionary<string, int> Causes);

    // Local-first repair/revalidation, shared by the one-time background upgrade
    // and the maintenance tool. No HTTP, media associations or manual text edits.
    internal async Task<ActorReconciliationReport> ReconcileActorLocalDataAsync(IReadOnlyList<MediaLibraryData> libraries,
        CancellationToken ct = default)
    {
        var scan = LoadLastScan();
        var actors = (scan?.Issues ?? []).Where(issue => issue.Rule == "actor-local-state" && issue.PersonId > 0)
            .DistinctBy(issue => issue.PersonId).ToArray();
        var portraits = 0; var thumbs = 0; var unavailable = 0;
        var causes = new Dictionary<string, int>();
        if (actors.Length == 0) return new(0, 0, 0, 0, 0, 0, causes);
        var operation = scheduler.BeginOperation("actor-local-reconciliation-267", "local-data.reconciliation",
            "Réconciliation des données locales des acteurs", BackgroundWorkPriority.Maintenance);
        using var scope = operation.EnterScope();
        try
        {
            // SQLite online backup is coherent even when WAL is active. Retain all
            // authoritative data before adjusting derived artwork references.
            await scheduler.Schedule("local-data.backup", BackgroundWorkPriority.Maintenance, BackgroundResource.Sql, _ =>
            {
                Directory.CreateDirectory(Path.Combine(StateDirectory, "recovery-backups"));
                using var source = FuzeCatalogDatabase.OpenConnection();
                using var backup = new SqliteConnection("Data Source=" + Path.Combine(StateDirectory, "recovery-backups",
                    $"before-actor-reconciliation-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.db"));
                backup.Open(); source.BackupDatabase(backup);
            }, cancellationToken: ct).ConfigureAwait(false);
            foreach (var actor in actors)
            {
                ct.ThrowIfCancellationRequested();
                await scheduler.WaitForPlaybackBudgetAsync(ct).ConfigureAwait(false);
                await scheduler.Schedule("local-data.reconcile-person", BackgroundWorkPriority.Maintenance, BackgroundResource.Image, token =>
                {
                    var id = actor.PersonId!.Value;
                    var language = TmdbPersonStore.NormalizeLanguage(string.IsNullOrWhiteSpace(actor.PersonLanguage) ? "fr-FR" : actor.PersonLanguage);
                    var person = repository.LoadPerson(id, language)?.Person;
                    var resolution = repository.ResolvePersonPortrait(id, language, isValid: LocalAvailabilityService.Shared.ImageValid);
                    if (resolution.Path is { } path)
                    {
                        portraits++;
                        repository.SavePersonProfileImagePath(id, language, path);
                        if (CacheProfileService.Current.PrepareMultipleThumbnailSizes && !resolution.IsThumbnail)
                        {
                            var before = LibraryThumbnailStore.CountPreparedVariants(path, "person", true, LocalAvailabilityService.Shared.ImageValid);
                            if (before.Ready < before.Total)
                            {
                                LibraryThumbnailStore.PrepareImageVariants(path, "person", token, LocalAvailabilityService.Shared.ImageValid);
                                var after = LibraryThumbnailStore.CountPreparedVariants(path, "person", true, LocalAvailabilityService.Shared.ImageValid);
                                thumbs += Math.Max(0, after.Ready - before.Ready);
                            }
                        }
                    }
                    var state = LocalAvailabilityService.Shared.EvaluatePerson(id, person, refresh: true, language: language);
                    if (state.Items.Where(item => item.Target?.Field.StartsWith("Portrait", StringComparison.Ordinal) == true).All(item => item.Ready))
                    {
                        var previous = repository.LoadPersonSourceEvidence(id, "Portrait", language);
                        if (previous?.SynchronizationFailed == true)
                            repository.SavePersonSourceEvidence(id, "Portrait", language, previous with
                            { SynchronizationFailed = false, FailureKind = SourceFailureKind.None, FailureMessage = "", HttpStatus = null });
                    }
                    unavailable += state.UnavailableCount;
                    foreach (var item in state.Items.Where(item => !item.Ready))
                    {
                        var cause = item.FailureKind == SourceFailureKind.None ? item.Name + ":" + item.StatusLabel : item.FailureKind.ToString();
                        causes[cause] = causes.GetValueOrDefault(cause) + 1;
                    }
                    operation.Report("Vérification locale et miniatures", portraits, actors.Length);
                }, cancellationToken: ct).ConfigureAwait(false);
            }
            var snapshot = await scheduler.Schedule("local-data.reconcile-snapshot", BackgroundWorkPriority.Maintenance,
                BackgroundResource.Sql, token => repository.CaptureHealthSnapshot(false, token), cancellationToken: ct).ConfigureAwait(false);
            var context = new DiagnosticContext(snapshot, libraries);
            var refreshed = new List<FuzeHealthIssue>();
            foreach (var actor in actors)
            {
                await scheduler.WaitForPlaybackBudgetAsync(ct).ConfigureAwait(false);
                var current = await scheduler.Schedule("local-data.revalidate-person", BackgroundWorkPriority.Maintenance,
                    BackgroundResource.Disk, _ => context.ActorIssueFor(actor.PersonId!.Value), cancellationToken: ct).ConfigureAwait(false);
                if (current is not null) refreshed.Add(current);
            }
            lock (_resultGate)
            {
                var current = LoadLastScanLocked();
                if (current is not null && current.ScannedUtc == scan!.ScannedUtc)
                {
                    var ids = actors.Select(actor => actor.PersonId).ToHashSet();
                    var next = current with
                    {
                        Issues = current.Issues.Where(issue => issue.Rule != "actor-local-state" ||
                            !ids.Contains(issue.PersonId)).Concat(refreshed).DistinctBy(issue => issue.Id).ToArray()
                    };
                    WriteAtomically(LastScanPath, JsonSerializer.Serialize(next));
                    _latestScan = next;
                }
            }
            var report = new ActorReconciliationReport(actors.Length, portraits, thumbs, unavailable, refreshed.Count,
                Math.Max(0, actors.Length - refreshed.Count), causes);
            WriteAtomically(Path.Combine(StateDirectory, "actor-reconciliation-267.json"), JsonSerializer.Serialize(report));
            BackgroundSchedulerTrace.Event("ACTOR_LOCAL_RECONCILIATION", JsonSerializer.Serialize(report));
            operation.Complete();
            return report;
        }
        catch (OperationCanceledException) { operation.Cancelled(); throw; }
        catch (Exception error) { operation.Fail(error.Message); throw; }
    }
}
