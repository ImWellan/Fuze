using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed record FileRelocationCandidate(string Path, string Confidence, string Evidence,
    long Size, long DurationMilliseconds, string Title, int? SeasonNumber, int? EpisodeNumber,
    MediaFileFingerprint? Fingerprint = null);
internal sealed record FileRelocationResult(string MediaId, string OldPath,
    FileRelocationCandidate[] Candidates, bool SearchIncomplete = false, bool Relocated = false);

internal sealed partial class FuzeHealthCenterService
{
    private int _fileRefreshGeneration;
    private readonly Dictionary<string, int> _fileCorrections = new(StringComparer.OrdinalIgnoreCase);
    private sealed record ReconciliationCheckpoint(string Source, Dictionary<string, FileRelocationResult> Results,
        Dictionary<string, MediaFileFingerprint> Candidates);
    private static readonly HashSet<string> RelocationExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".mov", ".webm", ".wmv", ".m4v", ".ts", ".m2ts", ".mpg", ".mpeg", ".flv", ".vob", ".ogm", ".mp3", ".flac", ".wav", ".aac", ".ogg", ".opus", ".m4a" };

    internal static bool IsMissingFileIssue(FuzeHealthIssue issue) => issue.Rule == "media-file-missing" && issue.EntityId.Length > 0 && RelocationExtensions.Contains(Path.GetExtension(issue.Path));
    internal static bool IsRelocationIssue(FuzeHealthIssue issue) => issue.Rule is "media-file-missing" or "media-relocation-possible" or "media-relocation-incomplete" or "media-old-path";
    internal static bool IsObsoleteFileEntryIssue(FuzeHealthIssue issue) => IsRelocationIssue(issue) &&
        issue.EntityId.Length > 0 && Path.IsPathFullyQualified(issue.Path) && RelocationExtensions.Contains(Path.GetExtension(issue.Path));

    internal void RequestRelocationSearch(IReadOnlyList<MediaLibraryData> libraries, bool playlistsHidden) =>
        RequestAnalysis(libraries, playlistsHidden, deep: true, userRequested: true);

    internal void RemoveResolvedFileIssues(IEnumerable<string> mediaIds)
    {
        var ids = mediaIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        FuzeHealthScanResult? next;
        lock (_resultGate)
        {
            var generation = Interlocked.Increment(ref _fileRefreshGeneration);
            foreach (var id in ids) _fileCorrections[id] = generation;
            var current = LoadLastScanLocked();
            if (current is null) return;
            next = current with { Issues = current.Issues.Where(i => !ids.Contains(i.EntityId)).ToArray() };
            next = StoreResultLocked(next);
        }
        ScanCompleted?.Invoke(next);
    }

    // Both health scans and explicit searches use this same library-wide,
    // one-to-one resolver. Physical season folders never define TMDB identity.
    private Dictionary<string, FileRelocationResult> ReconcileLibraryFiles(HealthRepositorySnapshot snapshot,
        IReadOnlyList<MediaLibraryData> libraries, bool deep, CancellationToken token, HashSet<string>? probeKeys = null)
    {
        var data = HealthLibraryScope.Build(snapshot, libraries, token).Data;
        var fingerprints = MediaFileFingerprint.Load();
        var byPath = data.Metadata.GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var baseline = data.Baselines.GroupBy(b => b.MediaId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var duration = data.Progress.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(p => p.DurationMilliseconds), StringComparer.OrdinalIgnoreCase);
        var memberships = data.LibraryFiles.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(f => f.LibraryKey).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        // A reused checkpoint for another missing file must not make this
        // candidate look unique. Include every scoped absent identity when
        // checking competing strong fingerprints, even outside the probe batch.
        var missingFingerprints = data.Entities.Where(entity => fingerprints.ContainsKey(entity.MediaId) &&
                !File.Exists(entity.Path) && !Directory.Exists(entity.Path)).DistinctBy(entity => entity.MediaId)
            .GroupBy(entity => fingerprints[entity.MediaId].Size).ToDictionary(group => group.Key, group => group.ToArray());
        var results = new Dictionary<string, FileRelocationResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries)
        {
            scheduler.YieldToPlayback(token);
            var key = LibraryIndexStore.GetLibraryKey(library);
            var absent = data.Entities.Where(e =>
                (probeKeys is null || probeKeys.Contains(FileUnitKey(e))) &&
                memberships.GetValueOrDefault(e.Path)?.Contains(key) == true &&
                RelocationExtensions.Contains(Path.GetExtension(e.Path)) &&
                !File.Exists(e.Path) && !Directory.Exists(e.Path)).ToArray();
            if (absent.Length == 0) continue;
            var absentIds = absent.Select(a => a.MediaId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var incomplete = false;
            var candidates = data.LibraryFiles.Where(f => f.LibraryKey == key && File.Exists(f.Path))
                .Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (deep)
            {
                foreach (var root in library.Folders ?? [])
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var stack = new Stack<string>(); stack.Push(Path.GetFullPath(root));
                        while (stack.TryPop(out var folder))
                        {
                            scheduler.YieldToPlayback(token);
                            scheduler.ReportCurrentWork("Recherche des fichiers — " + library.Name + $" · {candidates.Count:N0} candidats");
                            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { incomplete = true; continue; }
                            foreach (var file in Directory.EnumerateFileSystemEntries(folder))
                            {
                                token.ThrowIfCancellationRequested();
                                var attributes = File.GetAttributes(file);
                                if ((attributes & FileAttributes.ReparsePoint) != 0) { incomplete = true; continue; }
                                if ((attributes & FileAttributes.Directory) != 0) stack.Push(file);
                                else if (RelocationExtensions.Contains(Path.GetExtension(file))) candidates.Add(file);
                            }
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                    { incomplete = true; UiPerformanceTrace.Event("MEDIA_RELOCATION_SEARCH_INCOMPLETE", $"library={library.Name} root={root} error={error.Message}"); }
                }
            }
            foreach (var file in library.Files ?? []) if (File.Exists(file)) candidates.Add(file);
            // A persisted candidate must still be inside a CURRENT configured
            // root or explicit file; a stale index cannot broaden disk scope.
            candidates.RemoveWhere(path => !WithinLibrary(path, library));
            var sizes = new Dictionary<long, List<string>>();
            var candidateInfo = new Dictionary<string, MediaFileFingerprint>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in candidates.Order(StringComparer.OrdinalIgnoreCase))
            {
                scheduler.YieldToPlayback(token);
                if (MediaFileFingerprint.Capture(path, false, token) is not { } info) { incomplete = true; continue; }
                candidateInfo[path] = info;
                if (!sizes.TryGetValue(info.Size, out var bucket)) sizes[info.Size] = bucket = [];
                bucket.Add(path);
            }
            var source = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { ReconciliationPolicy = 2, Deep = deep, Absent = absent, Baseline = baseline.Where(p => absentIds.Contains(p.Key)).OrderBy(p => p.Key),
              Fingerprints = fingerprints.Where(p => absentIds.Contains(p.Key)).OrderBy(p => p.Key),
              Candidates = candidateInfo.OrderBy(p => p.Key), Metadata = data.Metadata.Select(m => new { m.Path, m.Title, m.SeriesTmdbId, m.TmdbId, m.SeasonNumber, m.EpisodeNumber }),
              Duration = duration.OrderBy(p => p.Key), incomplete } )));
            var checkpointPath = Path.Combine(StateDirectory, "reconcile-" + key + ".json");
            var checkpoint = new ReconciliationCheckpoint(source, [], []);
            try
            {
                if (File.Exists(checkpointPath))
                {
                    var prior = JsonSerializer.Deserialize<ReconciliationCheckpoint>(File.ReadAllText(checkpointPath));
                    if (prior?.Source == source && prior.Results is not null && prior.Candidates is not null &&
                        prior.Results.Values.All(r => r is not null && r.Candidates is not null) && prior.Candidates.Values.All(f => f is not null)) checkpoint = prior;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            { UiPerformanceTrace.Event("MEDIA_RELOCATION_CHECKPOINT_INVALID", e.Message); }
            var titles = absent.Select(e => byPath.GetValueOrDefault(e.Path)).Where(m => m?.SeriesTmdbId is > 0)
                .Select(m => data.Metadata.FirstOrDefault(s => s.TmdbId == m!.SeriesTmdbId && s.MediaType == "tv" && s.EpisodeNumber is null)?.Title
                    ?? EpisodeTitleResolver.SeriesTitle(m!.Title)).Distinct().ToArray();
            var operation = scheduler.BeginOperation("file-reconciliation:" + key + ":" + source[..16],
                "health.files.reconciliation", "Réconciliation des fichiers — " + (titles.Length == 1 ? titles[0] : library.Name),
                BackgroundWorkPriority.Maintenance,
                element: BackgroundTaskElementResolver.Library(key, library.Name));
            operation.SetCheckpointAvailable(true);
            using var operationScope = operation.EnterScope();
            try
            {
                foreach (var old in absent)
                {
                    token.ThrowIfCancellationRequested();
                    if (checkpoint.Results.ContainsKey(old.MediaId)) continue;
                    var prior = fingerprints.GetValueOrDefault(old.MediaId);
                    var oldBaseline = baseline.GetValueOrDefault(old.MediaId);
                    var length = prior?.Size ?? oldBaseline?.FileLength ?? -1;
                    var meta = byPath.GetValueOrDefault(old.Path);
                    var plausible = length >= 0 ? sizes.GetValueOrDefault(length) ?? [] : candidates.Where(p =>
                        meta?.SeriesTmdbId is > 0 && byPath.GetValueOrDefault(p)?.SeriesTmdbId == meta.SeriesTmdbId).ToList();
                    var matches = new List<FileRelocationCandidate>();
                    foreach (var path in plausible)
                    {
                        token.ThrowIfCancellationRequested();
                        var info = candidateInfo.GetValueOrDefault(path);
                        if (info is null) continue;
                        var cm = byPath.GetValueOrDefault(path);
                        var evidence = new List<string>();
                        var confidence = "Ambiguë";
                        if (length >= 0 && info.Size == length) evidence.Add("Même taille");
                        if (prior?.PhysicalId.Length > 0 && prior.PhysicalId == info.PhysicalId) evidence.Add("Même identité physique Windows");
                        if (info.CreatedTicks == (prior?.CreatedTicks ?? oldBaseline?.CreationTicks)) evidence.Add("Même date de création");
                        if (meta is not null && cm is not null)
                        {
                            if (meta.SeriesTmdbId is > 0 && meta.SeriesTmdbId == cm.SeriesTmdbId) evidence.Add("Même série locale associée");
                            if (meta.TmdbId > 0 && meta.TmdbId == cm.TmdbId && meta.MediaType == cm.MediaType) evidence.Add("Même association TMDB");
                            if (meta.EpisodeNumber is not null && meta.EpisodeNumber == cm.EpisodeNumber && meta.SeasonNumber == cm.SeasonNumber) evidence.Add("Même épisode associé");
                            if (!string.IsNullOrWhiteSpace(meta.Title) && meta.Title.Equals(cm.Title, StringComparison.OrdinalIgnoreCase)) evidence.Add("Même titre local");
                        }
                        var oldDuration = duration.GetValueOrDefault(old.Path);
                        var newDuration = duration.GetValueOrDefault(path);
                        if (oldDuration > 0 && newDuration > 0 && Math.Abs(oldDuration - newDuration) <= 1000) evidence.Add("Même durée locale");
                        var associationConflict = meta is not null && cm is not null &&
                            (meta.TmdbId > 0 && cm.TmdbId > 0 && (meta.TmdbId != cm.TmdbId || meta.MediaType != cm.MediaType) ||
                             meta.SeriesTmdbId > 0 && cm.SeriesTmdbId > 0 && meta.SeriesTmdbId != cm.SeriesTmdbId ||
                             meta.EpisodeNumber.HasValue && cm.EpisodeNumber.HasValue &&
                                 (meta.EpisodeNumber != cm.EpisodeNumber || meta.SeasonNumber != cm.SeasonNumber));
                        // Indexed candidates need at most three small samples,
                        // never a complete-video hash. A rename with a stable
                        // physical ID can also match a pre-hash fingerprint.
                        if (prior?.SampleHash.Length > 0)
                        {
                            if (!checkpoint.Candidates.TryGetValue(path, out var hashed))
                            {
                                hashed = MediaFileFingerprint.Capture(path, true, token);
                                if (hashed is not null) checkpoint.Candidates[path] = hashed;
                            }
                            if (hashed is not null && prior.SampleHash == hashed.SampleHash && prior.Size == hashed.Size)
                            {
                                evidence.Add("Empreinte des portions identique (SHA-256)");
                                if (!associationConflict && prior.ReliableRelocationMatch(hashed)) confidence = "Certaine";
                            }
                            else if (hashed is not null) continue; // Known bytes differ: never relink by title/size.
                        }
                        else if (!associationConflict && prior?.ReliableRelocationMatch(info) == true)
                        {
                            confidence = "Certaine";
                            evidence.Add("Identité physique, taille et horodatages inchangés");
                        }
                        if (associationConflict) evidence.Add("Association actuelle différente — validation manuelle nécessaire");
                        if (evidence.Count == 0) continue;
                        if (evidence.Count == 1) evidence.Add("Indice insuffisant pour une relocalisation automatique");
                        matches.Add(new(path, confidence, string.Join(" · ", evidence), info.Size, newDuration,
                            cm?.Title ?? Path.GetFileName(path), cm?.SeasonNumber, cm?.EpisodeNumber,
                            checkpoint.Candidates.GetValueOrDefault(path) ?? info));
                    }
                    checkpoint.Results[old.MediaId] = new(old.MediaId, old.Path, matches.ToArray(), incomplete);
                    UiPerformanceTrace.Event("MEDIA_RELOCATION_MATCHES", $"media={old.MediaId} library={library.Name} candidates={matches.Count} certain={matches.Count(m => m.Confidence == "Certaine")} source=local-fingerprint-and-repository");
                    WriteAtomically(checkpointPath, JsonSerializer.Serialize(checkpoint));
                    operation.Report($"{candidateInfo.Count:N0} candidats · {checkpoint.Results.Values.Count(r => r.Candidates.Length == 1):N0} correspondances · " +
                        $"{checkpoint.Results.Values.Count(r => r.Candidates.Length > 1):N0} ambiguës · {checkpoint.Results.Values.Count(r => r.Candidates.Length == 0):N0} non retrouvés",
                        checkpoint.Results.Count, absent.Length);
                }
                foreach (var result in checkpoint.Results.Values)
                {
                    if (results.TryGetValue(result.MediaId, out var previous))
                        results[result.MediaId] = result with { Candidates = previous.Candidates.Concat(result.Candidates).DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToArray(),
                            SearchIncomplete = previous.SearchIncomplete || result.SearchIncomplete };
                    else results[result.MediaId] = result;
                }
                operation.Complete();
            }
            catch (OperationCanceledException) { operation.Interrupted(); throw; }
            catch (Exception error) { operation.Fail(error.Message); throw; }
        }
        var reverse = results.Values.SelectMany(r => r.Candidates.Where(c => c.Confidence == "Certaine").Select(c => (c.Path, r.MediaId)))
            .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(x => x.MediaId).Distinct().Count(), StringComparer.OrdinalIgnoreCase);
        var certain = new List<CatalogueFileTarget>();
        foreach (var result in results.Values.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (result.SearchIncomplete || result.Candidates.Where(c => c.Confidence == "Certaine").ToArray() is not [var match] || reverse[match.Path] != 1 ||
                !repository.CanRelocateTo(result.MediaId, match.Path)) continue;
            try
            {
                var actual = MediaFileFingerprint.Capture(match.Path, true, token);
                if (actual is not null && fingerprints[result.MediaId].ReliableRelocationMatch(actual) &&
                    !missingFingerprints.GetValueOrDefault(actual.Size, []).Any(entity => entity.MediaId != result.MediaId &&
                        fingerprints[entity.MediaId].ReliableRelocationMatch(actual)))
                {
                    certain.Add(new(result.MediaId, result.OldPath, match.Path, actual));
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            { UiPerformanceTrace.Event("MEDIA_RELOCATION_NOT_APPLIED", $"media={result.MediaId} error={error.Message}"); }
        }
        if (certain.Count > 0)
        {
            try
            {
                repository.ChangeCatalogueFiles(certain.ToArray(), false, null, token);
                foreach (var target in certain) results[target.MediaId] = results[target.MediaId] with { Relocated = true };
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            { UiPerformanceTrace.Event("MEDIA_RELOCATION_NOT_APPLIED", $"count={certain.Count} error={error.Message}"); }
        }
        // Backfill fingerprints of currently accessible catalogue files only.
        // Old unavailable files never receive guessed/hypothetical signatures.
        if (deep)
        {
            using var c = FuzeCatalogDatabase.OpenConnection();
            foreach (var entity in data.Entities.Where(e => !fingerprints.ContainsKey(e.MediaId) && File.Exists(e.Path)))
            {
                token.ThrowIfCancellationRequested();
                scheduler.ReportCurrentWork("Mémorisation des empreintes locales — " + Path.GetFileName(entity.Path));
                if (MediaFileFingerprint.Capture(entity.Path, true, token) is not { } info) continue;
                using var tx = c.BeginTransaction();
                using var check = c.CreateCommand(); check.Transaction = tx;
                check.CommandText = "SELECT file_path FROM media_entities WHERE media_id=$id";
                check.Parameters.AddWithValue("$id", entity.MediaId);
                if (string.Equals(check.ExecuteScalar() as string, entity.Path, StringComparison.OrdinalIgnoreCase))
                    MediaFileFingerprint.Store(c, tx, entity.MediaId, info);
                tx.Commit();
            }
        }
        return results;
    }

    internal static bool WithinLibrary(string path, MediaLibraryData library)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return (library.Files ?? []).Any(p => full.Equals(Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase)) ||
                (library.Folders ?? []).Any(p => full.StartsWith(Path.GetFullPath(p).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return false; }
    }
}
