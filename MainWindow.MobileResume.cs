using System.Security.Cryptography;
using System.Text;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record MobileResumePreview(MobileMediaLaunch Launch, string Title, long Position,
        long Duration, bool CanResume, bool Current, string Revision, string Source, string Reason);

    internal MobileResumePreview CaptureMobileResume(MobileMediaLaunch launch)
    {
        var path = launch.Path;
        var metadata = GetLibraryCardMetadata(path, launch.Library);
        var title = TryBuildEpisodePlaybackTitle(path, metadata, out var episodeTitle) ? episodeTitle
            : GetLibraryCardTitle(path, metadata, launch.Library);
        var current = MediaLocationsMatch(_currentMedia?.Location ?? "", path) &&
            (CanOperateMobilePlayer() || CanResumeStoppedMobilePlayer());
        var stopped = current ? CurrentStoppedPlaybackPoint : null;
        var position = 0L;
        var duration = GetSavedMediaDuration(path);
        var canResume = false;
        var source = "Windows.MediaRepository";
        var reason = "Aucun point de reprise admissible dans Fuze Windows.";
        string revision;
        if (current)
        {
            // A running clock must not invalidate a choice every second. Resume
            // continues the very same Windows playback, never seeks to a stale clock.
            position = stopped?.Position ?? _pendingSeekTarget ?? Math.Max(0, _mediaPlayer.Time);
            duration = stopped?.Duration ?? Math.Max(0, _mediaPlayer.Length);
            canResume = true;
            source = stopped is null ? "Windows.ActivePlayer" : "Windows.StoppedPlaybackPoint";
            reason = stopped is null ? "Lecture déjà ouverte sur le PC. Reprendre conserve sa position actuelle."
                : "Point d’arrêt conservé par le lecteur Windows.";
            revision = $"{path}\n{CaptureMobilePlayback().PlaybackId}\n{source}\n{(stopped is null ? 0 : position)}";
        }
        else
        {
            if (!_resumePlayback) reason = "La reprise est désactivée dans les paramètres de Fuze Windows.";
            else if (TryGetSavedMediaResumePosition(path, out var saved))
            {
                canResume = !ShouldSkipResumePrompt(saved, duration);
                if (canResume) { position = saved; reason = "Point de reprise enregistré dans Fuze Windows."; }
                else reason = "Le point enregistré est exclu par les seuils de reprise de Fuze Windows.";
            }
            _libraryMediaProgress.TryGetValue(path, out var progress);
            revision = $"{path}\n{position}\n{duration}\n{progress?.UpdatedUtc.Ticks ?? 0}\n" +
                $"{progress?.IsWatched}\n{_resumePlayback}\n{_resumePromptStartSkipPercent}\n{_resumePromptEndSkipPercent}";
        }
        return new(launch, title ?? "", Math.Max(0, position), Math.Max(0, duration), canResume, current,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(revision))), source, reason);
    }
}
