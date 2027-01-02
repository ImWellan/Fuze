using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private sealed record VerifiedUnit(string Source, DateTime VerifiedUtc, string TaskId, FuzeHealthIssue[] Issues);
    private sealed record VerifiedStage(string Source, DateTime VerifiedUtc, string TaskId,
        bool Complete, FuzeHealthIssue[] Issues, Dictionary<string, VerifiedUnit> Units,
        int ExpectedTotal = 1, int CompletedCount = 0, int SchemaVersion = 1, bool External = false, int StoredUnitCount = -1);

    private static string SourceHash(object? source) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(source)));

    private static T? ReadState<T>(string path) where T : class
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var value = JsonSerializer.Deserialize<T>(File.ReadAllText(candidate));
                if (value is not null) return value;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            { UiPerformanceTrace.Event("HEALTH_STATE_READ_FAILED", $"file={Path.GetFileName(candidate)} error={error}"); }
        }
        return null;
    }

    private Dictionary<string, DateTime>? _resolved;
    private Dictionary<string, DateTime> ResolvedIssues() => _resolved ??=
        ReadState<Dictionary<string, DateTime>>(Path.Combine(StateDirectory, "resolved.json")) ?? [];

    private FuzeHealthScanResult FilterResolved(FuzeHealthScanResult scan, DateTime? sourceCapturedUtc = null) => scan with
    {
        Issues = scan.Issues.Where(i => !ResolvedIssues().TryGetValue(i.Id, out var resolved) ||
            (i.VerifiedUtc == default ? scan.ScannedUtc : i.VerifiedUtc) > resolved &&
                (!sourceCapturedUtc.HasValue || sourceCapturedUtc > resolved)).ToArray()
    };

    // Must be called under _resultGate. The resolution ledger is committed
    // before removing findings, so even a crash between the two replacements
    // cannot resurrect a previously repaired/deleted finding from a checkpoint.
    private DateTime _lastResultWrittenUtc;
    private bool _resultsDirty;
    private bool _resolvedDirty;
    private FuzeHealthScanResult StoreResultLocked(FuzeHealthScanResult result, bool persist = true)
    {
        result = WithSeriesCountCorrections(result)!;
        result = result with { Issues = result.Issues.Where(issue => issue.Rule != CompletenessRule).ToArray() };
        result = FilterResolved(result);
        var ids = result.Issues.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var removed = (_latestScan?.Issues ?? []).Where(i => !ids.Contains(i.Id)).ToArray();
        if (removed.Length > 0)
        {
            var resolved = ResolvedIssues();
            foreach (var issue in removed) resolved[issue.Id] = DateTime.UtcNow;
            _resolvedDirty = true;
        }
        _latestScan = result;
        _resultsDirty = true;
        if (persist)
        {
            PersistHealthResultsLocked();
        }
        return result;
    }

    private void PersistHealthResultsLocked()
    {
        // Commit the resolution ledger first: a stale snapshot cannot revive
        // findings removed by an already committed catalogue/cache correction.
        if (_resolvedDirty)
        {
            WriteAtomically(Path.Combine(StateDirectory, "resolved.json"), JsonSerializer.Serialize(ResolvedIssues()));
            _resolvedDirty = false;
        }
        if (_resultsDirty && _latestScan is { } result)
        {
            WriteAtomically(LastScanPath, JsonSerializer.Serialize(result));
            _resultsDirty = false;
            _lastResultWrittenUtc = DateTime.UtcNow;
        }
    }

    private void FlushHealthResults()
    {
        try { lock (_resultGate) PersistHealthResultsLocked(); }
        catch (Exception error) { UiPerformanceTrace.Event("HEALTH_STATE_FLUSH_FAILED", error.ToString()); }
    }

    internal void RecordResolvedIssues(IReadOnlyList<FuzeHealthIssue> issues)
    {
        var ids = issues.Select(issue => issue.Id).ToHashSet(StringComparer.Ordinal);
        FuzeHealthScanResult? next;
        lock (_resultGate)
        {
            var current = LoadLastScanLocked();
            if (current is null) return;
            next = StoreResultLocked(current with { Issues = current.Issues.Where(issue => !ids.Contains(issue.Id)).ToArray() });
        }
        NotifyResults(next);
    }

    private void RestoreCheckpointFindings(AnalysisCheckpoint checkpoint)
    {
        FuzeHealthScanResult? next = null;
        lock (_resultGate)
        {
            var current = LoadLastScanLocked();
            var recovered = MigrateScan(new(RuleVersion, checkpoint.UpdatedUtc == default ? checkpoint.CreatedUtc : checkpoint.UpdatedUtc,
                checkpoint.Deep, current?.MediaCount ?? 0, checkpoint.Issues, PresentationVersion));
            if (current is null) next = StoreResultLocked(recovered);
            else
            {
                // Prefer the more recently confirmed finding. The persistent
                // resolution ledger filters old deleted/repaired signatures.
                var issues = current.Issues.Concat(recovered.Issues.Where(i => i.VerifiedUtc > current.ScannedUtc))
                    .GroupBy(i => i.Id).Select(g => g.OrderByDescending(i => i.VerifiedUtc).First()).ToArray();
                if (issues.Length != current.Issues.Count || issues.Any(i => !current.Issues.Contains(i)))
                    next = StoreResultLocked(current with { Issues = issues, Deep = current.Deep || checkpoint.Deep });
            }
        }
        if (next is not null) NotifyResults(next);
        UiPerformanceTrace.Event("HEALTH_STATE_RESTORED", $"task={checkpoint.TaskId} finished={checkpoint.Finished} completed={checkpoint.CompletedUnits} total={checkpoint.TotalUnits}");
    }

    internal void RecordResolvedIssue(FuzeHealthIssue issue)
    {
        FuzeHealthScanResult? next;
        lock (_resultGate)
        {
            var current = LoadLastScanLocked();
            if (current is null) return;
            next = StoreResultLocked(current with { Issues = current.Issues.Where(i => i.Id != issue.Id).ToArray() });
        }
        NotifyResults(next);
    }

    // Each stage has its own dependencies. A playlist change cannot discard
    // verified actors or a deep image checkpoint, for example.
    private Dictionary<string, string> StageSources(HealthRepositorySnapshot? data,
        IReadOnlyList<MediaLibraryData> libraries, bool playlistsHidden,
        IReadOnlyDictionary<string, DuplicateDecision> decisions)
    {
        var configuration = SourceHash(libraries.Select(l => new
        { Key = LibraryIndexStore.GetLibraryKey(l), l.Name, l.Type, l.Folders, l.Files, l.Language }).OrderBy(l => l.Key));
        var identities = SourceHash(new { data?.Entities, data?.LibraryFiles, data?.Baselines, data?.Aliases, data?.ConfirmedDeletedPaths });
        var metadata = SourceHash(data?.Metadata);
        var people = SourceHash(new { data?.Cast, data?.People, data?.PersonSources, Policy = CacheProfileService.Current });
        var sourceAvailability = libraries.SelectMany(l => (l.Folders ?? []).Concat(l.Files ?? []))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order().Select(path => new
            {
                path,
                Accessible = Directory.Exists(path) || File.Exists(path)
            }).ToArray();
        string Hash(object value) => SourceHash(new { Schema = 2, Configuration = configuration, Value = value });
        return new()
        {
            ["Périmètre des médiathèques"] = Hash(new { identities, metadata, data?.Progress, data?.PlaylistMedia }),
            ["Sources des médiathèques"] = Hash(new { data?.ConfirmedDeletedPaths, sourceAvailability }),
            ["Maintenance SQL"] = SourceHash(SqlMaintenanceService.LoadSnapshot().Issues),
            ["Identités et fichiers"] = Hash(new { ActionableDiagnosticsVersion, identities, metadata, data?.Progress, sourceAvailability }),
            ["Progression et données orphelines"] = Hash(new { identities, data?.Progress }),
            ["Associations TMDB et épisodes"] = Hash(new { ActionableDiagnosticsVersion, identities, metadata, Assets = Volatile.Read(ref _assetRevision) }),
            ["Playlists et relations"] = Hash(new { identities, metadata, data?.Playlists, data?.PlaylistMedia, playlistsHidden }),
            ["Acteurs et relations"] = Hash(new { ActionableDiagnosticsVersion, metadata, people, Assets = Volatile.Read(ref _assetRevision) }),
            ["Images et métadonnées détaillées"] = Hash(new { ActionableDiagnosticsVersion, identities, metadata, people, Assets = Volatile.Read(ref _assetRevision) }),
            ["Doublons de photos d’acteurs"] = Hash(new { ActionableDiagnosticsVersion, people, Assets = Volatile.Read(ref _assetRevision) }),
            ["Doublons et éditions"] = Hash(new { ActionableDiagnosticsVersion, identities, metadata, decisions })
        };
    }

    // Read-only checks may be reused, not the source rows. Failed checks are
    // retried promptly; external file changes are also periodically rechecked.
    private static bool Reusable(DateTime verified, string recordedTask, string taskId,
        bool force, IReadOnlyList<FuzeHealthIssue> issues)
    {
        if (verified == default || verified > DateTime.UtcNow || force && recordedTask != taskId) return false;
        var lifetime = issues.Count > 0 ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(6);
        return DateTime.UtcNow - verified < lifetime && !issues.Any(i => i.Rule == "scan-stage-error");
    }

    private sealed class AnalysisJournal(FuzeHealthCenterService owner, AnalysisJob job,
        IProgress<FuzeHealthScanProgress>? progress, CancellationToken token)
    {
        private string _stage = "";
        private string _source = "";
        private Dictionary<string, VerifiedUnit> _units = [];
        private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
        private readonly HashSet<string> _modified = new(StringComparer.Ordinal);
        private readonly Stopwatch _saveClock = Stopwatch.StartNew();
        private int _unsaved;
        private int _completed;
        private int _total;
        private List<FuzeHealthIssue>? _stageIssues;
        private int _stageStart;
        private int _restoredCompleted;

        public bool BeginStage(string stage, string source, List<FuzeHealthIssue> issues)
        {
            _stage = stage; _source = source; _stageIssues = issues; _stageStart = issues.Count;
            _visited.Clear(); _completed = 0; _total = 1;
            var saved = job.Checkpoint.Stages?.GetValueOrDefault(stage);
            if (saved is { SchemaVersion: not 1 }) saved = null; // Only this stage is incompatible.
            _units = saved is null ? [] : new(saved.Units, StringComparer.Ordinal);
            _modified.Clear();
            if (saved is { External: false }) _modified.UnionWith(_units.Keys);
            _restoredCompleted = saved?.Source == source ? Math.Min(saved.Units.Count, job.StageTotals.GetValueOrDefault(stage, 1)) : 0;
            if (saved is { Complete: true } && saved.Source == source &&
                Reusable(saved.VerifiedUtc, saved.TaskId, job.Checkpoint.TaskId, job.ForceRefresh, saved.Issues))
            {
                issues.AddRange(saved.Issues);
                ReportGlobalProgress(job.StageTotals.GetValueOrDefault(stage, 1));
                return false;
            }
            ReportGlobalProgress(_restoredCompleted);
            return true;
        }

        public UnitScope Unit(string id, object source, List<FuzeHealthIssue> issues, int total)
        {
            token.ThrowIfCancellationRequested();
            _visited.Add(id); _total = Math.Max(1, total);
            var hash = SourceHash(source);
            var prior = _units.GetValueOrDefault(id);
            if (prior is not null && prior.Source == hash &&
                Reusable(prior.VerifiedUtc, prior.TaskId, job.Checkpoint.TaskId, job.ForceRefresh, prior.Issues))
            {
                issues.AddRange(prior.Issues);
                ReportUnit();
                return new UnitScope(null, true);
            }
            var first = issues.Count;
            return new UnitScope(() =>
            {
                // Cancellation inside an atomic unit must not commit partial
                // diagnostics. Already completed units stay on disk.
                if (token.IsCancellationRequested) return;
                var now = DateTime.UtcNow;
                for (var i = first; i < issues.Count; i++)
                    issues[i] = issues[i] with { VerifiedUtc = now, CheckStage = _stage, CheckUnit = id };
                _units[id] = new(hash, now, job.Checkpoint.TaskId, issues.Skip(first).ToArray());
                _modified.Add(id);
                ReportUnit();
                if (++_unsaved >= 500 || _saveClock.Elapsed >= TimeSpan.FromSeconds(3)) Save(complete: false);
            }, false);
        }

        private void ReportUnit() => ReportGlobalProgress(Math.Max(_restoredCompleted, ++_completed));
        private void ReportGlobalProgress(int completed)
        {
            var total = job.StageTotals.Values.Sum();
            var done = job.StageTotals.Where(p => p.Key != _stage).Sum(p =>
                job.Checkpoint.Stages?.GetValueOrDefault(p.Key) is { } s
                    ? Math.Min(p.Value, s.Complete ? p.Value : s.CompletedCount) : 0) +
                Math.Min(job.StageTotals.GetValueOrDefault(_stage, 1), completed);
            progress?.Report(new(_stage, done, Math.Max(done, total)));
        }

        public void FinishStage()
        {
            if (_stageIssues is not null)
                for (var i = _stageStart; i < _stageIssues.Count; i++)
                    _stageIssues[i] = (job.Context?.Enrich(_stageIssues[i]) ?? _stageIssues[i]) with
                    { CheckStage = _stage, VerifiedUtc = _stageIssues[i].VerifiedUtc == default ? DateTime.UtcNow : _stageIssues[i].VerifiedUtc };
            Save(complete: true);
            ReportGlobalProgress(job.StageTotals.GetValueOrDefault(_stage, 1));
        }

        // Called from the worker's finally block, even on pause/shutdown.
        public void Flush() { if (_unsaved > 0) Save(complete: false); }

        private void Save(bool complete)
        {
            if (_stageIssues is null) return;
            var now = DateTime.UtcNow;
            var stageIssues = complete ? _stageIssues.Skip(_stageStart)
                .Select(i => job.Context?.Enrich(i) ?? i)
                .Select(i => i with { CheckStage = _stage, VerifiedUtc = i.VerifiedUtc == default ? now : i.VerifiedUtc })
                .DistinctBy(i => i.Id).ToArray() : _visited.Where(_units.ContainsKey)
                .SelectMany(id => _units[id].Issues).DistinctBy(i => i.Id).ToArray();
            var units = complete ? _units.Where(p => _visited.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value)
                : new Dictionary<string, VerifiedUnit>(_units);
            var stages = new Dictionary<string, VerifiedStage>(job.Checkpoint.Stages ?? [], StringComparer.Ordinal)
            {
                [_stage] = new(_source, units.Count == 0 ? now : units.Values.Min(u => u.VerifiedUtc), job.Checkpoint.TaskId, complete, stageIssues, units,
                job.StageTotals.GetValueOrDefault(_stage, 1), complete ? job.StageTotals.GetValueOrDefault(_stage, 1) : Math.Max(_completed, _restoredCompleted))
            };
            var globalTotal = job.StageTotals.Values.Sum();
            var globalCompleted = stages.Sum(p => Math.Min(job.StageTotals.GetValueOrDefault(p.Key, 0), p.Value.CompletedCount));
            var next = job.Checkpoint with
            {
                Version = CheckpointVersion,
                Stages = stages,
                UpdatedUtc = now,
                ActiveStage = _stage,
                CompletedUnits = globalCompleted,
                TotalUnits = Math.Max(globalTotal, globalCompleted),
                CompletedStages = stages.Where(p => p.Value.Complete).Select(p => p.Key).ToArray(),
                Issues = stages.Values.SelectMany(s => s.Issues).DistinctBy(i => i.Id).ToArray()
            };
            StoreVerifiedStage(next.Deep, _stage, stages[_stage], _modified);
            stages[_stage] = stages[_stage] with { External = true };
            WriteAnalysisCheckpoint(next);
            job.Checkpoint = next;
            owner.PublishVerifiedStage(job, _stage, stages[_stage], complete ? null : _visited.Where(_units.ContainsKey).ToHashSet());
            _unsaved = 0; _modified.Clear(); _saveClock.Restart();
        }

        public sealed class UnitScope(Action? complete, bool cached) : IDisposable
        {
            public bool IsCached { get; } = cached;
            private Action? _complete = complete;
            public void Dispose() => Interlocked.Exchange(ref _complete, null)?.Invoke();
        }
    }

    private void PublishVerifiedStage(AnalysisJob job, string stage, VerifiedStage verified, HashSet<string>? units)
    {
        FuzeHealthScanResult next;
        lock (_resultGate)
        {
            var previous = LoadLastScanLocked() ?? new(RuleVersion, DateTime.UtcNow, job.Checkpoint.Deep, 0, [], PresentationVersion);
            bool Replaced(FuzeHealthIssue issue) => issue.CheckStage == stage && (units is null || units.Contains(issue.CheckUnit)) ||
                issue.CheckStage.Length == 0 && units is null && LegacyIssueStage(issue.Rule) == stage;
            next = previous with
            {
                Issues = previous.Issues.Where(i => !Replaced(i)).Concat(verified.Issues.Select(i => job.Context?.Enrich(i) ?? i))
                    .DistinctBy(i => i.Id).ToArray(),
                PresentationVersion = PresentationVersion,
                MediaCount = job.MediaCount,
                Deep = previous.Deep || job.Checkpoint.Deep
            };
            if (job.Context is { } context) next = context.Revalidate(next);
            next = StoreResultLocked(FilterResolved(ApplyLiveCorrections(next, job), job.SourceCapturedUtc),
                persist: verified.Complete || DateTime.UtcNow - _lastResultWrittenUtc >= TimeSpan.FromSeconds(30));
        }
        NotifyResults(next);
        UiPerformanceTrace.Event("HEALTH_SCAN_CHECKPOINT_SAVED", $"task={job.Checkpoint.TaskId} stage={stage} completed={job.Checkpoint.CompletedUnits} total={job.Checkpoint.TotalUnits} final={verified.Complete}");
    }

    private FuzeHealthScanResult ApplyLiveCorrections(FuzeHealthScanResult result, AnalysisJob job)
    {
        foreach (var (personId, correction) in _actorCorrections.Where(p => p.Value.Generation > job.ActorGeneration))
            result = ApplyActorCorrection(result, personId, correction.Issues);
        foreach (var (mediaId, correction) in _mediaSyncCorrections.Where(p => p.Value.Generation > job.MediaGeneration))
            result = ApplyMediaSyncCorrection(result, mediaId, correction.Issues);
        var files = _fileCorrections.Where(p => p.Value > job.FileGeneration).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (files.Count > 0) result = result with { Issues = result.Issues.Where(i => !files.Contains(i.EntityId)).ToArray() };
        return result;
    }

    private void NotifyResults(FuzeHealthScanResult result)
    {
        try { ScanCompleted?.Invoke(WithStartupRecoveries(result) ?? result); }
        catch (Exception error) { UiPerformanceTrace.Event("HEALTH_RESULT_NOTIFICATION_FAILED", error.ToString()); }
    }

    private static string LegacyIssueStage(string rule) => rule switch
    {
        "library-reference-orphan" => "Périmètre des médiathèques",
        "library-source-missing" => "Sources des médiathèques",
        _ when rule.StartsWith("sql-maintenance-", StringComparison.Ordinal) => "Maintenance SQL",
        _ when rule.StartsWith("progress-", StringComparison.Ordinal) => "Progression et données orphelines",
        _ when rule.StartsWith("playlist-", StringComparison.Ordinal) => "Playlists et relations",
        "actor-local-state" or "cast-media-orphan" or "cast-person-invalid" => "Acteurs et relations",
        "image-missing" or "image-empty" or "image-corrupt" or "image-unreadable" or "person-payload-conflict" or "person-payload-invalid" or
            "media-payload-invalid" or "tmdb-payload-conflict" or "episode-scope-multiple-series" => "Images et métadonnées détaillées",
        "actor-cache-duplicate" => "Doublons de photos d’acteurs",
        "duplicate-group" => "Doublons et éditions",
        "tmdb-unassociated" or "identity-multiple-tmdb" or "episode-number-invalid" or "episode-series-missing" or "episode-title-missing" or
            "media-source-state" => "Associations TMDB et épisodes",
        "media-identity-invalid" or "media-metadata-missing" or "media-file-missing" or "media-relocation-possible" or "media-relocation-incomplete" or
            "duplicate-media-id" or "path-multiple-identities" or "identity-multiple-files" or "library-file-without-identity" or "metadata-without-identity" => "Identités et fichiers",
        _ => ""
    };

    private static FuzeHealthScanResult MigrateScan(FuzeHealthScanResult scan)
    {
        // Adding a category/presentation property never invalidates all data.
        // Previously known false playlist rules alone require revalidation.
        var issues = scan.Issues.Where(i => ValidStoredIssue(i) && !(scan.PresentationVersion < 2 && i.Rule == "playlist-media-missing") &&
                (!(i.Rule == "actor-local-state" || i.PersonId is > 0 && IsActorIntegrityRule(i.Rule)) || i.SourceVerifiedAvailable) &&
                (i.Rule != "actor-cache-duplicate" || ActorArtworkCacheDeduplicator.SameLogicalVariant(
                    i.Details.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))))
            .Select(i => i with
            {
                Category = IsLibraryRule(i.Rule) || i.Rule == "library-reference-orphan" &&
                    i.TechnicalDetails.Contains("Anciens index de médiathèque", StringComparison.Ordinal) ? FuzeHealthCategory.Libraries : i.Category,
                CheckStage = i.CheckStage.Length == 0 ? LegacyIssueStage(i.Rule) : i.CheckStage,
                VerifiedUtc = i.VerifiedUtc == default ? scan.ScannedUtc : i.VerifiedUtc
            }).ToArray();
        return scan with { Issues = issues, PresentationVersion = PresentationVersion };
    }

    private static bool IsLibraryRule(string rule) => rule is "library-source-missing" or "library-file-without-identity" or
        "sql-maintenance-index-missing:ix_library_files_order" or "sql-maintenance-index-missing:ix_library_recent_baseline_order" or
        "sql-maintenance-index-missing:ix_library_recent_baseline_media_id";
    private static bool ValidStoredIssue(FuzeHealthIssue? issue) => issue is
    {
        Id.Length: > 0, Rule: not null,
        Title: not null, Details: not null, EntityId: not null, Path: not null, PlaylistId: not null, ProposedPath: not null,
        RepairKind: not null, EntityLabel: not null, ProblemType: not null, ReferenceMediaId: not null, TechnicalDetails: not null,
        Association: not null, ActorName: not null, CacheState: not null, PersonLanguage: not null, CheckStage: not null, CheckUnit: not null
    };

    private static string FileUnitKey(HealthMediaEntity entity) => "media:" + entity.MediaId + ":" + entity.Path;
    private static string LibrarySource(IReadOnlyList<MediaLibraryData> libraries, bool playlistsHidden) => SourceHash(new
    {
        ActionableDiagnosticsVersion,
        playlistsHidden,
        Policy = CacheProfileService.Current,
        SqlIssues = SqlMaintenanceService.LoadSnapshot().Issues,
        Libraries = libraries.Select(l => new
        {
            Key = LibraryIndexStore.GetLibraryKey(l),
            l.Name,
            l.Type,
            l.Language,
            l.Folders,
            l.Files,
            Sources = (l.Folders ?? []).Concat(l.Files ?? []).Select(path =>
            {
                try
                {
                    return new
                    {
                        path,
                        Accessible = Directory.Exists(path) || File.Exists(path),
                        Changed = Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue
                    };
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                { return new { path, Accessible = false, Changed = DateTime.MinValue }; }
            }).ToArray()
        }).OrderBy(l => l.Key).ToArray()
    });
    private Dictionary<string, string> BuildFileSources(HealthRepositorySnapshot snapshot,
        IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        var data = HealthLibraryScope.Build(snapshot, libraries, token).Data;
        var metadata = data.Metadata.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var baselines = data.Baselines.ToLookup(r => r.Path, StringComparer.OrdinalIgnoreCase);
        var roots = libraries.SelectMany(l => (l.Folders ?? []).Concat(l.Files ?? [])).Order().ToArray();
        var unavailable = roots.Where(p => !Directory.Exists(p) && !File.Exists(p)).ToArray();
        return data.Entities.DistinctBy(FileUnitKey).ToDictionary(FileUnitKey, e =>
        {
            scheduler.YieldToPlayback(token);
            return SourceHash(new { ActionableDiagnosticsVersion, e, Metadata = metadata.GetValueOrDefault(e.Path),
                Baselines = baselines[e.Path].ToArray(), roots, unavailable });
        });
    }

    private static object AssetStamp(string? image, string kind)
    {
        if (string.IsNullOrWhiteSpace(image)) return "";
        try
        {
            var file = new FileInfo(image);
            var variants = LibraryThumbnailStore.CountPreparedVariants(image, kind, multiple: true);
            return new
            {
                image,
                file.Exists,
                Length = file.Exists ? file.Length : 0,
                Modified = file.Exists ? file.LastWriteTimeUtc.Ticks : 0,
                variants.Ready,
                variants.Total
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return error.GetType().Name; }
    }

    private static object PersonAssetStamp(IEnumerable<HealthPerson> people)
    {
        return people.Select(p =>
        {
            try { return AssetStamp(JsonSerializer.Deserialize<TmdbPersonMetadata>(p.Payload)?.ProfileLocalPath, "person"); }
            catch (JsonException) { return (object)"invalid"; }
        }).ToArray();
    }

    private Action? _enqueueRefresh;
    private System.Threading.Timer? _refreshTimer;
    private int _refreshDirty;
    private long _assetRevision;
    private long _lastAutomaticRefreshTick;
    private static readonly TimeSpan AssociationQuietPeriod = TimeSpan.FromMinutes(1);
    private readonly object _associationGate = new();
    private int _associationCount;
    private long _associationQuietUntil;

    internal bool CatalogSettling => AssociationWaitReason() is not null;

    // The scheduler reads this under its own lock. Never query the dispatcher
    // or acquire a service lock from an admission callback.
    private string? AssociationWaitReason()
    {
        var until = Volatile.Read(ref _associationQuietUntil);
        if (until == long.MaxValue) return "Associations TMDB en cours ou en attente";
        return Environment.TickCount64 < until ? "Délai d’une minute après les associations TMDB" : null;
    }

    private sealed class AssociationLease(FuzeHealthCenterService service, IDisposable? reservation) : IDisposable
    {
        private FuzeHealthCenterService? _owner = service;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } owner) return;
            reservation?.Dispose();
            owner.EndAssociation();
        }
    }

    internal IDisposable DeferAnalysisForAssociation(bool refresh = true, bool reserveCatalog = true)
    {
        var reservation = reserveCatalog ? scheduler.ReserveCatalogWork() : null;
        bool first;
        lock (_associationGate)
        {
            first = ++_associationCount == 1;
            Volatile.Write(ref _associationQuietUntil, long.MaxValue);
            if (refresh) Volatile.Write(ref _refreshDirty, 1);
        }
        if (first) YieldAutomaticScanToAssociation();
        return new AssociationLease(this, reservation);
    }

    private void EndAssociation()
    {
        lock (_associationGate)
        {
            if (--_associationCount != 0) return;
            Volatile.Write(ref _associationQuietUntil,
                Environment.TickCount64 + (long)AssociationQuietPeriod.TotalMilliseconds);
            scheduler.DeferBulkValidationUntil(_associationQuietUntil);
            // Reset the existing pulse instead of starting a timer per file.
            _refreshTimer?.Change(AssociationQuietPeriod, TimeSpan.FromMinutes(1));
        }
    }
    private long _invalidationSequence;
    private readonly ConcurrentDictionary<int, long> _pendingPeople = new();
    private readonly ConcurrentDictionary<string, long> _pendingMedia = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private long NextInvalidation() => Interlocked.Increment(ref _invalidationSequence);

    internal void ConfigureAutomaticRefresh(Action enqueue)
    {
        lock (_associationGate)
        {
            if (_refreshTimer is not null || Volatile.Read(ref _analysisStopping) != 0) return;
            _enqueueRefresh = enqueue;
            repository.Changed += RepositoryHealthChanged;
            repository.PersonChanged += PersonHealthChanged;
            LocalAvailabilityService.Shared.CacheFileChanged += AssetsHealthChanged;
            LocalAvailabilityService.Shared.ValidationProgress += CompletenessChanged;
            CacheProfileService.Changed += CachePolicyHealthChanged;
            var delay = _associationCount == 0 ? _associationQuietUntil - Environment.TickCount64 : 0;
            _refreshTimer = new(_ => PulseAutomaticRefresh(), null,
                delay > 0 ? TimeSpan.FromMilliseconds(delay) : TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1));
        }
    }
    private void RepositoryHealthChanged(object? sender, MediaRepositoryChange change)
    {
        if (change.Kind.StartsWith("user_state:", StringComparison.Ordinal) || change.Kind == "progress") return;
        if (change.MediaId.Length > 0) _pendingMedia[change.MediaId] = NextInvalidation();
        foreach (var path in (change.Paths ?? []).Concat(new[] { change.FilePath, change.PreviousPath ?? "" })
                     .Concat((change.PathMoves ?? []).SelectMany(move => new[] { move.OldPath, move.NewPath })).Where(p => p.Length > 0))
            _pendingPaths[path] = NextInvalidation();
        Volatile.Write(ref _refreshDirty, 1);
    }
    private void PersonHealthChanged(int id)
    { _pendingPeople[id] = NextInvalidation(); Volatile.Write(ref _refreshDirty, 1); }
    private void AssetsHealthChanged(string path)
    {
        if (path.Length > 0) _pendingPaths[path] = NextInvalidation();
        Interlocked.Increment(ref _assetRevision);
        Volatile.Write(ref _refreshDirty, 1);
    }
    private void CachePolicyHealthChanged() => AssetsHealthChanged("");
    private void CompletenessChanged(LocalDataValidationView view, bool checking)
    {
        if (Volatile.Read(ref _analysisStopping) != 0) return;
        NotifyResults(LatestScan ?? new(RuleVersion, view.CheckedUtc, false, 0, [], PresentationVersion));
    }
    private void PulseAutomaticRefresh()
    {
        if (Volatile.Read(ref _analysisStopping) != 0 || Volatile.Read(ref _analysisExecuting) != 0 ||
            AssociationWaitReason() is not null || GetAnalyses().Any(t => t.IsOperational)) return;
        var last = Volatile.Read(ref _lastAutomaticRefreshTick);
        if (Volatile.Read(ref _refreshDirty) == 0 && last != 0 &&
            Environment.TickCount64 - last < TimeSpan.FromMinutes(15).TotalMilliseconds) return;
        // A dispatcher callback can still be overtaken by a new association.
        // Consume pending changes only when the scan actually starts.
        try { _enqueueRefresh?.Invoke(); }
        catch (Exception error) { UiPerformanceTrace.Event("HEALTH_INCREMENTAL_REFRESH_FAILED", error.ToString()); }
    }
    private void StopAutomaticRefresh()
    {
        lock (_associationGate)
        {
            _refreshTimer?.Dispose(); _refreshTimer = null;
        }
        repository.Changed -= RepositoryHealthChanged;
        repository.PersonChanged -= PersonHealthChanged;
        LocalAvailabilityService.Shared.CacheFileChanged -= AssetsHealthChanged;
        LocalAvailabilityService.Shared.ValidationProgress -= CompletenessChanged;
        CacheProfileService.Changed -= CachePolicyHealthChanged;
        _enqueueRefresh = null;
    }

    private async Task RefreshKnownDetailsAsync(IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        // Never restart a completed deep scan: use the same local rules on a
        // bounded batch of changed owners / old deep findings instead.
        var known = LatestScan;
        if (known is null) return;
        if (!known.Deep)
        {
            // Quick stages have already checked changed identities/profiles.
            // There are no previous deep findings needing separate inspection.
            _pendingPeople.Clear(); _pendingMedia.Clear(); _pendingPaths.Clear();
            return;
        }
        var pathVersions = _pendingPaths.Take(128).ToArray();
        var paths = pathVersions.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pathVersions) ((ICollection<KeyValuePair<string, long>>)_pendingPaths).Remove(pair);
        var mediaIds = await scheduler.Schedule("health.changed-identities", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Sql, ct => paths.Select(path => { ct.ThrowIfCancellationRequested(); return repository.FindMediaId(path); })
                .Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToArray(),
            cancellationToken: token, awaitCancellationCompletion: true);
        foreach (var id in mediaIds) _pendingMedia[id] = NextInvalidation();
        foreach (var issue in known.Issues.Where(i => paths.Contains(i.Path) || paths.Contains(i.EntityId)))
        {
            if (issue.PersonId is > 0 and var person) _pendingPeople[person] = NextInvalidation();
            else if (issue.ReferenceMediaId.Length > 0) _pendingMedia[issue.ReferenceMediaId] = NextInvalidation();
        }
        if (known.Deep)
            foreach (var issue in known.Issues.Where(i => IsActorIntegrityRule(i.Rule) &&
                         DateTime.UtcNow - i.VerifiedUtc >= TimeSpan.FromMinutes(15)).OrderBy(i => i.VerifiedUtc).Take(64))
            {
                if (issue.PersonId is > 0 and var person) _pendingPeople.TryAdd(person, NextInvalidation());
                else if (issue.ReferenceMediaId.Length > 0) _pendingMedia.TryAdd(issue.ReferenceMediaId, NextInvalidation());
            }
        // Retained deep cache findings must not live forever after a quick
        // refresh. Recheck only their affected owners, including reference
        // changes; this is not a new global image scan or a TMDB request.
        var cachePeople = known.Issues.Where(issue => issue.Rule == "actor-cache-duplicate" &&
                (_pendingPeople.ContainsKey(issue.PersonId ?? 0) || paths.Contains(issue.Path) ||
                 issue.Details.Split('\n').Any(paths.Contains) || DateTime.UtcNow - issue.VerifiedUtc >= TimeSpan.FromMinutes(15)))
            .Select(issue => issue.PersonId ?? (int.TryParse(issue.EntityId, out var person) ? person : 0))
            .Where(person => person > 0).Distinct().Take(32).ToHashSet();
        await RefreshReportedCacheDuplicatesAsync(cachePeople, token).ConfigureAwait(false);
        foreach (var pair in _pendingPeople.Take(32).ToArray())
        {
            var person = pair.Key;
            token.ThrowIfCancellationRequested();
            try
            {
                await RefreshActorDiagnosticAsync(person, libraries, token, BackgroundWorkPriority.Maintenance).ConfigureAwait(false);
                ((ICollection<KeyValuePair<int, long>>)_pendingPeople).Remove(pair);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { UiPerformanceTrace.Event("HEALTH_TARGET_RECHECK_FAILED", $"person={person} error={error}"); }
        }
        foreach (var pair in _pendingMedia.Take(32).ToArray())
        {
            var id = pair.Key;
            token.ThrowIfCancellationRequested();
            try
            {
                await RefreshMediaDiagnosticAsync(id, libraries, token, BackgroundWorkPriority.Maintenance).ConfigureAwait(false);
                ((ICollection<KeyValuePair<string, long>>)_pendingMedia).Remove(pair);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { UiPerformanceTrace.Event("HEALTH_TARGET_RECHECK_FAILED", $"media={id} error={error}"); }
        }
        if (!_pendingPeople.IsEmpty || !_pendingMedia.IsEmpty || !_pendingPaths.IsEmpty) Volatile.Write(ref _refreshDirty, 1);
    }
}
