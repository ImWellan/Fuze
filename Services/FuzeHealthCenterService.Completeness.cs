using System.Collections.Concurrent;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private const string CompletenessRule = "local-data-completeness";
    private IReadOnlyDictionary<string, (string Name, string Language)> _completenessLibraries =
        new Dictionary<string, (string, string)>();
    private readonly ConcurrentDictionary<string, (LocalDataValidationView View, FuzeHealthIssue[] Issues)> _completenessProjection = new();
    private readonly LocalDataCompletionService _completenessRepair =
        new(metadataService, LocalAvailabilityService.Shared, scheduler);
    private readonly CancellationTokenSource _completenessCancellation = new();

    internal void SetCompletenessLibraries(IReadOnlyList<MediaLibraryData> libraries)
    {
        LocalAvailabilityService.Shared.SetValidationLibraries(libraries);
        Volatile.Write(ref _completenessLibraries, libraries.GroupBy(LibraryIndexStore.GetLibraryKey)
            .ToDictionary(group => group.Key, group => (group.First().Name,
                TmdbPersonStore.NormalizeLanguage(TmdbMetadataService.ResolveLanguage(group.First().Language)))));
    }

    // Presentation of the SAME checkpoint used by the counter. Never save these
    // live findings into the independent deep-scan cache or resolution ledger.
    private FuzeHealthScanResult? WithLocalCompleteness(FuzeHealthScanResult? scan)
    {
        var libraries = Volatile.Read(ref _completenessLibraries);
        var issues = new List<FuzeHealthIssue>();
        foreach (var view in LocalAvailabilityService.Shared.ValidationViews)
        {
            if (!libraries.TryGetValue(view.LibraryKey, out var library) || library.Language != view.Language) continue;
            var key = view.LibraryKey + "|" + view.Language;
            if (!_completenessProjection.TryGetValue(key, out var cached) ||
                !ReferenceEquals(cached.View, view) || cached.Issues.Any(i => i.LibraryNames?.Contains(library.Name) != true))
            {
                cached = (view, ProjectCompleteness(view, library.Name));
                _completenessProjection[key] = cached;
            }
            issues.AddRange(cached.Issues);
            if (!string.IsNullOrWhiteSpace(view.LastError))
                issues.Add(new(LocalDataValidationStore.Hash("local-validation-error|" + view.LibraryKey),
                    CompletenessRule, FuzeHealthCategory.InternalConsistency, FuzeHealthSeverity.Warning,
                    "Erreur de vérification des données locales", view.LastError,
                    EntityLabel: library.Name, LibraryNames: [library.Name], LocalDataLibraryKey: view.LibraryKey,
                    VerifiedUtc: view.CheckedUtc, TechnicalDetails: $"Library ID : {view.LibraryKey}\nDernier checkpoint conservé : {view.Summary}\nErreur DB/cache : {view.LastError}"));
        }
        if (scan is null && issues.Count == 0) return null;
        scan ??= new(RuleVersion, DateTime.UtcNow, false, 0, [], PresentationVersion);
        return scan with { Issues = scan.Issues.Where(issue => issue.Rule != CompletenessRule).Concat(issues).ToArray() };
    }

    private static FuzeHealthIssue[] ProjectCompleteness(LocalDataValidationView view, string libraryName)
    {
        if (view.IncompleteUnits is null)
        {
            if (view.Summary.Incomplete == 0) return [];
            // Legacy summaries had no membership/cause manifest. Preserve the
            // counter, explain that it is awaiting migration, never invent media.
            return [new(LocalDataValidationStore.Hash("legacy-completeness|" + view.LibraryKey + "|" + view.Language),
                CompletenessRule, FuzeHealthCategory.InternalConsistency, FuzeHealthSeverity.Information,
                "État de données locales incohérent — ancien résultat à revérifier",
                $"{view.Summary.Complete} / {view.Summary.Total} : ce résultat ancien ne conservait pas ses causes. " +
                "La revérification incrémentale identifie les éléments concernés ; Synchroniser permet de la reprendre.",
                EntityLabel: libraryName, LibraryNames: [libraryName], CacheState: "À revérifier",
                VerifiedUtc: view.CheckedUtc, LocalDataLibraryKey: view.LibraryKey)];
        }
        var units = view.IncompleteUnits.Select(unit => unit.Causes.Length > 0 ? unit : unit with
        {
            Causes = [new("État de données locales incohérent", false,
                "L’unité est comptée incomplète mais son checkpoint ne possède aucune cause. " +
                $"État={unit.State}; Media IDs={string.Join(',', unit.Media.Select(member => member.MediaId))}",
                SynchronizationDataState.Unknown, FailureKind: SourceFailureKind.InternalConsistency)]
        }).ToArray();
        var issues = units.SelectMany(unit => unit.Causes.Select(cause => (Unit: unit, Cause: cause)))
            .GroupBy(pair => pair.Cause.Target?.Key ?? pair.Unit.Key + "|" + pair.Cause.Name)
            .Select(group =>
            {
                var first = group.First();
                var target = first.Cause.Target;
                var members = group.SelectMany(pair => pair.Cause.Target is { PersonId: 0, SeasonNumber: null } mediaTarget
                        ? pair.Unit.Media.Where(member => member.MediaId == mediaTarget.Identity ||
                            member.Path.Equals(mediaTarget.MediaPath, StringComparison.OrdinalIgnoreCase))
                        : pair.Cause.Target?.SeasonNumber is { } seasonNumber
                            ? pair.Unit.Media.Where(member => member.SeasonNumber == seasonNumber || member.SeasonNumber is null)
                            : pair.Unit.Media).DistinctBy(member => member.MediaId.Length > 0
                    ? member.MediaId : member.Path).ToArray();
                var owner = members.FirstOrDefault(member => member.Path.Equals(target?.MediaPath, StringComparison.OrdinalIgnoreCase))
                    ?? members.FirstOrDefault();
                var ids = members.Select(member => member.MediaId).Where(id => id.Length > 0).Distinct().ToArray();
                var classification = LocalDataProblemClassifier.Classify(first.Cause);
                var details = group.Select(pair => pair.Cause.Name + " : " + pair.Cause.StatusLabel + " — " +
                    LocalDataProblemClassifier.Classify(pair.Cause).Cause).Distinct().ToArray();
                var failure = group.Any(pair => pair.Unit.State == LocalDataCompletenessState.TemporaryError);
                var unknown = group.Any(pair => pair.Unit.State == LocalDataCompletenessState.NeedsRecheck);
                return new FuzeHealthIssue(LocalDataValidationStore.Hash(CompletenessRule + "|" + view.LibraryKey + "|" + view.Language + "|" + group.Key),
                    CompletenessRule, classification.Category,
                    group.Min(pair => LocalDataProblemClassifier.Classify(pair.Cause).Severity),
                    first.Cause.Name, string.Join("\n", details),
                    EntityId: target?.PersonId > 0 ? target.PersonId.ToString() : owner?.MediaId ?? "",
                    Path: owner?.Path ?? "", EntityLabel: owner?.Title ?? libraryName,
                    ReferenceMediaId: owner?.MediaId ?? "", LibraryNames: [libraryName],
                    ProblemType: classification.Type, CheckStage: classification.Source, CheckUnit: classification.Action,
                    Association: string.Join("\n", members.Select(member => member.Title + " — " + member.Path)),
                    PersonId: target?.PersonId > 0 ? target.PersonId : null,
                    CacheState: first.Cause.IsUnavailableAtSource ? "UnavailableAtSource — obligatoire" :
                        failure ? first.Cause.StatusLabel : unknown ? "À revérifier" : "Incomplet — action requise",
                    MissingData: group.Select(pair => pair.Cause.Name).Distinct().ToArray(),
                    PersonLanguage: view.Language, VerifiedUtc: group.Max(pair => pair.Unit.CheckedUtc),
                    RelatedMediaIds: ids, SourceVerifiedAvailable: first.Cause.SourceVerifiedAvailable,
                    TechnicalDetails: $"Library ID : {view.LibraryKey}\nLangue : {view.Language}\n" +
                        "Media IDs : " + string.Join(", ", ids) + "\nTypes : " + string.Join(", ", members.Select(m => m.MediaType).Distinct()) +
                        "\nUnités : " + string.Join(", ", group.Select(pair => pair.Unit.Key).Distinct()) +
                        "\nChamp : " + (target?.Field ?? first.Cause.Name) +
                        $"\nCatégorie : {FuzeHealthIssue.LabelForCategory(classification.Category)}\nSous-type : {classification.Type}" +
                        $"\nSource : {classification.Source}\nAction : {classification.Action}\nÉtat : {first.Cause.SynchronizationState}" +
                        $"\nCause technique : {classification.Cause}\nFichier : {first.Cause.ResourcePath}\nValidation fichier : {first.Cause.FileState}" +
                        $"\nRequis à la source : {first.Cause.RequiredAtSource}\nVérification : {view.CheckedUtc:O}",
                    LocalDataTargets: group.Select(pair => pair.Cause.Target).OfType<LocalAvailabilityTarget>().DistinctBy(t => t.Key).ToArray(),
                    LocalDataLibraryKey: view.LibraryKey);
            }).ToArray();
        if (units.Length != view.Summary.Incomplete)
            issues = [.. issues, new(LocalDataValidationStore.Hash("completeness-count-mismatch|" + view.LibraryKey),
                CompletenessRule, FuzeHealthCategory.InternalConsistency, FuzeHealthSeverity.Warning,
                "Compteur de données locales incohérent",
                $"Le compteur indique {view.Summary.Incomplete} unité(s) incomplète(s), mais le manifeste en décrit {units.Length}. Revérifier la médiathèque.",
                LibraryNames: [libraryName], EntityLabel: libraryName, LocalDataLibraryKey: view.LibraryKey,
                TechnicalDetails: $"Library ID : {view.LibraryKey}\nSummary : {view.Summary}\nUnités : {string.Join(',', units.Select(unit => unit.Key))}")];
        var projectedIds = issues.Select(issue => issue.Id).ToHashSet();
        var unexplained = units.Where(unit => unit.Media.Length == 0 || !unit.Causes.Any(cause =>
            projectedIds.Contains(LocalDataValidationStore.Hash(CompletenessRule + "|" + view.LibraryKey + "|" +
                view.Language + "|" + (cause.Target?.Key ?? unit.Key + "|" + cause.Name))))).ToArray();
        if (units.Length != view.Summary.Incomplete || unexplained.Length > 0)
            BackgroundSchedulerTrace.Event("CompletenessDiagnosticMismatch",
                $"library={view.LibraryKey} incomplete={view.Summary.Incomplete} units={units.Length} diagnostics={issues.Length} unexplained={unexplained.Length} reason=checkpoint-membership " +
                string.Join(";", unexplained.Select(unit => $"unit={unit.Key} media_ids={string.Join(',', unit.Media.Select(m => m.MediaId))} " +
                    $"state={unit.State} fields={string.Join(',', unit.Causes.Select(c => c.Name))}")));
        BackgroundSchedulerTrace.Event("LOCAL_DATA_HEALTH_SELF_CHECK",
            $"library={view.LibraryKey} incomplete={view.Summary.Incomplete} explained={units.Length - unexplained.Length} diagnostics={issues.Length}");
        return issues;
    }

    internal async Task SynchronizeSelectionAsync(IReadOnlyList<FuzeHealthIssue> issues,
        IReadOnlyList<MediaLibraryData> libraries, bool wholeView = false)
    {
        if (Volatile.Read(ref _analysisStopping) != 0) return;
        var token = _completenessCancellation.Token;
        SetCompletenessLibraries(libraries);
        var legacy = issues.Where(issue => issue.Rule != CompletenessRule).ToArray();
        if (legacy.Length > 0)
        {
            if (wholeView) SynchronizeAll(legacy, libraries);
            else SynchronizeSelection(legacy, libraries);
        }
        var local = issues.Where(issue => issue.Rule == CompletenessRule).ToArray();
        if (local.Length == 0) return;
        var targets = local.SelectMany(issue => issue.LocalDataTargets ?? []).DistinctBy(t => t.Key).ToArray();
        try
        {
            if (targets.Length > 0)
                await _completenessRepair.SynchronizeAsync(targets, "Données locales — Centre de santé").ConfigureAwait(false);
        }
        finally
        {
            // Even a partial repair must publish its verified result. Recheck
            // only the affected libraries through the shared incremental path.
            foreach (var library in libraries.Where(library => local.Any(issue =>
                issue.LocalDataLibraryKey == LibraryIndexStore.GetLibraryKey(library))))
            {
                if (Volatile.Read(ref _analysisStopping) != 0) break;
                var files = await scheduler.Schedule("health.local-data-index", BackgroundWorkPriority.UserSynchronization,
                    BackgroundResource.Sql, _ => repository.TryLoadLibraryFast(library, out var cached) ? cached : null,
                    cancellationToken: token).ConfigureAwait(false);
                if (files is not null)
                    await LocalAvailabilityService.Shared.EvaluateLibraryAsync(files, library.Language, scheduler,
                        BackgroundWorkPriority.UserSynchronization, token, libraryKey: LibraryIndexStore.GetLibraryKey(library),
                        forceIncomplete: true, libraryName: library.Name).ConfigureAwait(false);
            }
        }
    }
}
