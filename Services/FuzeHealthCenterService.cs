using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum FuzeHealthSeverity { Critical, Warning, Information }
internal enum FuzeHealthCategory
{
    Associations, Files, Images, SeriesEpisodes, Actors, Playlists,
    Cache, Database, Libraries, Metadata, Synchronization, RemoteSource, InternalConsistency
}

internal sealed record FuzeHealthIssue(
    string Id, string Rule, FuzeHealthCategory Category,
    FuzeHealthSeverity Severity, string Title, string Details,
    string EntityId = "", string Path = "", string PlaylistId = "",
    string ProposedPath = "", string RepairKind = "",
    string EntityLabel = "", string ProblemType = "", string ReferenceMediaId = "",
    string TechnicalDetails = "", IReadOnlyList<string>? LibraryNames = null,
    string Association = "", int? PersonId = null, string ActorName = "",
    string CacheState = "", IReadOnlyList<string>? MissingData = null,
    string PersonLanguage = "", IReadOnlyList<FileRelocationCandidate>? RelocationCandidates = null,
    DateTime VerifiedUtc = default, string CheckStage = "", string CheckUnit = "",
    IReadOnlyList<string>? RelatedMediaIds = null, bool SourceVerifiedAvailable = false,
    IReadOnlyList<LocalAvailabilityTarget>? LocalDataTargets = null, string LocalDataLibraryKey = "")
{
    public string CategoryLabel => LabelForCategory(Category);
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayCategoryLabel => LocalizationService.Get(CategoryLabel);
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayProblemLabel => LocalizationService.Get(ProblemLabel);
    internal static string LabelForCategory(FuzeHealthCategory category) => category switch
    {
        FuzeHealthCategory.Associations => "Associations",
        FuzeHealthCategory.Files => "Fichiers",
        FuzeHealthCategory.Images => "Images",
        FuzeHealthCategory.SeriesEpisodes => "Séries / épisodes",
        FuzeHealthCategory.Actors => "Acteurs",
        FuzeHealthCategory.Playlists => "Playlists",
        FuzeHealthCategory.Cache => "Cache",
        FuzeHealthCategory.Libraries => "Médiathèque",
        FuzeHealthCategory.Metadata => "Métadonnées",
        FuzeHealthCategory.Synchronization => "Synchronisation",
        FuzeHealthCategory.RemoteSource => "Source distante",
        FuzeHealthCategory.InternalConsistency => "Cohérence interne",
        _ => "Base de données"
    };
    public string ProblemLabel => !string.IsNullOrWhiteSpace(ProblemType)
        ? ProblemType : Rule switch
        {
            "library-source-missing" => "Source de médiathèque indisponible",
            "scan-stage-error" => "Analyse incomplète",
            "image-missing" => "Image manquante",
            "image-empty" => "Image vide",
            "image-corrupt" => "Image endommagée",
            "image-unreadable" => "Image inaccessible",
            _ => Title
        };
    public string DisplayEntity => string.IsNullOrWhiteSpace(EntityLabel)
        ? (string.IsNullOrWhiteSpace(Path) ? ProblemLabel : System.IO.Path.GetFileName(Path))
        : EntityLabel;
    public string ListTitle => $"[{Severity switch
    {
        FuzeHealthSeverity.Critical => "Critique",
        FuzeHealthSeverity.Warning => "Avertissement",
        _ => "Information"
    }}] {Title}";
}

internal sealed record FuzeHealthScanResult(int RuleVersion, DateTime ScannedUtc,
    bool Deep, int MediaCount, IReadOnlyList<FuzeHealthIssue> Issues,
    int PresentationVersion = 0)
{
    public int CriticalCount => Issues.Count(item =>
        item.Severity == FuzeHealthSeverity.Critical);
    public int WarningCount => Issues.Count(item =>
        item.Severity == FuzeHealthSeverity.Warning);
    public int InformationCount => Issues.Count(item =>
        item.Severity == FuzeHealthSeverity.Information);
    public int AutomaticRepairCount => Issues.Count(item =>
        !string.IsNullOrWhiteSpace(item.RepairKind));
}

internal sealed record FuzeHealthScanProgress(string Stage, int Completed,
    int Total);

