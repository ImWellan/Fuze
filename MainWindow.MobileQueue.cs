using System.IO;
using System.Security.Cryptography;
using System.Text;
using FusePlayer.Services;
using FusePlayer.Playback;

namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record MobileQueueEntry(string Id, string Path, string Title, long Duration);
    internal sealed record MobileQueueSnapshot(string Revision, string OrderRevision, MobileQueueEntry[] Items, string? CurrentId,
        MobileLibrary[] Libraries, bool Shuffle, bool Repeat, string State);

    internal MobileQueueSnapshot CaptureMobileQueue()
    {
        var playback = CaptureMobilePlayback();
        var items = Playlist.Select(item => new MobileQueueEntry(item.Id, item.Location,
            string.IsNullOrWhiteSpace(item.Title) || Path.IsPathRooted(item.Title) || item.Title.Contains("://", StringComparison.Ordinal)
                ? Path.GetFileNameWithoutExtension(item.Location) : item.Title,
            Math.Max(0, item.DurationMilliseconds))).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in items)
            hash.AppendData(Encoding.UTF8.GetBytes(item.Id + "\n" + item.Path + "\0"));
        var orderRevision = Convert.ToHexStringLower(hash.GetCurrentHash());
        hash.AppendData(Encoding.UTF8.GetBytes($"{_currentIndex}|{playback.PlaybackId}|{_shufflePlayback}|{_repeatPlaylist}|{_librarySeriesContinuousPlayback}"));
        var current = _currentMedia is not null && _currentIndex >= 0 && _currentIndex < items.Length &&
            MediaLocationsMatch(items[_currentIndex].Path, _currentMedia.Location) ? items[_currentIndex].Id : null;
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), orderRevision, items, current, GetMobileLibraries(),
            _shufflePlayback && !_librarySeriesContinuousPlayback, _repeatPlaylist,
            CurrentStoppedPlaybackPoint is not null ? "Arrêté" : _mediaPlayer.IsPaused ? "En pause" :
            _mediaPlayer.State == PlaybackState.Playing ? "En lecture" : _mediaPlayer.State == PlaybackState.Ended ? "Terminé" : "Ouvert sur le PC");
    }

    internal string SelectMobileQueue(string bearer, string revision, string itemId)
    {
        if (_isClosing || _displayRefreshCloseInProgress || !_applicationStartupReady || !IsEnabled ||
            _modalDialogDepth > 0 || _settingsDialogOpening || _fullscreenTransitionInProgress ||
            _mediaPlayer.State == PlaybackState.Opening || FuzeBackupService.IsBusy ||
            _playbackStartupBusy && !(CanOperateMobilePlayer() || CanResumeStoppedMobilePlayer()) &&
                _mediaPlayer.State != PlaybackState.Ended) return "busy";
        var snapshot = CaptureMobileQueue();
        if (snapshot.Revision != revision) return "changed";
        var index = Array.FindIndex(snapshot.Items, item => item.Id == itemId);
        if (index < 0) return "changed";
        // Only two paths need reauthorization on the UI mutation boundary;
        // full-list filtering remains on the API request worker.
        var access = LocalAccounts.AuthorizeMobileQueue(bearer, snapshot with
        { Items = snapshot.Items.Where(item => item.Id == itemId || item.Id == snapshot.CurrentId).ToArray() });
        if (!access.CanSelect || !access.Paths.Contains(snapshot.Items[index].Path)) throw new UnauthorizedAccessException();
        var path = snapshot.Items[index].Path;
        if (_activeRenamePaths.Any(move => IsPathAffectedByPhysicalRename(path, move))) return "busy";
        if (!File.Exists(path)) return "missing";
        // Same action as the Windows playlist double-click. Never OpenLocations,
        // ResolveSeriesPlaybackPath or a library launch: they could rebuild the queue.
        PlayAt(index, launchPath: "manual_selection");
        UiPerformanceTrace.Event("MOBILE_QUEUE_SELECT", $"item={itemId} index={index} source=desktop_playlist");
        return "accepted";
    }
}
