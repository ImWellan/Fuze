using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum DuplicateKind
{
    PhysicalExact, SameWork, Probable, Ghost, IdentityConflict,
    AssociationConflict, LibraryOverlap
}

internal enum DuplicateConfidence { Certain, VeryLikely, Possible }

internal sealed record DuplicateMediaItem(string MediaId, string Path,
    string Title, string Year, int TmdbId, string MediaType, long Size,
    bool Exists, IReadOnlyList<string> Libraries,
    long DurationMilliseconds = 0, string EditionHint = "")
{
    public string Summary =>
        string.Join(Environment.NewLine, $"{Title} ({Year})",
            LocalizationService.FormatKey("Library.Duplicates.MediaIdLine", MediaId),
            LocalizationService.FormatKey("Library.Duplicates.PathLine", Path),
            LocalizationService.FormatKey("Library.Duplicates.TmdbLine",
                TmdbId > 0 ? TmdbId.ToString(LocalizationService.CurrentCulture) : DuplicateDisplay.Missing),
            LocalizationService.FormatKey("Library.Duplicates.SizeLine",
                Size >= 0 ? LocalizationService.FormatKey("Common.Megabytes", Size / 1048576d) : DuplicateDisplay.Unknown),
            LocalizationService.FormatKey("Library.Duplicates.DurationLine",
                DurationMilliseconds > 0 ? TimeSpan.FromMilliseconds(DurationMilliseconds).ToString(@"h\:mm\:ss") : DuplicateDisplay.Unknown),
            LocalizationService.FormatKey("Library.Duplicates.EditionLine",
                EditionHint.Length > 0 ? EditionHint : LocalizationService.GetKey("Library.Duplicates.NotSpecified")),
            LocalizationService.FormatKey("Library.Duplicates.FileLine",
                Exists ? LocalizationService.GetKey("Library.Duplicates.Present") : DuplicateDisplay.Missing),
            LocalizationService.FormatKey("Library.Duplicates.LibraryLine", string.Join(", ", Libraries)));
}

internal sealed record DuplicateGroup(string Id, string Signature,
    DuplicateKind Kind, DuplicateConfidence Confidence, string Title,
    string Evidence, string Recommendation,
    IReadOnlyList<DuplicateMediaItem> Items, string Decision = "")
{
    public string ListTitle => (IsMarked ? $"[{DuplicateDisplay.Decision(Decision)}] " : "") +
        $"[{DuplicateDisplay.Confidence(Confidence)}] {Title}";

    public bool IsMarked => Decision is "version" or "edition";
}

internal static class DuplicateDisplay
{
    internal static string Unknown => LocalizationService.GetKey("Common.Unknown");
    internal static string Missing => LocalizationService.GetKey("Library.Duplicates.Missing");
    internal static string YesNo(bool value) => value
        ? LocalizationService.GetKey("Common.Yes") : LocalizationService.GetKey("Common.No");

    internal static string Kind(DuplicateKind kind) => kind switch
    {
        DuplicateKind.PhysicalExact => LocalizationService.GetKey("Library.Duplicates.Kind.PhysicalExact"),
        DuplicateKind.SameWork => LocalizationService.GetKey("Library.Duplicates.Kind.SameWork"),
        DuplicateKind.Probable => LocalizationService.GetKey("Library.Duplicates.Kind.Probable"),
        DuplicateKind.Ghost => LocalizationService.GetKey("Library.Duplicates.Kind.Ghost"),
        DuplicateKind.IdentityConflict => LocalizationService.GetKey("Library.Duplicates.Kind.IdentityConflict"),
        DuplicateKind.AssociationConflict => LocalizationService.GetKey("Library.Duplicates.Kind.AssociationConflict"),
        _ => LocalizationService.GetKey("Library.Duplicates.Kind.LibraryOverlap")
    };

