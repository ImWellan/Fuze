using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class TmdbMetadataService
{
    private async Task PersistLocalDataFailureAsync(LocalAvailabilityTarget target, TmdbMediaMetadata? original,
        Exception error, CancellationToken ct)
    {
        try
        {
            await BackgroundTaskScheduler.Shared.Schedule("local-data.persist-failure", BackgroundWorkPriority.UserSynchronization,
                BackgroundResource.Sql, _ =>
                {
                    var key = FieldSourceKey(target.Field);
                    SourceDataEvidence Evidence(SourceDataEvidence? previous) => TmdbHttpTransport.Failure(error, previous) with
                    {
                        FailureKind = error is LocalDataRepairVerificationException verification ? verification.Kind :
                            error is Microsoft.Data.Sqlite.SqliteException ? SourceFailureKind.InternalConsistency :
                            error is TmdbNotConfiguredException ? SourceFailureKind.Authentication :
                            error is System.Text.Json.JsonException ? SourceFailureKind.SourceTemporary :
                            TmdbHttpTransport.Failure(error, previous).FailureKind
                    };
                    if (target.PersonId > 0)
                        _repository.SavePersonSourceEvidence(target.PersonId, key, target.Language,
                            Evidence(_repository.LoadPersonSourceEvidence(target.PersonId, key, target.Language)));
                    else if (target.SeasonNumber is { } number)
                    {
                        var season = _repository.LoadSeriesSeasons(target.SeriesId, target.Language).FirstOrDefault(item => item.SeasonNumber == number);
                        if (season is null) return;
                        season.SourceData = new(season.SourceData ?? []);
                        season.SourceData[key] = Evidence(season.SourceData.GetValueOrDefault(key));
                        _repository.SaveSeriesSeasons(target.SeriesId, target.Language, [season]);
                    }
                    else if (_repository.FindPath(target.Identity) is { } path &&
                             _repository.LoadForFiles([path]).GetValueOrDefault(path) is { } current && original is not null &&
                             (current.TmdbId, current.SeriesTmdbId, current.SeasonNumber, current.EpisodeNumber, current.MediaType) ==
                             (original.TmdbId, original.SeriesTmdbId, original.SeasonNumber, original.EpisodeNumber, original.MediaType))
                    {
                        var updated = current.CreateSynchronizationSnapshot();
                        updated.SourceData = new(current.SourceData ?? []);
                        updated.SourceData[key] = Evidence(updated.SourceData.GetValueOrDefault(key));
                        if (!_repository.Merge([updated], expectedMediaId: target.Identity))
                            throw new System.IO.IOException("La preuve de l’échec n’a pas pu être persistée dans le catalogue.");
                    }
                }, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception persistenceError)
        {
            // Preserve the original repair exception even if its diagnostic
            // cannot be written to the same inaccessible data store.
            BackgroundSchedulerTrace.Event("LOCAL_DATA_FAILURE_PERSIST_FAILED", $"target={target.Key} repair={error} diagnostic={persistenceError}");
        }
    }
}
