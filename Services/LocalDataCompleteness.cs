using System.IO;

namespace FusePlayer.Services;

/// <summary>The count and its explanations are one immutable checkpoint.
/// Source-unavailable fields already satisfy DataItem.Ready: never turn them
/// into a failed download, nor invent source evidence from a missing file.</summary>
internal static class LocalDataCompleteness
{
    internal static LocalAvailabilityItem[] Causes(LocalAvailabilityResult result) =>
        (result.BlockingItems ?? result.Items).Where(item => !item.Ready).ToArray();

    internal static LocalDataCompletenessState State(LocalAvailabilityResult result) =>
        result.IsComplete ? LocalDataCompletenessState.Complete :
        result.State == LocalAvailabilityState.Error ? LocalDataCompletenessState.TemporaryError :
        Causes(result).Any(item => item.SynchronizationState is SynchronizationDataState.Unknown or
            SynchronizationDataState.Synchronizing || item.Target is null)
            ? LocalDataCompletenessState.NeedsRecheck : LocalDataCompletenessState.IncompleteActionable;

    internal static LocalDataIncompleteUnit Describe(LocalDataValidationEntry entry)
    {
        var causes = Causes(entry.Result);
        if (causes.Length == 0)
        {
            // An old/invalid cache can lack leaf causes. This is a validation
            // problem, not evidence that any particular artwork is absent.
            BackgroundSchedulerTrace.Event("CompletenessDiagnosticMismatch",
                $"unit={entry.Key} paths={string.Join('|', entry.Paths)} state={entry.Result.State} fields=none diagnostics=0 reason=missing-leaf-evidence");
            causes = [new("État de données locales incohérent", false,
                "Le résultat précédent ne contient pas de cause vérifiable. Relancer la vérification locale.\n" +
                $"État de complétion : {entry.Result.State}; cache : {entry.Status}; version : {entry.Version}; signature DB/métadonnées : {entry.Signature}\n" +
                "Champs vérifiés : " + string.Join("; ", entry.Result.Items.Select(item => item.Name + "=" + item.StatusLabel)) +
                "\nFichiers observés (taille à la vérification) : " + string.Join("; ", entry.Artifacts.Select(item => item.Path + "=" + item.Length)) +
                "\nContexte : " + entry.Result.Explanation,
                SynchronizationDataState.Unknown, FailureKind: FusePlayer.Models.SourceFailureKind.InternalConsistency)];
        }
        return new(entry.Key, causes.Any(cause => cause.Target is null && cause.FailureKind == FusePlayer.Models.SourceFailureKind.InternalConsistency)
                ? LocalDataCompletenessState.NeedsRecheck : State(entry.Result), entry.Media ?? entry.Paths.Select(path =>
            new LocalDataMedia("", path, Path.GetFileNameWithoutExtension(path), "")).ToArray(),
            causes, entry.Result.Explanation, entry.CheckedUtc);
    }

    internal static LocalDataValidationView Snapshot(string libraryKey, string language, string libraryName,
        IReadOnlyCollection<LocalDataValidationEntry> entries, string folderStamp)
    {
        var incomplete = entries.Where(entry => !entry.Result.IsComplete).Select(Describe).ToArray();
        var summary = new LibraryAvailabilitySummary(entries.Count - incomplete.Length, entries.Count,
            entries.Count(entry => entry.Result.State == LocalAvailabilityState.Error),
            entries.Count(entry => entry.Result.State == LocalAvailabilityState.Stale), incomplete.Length);
        return new(libraryKey, language, summary, DateTime.UtcNow, ArtifactDirectoryStamp: folderStamp,
            IncompleteUnits: incomplete, LibraryName: libraryName,
            MediaPreviews: entries.Select(entry => new LocalDataMediaPreview(entry.Key, entry.Paths,
                entry.Result.State, entry.Result.Explanation, entry.CheckedUtc)).ToArray());
    }

    // Publish one verified unit against the last valid aggregate, even when an
    // unrelated entry has disappeared or its membership awaits reconciliation.
    // Unexamined units retain their last facts; no guessed complete/incomplete
    // state is manufactured and their directory freshness is not advanced.
    internal static LocalDataValidationView UpdateKnownUnit(LocalDataValidationView previous,
        LocalDataValidationEntry entry)
    {
        var paths = entry.Paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousPreviews = previous.MediaPreviews ?? throw new ArgumentException("A verified preview index is required.", nameof(previous));
        var replaced = previousPreviews.Where(unit => unit.Key == entry.Key || unit.Paths.Any(paths.Contains))
            .Select(unit => unit.Key).ToHashSet(StringComparer.Ordinal);
        var previews = previousPreviews.Where(unit => !replaced.Contains(unit.Key))
            .Append(new(entry.Key, entry.Paths, entry.Result.State, entry.Result.Explanation, entry.CheckedUtc)).ToArray();
        var incomplete = (previous.IncompleteUnits ?? []).Where(unit => !replaced.Contains(unit.Key)).ToList();
        if (!entry.Result.IsComplete) incomplete.Add(Describe(entry));
        var complete = previews.Count(unit => unit.State == LocalAvailabilityState.Complete);
        return previous with
        {
            Summary = new(complete, previews.Length, previews.Count(unit => unit.State == LocalAvailabilityState.Error),
                previews.Count(unit => unit.State == LocalAvailabilityState.Stale), previews.Length - complete),
            CheckedUtc = DateTime.UtcNow,
            MediaPreviews = previews,
            IncompleteUnits = incomplete.ToArray(),
            LastError = null
        };
    }
}
