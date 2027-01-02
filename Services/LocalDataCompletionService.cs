using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>One resumable field-repair workflow for library sync, completion
/// and local-availability dialogs. Availability, not a successful HTTP response,
/// is authoritative for the final result.</summary>
internal sealed partial class LocalDataCompletionService(TmdbMetadataService metadata,
    LocalAvailabilityService availability, BackgroundTaskScheduler scheduler)
{
    internal sealed record Result(int Failed, LibraryAvailabilitySummary? Summary, string Message, string DiagnosticPath = "");
    private sealed class Checkpoint
    {
        public Checkpoint() { }
        public int Version { get; set; } = 1;
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public BackgroundTaskElement? Element { get; set; }
        public string LibraryKey { get; set; } = "";
        public string LibraryName { get; set; } = "";
        public string Language { get; set; } = "";
        public string[] Files { get; set; } = [];
        public Dictionary<string, string> MediaIds { get; set; } = [];
        public Dictionary<string, string> ExpectedAssociations { get; set; } = [];
        public Dictionary<int, string> AffectedPeople { get; set; } = [];
        public bool Library { get; set; }
        public LocalAvailabilityTarget[] Targets { get; set; } = [];
        public LocalAvailabilityTarget[] Roots { get; set; } = [];
        public Dictionary<string, string> Outcomes { get; set; } = [];
        public Dictionary<string, string> Details { get; set; } = [];
        public int Next { get; set; }
        public int Pass { get; set; }
        public string State { get; set; } = "Running";
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }
    private sealed class Job(Checkpoint checkpoint)
    {
        internal readonly Checkpoint Data = checkpoint;
        internal Task<Result>? Execution;
        internal CancellationTokenSource? Cancellation;
        internal volatile bool PauseRequested;
        internal volatile bool CancelRequested;
    }
    private readonly object _gate = new();
    internal Func<IDisposable>? BeginAssociationWork { get; init; }
    private readonly Dictionary<string, Job> _jobs = [];
    private bool _stopping;
    private static string DirectoryPath => Path.Combine(FuzeStoragePaths.DataRoot, "metadata", "local-data-jobs");
    private static string FilePath(Checkpoint data) => Path.Combine(DirectoryPath, data.Id + ".json");
    private static string Key(string scope) => "local-data-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..24];

    internal Task<Result> CompleteLibraryAsync(string libraryKey, string name, string? language,
        IReadOnlyCollection<string> files, CancellationToken cancellationToken = default)
    {
        var snapshot = files.ToArray();
        return Task.Run(() =>
        {
            using var independent = BackgroundTaskScheduler.EnterIndependentCompletionScope();
            var paths = snapshot.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var data = new Checkpoint
            {
                Id = Key(libraryKey + "\n" + string.Join("\n", paths)),
                Name = "Vérification et réparation des données locales — " + name,
                Element = BackgroundTaskElementResolver.Library(libraryKey, name),
                LibraryKey = libraryKey,
                LibraryName = name,
                Library = true,
                Language = TmdbMetadataService.ResolveLanguage(language),
                Files = paths
            };
            return Start(data, cancellationToken);
        }, CancellationToken.None);
    }

    internal Task<Result> SynchronizeAsync(IReadOnlyList<LocalAvailabilityTarget> targets, string name,
        BackgroundTaskElement? element = null)
    {
        var normalized = Normalize(targets);
        if (normalized.Length == 0)
            return Task.FromResult(new Result(0, null,
                LocalizationService.GetKey("Library.Completion.AlreadyLocal")));
        return Start(new Checkpoint
        {
            Id = Key(string.Join("\n", normalized.Select(t => t.Key).Order())),
            Name = "Synchronisation des données manquantes — " + name,
            Targets = normalized,
            Roots = normalized,
            Element = element ?? (normalized.All(t => t.PersonId > 0) && normalized.Select(t => t.PersonId).Distinct().Count() == 1
                ? BackgroundTaskElementResolver.Person(normalized[0].PersonId, name)
                : BackgroundTaskElementResolver.System(Key(string.Join("\n", normalized.Select(t => t.ObjectKey).Order())), name)),
            MediaIds = new(MediaRepository.Shared.FindMediaIds(normalized.Where(t => t.MediaPath.Length > 0).Select(t => t.MediaPath)),
                StringComparer.OrdinalIgnoreCase)
        }, default);
    }

    private static LocalAvailabilityTarget[] Normalize(IEnumerable<LocalAvailabilityTarget> targets) => targets
        .Select(t => t.PersonId > 0 ? t with { Language = TmdbPersonStore.NormalizeLanguage(t.Language) } : t)
        .DistinctBy(t => t.PersonId > 0 && t.Field is "Portrait" or "PortraitOriginal" or "PortraitReference" or "PortraitThumbnails"
            ? $"person:{t.PersonId}:{t.Field}" : t.Key).ToArray();

    private Task<Result> Start(Checkpoint data, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_stopping) throw new OperationCanceledException("Fermeture de Fuze.");
            if (!_jobs.TryGetValue(data.Id, out var job))
            {
                job = new(data); _jobs.Add(data.Id, job); Save(data);
            }
            if (job.Execution is { IsCompleted: false }) return job.Execution.WaitAsync(cancellationToken);
            if (job.Data.State is "Cancelled" or "Interrupted")
            {
                foreach (var key in job.Data.Outcomes.Where(p => p.Value.Length > 0).Select(p => p.Key).ToArray())
                    job.Data.Outcomes.Remove(key);
                job.Data.Pass = 0;
            }
            job.PauseRequested = job.CancelRequested = false;
            job.Cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            job.Execution = Task.Run(() => RunAsync(job), CancellationToken.None);
            return job.Execution;
        }
    }

    // Restoration uses the saved media IDs and remaining fields, never the
    // broad TMDB synchronization pipeline or a reconstructed list of folders.
    internal void Restore(IReadOnlySet<string> currentLibraries)
    {
        if (!Directory.Exists(DirectoryPath)) return;
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "local-data-*.json"))
        {
            try
            {
                var data = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllText(file));
                if (data is null || data.Version != 1 || data.State is "Completed" or "Cancelled" ||
                    data.Id != Path.GetFileNameWithoutExtension(file) ||
                    (data.Library || data.ExpectedAssociations.Count > 0) && !currentLibraries.Contains(data.LibraryKey)) continue;
                MigratePortraitKeys(data.Outcomes);
                MigratePortraitKeys(data.Details);
                lock (_gate) { if (!_jobs.TryAdd(data.Id, new(data))) continue; }
                scheduler.RegisterResumableOperation(data.Id, "local-data.completion", data.Name,
                    CompletionPriority(data),
                    () => _ = Start(data, default), autoResumeOnRestart: data.State != "Paused",
                    stage: "Reprise de la vérification / réparation ciblée", completed: data.Outcomes.Count,
                    total: data.Outcomes.Count + data.Targets.Length - data.Next,
                    resumeBlockReason: () => _stopping ? "Fermeture de Fuze" : null,
                    cancel: () => Cancel(_jobs[data.Id]), queuedUtc: data.CreatedUtc, element: DisplayElement(data));
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            { BackgroundSchedulerTrace.Event("LOCAL_DATA_CHECKPOINT_ERROR", error.Message); }
        }
    }

    private static void MigratePortraitKeys(Dictionary<string, string> entries)
    {
        // Older checkpoints keyed the same nonlinguistic resource by language.
        // Preserve their validated units and cursor when sharing that resource.
        foreach (var key in entries.Keys.ToArray())
        {
            var parts = key.Split(':');
            if (parts.Length != 4 || parts[0] != "person" || parts[2] == "*" ||
                parts[3] is not ("Portrait" or "PortraitOriginal" or "PortraitReference" or "PortraitThumbnails")) continue;
            var value = entries[key]; entries.Remove(key);
            var common = $"person:{parts[1]}:*:{parts[3]}";
            if (!entries.TryGetValue(common, out var previous) || previous.Length > 0) entries[common] = value;
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _stopping = true;
            foreach (var job in _jobs.Values.Where(j => j.Execution is { IsCompleted: false }))
                try { job.Cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
    internal async Task StopAsync()
    {
        Task[] tasks;
        lock (_gate) { Stop(); tasks = _jobs.Values.Select(j => j.Execution).OfType<Task>().ToArray(); }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (Exception error) { BackgroundSchedulerTrace.Event("LOCAL_DATA_SHUTDOWN", error.Message); }
    }
    private void Cancel(Job job)
    {
        job.CancelRequested = true;
        if (job.Execution is { IsCompleted: false }) job.Cancellation?.Cancel();
        else { job.Data.State = "Cancelled"; Save(job.Data); }
    }

    private async Task<Result> RunAsync(Job job)
    {
        var data = job.Data;
        // A resumed job no longer has the original association dialog or caller.
        using var associationWork = data.ExpectedAssociations.Count > 0 ? BeginAssociationWork?.Invoke() : null;
        using var independent = data.Library ? BackgroundTaskScheduler.EnterIndependentCompletionScope() : null;
        var priority = CompletionPriority(data);
        using var source = job.Cancellation!;
        var ct = source.Token;
        var operation = scheduler.BeginOperation(data.Id, "local-data.completion", data.Name,
            priority,
            pause: () => { job.PauseRequested = true; source.Cancel(); }, cancel: () => Cancel(job),
            resume: () => _ = Start(data, default), retry: () => _ = Start(data, default), element: DisplayElement(data));
        using var scope = operation.EnterScope();
        using var responses = metadata.BeginTargetedSynchronizationScope();
        LibraryAvailabilitySummary? summary = null;
        LocalDataValidationView? initialView = data.Library ? availability.PeekLibraryValidation(data.LibraryKey, data.Language) : null;
        var affectedRoots = data.Roots.Length > 0 ? data.Roots : data.Targets;
        try
        {
            data.State = "Running"; Save(data);
            await YieldAsync().ConfigureAwait(false);
            await EnsureAssociationMatchesAsync(data, ct).ConfigureAwait(false);
            if (data.ExpectedAssociations.Count > 0)
                await RevalidateAssociationAsync(data, ct).ConfigureAwait(false);
            if (data.Library && data.MediaIds.Count == 0)
            {
                data.MediaIds = await scheduler.Schedule("local-data.identities", priority, BackgroundResource.Sql,
                    _ => new Dictionary<string, string>(MediaRepository.Shared.FindMediaIds(data.Files), StringComparer.OrdinalIgnoreCase),
                    cancellationToken: ct).ConfigureAwait(false);
                Save(data);
            }
            do
            {
                await YieldAsync().ConfigureAwait(false);
                // Resume an interrupted repair wave before reevaluating anything.
                if (data.Next >= data.Targets.Length)
                {
                    availability.Invalidate();
                    IReadOnlyList<LocalAvailabilityTarget> remaining;
                    if (data.Library)
                    {
                        var evaluation = await availability.EvaluateLibraryAsync(CurrentFiles(data), data.Language,
                            scheduler, priority, ct,
                            (done, total) => operation.Report("Vérification des données locales", done, total),
                            libraryKey: data.LibraryKey, forceIncomplete: true, libraryName: data.LibraryName).ConfigureAwait(false);
                        summary = evaluation.Summary;
                        initialView ??= availability.PeekLibraryValidation(data.LibraryKey, data.Language);
                        remaining = evaluation.Targets;
                    }
                    else remaining = (await EvaluateRootsAsync(data, ct).ConfigureAwait(false)).Targets;
                    data.Targets = Normalize(remaining).Where(t => !data.Outcomes.ContainsKey(t.Key)).ToArray();
                    data.Next = 0;
                    Save(data); // Exact field list is durable before the first repair.
                }
                for (; data.Next < data.Targets.Length;)
                {
                    await YieldAsync().ConfigureAwait(false);
                    var target = data.Targets[data.Next];
                    if (target.PersonId > 0) data.AffectedPeople[target.PersonId] = target.Language;
                    var errorMessage = "";
                    try
                    {
                        await EnsureAssociationMatchesAsync(data, ct, target).ConfigureAwait(false);
                        var displayTarget = DisplayTarget(target);
                        using var targetScope = BackgroundTaskScheduler.EnterElementScope(displayTarget);
                        operation.Report(target.Field.Contains("Thumbnails", StringComparison.Ordinal)
                            ? "Miniatures" : "Réparation des données manquantes", data.Outcomes.Count,
                            data.Outcomes.Count + data.Targets.Length - data.Next, element: displayTarget);
                        var outcome = await RepairWithRetryAsync(target, ct).ConfigureAwait(false);
                        availability.CompleteTargetedItem(target);
                        data.Details[target.Key] = outcome;
                        operation.Report($"{outcome} — {target.Field}", data.Outcomes.Count + 1,
                            data.Outcomes.Count + data.Targets.Length - data.Next, element: displayTarget);
                    }
                    catch (AssociationSupersededException) { throw; }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        errorMessage = error.Message;
                        data.Details[target.Key] = "Erreur — " + errorMessage;
                        availability.CompleteTargetedItem(target, errorMessage,
                            error is LocalDataRepairVerificationException verification ? verification.Kind :
                            error is Microsoft.Data.Sqlite.SqliteException ? FusePlayer.Models.SourceFailureKind.InternalConsistency :
                            error is FusePlayer.Models.TmdbNotConfiguredException ? FusePlayer.Models.SourceFailureKind.Authentication :
                            error is System.Text.Json.JsonException ? FusePlayer.Models.SourceFailureKind.SourceTemporary :
                            TmdbHttpTransport.Failure(error).FailureKind);
                        BackgroundSchedulerTrace.Event("LOCAL_DATA_ITEM_FAILED", $"field={target.Key} error={error}");
                    }
                    data.Outcomes[target.Key] = errorMessage;
                    data.Next++;
                    Save(data); // Durable cursor BEFORE a possibly deferred revalidation.
                    if (data.Library)
                    {
                        // Recompute only the unit touched by this exact
                        // repair; publish count + causes in one checkpoint.
                        // Other complete/incomplete units retain their state.
                        var view = availability.PeekLibraryValidation(data.LibraryKey, data.Language);
                        var affected = target.MediaPath.Length > 0 ? [target.MediaPath] :
                            (view?.IncompleteUnits ?? []).Where(unit => unit.Causes.Any(cause => cause.Target?.PersonId == target.PersonId))
                                .SelectMany(unit => unit.Media.Select(member => member.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        summary = (await availability.EvaluateLibraryAsync(CurrentFiles(data), data.Language,
                            scheduler, priority, ct, libraryKey: data.LibraryKey,
                            libraryName: data.LibraryName, forcePaths: affected).ConfigureAwait(false)).Summary;
                    }
                }
                data.Pass++;
                Save(data);
                if (data.ExpectedAssociations.Count > 0)
                    await RevalidateAssociationAsync(data, ct).ConfigureAwait(false);
                if (data.Targets.Length == 0) break;
            } while (data.Pass < 5); // Cast -> sheets -> portraits -> derivatives.

            await YieldAsync().ConfigureAwait(false);
            availability.Invalidate();
            operation.Report("Validation finale", 0, data.Files.Length);
            if (data.Library)
            {
                summary = (await availability.EvaluateLibraryAsync(CurrentFiles(data), data.Language,
                    scheduler, priority, ct,
                    (done, total) => operation.Report("Validation finale", done, total),
                    libraryKey: data.LibraryKey, forceIncomplete: true, libraryName: data.LibraryName).ConfigureAwait(false)).Summary;
            }
            else
            {
                var final = await EvaluateRootsAsync(data, ct).ConfigureAwait(false);
                if (final.Incomplete) operation.Warn("Certaines données restent à vérifier ou à réparer; consulter Disponibilité locale.");
                summary = new(final.Incomplete ? 0 : 1, 1, 0, 0, final.Incomplete ? 1 : 0);
                if (data.ExpectedAssociations.Count > 0)
                    await RevalidateAssociationAsync(data, ct).ConfigureAwait(false);
                await availability.RecheckAffectedLibrariesAsync(affectedRoots.Concat(data.AffectedPeople.Select(pair =>
                    new LocalAvailabilityTarget(pair.Key.ToString(), "Profile", pair.Value, PersonId: pair.Key))).ToArray(),
                    scheduler, ct).ConfigureAwait(false);
            }
            var finalView = data.Library ? availability.PeekLibraryValidation(data.LibraryKey, data.Language) : null;
            var remainingKeys = finalView?.IncompleteUnits?.SelectMany(unit => unit.Causes)
                .Select(item => item.Target?.Key).OfType<string>().ToHashSet();
            var failed = data.Outcomes.Count(pair => pair.Value.Length > 0 && (remainingKeys is null || remainingKeys.Contains(pair.Key)));
            if (failed > 0) operation.Warn($"{failed:N0} champ(s) n’ont pas pu être réparés.");
            if (summary?.Incomplete > 0) operation.Warn($"{summary.Incomplete:N0} média(s) restent incomplets; consulter Disponibilité locale.");
            var message = failed > 0 || summary?.Incomplete > 0
                ? LocalizationService.GetKey("Library.Completion.WithWarnings")
                : LocalizationService.GetKey("Library.Completion.AllLocal");
            if (data.Library && summary?.Incomplete > 0 && finalView is { IncompleteUnits: { } remainingUnits })
            {
                var remaining = remainingUnits.SelectMany(unit => unit.Causes.Select(cause =>
                    (unit.Media.FirstOrDefault(member => member.Path == cause.Target?.MediaPath)?.Title ??
                        unit.Media.FirstOrDefault()?.Title ?? unit.Key) + " — " + cause.Name + " : " +
                    cause.StatusLabel + (cause.Detail.Length > 0 ? " — " + cause.Detail : ""))).ToArray();
                foreach (var detail in remaining) BackgroundSchedulerTrace.Event("LOCAL_DATA_COMPLETION_REMAINING",
                    $"library={data.LibraryKey} {detail}");
                message += " " + LocalizationService.GetKey("Library.Completion.HealthDetails");
            }
            var outcomes = data.Details.Values.GroupBy(value => value.StartsWith("Erreur —", StringComparison.Ordinal) ? "Erreur" : value)
                .Select(group => LocalizationService.FormatKey("Library.Completion.OutcomeCount",
                    DisplayOutcome(group.Key), group.Count())).ToArray();
            if (outcomes.Length > 0)
            {
                var details = string.Join(" · ", outcomes);
                operation.Report(LocalizationService.FormatKey("Settings.Tasks.Stage.FinalWithDetails", details),
                    data.Outcomes.Count, data.Outcomes.Count);
                message += " " + details;
            }
            var reportPath = "";
            if (finalView is not null)
            {
                var report = await scheduler.Schedule("local-data.completion-report", priority,
                    BackgroundResource.Disk, _ => SaveCompletionReport(data, initialView, finalView), cancellationToken: ct).ConfigureAwait(false);
                reportPath = report.Path;
                var before = initialView?.Summary ?? finalView.Summary;
                message = LocalizationService.FormatKey("Library.Completion.Report",
                    before.Complete, before.Total, finalView.Summary.Complete, finalView.Summary.Total,
                    report.Resolved, report.Unavailable);
                if (finalView.Summary.Incomplete > 0)
                    message += " " + LocalizationService.FormatKey("Library.Completion.Remaining",
                        finalView.Summary.Incomplete);
                message += " " + LocalizationService.FormatKey("Library.Completion.Diagnostic", report.Id);
                if (reportPath.Length == 0)
                {
                    operation.Warn("Le rapport n’a pas pu être écrit ; les causes restent consultables dans le Centre de santé.");
                    message += " " + LocalizationService.GetKey("Library.Completion.DiagnosticNotSaved");
                }
            }
            data.State = "Completed"; Save(data);
            operation.Complete();
            lock (_gate) _jobs.Remove(data.Id);
            return new(failed, summary, message, reportPath);
        }
        catch (AssociationSupersededException)
        {
            // Do not replay a follow-up for an association explicitly replaced
            // or removed since its confirmation, including after a restart.
            data.State = "Cancelled"; Save(data); operation.Cancelled(); throw;
        }
        catch (OperationCanceledException)
        {
            data.State = job.CancelRequested ? "Cancelled" : job.PauseRequested ? "Paused" : "Interrupted";
            var saved = TrySave(data);
            operation.SetCheckpointAvailable(!job.CancelRequested && saved);
            if (!saved) { operation.Fail("Le checkpoint n’a pas pu être enregistré; les réparations déjà validées sont conservées."); throw; }
            if (job.CancelRequested) operation.Cancelled();
            else if (job.PauseRequested) operation.Paused(); else operation.Interrupted();
            throw;
        }
        catch (Exception error)
        {
            data.State = "Interrupted";
            operation.SetCheckpointAvailable(TrySave(data)); operation.Fail(error.Message); throw;
        }
        finally { availability.Invalidate(); }
        async Task YieldAsync()
        {
            ct.ThrowIfCancellationRequested();
            if (job.PauseRequested) throw new OperationCanceledException("Analyse mise en pause après l’unité courante.");
            if (data.Library) await scheduler.WaitForCompletionBudgetAsync(ct, operation.SetBudgetWait).ConfigureAwait(false);
            else await scheduler.WaitForPlaybackBudgetAsync(ct).ConfigureAwait(false);
        }
    }

    // Legacy and current checkpoint outcome values stay invariant. Only their display is localized.
    internal static string DisplayOutcome(string outcome) =>
        string.Join(" · ", outcome.Split(" · ", StringSplitOptions.None).Select(LocalizationService.Get));

    private static BackgroundWorkPriority CompletionPriority(Checkpoint data) => data.Library
        ? BackgroundWorkPriority.LocalDataCompletion : BackgroundWorkPriority.UserSynchronization;

    // HTTP retries/cooldown have one owner; do not multiply them per field.
    private async Task<string> RepairWithRetryAsync(LocalAvailabilityTarget target, CancellationToken ct)
    {
        // Claim only this field's object, never a complete repair wave. A
        // second request joins/promotes the same keyed repair before claiming.
        var key = "local-data-repair:" + target.Key;
        while (true)
        {
            var shared = scheduler.TryJoinCompletionRepair<string>(key, BackgroundTaskScheduler.CurrentPriority, ct);
            if (shared is not null) return await shared.ConfigureAwait(false);
            var changed = availability.TargetSynchronizationChanged;
            var claimed = availability.BeginTargetedSynchronization([target]);
            if (claimed.Length == 0)
            {
                using var waiting = BackgroundTaskScheduler.EnterExternalWait("WaitingForLock", "Réparation de cet élément en cours");
                await changed.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                return await scheduler.ScheduleAsync("local-data.repair-field", BackgroundTaskScheduler.CurrentPriority,
                    BackgroundResource.Coordination, token => metadata.SynchronizeLocalDataFieldAsync(target, token),
                    key: key, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
            }
            finally { availability.EndTargetedSynchronization(claimed); }
        }
    }
    private Task<(LocalAvailabilityTarget[] Targets, bool Incomplete)> EvaluateRootsAsync(Checkpoint data, CancellationToken ct) =>
        scheduler.Schedule("local-data.validation", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Disk, token =>
        {
            var results = new List<LocalAvailabilityResult>();
            var roots = data.Roots.Length == 0 ? data.Targets : data.Roots;
            foreach (var person in roots.Where(t => t.PersonId > 0).DistinctBy(t => (t.PersonId, t.Language)))
            {
                token.ThrowIfCancellationRequested();
                results.Add(availability.EvaluatePerson(person.PersonId,
                    MediaRepository.Shared.LoadPerson(person.PersonId, person.Language)?.Person, refresh: true, language: person.Language));
            }
            var current = MediaRepository.Shared.FindPaths(data.MediaIds.Values);
            var media = roots.Where(t => t.PersonId == 0).Select(t => t.SeasonNumber.HasValue
                ? data.MediaIds.TryGetValue(t.MediaPath, out var id) ? current.GetValueOrDefault(id) : t.MediaPath
                : MediaRepository.Shared.FindPath(t.Identity)).Where(p => p is not null).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var records = MediaRepository.Shared.LoadForFiles(media);
            foreach (var group in media.GroupBy(path =>
            {
                var record = records.GetValueOrDefault(path);
                var series = record?.SeriesTmdbId ?? (record?.MediaType == "tv" ? record.TmdbId : 0);
                return series > 0 ? "series:" + series : "file:" + path;
            }, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                // One evaluation per actual series, not once per episode
                // over the same complete set of siblings (formerly O(n²)).
                var members = group.Select(path => records.GetValueOrDefault(path)).OfType<FusePlayer.Models.TmdbMediaMetadata>().ToArray();
                var record = members.OrderByDescending(item => item.Cast?.Count ?? 0).FirstOrDefault();
                var path = record?.FilePath ?? group.First();
                var language = roots.FirstOrDefault(t => t.MediaPath == path)?.Language ?? roots[0].Language;
                results.Add(availability.EvaluateMedia(record, path, language, members));
            }
            return (Normalize(results.SelectMany(r => (r.SynchronizationTargets ?? []).Concat(r.VerificationTargets ?? []))),
                results.Any(r => !r.IsComplete));
        }, cancellationToken: ct, awaitCancellationCompletion: true);
    private static string[] CurrentFiles(Checkpoint data)
    {
        var current = MediaRepository.Shared.FindPaths(data.MediaIds.Values);
        return data.Files.Select(path => data.MediaIds.TryGetValue(path, out var id) ? current.GetValueOrDefault(id) : path)
            .Where(path => path is not null).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static BackgroundTaskElement DisplayElement(Checkpoint data)
    {
        if (data.Element is { } saved) return saved;
        var name = data.Name.Contains(" — ", StringComparison.Ordinal) ? data.Name.Split(" — ", 2)[1] : null;
        if (data.Library) return BackgroundTaskElementResolver.Library(data.LibraryKey, name);
        var roots = data.Roots.Length > 0 ? data.Roots : data.Targets;
        var root = roots.FirstOrDefault();
        if (root is not null && roots.All(t => t.ObjectKey == root.ObjectKey))
            return root.PersonId > 0 ? BackgroundTaskElementResolver.Person(root.PersonId, name)
                : BackgroundTaskElementResolver.Media(root.Identity, name, root.MediaPath);
        return BackgroundTaskElementResolver.System("local-data", name ?? "Catalogue Fuze");
    }

    internal static BackgroundTaskElement DisplayTarget(LocalAvailabilityTarget target)
    {
        var repository = MediaRepository.Shared;
        var detail = BackgroundTaskElementResolver.Field(target.Field);
        try
        {
            if (target.PersonId > 0)
                return BackgroundTaskElementResolver.Person(target.PersonId,
                    repository.LoadPerson(target.PersonId, target.Language)?.Person.Name, detail);
            var path = target.MediaPath.Length > 0 ? target.MediaPath : repository.FindPath(target.Identity);
            var record = path is null ? null : repository.LoadForFiles([path]).GetValueOrDefault(path);
            return BackgroundTaskElementResolver.Media(target.Identity, record?.DisplayTitle, path,
                target.SeasonNumber ?? record?.SeasonNumber, record?.EpisodeNumber, record?.SecondaryText).WithDetail(detail);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            BackgroundSchedulerTrace.Event("TASK_ELEMENT_RESOLUTION_FALLBACK", error.Message);
            return target.PersonId > 0 ? BackgroundTaskElementResolver.Person(target.PersonId, null, detail)
                : BackgroundTaskElementResolver.Media(target.Identity, null, target.MediaPath).WithDetail(detail);
        }
    }
    private static void Save(Checkpoint data)
    {
        Directory.CreateDirectory(DirectoryPath);
        var destination = FilePath(data);
        var temporary = destination + ".tmp";
        var payload = JsonSerializer.Serialize(data);
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        using (var writer = new StreamWriter(stream)) { writer.Write(payload); writer.Flush(); stream.Flush(true); }
        // Same-volume replace: a crash cannot expose a half-written checkpoint.
        File.Move(temporary, destination, true);
    }
    private static bool TrySave(Checkpoint data)
    {
        try { Save(data); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { BackgroundSchedulerTrace.Event("LOCAL_DATA_CHECKPOINT_ERROR", error.Message); return false; }
    }
}
