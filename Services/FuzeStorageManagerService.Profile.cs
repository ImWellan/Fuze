using FusePlayer.Models;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed partial class FuzeStorageManagerService
{
    private static readonly object ProfilePreparationGate = new();
    private static CancellationTokenSource? _profilePreparation;

    internal void CancelProfilePreparation()
    {
        lock (ProfilePreparationGate) _profilePreparation?.Cancel();
    }

    /// <summary>Only adds missing reconstructible data. A less generous
    /// profile never starts deletion here; the storage preview remains the
    /// explicit path for a substantial cleanup.</summary>
    internal async Task PrepareProfileAsync(CancellationToken cancellation = default)
    {
        CancellationTokenSource source;
        lock (ProfilePreparationGate)
        {
            _profilePreparation?.Cancel();
            source = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _profilePreparation = source;
        }
        var operation = scheduler.BeginOperation(
            $"cache:profile:{Guid.NewGuid():N}", "cache.profile-preparation",
            "Préparation du profil de cache",
            BackgroundWorkPriority.Offscreen, cancel: source.Cancel,
            element: BackgroundTaskElementResolver.System("cache", "Cache"));
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(BackgroundTaskElementResolver.System("cache", "Cache"));
        string[] affectedPaths = [];
        try
        {
            var policy = CacheProfileService.Current;
            var entries = await scheduler.Schedule("cache.profile-media-read",
                BackgroundWorkPriority.Offscreen, BackgroundResource.Sql,
                _ => repository.Load().Values.ToArray(),
                cancellationToken: source.Token);
            affectedPaths = entries.Select(item => item.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            LocalAvailabilityService.Shared.BeginBatch(affectedPaths,
                affectedPaths.Length, "Préparation du profil");
            if (policy.PrepareMultipleThumbnailSizes)
            {
                for (var index = 0; index < entries.Length; index += 40)
                {
                    source.Token.ThrowIfCancellationRequested();
                    await scheduler.WaitForOffscreenPermitAsync(source.Token);
                    var batch = entries.Skip(index).Take(40).ToArray();
                    await scheduler.Schedule("cache.profile-thumbnails",
                        BackgroundWorkPriority.Offscreen,
                        BackgroundResource.Image,
                        token => LibraryThumbnailStore.PrepareMetadata(batch,
                            cancellationToken: token),
                        cancellationToken: source.Token);
                    operation.Report("Miniatures", Math.Min(index + batch.Length,
                        entries.Length), entries.Length);
                }
            }
            if (policy.ActorPreloadDepth > 0)
            {
                var actors = entries.SelectMany(item => item.Cast ?? [])
                    .Where(actor => actor.TmdbId > 0)
                    .GroupBy(actor => actor.TmdbId)
                    .Select(group => (Id: group.Key,
                        Name: group.First().Name,
                        RequirePortrait: group.Any(actor =>
                            !string.IsNullOrWhiteSpace(actor.ProfileLocalPath))))
                    .ToArray();
                var tmdb = new TmdbMetadataService();
                for (var index = 0; index < actors.Length; index++)
                {
                    source.Token.ThrowIfCancellationRequested();
                    await scheduler.WaitForOffscreenPermitAsync(source.Token);
                    var (personId, name, requirePortrait) = actors[index];
                    try
                    {
                        await scheduler.ScheduleAsync("cache.profile-actor",
                            BackgroundWorkPriority.Offscreen,
                            BackgroundResource.Network,
                            token => tmdb.LoadPersonAsync(personId,
                                cancellationToken: token,
                                requirePortrait: requirePortrait, prefetch: true),
                            cancellationToken: source.Token, element: BackgroundTaskElementResolver.Person(personId, name));
                    }
                    catch (Exception error) when (error is IOException or
                                                  UnauthorizedAccessException or
                                                  HttpRequestException or
                                                  JsonException or SqliteException)
                    {
                        UiPerformanceTrace.Event("CACHE_PROFILE_ACTOR_FAILED",
                            $"id={personId} error={error.Message}");
                        LocalAvailabilityService.Shared.RecordPersonFailure(
                            personId, error.Message);
                    }
                    if (index % 20 == 0 || index == actors.Length - 1)
                        operation.Report("Acteurs liés aux médias possédés",
                            index + 1, actors.Length);
                }
            }
            operation.Complete();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            operation.Cancelled();
            throw;
        }
        catch (Exception error)
        {
            operation.Fail(error.Message);
            throw;
        }
        finally
        {
            if (affectedPaths.Length > 0)
                LocalAvailabilityService.Shared.EndBatch(affectedPaths);
            lock (ProfilePreparationGate)
                if (ReferenceEquals(_profilePreparation, source))
                    _profilePreparation = null;
            source.Dispose();
        }
    }
}
