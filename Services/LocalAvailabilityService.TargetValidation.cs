using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class LocalAvailabilityService
{
    internal Task<LocalAvailabilityItem?> VerifyTargetAsync(LocalAvailabilityTarget target,
        BackgroundTaskScheduler scheduler, CancellationToken token) => scheduler.Schedule("local-data.verify-field",
        BackgroundWorkPriority.UserSynchronization, BackgroundResource.Disk, _ =>
        {
            LocalAvailabilityResult result;
            if (target.PersonId > 0)
                result = EvaluatePerson(target.PersonId, MediaRepository.Shared.LoadPerson(target.PersonId, target.Language)?.Person,
                    refresh: true, language: target.Language);
            else
            {
                var path = target.MediaPath;
                if (!target.SeasonNumber.HasValue) path = MediaRepository.Shared.FindPath(target.Identity) ?? path;
                var record = MediaRepository.Shared.LoadForFiles([path]).GetValueOrDefault(path);
                TmdbMediaMetadata[] members = record is null ? [] : [record];
                if (target.SeasonNumber is { } number && target.SeriesId > 0)
                {
                    members = MediaRepository.Shared.LoadSeriesMembers(target.SeriesId).Where(item => item.SeasonNumber == number).ToArray();
                    record = members.FirstOrDefault() ?? record;
                    path = record?.FilePath ?? path;
                }
                lock (_gate) _media.Remove(path);
                result = EvaluateMedia(record, path, target.Language, members);
            }
            return (result.ObservedItems ?? result.Items).FirstOrDefault(item => item.Target?.Key == target.Key);
        }, cancellationToken: token, awaitCancellationCompletion: true);
}
