using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record MobileOfflineCandidate(MobileResumePreview Preview, string? Edition, long Revision);

    internal MobileOfflineCandidate[] CaptureMobileOfflineCandidates(string libraryId, string path, string scope,
        int offset = 0, int limit = 12, bool guest = false,
        IReadOnlyDictionary<string, LocalAccounts.GuestVideoProgress>? guestProgress = null)
    {
        if (!_applicationStartupReady || _isClosing) return [];
        var library = _mediaLibraries.FirstOrDefault(item => LibraryIndexStore.GetLibraryKey(item) == libraryId);
        if (library is null) return [];
        var metadata = GetLibraryCardMetadata(path, library);
        var series = IsSeriesMedia(metadata, library);
        LocalAccounts.GuestVideoProgress? Personal(string candidate) =>
            guestProgress is not null && guestProgress.TryGetValue(candidate, out var state) ? state : null;
        bool Watched(string candidate) => guest ? Personal(candidate)?.Watched == true : IsLibraryMediaWatched(candidate);
        long Position(string candidate) => guest ? Personal(candidate)?.Position ?? 0
            : _libraryMediaProgress.TryGetValue(candidate, out var progress) ? progress.PositionMilliseconds : 0;
        long Revision(string candidate) => guest ? Personal(candidate)?.Revision ?? 0
            : _libraryMediaProgress.TryGetValue(candidate, out var progress) ? progress.UpdatedUtc.Ticks : 0;
        MobileOfflineCandidate Describe(string candidate, string? edition = null)
        {
            if (guest)
            {
                var details = GetLibraryCardMetadata(candidate, library);
                var title = TryBuildEpisodePlaybackTitle(candidate, details, out var episodeTitle)
                    ? episodeTitle : GetLibraryCardTitle(candidate, details, library);
                var state = Personal(candidate);
                var resume = state is { Watched: false, Position: > 0 } && state.Position < state.Duration;
                return new(new(new(library, candidate), title, resume ? state!.Position : 0,
                    state?.Duration ?? 0, resume, false, "", "", ""), edition, state?.Revision ?? 0);
            }
            _libraryMediaProgress.TryGetValue(candidate, out var progress);
            return new(CaptureMobileResume(new(library, candidate)), edition, progress?.UpdatedUtc.Ticks ?? 0);
        }

        if (scope == "exact") return [Describe(path)];
        if (scope == "file")
        {
            if (series) return [];
            var work = _mediaRepository.GetMovieWork(path);
            return work is null ? [Describe(path)] : work.Versions.Where(version => version.IsAvailable)
                .OrderByDescending(version => !guest && version.VersionId == work.Preferred?.VersionId)
                .Take(20).Select(version => Describe(version.Path, version.DisplayLabel)).ToArray();
        }
        if (!series) return [];

        // Reuse the actual local/adapted episode order, excluding specials.
        // Prefer the copy the user started; do not download a second version of an episode.
        var episodes = GetRegularSeriesPlaybackEntries(GetSeriesTmdbId(metadata), path, library)
            .Where(episode => IsPhoneVideoConversionCandidate(episode.Path))
            .GroupBy(episode => (episode.SeasonNumber,
                Episode: episode.EpisodeNumber > 0 ? episode.EpisodeNumber.ToString() : episode.Path))
            .Where(group => !group.Any(episode => Watched(episode.Path)))
            .Select(group => group.OrderByDescending(episode => Position(episode.Path) > 0)
                .First())
            .ToArray();
        var started = episodes.Where(episode => Position(episode.Path) > 0)
            .OrderByDescending(episode => Revision(episode.Path))
            .FirstOrDefault();
        var first = started is null ? 0 : Array.IndexOf(episodes, started);
        return episodes.Skip(first + offset).Take(limit).Select(episode => Describe(episode.Path)).ToArray();
    }

    internal MobileVideoConsole? CaptureMobileOfflineVideo(string libraryId, string path, bool guest = false,
        IReadOnlyDictionary<string, LocalAccounts.GuestVideoProgress>? guestProgress = null)
    {
        var candidate = CaptureMobileOfflineCandidates(libraryId, path, "exact", guest: guest, guestProgress: guestProgress).FirstOrDefault();
        if (candidate is null) return null;
        var launch = candidate.Preview.Launch;
        var saga = GetMobileMovieSaga(launch.Path, launch.Library, guest);
        return new(candidate.Preview, saga?.Previous, saga?.Next, _rewindSeconds, _forwardSeconds,
            candidate.Revision, saga is not null);
    }
}
