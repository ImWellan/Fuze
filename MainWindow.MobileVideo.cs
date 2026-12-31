using System.IO;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal static bool IsPhoneVideoConversionCandidate(string path) =>
        EnhancedVideoExtensions.Contains(Path.GetExtension(path));

    internal sealed record MobileVideoConsole(MobileResumePreview Preview, string? PreviousPath,
        string? NextPath, int RewindSeconds, int ForwardSeconds, long ProgressRevision, bool MovieSaga = false);

    internal MobileVideoConsole? CaptureMobileVideoConsole(string libraryId, string path, bool exactEpisode,
        bool guest = false, IReadOnlyDictionary<string, LocalAccounts.GuestVideoProgress>? guestProgress = null,
        bool exactFilm = false)
    {
        var launch = guest || exactFilm
            ? _mediaLibraries.FirstOrDefault(candidate => LibraryIndexStore.GetLibraryKey(candidate) == libraryId) is { } configuredLibrary
                ? new MobileMediaLaunch(configuredLibrary, path) : null
            : ResolveMobileMediaLaunch(libraryId, path, exactEpisode);
        if (launch is null) return null;
        string? previous = null, next = null;
        var metadata = GetLibraryCardMetadata(launch.Path, launch.Library);
        bool series = IsSeriesMedia(metadata, launch.Library);
        if (guest && exactEpisode && !series) return null;
        var saga = series ? null : GetMobileMovieSaga(launch.Path, launch.Library, guest);
        if (exactFilm && saga is null) return null;
        LocalAccounts.GuestVideoProgress? Saved(string file) =>
            guestProgress is not null && guestProgress.TryGetValue(file, out var personal) ? personal : null;
        if (series)
        {
            // Same local and adapted season order as Windows; no read of the
            // live playback queue and no mutation to the desktop player.
            var episodes = GetRegularSeriesPlaybackEntries(GetSeriesTmdbId(metadata), launch.Path, launch.Library);
            if (guest && !exactEpisode && episodes.Length > 0)
            {
                var resume = episodes.Select(ep => (ep.Path, Progress: Saved(ep.Path)))
                    .Where(ep => ep.Progress is { Watched: false, Position: > 0 } progress &&
                        progress.Position < progress.Duration)
                    .OrderByDescending(ep => ep.Progress!.Revision).FirstOrDefault();
                var indexToPlay = SeriesPlaybackPolicy.SelectStartIndex(episodes,
                    ep => Saved(ep.Path)?.Watched == true, replayWhenComplete: true);
                launch = launch with { Path = resume.Path ?? episodes[Math.Max(0, indexToPlay)].Path };
                metadata = GetLibraryCardMetadata(launch.Path, launch.Library);
            }
            var index = Array.FindIndex(episodes, episode => MediaLocationsMatch(episode.Path, launch.Path));
            if (index > 0) previous = episodes[index - 1].Path;
            if (index >= 0 && index + 1 < episodes.Length) next = episodes[index + 1].Path;
        }
        else if (saga is not null)
        {
            previous = saga.Previous;
            next = saga.Next;
        }
        if (guest)
        {
            var title = TryBuildEpisodePlaybackTitle(launch.Path, metadata, out var episodeTitle) ? episodeTitle
                : GetLibraryCardTitle(launch.Path, metadata, launch.Library);
            var saved = Saved(launch.Path);
            bool canResume = saved is { Watched: false, Position: > 0 } && saved.Position < saved.Duration;
            return new(new(launch, title, canResume ? saved!.Position : 0, saved?.Duration ?? 0,
                canResume, false, "", "", ""), previous, next, _rewindSeconds, _forwardSeconds, saved?.Revision ?? 0, saga is not null);
        }
        var preview = CaptureMobileResume(launch);
        _libraryMediaProgress.TryGetValue(launch.Path, out var progress);
        return new(preview, previous, next, _rewindSeconds, _forwardSeconds, progress?.UpdatedUtc.Ticks ?? 0, saga is not null);
    }

    internal int RecordMobileVideoProgress(string path, FuzeMobileApi.MobileVideoProgressRequest checkpoint,
        long expectedRevision, out long revision)
    {
        revision = expectedRevision;
        if (!_applicationStartupReady || _isClosing || (_safeMode.IsSafeMode && !_safeModeSettingsApproved) ||
            FuzeBackupService.IsBusy || FuzeBackupService.RestorationAppliedThisProcess ||
            _activeRenamePaths.Any(move => IsPathAffectedByPhysicalRename(path, move)))
            return 423;
        var current = MediaLocationsMatch(_currentMedia?.Location ?? "", path);
        if (current && (_playbackStartupBusy || CanOperateMobilePlayer())) return 423;
        _libraryMediaProgress.TryGetValue(path, out var progress);
        if ((progress?.UpdatedUtc.Ticks ?? 0) != expectedRevision) return 409;

        var position = checkpoint.PositionMilliseconds;
        var duration = checkpoint.DurationMilliseconds;
        if (progress?.PositionMilliseconds == position && progress.DurationMilliseconds == duration &&
            (!checkpoint.Completed || progress.IsWatched)) return 200;
        RecordLibraryMediaProgress(path, position, duration, checkpoint.Completed);
        if (current && CurrentStoppedPlaybackPoint is { } stopped)
            _stoppedPlaybackPoint = (stopped.Media, checkpoint.Completed ? 0 : position, duration);
        revision = _libraryMediaProgress[path].UpdatedUtc.Ticks;
        _mobileHomePhoneProgressDirty = true;
        PersistSession(saveAsynchronously: true);
        return 200;
    }
}
