using System.Collections.Concurrent;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private const string SeriesCountRule = "series-official-count-mismatch";
    private readonly ConcurrentDictionary<int, FuzeHealthIssue[]> _seriesCountCorrections = new();

    private FuzeHealthScanResult? WithSeriesCountCorrections(FuzeHealthScanResult? scan)
    {
        if (_seriesCountCorrections.IsEmpty) return scan;
        scan ??= new(RuleVersion, DateTime.UtcNow, false, 0, [], PresentationVersion);
        var corrections = _seriesCountCorrections.ToArray();
        var ids = corrections.Select(pair => pair.Key.ToString()).ToHashSet(StringComparer.Ordinal);
        return scan with { Issues = scan.Issues.Where(issue => issue.Rule != SeriesCountRule || !ids.Contains(issue.EntityId))
            .Concat(corrections.SelectMany(pair => pair.Value)).ToArray() };
    }

    internal async Task UpdateSeriesCountDiagnosticAsync(SeriesOfficialCountSummary summary, string path, string title,
        IReadOnlyList<MediaLibraryData> libraries, BackgroundWorkPriority priority)
    {
        if (Volatile.Read(ref _analysisStopping) != 0) return;
        if (summary.ObservedUtc == default) return; // No new source proof: do not resolve a known contradiction.
        var token = _completenessCancellation.Token;
        var names = libraries.Where(library => WithinLibrary(path, library) &&
            (LibraryMediaTypePolicy.ContentKinds(library.Type) & LibraryContentKinds.Series) != 0)
            .Select(library => library.Name).Distinct().ToArray();
        var actionable = summary.SourceMismatch && names.Length > 0;
        var mediaId = actionable ? await scheduler.Schedule("health.series-count-identity",
            priority, BackgroundResource.Sql, _ => repository.FindMediaId(path) ?? "",
            cancellationToken: token) : "";
        FuzeHealthIssue[] issues = actionable
            ? [new(LocalDataValidationStore.Hash(SeriesCountRule + "|" + summary.SeriesId), SeriesCountRule,
                FuzeHealthCategory.Metadata, FuzeHealthSeverity.Warning,
                "Métadonnées série incohérentes", "Les compteurs TMDB et la structure détaillée ne concordent pas. " +
                "Synchronisez cette série depuis sa fiche pour vérifier la structure complète.",
                EntityId: summary.SeriesId.ToString(), Path: path, EntityLabel: title,
                ProblemType: "Total officiel d’épisodes contradictoire", ReferenceMediaId: mediaId,
                TechnicalDetails: summary.Details, LibraryNames: names, VerifiedUtc: summary.ObservedUtc,
                CheckStage: "Structure officielle TMDB", CheckUnit: "Synchroniser la série", CacheState: summary.Source)] : [];
        await scheduler.Schedule("health.series-count-result", priority, BackgroundResource.Disk, _ =>
        {
            lock (_resultGate)
            {
                var current = LoadLastScanLocked();
                var previous = current?.Issues.FirstOrDefault(issue => issue.Rule == SeriesCountRule && issue.EntityId == summary.SeriesId.ToString());
                if (issues.Length == 0 && previous is null && !_seriesCountCorrections.ContainsKey(summary.SeriesId)) return;
                _seriesCountCorrections[summary.SeriesId] = issues;
                if (previous?.TechnicalDetails == issues.FirstOrDefault()?.TechnicalDetails &&
                    previous?.Path == issues.FirstOrDefault()?.Path &&
                    (previous?.LibraryNames ?? []).SequenceEqual(names)) return;
                current ??= new(RuleVersion, DateTime.UtcNow, false, 0, [], PresentationVersion);
                StoreResultLocked(WithSeriesCountCorrections(current)!, persist: true);
            }
        }, cancellationToken: token);
        NotifyHealthCorrection();
    }
}