    internal static string Confidence(DuplicateConfidence confidence) => confidence switch
    {
        DuplicateConfidence.Certain => LocalizationService.GetKey("Library.Duplicates.Confidence.Certain"),
        DuplicateConfidence.VeryLikely => LocalizationService.GetKey("Library.Duplicates.Confidence.VeryLikely"),
        _ => LocalizationService.GetKey("Library.Duplicates.Confidence.Possible")
    };

    internal static string Decision(string decision) => decision switch
    {
        "version" => LocalizationService.GetKey("Library.Duplicates.Decision.Versions"),
        "edition" => LocalizationService.GetKey("Library.Duplicates.Decision.Editions"),
        _ => decision
    };
}

/// <summary>
/// Classification commune à l'assistant et au Centre de santé. Aucun scan
/// ne modifie les médias; seuls les choix explicites de version/édition sont
/// persistés séparément dans le repository.
/// </summary>
internal sealed class DuplicateAssistantService(MediaRepository repository,
    BackgroundTaskScheduler scheduler)
{
    public async Task<IReadOnlyList<DuplicateGroup>> ScanAsync(
        IReadOnlyList<MediaLibraryData> libraries, bool deep,
        CancellationToken cancellationToken)
    {
        UiPerformanceTrace.Event("DUPLICATE_SCAN_START",
            $"deep={deep} libraries={libraries.Count}");
        var snapshot = await scheduler.Schedule("duplicate.catalog-snapshot",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
            token => repository.CaptureHealthSnapshot(false, token),
            cancellationToken: cancellationToken);
        var decisions = await scheduler.Schedule("duplicate.decisions",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
            _ => repository.LoadDuplicateDecisions(),
            cancellationToken: cancellationToken);
        var classified = await scheduler.Schedule("duplicate.classify",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
            token => Analyze(snapshot, libraries, decisions, deep, token),
            cancellationToken: cancellationToken);
        var result = classified.Select(group =>
        {
            if (group.Items.Count < 2) return group;
            var workIds = group.Items.Select(item =>
                    repository.GetMovieWork(item.Path)?.WorkId)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return workIds.Length == 1 && workIds[0] is not null
                ? group with { Decision = "version" } : group;
        }).ToArray();
        UiPerformanceTrace.Event("DUPLICATE_SCAN_COMPLETE",
            $"groups={result.Length} deep={deep}");
        return result;
    }

    public async Task<bool> MarkAsync(DuplicateGroup group, string decision)
    {
        if (group.Kind is not (DuplicateKind.SameWork or
                DuplicateKind.Probable) ||
            decision is not ("version" or "edition")) return false;
        if (decision == "version")
        {
            // Grouping changes catalogue identity. A validated pre-operation
            // snapshot is required before the atomic SQL relation is created.
            var backup = await new FuzeBackupService().CreateAsync(
                FuzeBackupKind.PreOperation,
                $"Regroupement de versions : {group.Title}");
            repository.GroupMovieVersions(group, backup.Manifest.Id);
            return true;
        }
        var current = repository.LoadDuplicateDecisions();
        if (!repository.SaveDuplicateDecision(group.Id, group.Signature,
                decision)) return false;
        UiPerformanceTrace.Event(decision == "version"
                ? "DUPLICATE_MARKED_AS_VERSION" : "DUPLICATE_MARKED_AS_EDITION",
            $"group={group.Id} previous={current.GetValueOrDefault(group.Id)?.Decision}");
        return true;
    }

    public bool Reconsider(DuplicateGroup group)
    {
        // A real version relation must be detached via the movie detail.
        // Clearing only the detector's decision would leave a hidden group.
        if (group.Decision != "edition" ||
            !repository.ClearDuplicateDecision(group.Id, group.Signature))
            return false;
        UiPerformanceTrace.Event("DUPLICATE_DECISION_RECONSIDERED",
            $"group={group.Id}");
        return true;
    }

    public Task<string> BuildMergePreviewAsync(DuplicateGroup group,
        CancellationToken cancellationToken = default) =>
        scheduler.Schedule("duplicate.merge-preview:" + group.Id,
            BackgroundWorkPriority.Visible, BackgroundResource.Sql,
            _ => repository.BuildDuplicateMergePreview(group),
            cancellationToken: cancellationToken);

    public Task<string> BuildVersionGroupingPreviewAsync(DuplicateGroup group,
        CancellationToken cancellationToken = default) =>
        scheduler.Schedule("duplicate.version-preview:" + group.Id,
            BackgroundWorkPriority.Visible, BackgroundResource.Sql,
            _ => repository.BuildMovieVersionGroupingPreview(group),
            cancellationToken: cancellationToken);

    internal static Dictionary<string, string> ResolveLibraryNames(
        HealthRepositorySnapshot snapshot, IReadOnlyList<MediaLibraryData> libraries)
    {
        var names = libraries.GroupBy(LibraryIndexStore.GetLibraryKey,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Name,
                StringComparer.OrdinalIgnoreCase);
        var unknown = 0;
        foreach (var key in snapshot.LibraryFiles.Select(item => item.LibraryKey)
                     .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            if (!names.ContainsKey(key))
                names[key] = LocalizationService.FormatKey("Library.Duplicates.Group.UnconfiguredLibrary", ++unknown);
        return names;
    }

    internal static IReadOnlyList<DuplicateGroup> Analyze(
        HealthRepositorySnapshot snapshot,
        IReadOnlyList<MediaLibraryData> libraries,
        IReadOnlyDictionary<string, DuplicateDecision> decisions,
        bool deep, CancellationToken cancellationToken, Action? playbackCheckpoint = null)
    {
        void Checkpoint()
        {
            cancellationToken.ThrowIfCancellationRequested();
            playbackCheckpoint?.Invoke();
        }

        Checkpoint();
        var libraryNames = ResolveLibraryNames(snapshot, libraries);
        var membership = snapshot.LibraryFiles.GroupBy(item => item.Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group
                .Select(item => libraryNames[item.LibraryKey])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var metadata = snapshot.Metadata.GroupBy(item => item.Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        var baseline = snapshot.Baselines.GroupBy(item => item.Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        var baselinesByMediaId = snapshot.Baselines.Where(item =>
                !string.IsNullOrWhiteSpace(item.MediaId))
            .GroupBy(item => item.MediaId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var durations = snapshot.Progress.GroupBy(item => item.Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group
                .Max(item => item.DurationMilliseconds),
                StringComparer.OrdinalIgnoreCase);
        var items = snapshot.Entities.Select(entity =>
        {
            Checkpoint();
            metadata.TryGetValue(entity.Path, out var info);
            baseline.TryGetValue(entity.Path, out var old);
            var fileExists = File.Exists(entity.Path);
            var exists = fileExists || Directory.Exists(entity.Path);
            long size = old?.FileLength ?? -1;
            if (fileExists)
            {
                try { size = new FileInfo(entity.Path).Length; }
                catch (Exception error) when (error is IOException or
                                              UnauthorizedAccessException)
                { /* The persisted baseline remains a diagnostic hint. */ }
            }
            return new DuplicateMediaItem(entity.MediaId, entity.Path,
                string.IsNullOrWhiteSpace(info?.Title)
                    ? Path.GetFileNameWithoutExtension(entity.Path)
                    : info.Title,
                info?.ReleaseYear ?? string.Empty, info?.TmdbId ?? 0,
                info?.MediaType ?? string.Empty, size, exists,
                membership.GetValueOrDefault(entity.Path) ?? [],
                durations.GetValueOrDefault(entity.Path),
                ExtractEditionHint(entity.Path));
        }).ToArray();
        var byPath = items.ToDictionary(item => item.Path,
            StringComparer.OrdinalIgnoreCase);
        DuplicateMediaItem FromBaseline(HealthBaseline source)
        {
            if (byPath.TryGetValue(source.Path, out var existing))
                return existing with { MediaId = source.MediaId };
            metadata.TryGetValue(source.Path, out var info);
            return new DuplicateMediaItem(source.MediaId, source.Path,
                string.IsNullOrWhiteSpace(info?.Title)
                    ? Path.GetFileNameWithoutExtension(source.Path)
                    : info.Title,
                info?.ReleaseYear ?? string.Empty, info?.TmdbId ?? 0,
                info?.MediaType ?? string.Empty, source.FileLength,
                File.Exists(source.Path) || Directory.Exists(source.Path),
                membership.GetValueOrDefault(source.Path) ?? [],
                durations.GetValueOrDefault(source.Path),
                ExtractEditionHint(source.Path));
        }
        var groups = new List<DuplicateGroup>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(DuplicateKind kind, DuplicateConfidence confidence,
            string title, string evidence, string recommendation,
            IEnumerable<DuplicateMediaItem> members)
        {
            Checkpoint();
            var subset = members.DistinctBy(item => kind ==
                    DuplicateKind.IdentityConflict
                    ? item.MediaId + "|" + item.Path : item.Path,
                StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (subset.Length == 0) return;
            var key = Fingerprint(kind + "|" + string.Join('|', subset.Select(
                item => item.MediaId + "|" + item.Path.ToUpperInvariant())));
            if (!seen.Add(key)) return;
            var signature = Fingerprint(string.Join('|', subset.Select(item =>
                $"{item.MediaId}|{item.Path.ToUpperInvariant()}|{item.Size}|{item.TmdbId}|{item.Exists}")));
            var decision = decisions.TryGetValue(key, out var saved) &&
                           saved.Signature == signature ? saved.Decision : "";
            var group = new DuplicateGroup(key, signature, kind,
                confidence, title, evidence, recommendation, subset, decision);
            groups.Add(group);
            UiPerformanceTrace.Event("DUPLICATE_GROUP_FOUND",
                $"id={key} kind={kind} count={subset.Length}");
            UiPerformanceTrace.Event("DUPLICATE_CONFIDENCE",
                $"id={key} confidence={confidence}");
        }

        foreach (var overlap in membership.Where(pair => pair.Value.Length > 1))
            if (byPath.TryGetValue(overlap.Key, out var item))
                Add(DuplicateKind.LibraryOverlap, DuplicateConfidence.Certain,
                    LocalizationService.GetKey("Library.Duplicates.Group.Overlap.Title"),
                    LocalizationService.FormatKey("Library.Duplicates.Group.Overlap.Evidence", string.Join(", ", overlap.Value)),
                    LocalizationService.GetKey("Library.Duplicates.Group.Overlap.Recommendation"),
                    [item]);

        foreach (var duplicateId in baselinesByMediaId.Values)
        {
            Checkpoint();
            var active = duplicateId.Where(item => File.Exists(item.Path) ||
                    Directory.Exists(item.Path))
                .Select(FromBaseline)
                .DistinctBy(item => item.Path,
                    StringComparer.OrdinalIgnoreCase).ToArray();
            if (active.Length > 1)
                Add(DuplicateKind.IdentityConflict,
                    DuplicateConfidence.Certain,
                    LocalizationService.GetKey("Library.Duplicates.Group.ActiveMediaId.Title"),
                    LocalizationService.GetKey("Library.Duplicates.Group.ActiveMediaId.Evidence"),
                    LocalizationService.GetKey("Library.Duplicates.Group.ActiveMediaId.Recommendation"),
                    active);
            var tmdbIds = duplicateId.Select(item =>
                    metadata.GetValueOrDefault(item.Path)?.TmdbId ?? 0)
                .Where(id => id > 0).Distinct().ToArray();
            if (tmdbIds.Length > 1)
                Add(DuplicateKind.AssociationConflict,
                    DuplicateConfidence.Certain,
                    LocalizationService.GetKey("Library.Duplicates.Group.TmdbConflict.Title"),
                    LocalizationService.FormatKey("Library.Duplicates.Group.TmdbConflict.Evidence", string.Join(", ", tmdbIds)),
                    LocalizationService.GetKey("Library.Duplicates.Group.TmdbConflict.Recommendation"),
                    duplicateId.Select(FromBaseline));
        }
        foreach (var samePath in snapshot.Baselines.GroupBy(item => item.Path,
                     StringComparer.OrdinalIgnoreCase))
            if (samePath.Select(item => item.MediaId).Where(id => id != "")
                    .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                Add(DuplicateKind.IdentityConflict,
                    DuplicateConfidence.Certain,
                    LocalizationService.GetKey("Library.Duplicates.Group.HistoricalMediaId.Title"),
                    LocalizationService.GetKey("Library.Duplicates.Group.HistoricalMediaId.Evidence"),
                    LocalizationService.GetKey("Library.Duplicates.Group.HistoricalMediaId.Recommendation"),
                    samePath.Select(FromBaseline));

        foreach (var old in items.Where(item => !item.Exists))
        {
            Checkpoint();
            var replacement = (baselinesByMediaId.GetValueOrDefault(
                    old.MediaId) ?? []).Where(item =>
                !item.Path.Equals(old.Path,
                    StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(item.Path) || Directory.Exists(item.Path)))
                .Select(FromBaseline)
                .ToArray();
            if (replacement.Length == 1)
                Add(DuplicateKind.Ghost, DuplicateConfidence.VeryLikely,
                    LocalizationService.GetKey("Library.Duplicates.Group.Moved.Title"),
                    LocalizationService.GetKey("Library.Duplicates.Group.Moved.Evidence"),
                    LocalizationService.GetKey("Library.Duplicates.Group.Moved.Recommendation"),
                    [old, replacement[0]]);
        }

        var live = items.Where(item =>
        {
            Checkpoint();
            return File.Exists(item.Path);
        }).ToArray();
        foreach (var sameWork in live.Where(item => item.TmdbId > 0 &&
                     item.MediaType.Equals("movie",
                         StringComparison.OrdinalIgnoreCase))
                     .GroupBy(item => item.TmdbId).Where(group =>
                         group.Select(item => item.Path).Distinct(
                             StringComparer.OrdinalIgnoreCase).Count() > 1))
            Add(DuplicateKind.SameWork, DuplicateConfidence.Certain,
                LocalizationService.FormatKey("Library.Duplicates.Group.SameWork.Title", sameWork.First().Title),
                LocalizationService.FormatKey("Library.Duplicates.Group.SameWork.Evidence", sameWork.Key),
                LocalizationService.GetKey("Library.Duplicates.Group.SameWork.Recommendation"),
                sameWork);

        foreach (var probable in live.Where(item => item.TmdbId == 0)
                     .GroupBy(item => NormalizeTitle(item.Title) + "|" +
                         item.Year).Where(group => group.Key.Length > 1 &&
                         group.Count() > 1))
        {
            var closeSizes = probable.All(item => item.Size > 0) &&
                probable.Max(item => item.Size) <=
                probable.Min(item => item.Size) * 1.05;
            var closeDurations = probable.All(item =>
                    item.DurationMilliseconds > 0) &&
                probable.Max(item => item.DurationMilliseconds) <=
                probable.Min(item => item.DurationMilliseconds) * 1.02;
            Add(DuplicateKind.Probable, closeSizes && closeDurations
                    ? DuplicateConfidence.VeryLikely :
                    DuplicateConfidence.Possible,
                LocalizationService.FormatKey("Library.Duplicates.Group.Probable.Title", probable.First().Title),
                LocalizationService.FormatKey("Library.Duplicates.Group.Probable.Evidence",
                    closeSizes ? LocalizationService.GetKey("Library.Duplicates.Group.Probable.SimilarSizes")
                        : LocalizationService.GetKey("Library.Duplicates.Group.Probable.OtherSizes"),
                    closeDurations ? LocalizationService.GetKey("Library.Duplicates.Group.Probable.SimilarDurations")
                        : LocalizationService.GetKey("Library.Duplicates.Group.Probable.OtherDurations")),
                LocalizationService.GetKey("Library.Duplicates.Group.Probable.Recommendation"),
                probable);
        }

        if (deep)
        {
            // Expensive hashes are restricted to already suspicious groups.
            var suspicious = groups.Where(group => group.Kind is
                    DuplicateKind.SameWork or DuplicateKind.Probable)
                .SelectMany(group => group.Items).Where(item =>
                    item.Exists && item.Size > 0);
            var matchingNames = live.Where(item => item.Size > 0)
                .GroupBy(item => item.Size).Where(group => group.Count() > 1)
                .SelectMany(group => group.GroupBy(item => NormalizeTitle(
                        Path.GetFileNameWithoutExtension(item.Path)))
                    .Where(named => named.Key.Length > 0 &&
                                    named.Count() > 1)
                    .SelectMany(named => named));
            var candidates = suspicious.Concat(matchingNames)
                .DistinctBy(item => item.Path,
                    StringComparer.OrdinalIgnoreCase)
                .GroupBy(item => item.Size).Where(group => group.Count() > 1);
            foreach (var sameSize in candidates)
            {
                var hashes = new Dictionary<string, List<DuplicateMediaItem>>(
                    StringComparer.Ordinal);
                foreach (var item in sameSize)
                {
                    Checkpoint();
                    var hash = HashStableFile(item.Path, cancellationToken);
                    if (hash is null) continue;
                    if (!hashes.TryGetValue(hash, out var members))
                        hashes[hash] = members = [];
                    members.Add(item);
                }
                foreach (var exact in hashes.Values.Where(value => value.Count > 1))
                    Add(DuplicateKind.PhysicalExact,
                        DuplicateConfidence.Certain,
                        LocalizationService.GetKey("Library.Duplicates.Group.Identical.Title"),
                        LocalizationService.GetKey("Library.Duplicates.Group.Identical.Evidence"),
                        LocalizationService.GetKey("Library.Duplicates.Group.Identical.Recommendation"),
                        exact);
            }
        }
        return groups.OrderBy(group => group.IsMarked)
            .ThenBy(group => group.Kind).ThenBy(group => group.Title,
                StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static string NormalizeTitle(string title) =>
        Regex.Replace(title.ToLowerInvariant(),
            @"\b(?:2160p|1080p|720p|4k|remux|bluray|bdrip|webrip|director.?s cut|extended)\b|[^\p{L}\p{N}]+",
            " ").Trim();

    internal static string ExtractEditionHint(string path) =>
        string.Join(", ", Regex.Matches(Path.GetFileNameWithoutExtension(path).Replace('.', ' ').Replace('_', ' '),
                @"(?i)\b(?:2160p|1080p|720p|4k|remux|bluray|director.?s cut|extended cut|extended|final cut|theatrical cut|theatrical|alternate cut|alternative cut|alternate ending|alternative ending|version alternative|version cinéma|version longue)\b")
            .Select(match => match.Value).Distinct(
                StringComparer.OrdinalIgnoreCase));

    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string? HashStableFile(string path,
        CancellationToken cancellationToken)
    {
        try
        {
            var before = new FileInfo(path);
            var length = before.Length;
            var modified = before.LastWriteTimeUtc;
            using var stream = new FileStream(path, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite, 4 * 1024 * 1024,
                FileOptions.SequentialScan);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[4 * 1024 * 1024];
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                digest.AppendData(buffer, 0, count);
            }
            var after = new FileInfo(path);
            return length == after.Length && modified == after.LastWriteTimeUtc
                ? Convert.ToHexString(digest.GetHashAndReset()) : null;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("DUPLICATE_HASH_FAILED",
                $"path={path} error={error.Message}");
            return null;
        }
    }
}
