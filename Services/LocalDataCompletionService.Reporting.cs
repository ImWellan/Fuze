using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

internal sealed partial class LocalDataCompletionService
{
    private static (string Id, string Path, int Resolved, int Unavailable) SaveCompletionReport(Checkpoint data,
        LocalDataValidationView? initial, LocalDataValidationView final)
    {
        var id = "LOCALDATA-" + DateTime.UtcNow.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        static string Key(LocalDataIncompleteUnit unit, LocalAvailabilityItem cause) =>
            unit.Key + "|" + (cause.Target?.Key ?? cause.Name);
        var beforeKeys = (initial?.IncompleteUnits ?? []).SelectMany(unit => unit.Causes.Select(cause => Key(unit, cause))).ToHashSet();
        var afterKeys = (final.IncompleteUnits ?? []).SelectMany(unit => unit.Causes.Select(cause => Key(unit, cause))).ToHashSet();
        var resolved = beforeKeys.Except(afterKeys).Count();
        var unavailable = data.Details.Values.Count(value => value.StartsWith("Non disponible à la source", StringComparison.Ordinal));
        var problems = (final.IncompleteUnits ?? []).SelectMany(unit => unit.Causes.Select(cause =>
        {
            var classification = LocalDataProblemClassifier.Classify(cause);
            return new
            {
                Id = LocalDataValidationStore.Hash(final.LibraryKey + "|" + (cause.Target?.Key ?? unit.Key + "|" + cause.Name)),
                Unit = unit.Key,
                UnitState = unit.State.ToString(),
                LibraryId = final.LibraryKey,
                Library = final.LibraryName,
                Media = cause.Target is { PersonId: 0, SeasonNumber: null } target
                    ? unit.Media.Where(member => member.MediaId == target.Identity || member.Path.Equals(target.MediaPath, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : unit.Media,
                Field = cause.Target?.Field ?? cause.Name,
                State = cause.SynchronizationState?.ToString(),
                Category = FuzeHealthIssue.LabelForCategory(classification.Category),
                Subtype = classification.Type,
                Severity = classification.Severity.ToString(),
                classification.Source,
                classification.Cause,
                classification.Action,
                cause.ResourcePath,
                FileState = cause.FileState.ToString(),
                cause.SourceVerifiedAvailable,
                cause.RequiredAtSource
            };
        })).GroupBy(problem => problem.Id).Select(group => group.First() with
        {
            Media = group.SelectMany(problem => problem.Media).DistinctBy(member =>
                member.MediaId.Length > 0 ? member.MediaId : member.Path).ToArray()
        }).ToArray();
        var directory = System.IO.Path.Combine(StorageRootService.MetadataRoot, "local-data-reports");
        var destination = System.IO.Path.Combine(directory, data.Id + ".json");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new
                {
                    DiagnosticId = id,
                    CreatedUtc = DateTime.UtcNow,
                    JobId = data.Id,
                    LibraryId = final.LibraryKey,
                    Library = final.LibraryName,
                    Before = initial?.Summary,
                    After = final.Summary,
                    ResolvedCauses = resolved,
                    UnavailableAtSource = unavailable,
                    AttemptsFailed = data.Outcomes.Count(pair => pair.Value.Length > 0),
                    Checkpoint = final,
                    Problems = problems,
                    GroupedCauses = problems.GroupBy(problem => problem.Category + " — " + problem.Subtype)
                        .Select(group => new { Cause = group.Key, Count = group.Count() }).ToArray(),
                    Outcomes = data.Details
                }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                stream.Flush(true);
            }
            File.Move(temporary, destination, true);
            BackgroundSchedulerTrace.Event("LOCAL_DATA_COMPLETION_DIAGNOSTIC",
                $"id={id} path={destination} library={final.LibraryKey} incomplete={final.Summary.Incomplete} problems={problems.Length} resolved={resolved}");
            return (id, destination, resolved, unavailable);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            BackgroundSchedulerTrace.Event("LOCAL_DATA_COMPLETION_DIAGNOSTIC_FAILED", $"id={id} {error}");
            return (id, "", resolved, unavailable);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { BackgroundSchedulerTrace.Event("LOCAL_DATA_REPORT_TEMP_FAILED", error.ToString()); }
        }
    }
}