/// <summary>
/// Read-only, versioned health rules over a persistent MediaRepository snapshot.
/// The result cache and ignored signatures are presentation state only; they
/// never override SQLite, file existence or an authoritative Media ID.
/// </summary>
internal sealed partial class FuzeHealthCenterService(
    MediaRepository repository, BackgroundTaskScheduler scheduler,
    TmdbMetadataService metadataService)
{
    private const int RuleVersion = 1;
    private const int PresentationVersion = 7;
    private const int ActionableDiagnosticsVersion = 5;
    private static readonly string StateDirectory = StorageRootService.HealthRoot;
    private static readonly string LastScanPath = Path.Combine(StateDirectory,
        "last-scan.json");
    private static readonly string IgnoredPath = Path.Combine(StateDirectory,
        "ignored.json");
    private readonly object _ignoredGate = new();
    private readonly object _resultGate = new();
    private FuzeHealthScanResult? _latestScan;
    private long _actorRefreshGeneration;
    private readonly Dictionary<int, (long Generation, FuzeHealthIssue[] Issues)> _actorCorrections = [];
    private HashSet<string>? _ignored;

    public FuzeHealthScanResult? LoadLastScan()
    {
        lock (_resultGate) return WithStartupRecoveries(LoadLastScanLocked());
    }

    internal FuzeHealthScanResult? LatestScan => WithStartupRecoveries(Volatile.Read(ref _latestScan));

    internal void ObserveSchedulerDiagnostics()
    {
        BackgroundSchedulerIncident? previous = null;
        void Changed()
        {
            var current = scheduler.SchedulerIncident;
            if (ReferenceEquals(current, previous)) return;
            previous = current;
            NotifyHealthCorrection();
        }
        scheduler.TasksChanged += Changed;
        _completenessCancellation.Token.Register(() => scheduler.TasksChanged -= Changed);
    }

    private FuzeHealthScanResult? WithStartupRecoveries(FuzeHealthScanResult? scan)
    {
        scan = WithLocalCompleteness(scan);
        scan = WithSeriesCountCorrections(scan);
        if (scan is not null) scan = scan with { Issues = scan.Issues.Where(issue => issue.Rule != "background-scheduler-stall").ToArray() };
        var schedulerIncident = scheduler.SchedulerIncident;
        if (schedulerIncident is not null)
        {
            scan ??= new(RuleVersion, DateTime.UtcNow, false, 0, [], PresentationVersion);
            scan = scan with { Issues = scan.Issues.Where(issue => issue.Rule != "background-scheduler-stall")
                .Append(new FuzeHealthIssue("background-scheduler-stall", "background-scheduler-stall",
                    FuzeHealthCategory.InternalConsistency, FuzeHealthSeverity.Warning,
                    "Planificateur de tâches en arrière-plan bloqué",
                    "Une attente incohérente ou répétée a été détectée. Consultez le Centre des tâches et ses raisons d’attente.",
                    EntityLabel: "Planificateur", TechnicalDetails: schedulerIncident.Details,
                    VerifiedUtc: schedulerIncident.ObservedUtc)).ToArray() };
        }
        var recoveries = StartupDiagnosticStore.ActiveObservations();
        if (scan is null && recoveries.Count == 0) return null;
        scan ??= new(RuleVersion, DateTime.UtcNow, false, 0, [], PresentationVersion);
        return scan with { Issues = scan.Issues.Where(issue => issue.Rule != "startup-recovery")
            .Concat(recoveries.Select(item => new FuzeHealthIssue(item.Id, "startup-recovery",
                FuzeHealthCategory.Cache, FuzeHealthSeverity.Warning,
                "Fuze a récupéré d’une erreur de démarrage", item.Summary,
                Path: item.Path ?? "", EntityLabel: "Démarrage Fuze", ProblemType: "Démarrage récupéré",
                TechnicalDetails: $"Phase : {item.Phase}\nDiagnostic : {item.Id}", VerifiedUtc: item.CreatedUtc))).ToArray() };
    }

    private FuzeHealthScanResult? LoadLastScanLocked()
    {
        if (_latestScan is not null) return _latestScan;
        try
        {
            var scan = ReadState<FuzeHealthScanResult>(LastScanPath);
            // Presentation/schema additions are migrated, not a reason to
            // discard the user's last findings. No ignored signature changes.
            return _latestScan = scan?.Issues is not null ? FilterResolved(MigrateScan(scan)) : null;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or JsonException)
        {
            UiPerformanceTrace.Event("HEALTH_CACHE_READ_FAILED", error.ToString());
            return null;
        }
    }

    public bool IsIgnored(FuzeHealthIssue issue)
    {
        if (issue.Rule == CompletenessRule) return false; // A counted blocker must stay discoverable.
        lock (_ignoredGate)
            return LoadIgnored().Contains(issue.Id);
    }

    public void SetIgnored(FuzeHealthIssue issue, bool ignored) => SetIgnored([issue], ignored);

    public void SetIgnored(IReadOnlyList<FuzeHealthIssue> issues, bool ignored)
    {
        lock (_ignoredGate)
        {
            var values = LoadIgnored();
            var before = new HashSet<string>(values);
            foreach (var issue in issues)
            {
                if (issue.Rule == CompletenessRule) continue;
                if (ignored) values.Add(issue.Id);
                else values.Remove(issue.Id);
            }
            try { WriteAtomically(IgnoredPath, JsonSerializer.Serialize(values)); }
            catch
            {
                _ignored = before;
                throw;
            }
        }
        foreach (var issue in issues)
            UiPerformanceTrace.Event(ignored ? "HEALTH_ISSUE_IGNORED" :
                "HEALTH_ISSUE_UNIGNORED", $"id={issue.Id} rule={issue.Rule}");
    }

    private HashSet<string> LoadIgnored()
    {
        if (_ignored is not null) return _ignored;
        try
        {
            _ignored = ReadState<HashSet<string>>(IgnoredPath) ?? [];
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or JsonException)
        {
            UiPerformanceTrace.Event("HEALTH_IGNORED_READ_FAILED", error.ToString());
            _ignored = [];
        }
        return _ignored;
    }

    private async Task<FuzeHealthScanResult> ScanAsync(
        IReadOnlyList<MediaLibraryData> libraries, bool playlistsHidden,
        bool deep, IProgress<FuzeHealthScanProgress>? progress,
        CancellationToken cancellationToken, AnalysisJob job)
    {
        var actorGeneration = Volatile.Read(ref _actorRefreshGeneration);
        var mediaSyncGeneration = Volatile.Read(ref _mediaSyncGeneration);
        var fileGeneration = Volatile.Read(ref _fileRefreshGeneration);
        job.ActorGeneration = actorGeneration; job.MediaGeneration = mediaSyncGeneration; job.FileGeneration = fileGeneration;
        job.SourceCapturedUtc = DateTime.UtcNow;
        var revision = await scheduler.Schedule("health.source-revision", BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
            _ => repository.ReadHealthSourceRevision(), cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        var librarySource = await scheduler.Schedule("health.library-revision", BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
            _ => LibrarySource(libraries, playlistsHidden), cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        var assetRevision = Volatile.Read(ref _assetRevision);
        if (!deep && !job.ForceRefresh && job.Checkpoint.SourceRevision == revision &&
            job.Checkpoint.LibrarySource == librarySource && job.Checkpoint.AssetRevision == assetRevision &&
            job.Checkpoint.Stages is { Count: >= 9 } stages && stages.Values.All(s => s.Complete &&
                Reusable(s.VerifiedUtc, s.TaskId, job.Checkpoint.TaskId, false, s.Issues)) && LoadLastScan() is { } cached)
        {
            // A compact revision manifest is enough when all sources and cache
            // leases are unchanged: no full SQLite snapshot or disk walk.
            await RefreshKnownDetailsAsync(libraries, cancellationToken).ConfigureAwait(false);
            UiPerformanceTrace.Event("HEALTH_INCREMENTAL_STATE_REUSED", $"task={job.Checkpoint.TaskId} revision={revision}");
            return LatestScan ?? cached;
        }
        job.Checkpoint = job.Checkpoint with { SourceRevision = revision, LibrarySource = librarySource, AssetRevision = assetRevision };
        UiPerformanceTrace.Event("HEALTH_SCAN_START",
            $"mode={(deep ? "deep" : "quick")} libraries={libraries.Count}");
        progress?.Report(new FuzeHealthScanProgress("Catalogue SQLite", job.Checkpoint.CompletedUnits,
            Math.Max(1, Math.Max(job.Checkpoint.CompletedUnits, job.Checkpoint.TotalUnits))));
        HealthRepositorySnapshot? snapshot = null;
        Exception? snapshotError = null;
        try
        {
            snapshot = await scheduler.Schedule("health.catalog-snapshot",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
                token => repository.CaptureHealthSnapshot(deep, token),
                cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            snapshotError = error;
        }
        Dictionary<string, FileRelocationResult>? relocations = null;
        if (snapshot is not null)
        {
            try
            {
                job.FileSources = await scheduler.Schedule("health.file-sources", BackgroundWorkPriority.Maintenance,
                    BackgroundResource.Cpu, token => BuildFileSources(snapshot, libraries, token),
                    cancellationToken: cancellationToken, awaitCancellationCompletion: true);
                var fileUnits = job.Checkpoint.Stages?.GetValueOrDefault("Identités et fichiers")?.Units;
                var probes = job.FileSources.Where(pair => fileUnits?.GetValueOrDefault(pair.Key) is not { } unit ||
                        unit.Source != SourceHash(pair.Value) ||
                        !Reusable(unit.VerifiedUtc, unit.TaskId, job.Checkpoint.TaskId, job.ForceRefresh, unit.Issues))
                    .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                relocations = await scheduler.Schedule("health.files.reconcile", BackgroundWorkPriority.Maintenance,
                    BackgroundResource.Disk, token => ReconcileLibraryFiles(snapshot, libraries, deep, token, probes),
                    cancellationToken: cancellationToken, awaitCancellationCompletion: true);
                if (relocations.Values.Any(r => r.Relocated))
                    snapshot = await scheduler.Schedule("health.catalog-after-relocation", BackgroundWorkPriority.Maintenance,
                        BackgroundResource.Sql, token => repository.CaptureHealthSnapshot(deep, token),
                        cancellationToken: cancellationToken, awaitCancellationCompletion: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            { UiPerformanceTrace.Event("MEDIA_RELOCATION_SEARCH_FAILED", error.ToString()); }
        }
        IReadOnlyDictionary<string, DuplicateDecision> duplicateDecisions =
            new Dictionary<string, DuplicateDecision>();
        try
        {
            duplicateDecisions = await scheduler.Schedule(
                "health.duplicate-decisions",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
                _ => repository.LoadDuplicateDecisions(),
                cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw; }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("HEALTH_DUPLICATE_DECISIONS_FAILED",
                error.ToString());
        }
        // A checkpoint is reusable only against the same local source data.
        // No cached diagnostic result is allowed to override a changed catalogue.
        var fingerprint = await scheduler.Schedule("health.checkpoint-source",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Cpu,
            token =>
            {
                token.ThrowIfCancellationRequested();
                return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    RuleVersion, PresentationVersion, Relocations = relocations,
                    Data = snapshot is null ? null : snapshot with { ChangedDuringCapture = false },
                    Libraries = libraries.Select(library => new
                    {
                        Key = LibraryIndexStore.GetLibraryKey(library), library.Name,
                        library.Type, library.Folders, library.Files, library.Language
                    }).OrderBy(library => library.Key).ToArray(), PlaylistsHidden = playlistsHidden,
                    ActorCachePolicy = CacheProfileService.Current,
                    Decisions = duplicateDecisions.OrderBy(item => item.Key).ToArray(),
                    SqlMaintenance = SqlMaintenanceService.LoadSnapshot().Issues
                        .Select(issue => new { issue.Code, issue.Stage, issue.Details, issue.Critical })
                        .OrderBy(issue => issue.Code).ToArray()
                })));
            }, cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        PrepareCheckpoint(job, fingerprint);
        var result = await scheduler.Schedule("health.validate",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
            token => Analyze(snapshot, snapshotError, libraries,
                playlistsHidden, deep, duplicateDecisions, progress, token,
                job, relocations),
            cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        if (snapshot is null) job.Checkpoint = job.Checkpoint with { SourceRevision = "" };
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await scheduler.Schedule("health.store-result",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    FuzeHealthScanResult? previous;
                    lock (_resultGate)
                    {
                        previous = LoadLastScanLocked();
                        if (snapshot is null && previous is not null)
                            result = result with { Deep = previous.Deep || result.Deep, MediaCount = previous.MediaCount,
                                Issues = previous.Issues.Concat(result.Issues).DistinctBy(i => i.Id).ToArray() };
                        // Quick rules are not proof that a deep-only finding
                        // disappeared. Keep the last confirmed deep results.
                        if (!deep && previous is { Deep: true })
                            result = result with { Deep = true, Issues = result.Issues.Concat(previous.Issues.Where(i =>
                                i.CheckStage is "Images et métadonnées détaillées" or "Doublons de photos d’acteurs"))
                                .DistinctBy(i => i.Id).ToArray() };
                        // Revalidate the snapshot first. Newer targeted repairs
                        // must win over this older capture, not be re-pruned.
                        if (job.Context is { } context) result = context.Revalidate(result);
                        foreach (var (personId, correction) in _actorCorrections.Where(pair => pair.Value.Generation > actorGeneration))
                            result = ApplyActorCorrection(result, personId, correction.Issues);
                        foreach (var (mediaId, correction) in _mediaSyncCorrections.Where(pair => pair.Value.Generation > mediaSyncGeneration))
                            result = ApplyMediaSyncCorrection(result, mediaId, correction.Issues);
                        var changedFiles = _fileCorrections.Where(pair => pair.Value > fileGeneration).Select(pair => pair.Key)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (changedFiles.Count > 0)
                            result = result with { Issues = result.Issues.Where(issue => !changedFiles.Contains(issue.EntityId)).ToArray() };
                        result = StoreResultLocked(FilterResolved(result, job.SourceCapturedUtc));
                    }
                    // A quick scan does not execute the deep rules. Omitting
                    // one of those findings is not evidence it was resolved.
                    if (previous is null || previous.Deep != result.Deep) return;
                    var currentIds = result.Issues.Select(item => item.Id)
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var resolved in previous.Issues.Where(item =>
                                 !currentIds.Contains(item.Id)).Take(100))
                        UiPerformanceTrace.Event("HEALTH_ISSUE_RESOLVED",
                            $"id={resolved.Id} rule={resolved.Rule}");
                }, cancellationToken: cancellationToken, awaitCancellationCompletion: true);
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            // A failed presentation cache must never invalidate the scan.
            UiPerformanceTrace.Event("HEALTH_CACHE_WRITE_FAILED", error.ToString());
        }
        UiPerformanceTrace.Event("HEALTH_SCAN_COMPLETE",
            $"mode={(deep ? "deep" : "quick")} media={result.MediaCount} " +
            $"critical={result.CriticalCount} warning={result.WarningCount} " +
            $"information={result.InformationCount}");
        if (!deep)
        {
            await RefreshKnownDetailsAsync(libraries, cancellationToken).ConfigureAwait(false);
            result = LatestScan ?? result;
        }
        return result;
    }

    private FuzeHealthScanResult Analyze(HealthRepositorySnapshot? data,
        Exception? snapshotError, IReadOnlyList<MediaLibraryData> libraries,
        bool playlistsHidden, bool deep,
        IReadOnlyDictionary<string, DuplicateDecision> duplicateDecisions,
        IProgress<FuzeHealthScanProgress>? progress,
        CancellationToken cancellationToken, AnalysisJob job,
        IReadOnlyDictionary<string, FileRelocationResult>? relocations)
    {
        var issues = new List<FuzeHealthIssue>();
        var playlistLabels = new Dictionary<string, string>(job.Checkpoint.PlaylistLabels,
            StringComparer.OrdinalIgnoreCase);
        // Scope is derived before any physical existence check or cache hash.
        var scope = data is null ? null : HealthLibraryScope.Build(data, libraries, cancellationToken);
        data = scope?.Data;
        job.Context = data is null ? null : new DiagnosticContext(data, libraries);
        job.MediaCount = data?.Entities.Count ?? 0;
        var sources = StageSources(data, libraries, playlistsHidden, duplicateDecisions);
        job.StageTotals = sources.Keys.Where(s => deep || s is not ("Images et métadonnées détaillées" or "Doublons de photos d’acteurs"))
            .ToDictionary(s => s, s => s switch
            {
                "Identités et fichiers" => Math.Max(1, data?.Entities.Count ?? 0),
                "Associations TMDB et épisodes" => Math.Max(1, (data?.Metadata.Count ?? 0) * 2),
                "Acteurs et relations" => Math.Max(1, data?.Cast.Select(c => c.PersonId).Where(id => id > 0).Distinct().Count() ?? 0),
                "Images et métadonnées détaillées" => Math.Max(1, (data?.Metadata.Count ?? 0) + (data?.People.Count ?? 0)),
                _ => 1
            });
        var journal = job.Journal = new AnalysisJournal(this, job, progress, cancellationToken);
        var loggedIssues = 0;
        void Add(string rule, FuzeHealthCategory category,
            FuzeHealthSeverity severity, string title, string details,
            string entity = "", string path = "", string playlist = "",
            string proposed = "", string repair = "", string? evidence = null,
            IReadOnlyList<string>? libraryNames = null, string association = "", string actorName = "",
            IReadOnlyList<FileRelocationCandidate>? relocationCandidates = null)
        {
            var signature = string.Join('|', RuleVersion, rule, entity, path,
                playlist, evidence ?? details);
            var id = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(signature)));
            issues.Add(new FuzeHealthIssue(id, rule, category, severity,
                title, details, entity, path, playlist, proposed, repair,
                LibraryNames: libraryNames, Association: association, ActorName: actorName, RelocationCandidates: relocationCandidates));
            if (++loggedIssues <= 100 || loggedIssues % 500 == 0)
                UiPerformanceTrace.Event("HEALTH_ISSUE_FOUND",
                    $"id={id} rule={rule} severity={severity} count={loggedIssues}");
        }
        void Stage(string name, Action action)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scheduler.YieldToPlayback(cancellationToken);
            if (!journal.BeginStage(name, sources.GetValueOrDefault(name, ""), issues)) return;
            try { action(); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { throw; }
            catch (Exception error)
            {
                Add("scan-stage-error", FuzeHealthCategory.Database,
                    FuzeHealthSeverity.Warning, "Vérification incomplète : " + name,
                    error.Message, evidence: name + error.GetType().Name);
                UiPerformanceTrace.Event("HEALTH_SCAN_STAGE_FAILED",
                    $"stage={name} error={error}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            job.Checkpoint = job.Checkpoint with { PlaylistLabels = new(playlistLabels, StringComparer.OrdinalIgnoreCase) };
            journal.FinishStage();
        }

        Stage("Périmètre des médiathèques", () =>
        {
            if (scope is not null) issues.AddRange(scope.Orphans);
        });

        Stage("Sources des médiathèques", () =>
        {
            foreach (var library in libraries)
            foreach (var source in (library.Folders ?? [])
                         .Concat(library.Files ?? [])
                         .Where(value => !string.IsNullOrWhiteSpace(value))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(source) || File.Exists(source)) continue;
                if (data?.ConfirmedDeletedPaths?.Contains(source, StringComparer.OrdinalIgnoreCase) == true) continue;
                Add("library-source-missing", FuzeHealthCategory.Libraries,
                    FuzeHealthSeverity.Warning,
                    $"Source indisponible : {library.Name}",
                    "Le dossier ou fichier source de cette médiathèque n’est pas accessible. " +
                    "Un disque déconnecté peut produire cet avertissement sans perte de données.",
                    path: source, evidence: library.Name + source,
                    libraryNames: [library.Name], association: "Médiathèque : " + library.Name);
            }
        });

        Stage("Maintenance SQL", () =>
        {
            foreach (var issue in SqlMaintenanceService.LoadSnapshot().Issues)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var missingIndex = issue.Code.StartsWith("index-missing:",
                    StringComparison.Ordinal);
                var indexName = missingIndex
                    ? issue.Code["index-missing:".Length..] : string.Empty;
                Add("sql-maintenance-" + issue.Code,
                    IsLibraryRule("sql-maintenance-" + issue.Code) ? FuzeHealthCategory.Libraries : FuzeHealthCategory.Database,
                    issue.Critical ? FuzeHealthSeverity.Critical :
                    issue.Code == "compaction-candidate"
                        ? FuzeHealthSeverity.Information :
                        FuzeHealthSeverity.Warning,
                    missingIndex ? "Index SQLite manquant" :
                        "Maintenance SQL : anomalie détectée",
                    issue.Details,
                    proposed: indexName,
                    repair: missingIndex ? "sql-index" : string.Empty,
                    evidence: issue.Code,
                    libraryNames: IsLibraryRule("sql-maintenance-" + issue.Code) ? libraries.Select(l => l.Name).Distinct().ToArray() : null,
                    association: IsLibraryRule("sql-maintenance-" + issue.Code) ? "Index commun des médiathèques" : "");
            }
        });

        if (data is null)
        {
            Add("catalog-unreadable", FuzeHealthCategory.Database,
                FuzeHealthSeverity.Critical, "Catalogue local illisible",
                snapshotError?.ToString() ?? "Capture du catalogue indisponible.");
            return new FuzeHealthScanResult(RuleVersion, DateTime.UtcNow,
                deep, 0, issues, PresentationVersion);
        }
        if (!string.Equals(data.IntegrityResult, "ok",
                StringComparison.OrdinalIgnoreCase))
            Add("sqlite-integrity", FuzeHealthCategory.Database,
                FuzeHealthSeverity.Critical, "Intégrité SQLite à vérifier",
                data.IntegrityResult);
        if (data.ChangedDuringCapture)
            Add("catalog-changed-during-scan", FuzeHealthCategory.Database,
                FuzeHealthSeverity.Information, "Catalogue modifié pendant l’analyse",
                "Les résultats peuvent être transitoires. Relancez l’analyse après la synchronisation.");

        var entitiesById = data.Entities.GroupBy(item => item.MediaId,
            StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key,
            group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var entitiesByPath = data.Entities.GroupBy(item => item.Path,
            StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key,
            group => group.First(), StringComparer.OrdinalIgnoreCase);
        var metadataByPath = data.Metadata.GroupBy(item => item.Path,
            StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key,
            group => group.First(), StringComparer.OrdinalIgnoreCase);
        var baselineById = data.Baselines.Where(item =>
                !string.IsNullOrWhiteSpace(item.MediaId))
            .GroupBy(item => item.MediaId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var baselinesByPath = data.Baselines.GroupBy(item => item.Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var aliases = data.Aliases.ToDictionary(item => item.OldMediaId,
            item => item.MediaId, StringComparer.OrdinalIgnoreCase);
        HealthMediaEntity? ResolveIdentity(string? id)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!string.IsNullOrWhiteSpace(id) && visited.Add(id))
            {
                if (entitiesById.TryGetValue(id, out var rows))
                    return rows.Length == 1 ? rows[0] : null;
                id = aliases.GetValueOrDefault(id);
            }
            return null; // Missing/cyclic aliases never invent an identity.
        }
        bool IdentityConflict(string? id)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!string.IsNullOrWhiteSpace(id) && visited.Add(id))
            {
                if (entitiesById.TryGetValue(id, out var rows)) return rows.Length != 1;
                id = aliases.GetValueOrDefault(id);
            }
            return !string.IsNullOrWhiteSpace(id);
        }
        var libraryLabels = DuplicateAssistantService.ResolveLibraryNames(data, libraries);
        var memberships = data.LibraryFiles.GroupBy(item => item.Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(item => item.LibraryKey)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        var unavailableRoots = libraries.SelectMany(library =>
                (library.Folders ?? []).Concat(library.Files ?? []))
            .Where(path => !string.IsNullOrWhiteSpace(path) &&
                !File.Exists(path) && !Directory.Exists(path))
            .ToArray();
        bool UnderUnavailableRoot(string path) => unavailableRoots.Any(root =>
            path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) +
                Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        Stage("Identités et fichiers", () =>
        {
            var total = data.Entities.Count;
            for (var index = 0; index < total; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scheduler.YieldToPlayback(cancellationToken);
                var entity = data.Entities[index];
                var fileKey = FileUnitKey(entity);
                using var unit = journal.Unit(fileKey,
                    job.FileSources.GetValueOrDefault(fileKey, SourceHash(entity)), issues, total);
                if (unit.IsCached) continue;
                if (string.IsNullOrWhiteSpace(entity.MediaId) ||
                    !IsValidAbsolutePath(entity.Path))
                {
                    Add("media-identity-invalid", FuzeHealthCategory.Database,
                        FuzeHealthSeverity.Critical, "Identité média invalide",
                        "Le Media ID ou son chemin autoritaire est absent ou invalide.",
                        entity.MediaId, entity.Path);
                    continue;
                }
                if (!Directory.Exists(entity.Path) &&
                    !metadataByPath.ContainsKey(entity.Path))
                    Add("media-metadata-missing",
                        FuzeHealthCategory.Associations,
                        FuzeHealthSeverity.Information,
                        "Fiche média non synchronisée",
                        "Le fichier possède un Media ID local, mais aucune fiche TMDB persistante n’est encore liée à son chemin.",
                        entity.MediaId, entity.Path);
                if (File.Exists(entity.Path) || Directory.Exists(entity.Path) ||
                    UnderUnavailableRoot(entity.Path))
                    continue;
                // Series/season folders are logical containers, not deleted
                // episode files. A local regrouping need not mirror TMDB.
                if (metadataByPath.GetValueOrDefault(entity.Path) is { MediaType: "tv", EpisodeNumber: null } container &&
                    !RelocationExtensions.Contains(Path.GetExtension(entity.Path)) &&
                    data.Metadata.Any(m => m.EpisodeNumber.HasValue && m.SeriesTmdbId == (container.SeriesTmdbId ?? container.TmdbId) && File.Exists(m.Path)))
                    continue;
                var relocation = relocations?.GetValueOrDefault(entity.MediaId);
                if (relocation?.Relocated == true) continue;
                var candidates = relocation?.Candidates ?? [];
                var incomplete = relocation is null || relocation.SearchIncomplete;
                var rule = candidates.Length > 0 ? "media-relocation-possible" : incomplete ? "media-relocation-incomplete" : "media-file-missing";
                Add(rule, FuzeHealthCategory.Files, candidates.Length > 0 || incomplete ? FuzeHealthSeverity.Warning : FuzeHealthSeverity.Critical,
                    candidates.Length > 0 ? "Fichier déplacé possible — correspondance à confirmer" : incomplete ? "Relocalisation à vérifier — recherche incomplète" : "Fichier média absent",
                    "L’ancien chemin ne répond plus. " + (candidates.Length > 0
                        ? $"{candidates.Length:N0} candidat(s) dans la même médiathèque. Comparez les caractéristiques avant confirmation; aucune fusion ambiguë n’est automatique."
                        : incomplete ? "La recherche n’a pas pu couvrir toutes les sources. Vérifiez l’accès aux dossiers avant de conclure à une suppression."
                        : "La recherche de relocalisation n’a pas retrouvé de correspondance suffisamment fiable. Le fichier peut encore avoir été renommé ou déplacé; aucune suppression n’est déduite.") +
                    (!deep ? " Recherche légère sur l’index local : Rechercher / relocaliser lance la comparaison approfondie dans les racines configurées." : "") +
                    "\n\nAncienne taille connue : " + (baselineById.GetValueOrDefault(entity.MediaId)?.FirstOrDefault()?.FileLength is >= 0 and var length ? $"{length:N0} octets" : "inconnue") +
                    "\nAncienne durée locale connue : " + (data.Progress.FirstOrDefault(p => p.MediaId == entity.MediaId)?.DurationMilliseconds is > 0 and var durationMs ? TimeSpan.FromMilliseconds(durationMs).ToString() : "inconnue"),
                    entity.MediaId, entity.Path, evidence: entity.Path + string.Join('|', candidates.Select(c => c.Path)),
                    relocationCandidates: candidates);
            }
            foreach (var group in entitiesById.Values.Where(group => group.Length > 1))
                Add("duplicate-media-id", FuzeHealthCategory.Database,
                    FuzeHealthSeverity.Critical, "Media ID dupliqué",
                    string.Join("\n", group.Select(item => item.Path)),
                    group[0].MediaId);
            foreach (var group in data.Baselines.GroupBy(item => item.Path,
                         StringComparer.OrdinalIgnoreCase))
            {
                var ids = group.Select(item => item.MediaId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (ids.Length > 1)
                    Add("path-multiple-identities", FuzeHealthCategory.Database,
                        FuzeHealthSeverity.Critical,
                        "Un fichier possède plusieurs Media ID",
                        string.Join(", ", ids), path: group.Key);
            }
            foreach (var group in baselineById.Values.Where(group =>
                         group.Select(item => item.Path)
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .Count() > 1 &&
                         group.Count(item => File.Exists(item.Path)) > 1))
                Add("identity-multiple-files", FuzeHealthCategory.Database,
                    FuzeHealthSeverity.Warning,
                    "Un Media ID référence plusieurs fichiers existants",
                    string.Join("\n", group.Select(item => item.Path)),
                    group[0].MediaId);
            foreach (var indexed in data.LibraryFiles.Where(item =>
                         !entitiesByPath.ContainsKey(item.Path)))
                Add("library-file-without-identity",
                    FuzeHealthCategory.Libraries,
                    FuzeHealthSeverity.Warning,
                    "Fichier indexé sans Media ID",
                    "La médiathèque possède une entrée de fichier sans identité locale stable.",
                    path: indexed.Path,
                    evidence: indexed.LibraryKey + indexed.Path);
            foreach (var metadata in data.Metadata.Where(item =>
                         !entitiesByPath.ContainsKey(item.Path)))
                Add("metadata-without-identity", FuzeHealthCategory.Database,
                    FuzeHealthSeverity.Warning,
                    "Métadonnées sans Media ID autoritaire",
                    "La fiche persistante existe, mais aucune identité média ne porte son chemin.",
                    path: metadata.Path);
        });

        Stage("Progression et données orphelines", () =>
        {
            foreach (var progressRow in data.Progress)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(progressRow.MediaId) &&
                    !entitiesById.ContainsKey(progressRow.MediaId))
                    Add("progress-identity-orphan",
                        FuzeHealthCategory.Database,
                        FuzeHealthSeverity.Warning,
                        "Progression liée à un Media ID absent",
                        "La progression existe, mais son identité média n’existe plus.",
                        progressRow.MediaId, progressRow.Path);
                else if (string.IsNullOrWhiteSpace(progressRow.MediaId) &&
                         !File.Exists(progressRow.Path) &&
                         !UnderUnavailableRoot(progressRow.Path))
                    Add("progress-file-orphan",
                        FuzeHealthCategory.Database,
                        FuzeHealthSeverity.Information,
                        "Progression liée à un fichier absent",
                        "Cette ancienne position pourrait être inutilisée; aucune suppression automatique n’est proposée.",
                        path: progressRow.Path);
            }
        });

        Stage("Associations TMDB et épisodes", () =>
        {
            issues.AddRange(BuildMediaSourceDiagnostics(data, cancellationToken, journal));
            foreach (var group in baselineById.Values)
            {
                var ids = group.Select(item =>
                        metadataByPath.GetValueOrDefault(item.Path)?.TmdbId ?? 0)
                    .Where(id => id > 0).Distinct().ToArray();
                if (ids.Length > 1)
                    Add("identity-multiple-tmdb", FuzeHealthCategory.Associations,
                        FuzeHealthSeverity.Critical,
                        "Plusieurs associations TMDB pour un Media ID",
                        "Identifiants constatés : " + string.Join(", ", ids),
                        group[0].MediaId);
            }
            foreach (var metadata in data.Metadata)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var unit = journal.Unit("metadata:" + metadata.Path, new { ActionableDiagnosticsVersion, metadata }, issues, data.Metadata.Count * 2);
                if (unit.IsCached) continue;
                var mediaId = entitiesByPath.GetValueOrDefault(metadata.Path)?.MediaId ?? "";
                if (metadata.TmdbId <= 0 && metadata.SeriesTmdbId.GetValueOrDefault() <= 0)
                    Add("tmdb-unassociated", FuzeHealthCategory.Associations,
                        FuzeHealthSeverity.Information, "Association TMDB absente",
                        "Aucun identifiant TMDB n’est enregistré pour ce média.",
                        mediaId, metadata.Path);
                var isEpisode = metadata.EpisodeNumber.HasValue ||
                    metadata.SeasonNumber.HasValue;
                if (!isEpisode) continue;
                // 00, specials, extra seasons and unknown local numbering are
                // normal. Only actually negative stored coordinates are invalid.
                if (metadata.EpisodeNumber is < 0 || metadata.SeasonNumber is < 0)
                    Add("episode-number-invalid",
                        FuzeHealthCategory.SeriesEpisodes,
                        FuzeHealthSeverity.Warning,
                        "Numéro de saison ou d’épisode invalide",
                        $"Saison {metadata.SeasonNumber}, épisode {metadata.EpisodeNumber}.",
                        mediaId, metadata.Path);
                // A local-only episode need not have an official title or
                // association. The optional association diagnostic already
                // offers association without inventing a technical fault.
                if (metadata.TmdbId > 0 && metadata.SeriesTmdbId is > 0 &&
                    metadata.TmdbId != metadata.SeriesTmdbId &&
                    (string.IsNullOrWhiteSpace(metadata.Title) ||
                    metadata.Title.Trim().Equals(
                        $"Épisode {metadata.EpisodeNumber}",
                        StringComparison.OrdinalIgnoreCase)))
                    Add("episode-title-missing",
                        FuzeHealthCategory.SeriesEpisodes,
                        FuzeHealthSeverity.Warning, "Titre d’épisode absent",
                        "Le titre local est vide ou seulement générique.",
                        mediaId, metadata.Path);
            }
        });

        Stage("Playlists et relations", () =>
        {
            var playlistIds = data.Playlists.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var libraryNames = libraries.Select(item => item.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var playlistMap = new Dictionary<string, CustomPlaylistData>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var saved in data.Playlists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CustomPlaylistData? playlist;
                try { playlist = JsonSerializer.Deserialize<CustomPlaylistData>(
                    saved.Payload); }
                catch (JsonException error)
                {
                    Add("playlist-payload-invalid", FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Critical,
                        "Playlist illisible", error.Message,
                        playlist: saved.Id);
                    continue;
                }
                if (playlist is null) continue;
                playlistMap[saved.Id] = playlist;
                playlistLabels[saved.Id] = playlist.Name;
                if (!playlist.ShowInLibrary ||
                    string.IsNullOrWhiteSpace(playlist.LibraryName))
                    Add("playlist-unassociated", FuzeHealthCategory.Playlists,
                        playlistsHidden ? FuzeHealthSeverity.Critical :
                            FuzeHealthSeverity.Information,
                        "Playlist sans médiathèque",
                        playlistsHidden
                            ? "L’entrée Playlists est masquée : cette playlist risque d’être inaccessible."
                            : "La playlist reste accessible depuis l’entrée principale Playlists.",
                        playlist: saved.Id);
                else if (!libraryNames.Contains(playlist.LibraryName))
                    Add("playlist-library-missing",
                        FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Warning,
                        "Médiathèque de playlist inexistante",
                        $"Destination enregistrée : {playlist.LibraryName}.",
                        playlist: saved.Id);
            }
            foreach (var item in data.PlaylistMedia)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!playlistIds.Contains(item.PlaylistId))
                {
                    Add("playlist-relation-orphan",
                        FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Warning,
                        "Relation vers une playlist absente",
                        "Une relation persistante n’a plus de playlist propriétaire.",
                        item.MediaId ?? "", item.Path, item.PlaylistId);
                    continue;
                }
                // Presence in a playlist means presence in the catalogue, not
                // File.Exists(oldLocation). Series directories, disconnected
                // drives and renamed files still own their stable Media ID.
                if (IsRemoteLocation(item.Path)) continue;
                var referenced = ResolveIdentity(item.MediaId);
                if (referenced is null && IdentityConflict(item.MediaId))
                {
                    Add("playlist-media-identity-inconsistent", FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Warning, "Identité de relation playlist incohérente",
                        "L’identité est ambiguë ou sa migration contient une boucle. " +
                        "Examinez les identités avant de réassocier la relation; aucun média n’est déclaré absent.",
                        item.MediaId ?? "", item.Path, item.PlaylistId);
                    continue;
                }
                var evidence = "Media ID";
                if (referenced is null &&
                    (string.IsNullOrWhiteSpace(item.MediaId) || !entitiesById.ContainsKey(item.MediaId)))
                {
                    // Only exact persistent path/rename evidence is accepted;
                    // title or TMDB matches alone are not identity evidence.
                    var candidates = (baselinesByPath.GetValueOrDefault(item.Path) ?? [])
                        .Select(row => ResolveIdentity(row.MediaId))
                        .Append(ResolveIdentity(entitiesByPath.GetValueOrDefault(item.Path)?.MediaId))
                        .OfType<HealthMediaEntity>().DistinctBy(row => row.MediaId)
                        .Take(2).ToArray();
                    if (candidates.Length == 1)
                    {
                        referenced = candidates[0];
                        evidence = "Chemin exact / historique d’identité";
                    }
                    else if (candidates.Length > 1)
                    {
                        Add("playlist-media-ambiguous", FuzeHealthCategory.Playlists,
                            FuzeHealthSeverity.Warning, "Relation de playlist ambiguë",
                            "Plusieurs médias du catalogue correspondent à l’historique de ce chemin. " +
                            "La relation doit être examinée; aucun média n’est déclaré absent ni réassocié automatiquement.",
                            item.MediaId ?? "", item.Path, item.PlaylistId);
                        continue;
                    }
                }
                if (referenced is not null)
                {
                    var sameIdentity = string.Equals(item.MediaId, referenced.MediaId,
                        StringComparison.OrdinalIgnoreCase);
                    var samePath = item.Path.Equals(referenced.Path,
                        StringComparison.OrdinalIgnoreCase);
                    if (sameIdentity && samePath) continue;
                    // Keep the original relation for compare-and-swap / undo.
                    var beforeCount = issues.Count;
                    Add("playlist-media-old-path",
                        FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Information,
                        sameIdentity ? "Chemin de playlist périmé" : "Relation de playlist à réassocier",
                        $"Chemin enregistré : {item.Path}\n" +
                        $"Chemin actuel : {referenced.Path}\nPreuve : {evidence}. " +
                        "Le média existe toujours dans le catalogue. La réparation conserve le contenu de la playlist.",
                        referenced.MediaId, item.Path, item.PlaylistId,
                        referenced.Path, "playlist-relation",
                        item.Path + referenced.Path);
                    issues[beforeCount] = issues[beforeCount] with
                    {
                        ReferenceMediaId = item.MediaId ?? "",
                        ProblemType = sameIdentity ? "Chemin de playlist périmé" : "Relation de playlist à réassocier"
                    };
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(item.MediaId) && entitiesById.ContainsKey(item.MediaId))
                    continue; // Conflicting identities are diagnosed separately.
                if (metadataByPath.ContainsKey(item.Path))
                {
                    Add("playlist-media-no-identity", FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Information, "Média de playlist sans Media ID résolu",
                        "La fiche persistante existe dans le catalogue, mais sa relation n’a pas encore " +
                        "d’identité autoritaire exploitable. Elle est conservée pour examen, pas déclarée absente.",
                        item.MediaId ?? "", item.Path, item.PlaylistId);
                    continue;
                }
                if (!UnderUnavailableRoot(item.Path))
                    Add("playlist-media-missing",
                        FuzeHealthCategory.Playlists,
                        FuzeHealthSeverity.Warning,
                        "Média de playlist absent",
                        "Aucun média du catalogue ne peut être résolu par le Media ID, " +
                        "les migrations d’identité ou le chemin exact enregistré. " +
                        "La relation est conservée; aucune suppression automatique.",
                        item.MediaId ?? "", item.Path, item.PlaylistId);
            }
        });

        Stage("Acteurs et relations", () =>
        {
            foreach (var cast in data.Cast)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scheduler.YieldToPlayback(cancellationToken);
                if (!metadataByPath.ContainsKey(cast.Path))
                    Add("cast-media-orphan", FuzeHealthCategory.Actors,
                        FuzeHealthSeverity.Warning,
                        "Distribution liée à une fiche absente",
                        "Le crédit acteur n’a plus de média correspondant.",
                        entity: cast.PersonId > 0 ? cast.PersonId.ToString() : "",
                        path: cast.Path, evidence: cast.Path + cast.PersonId, actorName: cast.Name);
                if (cast.PersonId <= 0)
                    Add("cast-person-invalid", FuzeHealthCategory.Actors,
                        FuzeHealthSeverity.Warning,
                        "Acteur sans identifiant exploitable",
                        "Le TMDB Person ID du crédit est invalide.",
                        path: cast.Path, evidence: cast.Path + cast.PersonId, actorName: cast.Name);
            }
            issues.AddRange(BuildActorDiagnostics(data, libraries, cancellationToken, progress, journal));
        });

        if (deep)
        {
            Stage("Images et métadonnées détaillées", () =>
            {
                var total = data.Metadata.Count + data.People.Count;
                var completed = 0;
                var episodesByScope = new Dictionary<string,
                    List<TmdbMediaMetadata>>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in data.Metadata)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scheduler.YieldToPlayback(cancellationToken);
                    ++completed;
                    try
                    {
                        var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(
                            row.Payload);
                        if (metadata is null) throw new JsonException("Fiche nulle.");
                        // Group relationships use all current rows, including
                        // already verified ones. Image decoding alone is cached.
                        if (metadata.EpisodeNumber is >= 0 && !string.IsNullOrWhiteSpace(metadata.AssociationScope))
                        {
                            if (!episodesByScope.TryGetValue(metadata.AssociationScope, out var group))
                                episodesByScope[metadata.AssociationScope] = group = [];
                            group.Add(metadata);
                        }
                        using var unit = journal.Unit("image:" + row.Path, new { ActionableDiagnosticsVersion, row,
                            Poster = AssetStamp(metadata.PosterLocalPath, "poster"), Backdrop = AssetStamp(metadata.BackdropLocalPath, "backdrop"),
                            Still = AssetStamp(metadata.EpisodeStillLocalPath, "poster") }, issues, total);
                        if (unit.IsCached) continue;
                        if (!string.Equals(metadata.FilePath, row.Path,
                                StringComparison.OrdinalIgnoreCase) ||
                            metadata.TmdbId != row.TmdbId ||
                            metadata.SeriesTmdbId != row.SeriesTmdbId)
                            Add("tmdb-payload-conflict",
                                FuzeHealthCategory.Associations,
                                FuzeHealthSeverity.Critical,
                                "Association TMDB incohérente",
                                $"Colonnes : {row.TmdbId}/{row.SeriesTmdbId}; " +
                                $"fiche : {metadata.TmdbId}/{metadata.SeriesTmdbId}.",
                                entitiesByPath.GetValueOrDefault(row.Path)?.MediaId ?? "",
                                row.Path);
                        if (!SourceData.IsUnavailable(metadata.SourceData, "Poster")) CheckImage(metadata.PosterLocalPath, "affiche", row.Path);
                        if (!SourceData.IsUnavailable(metadata.SourceData, "Backdrop")) CheckImage(metadata.BackdropLocalPath, "fond", row.Path);
                        if (!SourceData.IsUnavailable(metadata.SourceData, "EpisodeStill")) CheckImage(metadata.EpisodeStillLocalPath,
                            "image d’épisode", row.Path);
                    }
                    catch (Exception error) when (error is JsonException or
                                                  NotSupportedException)
                    {
                        Add("media-payload-invalid",
                            FuzeHealthCategory.Database,
                            FuzeHealthSeverity.Warning,
                            "Fiche média illisible", error.Message,
                            path: row.Path);
                    }
                }
                foreach (var (scope, episodes) in episodesByScope)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var seriesIds = episodes.Select(item =>
                            item.SeriesTmdbId.GetValueOrDefault())
                        .Where(id => id > 0).Distinct().ToArray();
                    if (seriesIds.Length > 1)
                        Add("episode-scope-multiple-series",
                            FuzeHealthCategory.SeriesEpisodes,
                            FuzeHealthSeverity.Warning,
                            "Une série locale pointe vers plusieurs séries TMDB",
                            $"Périmètre : {scope}\nIDs TMDB : " +
                            string.Join(", ", seriesIds),
                            path: scope, evidence: string.Join(',',
                                seriesIds.Order()));
                }
                // Same actor-specific integrity rules are reused after a
                // targeted synchronization, without rerunning the catalogue.
                issues.AddRange(BuildActorIntegrityDiagnostics(data, cancellationToken, progress, journal,
                    () => scheduler.YieldToPlayback(cancellationToken)));
                void CheckImage(string? imagePath, string label, string owner)
                {
                    if (InspectHealthImage(imagePath, label, owner) is { } issue) issues.Add(issue);
                }
            });
            Stage("Doublons de photos d’acteurs", () =>
            {
                var imagesDirectory = new TmdbMetadataStore().ImagesDirectory;
                foreach (var duplicate in
                         ActorArtworkCacheDeduplicator.FindConfirmedDuplicates(
                             imagesDirectory, cancellationToken,
                             data.Cast.Select(item => item.PersonId).Where(id => id > 0).ToHashSet(),
                             () => scheduler.YieldToPlayback(cancellationToken)))
                    Add("actor-cache-duplicate", FuzeHealthCategory.Cache,
                        FuzeHealthSeverity.Information,
                        "Doublon réel du cache d’acteur",
                        string.Join("\n", duplicate.Paths),
                        duplicate.PersonId,
                        duplicate.Paths[0],
                        evidence: string.Join('|', duplicate.Paths
                            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)));
            });
        }
        Stage("Doublons et éditions", () =>
        {
            foreach (var group in DuplicateAssistantService.Analyze(data,
                         libraries, duplicateDecisions, false,
                         cancellationToken, () => scheduler.YieldToPlayback(cancellationToken)).Where(group => !group.IsMarked))
            {
                scheduler.YieldToPlayback(cancellationToken);
                var groupLibraries = group.Items.SelectMany(item => item.Libraries)
                    .Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
                issues.Add(new FuzeHealthIssue(group.Id, "duplicate-group",
                    group.Kind is DuplicateKind.AssociationConflict
                        ? FuzeHealthCategory.Associations
                        : group.Kind is DuplicateKind.Ghost or
                            DuplicateKind.LibraryOverlap or
                            DuplicateKind.PhysicalExact
                            ? FuzeHealthCategory.Files
                            : FuzeHealthCategory.Database,
                    group.Kind is DuplicateKind.IdentityConflict or
                        DuplicateKind.AssociationConflict
                        ? FuzeHealthSeverity.Critical :
                        FuzeHealthSeverity.Information,
                    group.Title, group.Evidence + "\n" + group.Recommendation +
                    (groupLibraries.Length == 0 ? "" : "\n\nPrésent dans :\n• " + string.Join("\n• ", groupLibraries)) +
                    (group.Kind == DuplicateKind.LibraryOverlap
                        ? $"\nNombre d’occurrences : {groupLibraries.Length}" : "") +
                    "\n\nChemins concernés :\n" + string.Join("\n", group.Items.Select(item => item.Path).Distinct()),
                    group.Id, group.Items.FirstOrDefault()?.Path ?? "",
                    EntityLabel: group.Items.FirstOrDefault()?.Title ?? group.Title,
                    ProblemType: group.Kind switch
                    {
                        DuplicateKind.LibraryOverlap => "Même fichier dans plusieurs médiathèques",
                        DuplicateKind.PhysicalExact => "Doublon physique exact",
                        DuplicateKind.SameWork => "Plusieurs versions d’une même œuvre",
                        DuplicateKind.Probable => "Doublon probable",
                        DuplicateKind.Ghost => "Entrée obsolète possible",
                        DuplicateKind.IdentityConflict => "Identité média incohérente",
                        _ => "Association incohérente"
                    }, LibraryNames: groupLibraries, Association: group.Title,
                    TechnicalDetails: string.Join("\n", group.Items.Select(item =>
                        $"Media ID : {item.MediaId}\nChemin : {item.Path}\n" +
                        "Index de médiathèque : " + string.Join(", ", memberships.GetValueOrDefault(item.Path) ?? []))),
                    RelatedMediaIds: group.Items.Select(item => item.MediaId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
            }
        });
        var personLabels = data.People.Where(item => !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => item.PersonId).ToDictionary(group => group.Key,
                group => group.First().Name);
        var diagnosticContext = job.Context!;
        FuzeHealthIssue Present(FuzeHealthIssue issue)
        {
            issue = diagnosticContext.Enrich(issue);
            if (!string.IsNullOrWhiteSpace(issue.EntityLabel)) return issue;
            var label = "";
            if (!string.IsNullOrWhiteSpace(issue.PlaylistId))
            {
                label = "Playlist : " + playlistLabels.GetValueOrDefault(issue.PlaylistId, "Playlist non disponible");
                var mediaPath = ResolveIdentity(issue.EntityId)?.Path ?? issue.Path;
                if (metadataByPath.GetValueOrDefault(mediaPath)?.Title is { Length: > 0 } mediaTitle)
                    label += " — " + mediaTitle;
            }
            else if ((issue.Category is FuzeHealthCategory.Actors or FuzeHealthCategory.Cache) &&
                     int.TryParse(issue.EntityId, out var personId))
                label = "Acteur : " + personLabels.GetValueOrDefault(personId, "Fiche locale incomplète");
            else
            {
                var path = ResolveIdentity(issue.EntityId)?.Path ?? issue.Path;
                label = metadataByPath.GetValueOrDefault(path)?.Title ??
                    (string.IsNullOrWhiteSpace(path) ? issue.ProblemLabel : Path.GetFileName(path));
                if (memberships.TryGetValue(path, out var keys))
                    label += " — " + string.Join(", ", keys.Select(key => libraryLabels[key]));
            }
            var technical = issue.TechnicalDetails;
            if (memberships.TryGetValue(issue.Path, out var membershipKeys))
                technical += "\nIndex de médiathèque : " + string.Join(", ", membershipKeys);
            if (issue.Rule is "path-multiple-identities" or "identity-multiple-tmdb")
                return issue with { EntityLabel = label,
                    Details = "Plusieurs identités ou associations ont été détectées pour cet élément. " +
                        "Consultez les détails techniques avant toute résolution.",
                    TechnicalDetails = technical + "\n" + issue.Details };
            return issue with { EntityLabel = label, TechnicalDetails = technical };
        }
        return diagnosticContext.Revalidate(new FuzeHealthScanResult(RuleVersion, DateTime.UtcNow,
            deep, data.Entities.Count, issues
                .DistinctBy(item => item.Id).Select(Present).ToArray(), PresentationVersion));
    }

    private static void WriteAtomically(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            // Validate the completed document before replacing a known-good
            // state. Keep one previous generation for recovery after corruption.
            using (JsonDocument.Parse(content)) { }
            if (File.Exists(path)) File.Replace(temporary, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool IsValidAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return Path.IsPathFullyQualified(path); }
        catch (ArgumentException) { return false; }
    }

    private static bool IsRemoteLocation(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile;
}
