using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class LocalDataCompletionService
{
    private sealed class AssociationSupersededException(string message) : OperationCanceledException(message);

    private static string AssociationStamp(TmdbMediaMetadata record) =>
        $"{record.MediaType}:{record.TmdbId}:{record.SeriesTmdbId}:{record.SeasonNumber}:{record.EpisodeNumber}";

    // Called only after the worker's association was read back successfully.
    // The caller never awaits this over a UI Busy state or scheduler CPU lease.
    internal Task<Result> CompleteAssociationAsync(string libraryKey, string libraryName, string? language,
        IReadOnlyCollection<string> libraryFiles, IReadOnlyCollection<TmdbMediaMetadata> persisted,
        CancellationToken cancellationToken)
    {
        var expected = persisted.Select(item => item.CreateSynchronizationSnapshot()).ToArray();
        if (expected.Length == 0)
            return Task.FromResult(new Result(0, null, "Aucun média associé à compléter."));
        var files = libraryFiles.Concat(expected.Select(item => item.FilePath)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Task.Run(async () =>
        {
            var roots = await scheduler.Schedule("local-data.association-identities", BackgroundWorkPriority.UserSynchronization,
                BackgroundResource.Sql, _ =>
                {
                    var ids = MediaRepository.Shared.FindMediaIds(expected.Select(item => item.FilePath));
                    if (expected.Any(item => !ids.ContainsKey(item.FilePath)))
                        throw new InvalidOperationException("Une association confirmée ne possède pas d’identité média persistée.");
                    return ids;
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var lang = TmdbMetadataService.ResolveLanguage(language);
            var stamps = expected.ToDictionary(item => roots[item.FilePath], AssociationStamp, StringComparer.Ordinal);
            var first = expected[0];
            foreach (var item in expected)
                BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_ROOT",
                    $"library={libraryKey} media_id={roots[item.FilePath]} tmdb_id={item.TmdbId} series_id={item.SeriesTmdbId} " +
                    $"type={item.MediaType} season={item.SeasonNumber} episode={item.EpisodeNumber}");
            var data = new Checkpoint
            {
                Id = Key("association\n" + libraryKey + "\n" + lang + "\n" +
                    string.Join("\n", stamps.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value))),
                Name = "Données locales après association — " + first.DisplayTitle,
                Element = BackgroundTaskElementResolver.Media(roots[first.FilePath], first.DisplayTitle, first.FilePath),
                LibraryKey = libraryKey,
                LibraryName = libraryName,
                Language = lang,
                Files = files,
                MediaIds = new(roots, StringComparer.OrdinalIgnoreCase),
                ExpectedAssociations = stamps,
                Roots = expected.Select(item => new LocalAvailabilityTarget(roots[item.FilePath], "Metadata", lang,
                    MediaPath: item.FilePath)).ToArray()
            };
            BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_QUEUED",
                $"job={data.Id} library={libraryKey} media={stamps.Count} priority=UserSynchronization");
            return await Start(data, cancellationToken).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    private async Task EnsureAssociationMatchesAsync(Checkpoint data, CancellationToken ct, LocalAvailabilityTarget? target = null)
    {
        if (data.ExpectedAssociations.Count == 0 || target?.PersonId > 0) return;
        var ids = target is { SeasonNumber: null } && data.ExpectedAssociations.ContainsKey(target.Identity)
            ? new[] { target.Identity } : data.ExpectedAssociations.Keys.ToArray();
        var staleId = await scheduler.Schedule("local-data.association-guard", BackgroundWorkPriority.UserSynchronization,
            BackgroundResource.Sql, _ =>
            {
                var paths = MediaRepository.Shared.FindPaths(ids);
                var current = MediaRepository.Shared.LoadForFiles(paths.Values);
                foreach (var id in ids)
                    if (!paths.TryGetValue(id, out var path) || !current.TryGetValue(path, out var record) ||
                        AssociationStamp(record) != data.ExpectedAssociations[id])
                        return id;
                return string.Empty;
            }, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
        if (staleId.Length > 0)
        {
            BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_SUPERSEDED", $"job={data.Id} media_id={staleId}");
            throw new AssociationSupersededException("L’association a changé ; son ancienne complétion ciblée est annulée.");
        }
    }

    private async Task RevalidateAssociationAsync(Checkpoint data, CancellationToken ct)
    {
        await EnsureAssociationMatchesAsync(data, ct).ConfigureAwait(false);
        var representatives = await scheduler.Schedule("local-data.association-scope", BackgroundWorkPriority.UserSynchronization,
            BackgroundResource.Sql, _ =>
            {
                var paths = MediaRepository.Shared.FindPaths(data.ExpectedAssociations.Keys);
                return MediaRepository.Shared.LoadForFiles(paths.Values).Values
                    .GroupBy(item => item.SeriesTmdbId is > 0 ? "series:" + item.SeriesTmdbId :
                        item.MediaType == "tv" ? "series:" + item.TmdbId : "file:" + item.FilePath)
                    .Select(group => group.First().FilePath).ToArray();
            }, cancellationToken: ct).ConfigureAwait(false);
        var files = CurrentFiles(data);
        foreach (var path in representatives)
        {
            var evaluation = await availability.EvaluateLibraryAsync(files, data.Language, scheduler,
                BackgroundWorkPriority.UserSynchronization, ct, libraryKey: data.LibraryKey, libraryName: data.LibraryName,
                forcePaths: [path], detailPath: path).ConfigureAwait(false);
            var result = evaluation.MediaResult;
            var reasons = (result?.BlockingItems ?? []).Select(item =>
                $"{item.Target?.Identity}:{item.Target?.Field ?? item.Name}:{item.SynchronizationState}:{item.FailureKind}:{item.Detail}");
            BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_VALIDATED",
                $"job={data.Id} library={data.LibraryKey} path={path} state={result?.State} " +
                $"complete={evaluation.Summary.Complete}/{evaluation.Summary.Total} causes={string.Join(" | ", reasons)}");
        }
    }
}
