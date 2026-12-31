using System.Windows;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed class ActiveCustomPlaylist(string id, string[] locations)
    {
        public string Id { get; } = id;
        public string[] Locations { get; } = locations;
        public Dictionary<string, int> Indices { get; } = locations
            .Select((path, index) => (path, index))
            .DistinctBy(item => item.path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.path, item => item.index, StringComparer.OrdinalIgnoreCase);
        public MpvMedia? FinishedMedia { get; set; }
    }

    private ActiveCustomPlaylist? _activeCustomPlaylist;
    private readonly Dictionary<string, CustomPlaylistResumeData> _customPlaylistResumes =
        new(StringComparer.OrdinalIgnoreCase);

    private void RestoreCustomPlaylistResumes(PlayerSession session)
    {
        _customPlaylistResumes.Clear();
        foreach (var playlist in _customPlaylists)
        {
            if (session.CustomPlaylistResumes?.GetValueOrDefault(playlist.Id) is { } saved &&
                saved.Locations is { Length: > 0 } && saved.Index >= 0 && saved.Index < saved.Locations.Length &&
                saved.Locations.All(path => !string.IsNullOrWhiteSpace(path)))
                _customPlaylistResumes[playlist.Id] = saved;
        }
    }

    private Dictionary<string, CustomPlaylistResumeData> CaptureCustomPlaylistResumes()
    {
        // Records/arrays are replaced, never mutated, so the background session
        // writer can retain this snapshot while playback moves to the next item.
        var saved = new Dictionary<string, CustomPlaylistResumeData>(StringComparer.OrdinalIgnoreCase);
        foreach (var playlist in _customPlaylists)
            if (_customPlaylistResumes.TryGetValue(playlist.Id, out var checkpoint))
                saved[playlist.Id] = checkpoint;
        return saved;
    }

    private void RemapCustomPlaylistResumes(Func<string, string> remap)
    {
        foreach (var id in _customPlaylistResumes.Keys.ToArray())
        {
            var checkpoint = _customPlaylistResumes[id];
            _customPlaylistResumes[id] = checkpoint with { Locations = checkpoint.Locations.Select(remap).ToArray() };
        }
        if (_activeCustomPlaylist is { } active)
            _activeCustomPlaylist = new(active.Id, active.Locations.Select(remap).ToArray())
            {
                FinishedMedia = active.FinishedMedia
            };
    }

    private bool RecordCustomPlaylistCheckpoint(string location, long position, bool finished = false)
    {
        if (_activeCustomPlaylist is not { } active ||
            _currentMedia is not { } media ||
            !MediaLocationsMatch(media.Location, location) ||
            !active.Indices.TryGetValue(location, out var index) ||
            (!finished && (!_playbackRestartedForCurrentMedia ||
                _pendingPlaybackStartPositionMilliseconds > 0 ||
                ReferenceEquals(active.FinishedMedia, media) ||
                !MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation))))
            return false;

        if (!finished && _customPlaylistResumes.TryGetValue(active.Id, out var previous) &&
            ReferenceEquals(previous.Locations, active.Locations) && previous.Index == index &&
            !previous.ItemCompleted && Math.Abs(previous.PositionMilliseconds - (double)position) < 500)
            return false;

        if (finished)
            active.FinishedMedia = media;
        _customPlaylistResumes[active.Id] = new(active.Locations, index,
            finished ? 0 : Math.Max(0, position), finished);
        UpdateCustomPlaylistResumeButton();
        return true;
    }

    private CustomPlaylistResumeData? GetCustomPlaylistResume(CustomPlaylistData? playlist) =>
        playlist is not null && _customPlaylistResumes.TryGetValue(playlist.Id, out var saved) &&
        (saved.ItemCompleted ? saved.Index + 1 < saved.Locations.Length : saved.Index > 0 || saved.PositionMilliseconds > 0)
            ? saved : null;

    private void UpdateCustomPlaylistResumeButton()
    {
        if (LibraryResumeCustomPlaylistButton is not { } button)
            return;
        var label = LocalizationService.Get(ContextMenuCatalog.PlaylistResumeLabel);
        if (!Equals(button.Content, label))
            button.Content = label;
        var visibility = GetCustomPlaylistResume(_selectedCustomPlaylist) is null
            ? Visibility.Collapsed : Visibility.Visible;
        if (button.Visibility != visibility)
            button.Visibility = visibility;
    }

    private bool TryPlayCustomPlaylistMember(object? tag)
    {
        if (tag is not LibraryHomeMediaEntry { CustomPlaylistId: { } id, SourcePath: { } path })
            return false;

        if (_customPlaylists.FirstOrDefault(playlist => playlist.Id == id) is { } playlist)
            PlayCustomPlaylist(playlist, startAtMember: path);
        return true; // A stale card must not silently open a different queue.
    }

    private void LibraryResumeCustomPlaylistButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selectedCustomPlaylist is { } playlist)
            ResumeCustomPlaylist(playlist);
    }

    private void ResumeCustomPlaylist(CustomPlaylistData playlist)
    {
        // When resuming from the mini-player, checkpoint the still-playing
        // item before reading the bookmark, not an older timer value.
        if (string.Equals(_activeCustomPlaylist?.Id, playlist.Id, StringComparison.OrdinalIgnoreCase))
        {
            PersistResumeCheckpoint();
            if (_currentMedia is { } current && MediaLocationsMatch(current.Location, _mediaPlayer.LoadedLocation) &&
                _mediaPlayer.State is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Buffering)
            {
                ExitLibraryHome();
                if (_mediaPlayer.State == PlaybackState.Paused) TogglePlayback();
                return;
            }
        }
        if (GetCustomPlaylistResume(playlist) is not { } saved)
            return;

        var first = saved.ItemCompleted ? saved.Index + 1 : saved.Index;
        var target = Array.FindIndex(saved.Locations, first, path => IsUsableMediaLocation(path));
        if (target < 0)
        {
            ShowToast(LocalizationService.GetKey("Playlist.ResumeUnavailable"));
            return;
        }
        OpenLocations(saved.Locations, PlaybackLaunchOrigin.LibraryHome,
            initialLocation: saved.Locations[target],
            continuousSeriesPlayback: saved.Locations.Length > 1,
            explicitStartPosition: target == saved.Index && !saved.ItemCompleted ? saved.PositionMilliseconds : 0,
            customPlaylistId: playlist.Id, startPlaybackExplicitly: true);
    }
}
