using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private MpvMedia? _stopAfterEpisodeMedia;

    private bool StopAfterCurrentEpisode =>
        _stopAfterEpisodeMedia is not null && ReferenceEquals(_currentMedia, _stopAfterEpisodeMedia);

    private bool RepeatCurrentMediaActive => _repeatPlayback && !StopAfterCurrentEpisode;

    private bool CurrentMediaIsEpisode =>
        _currentPlaybackContext is { IsEpisode: true } episode &&
        MediaLocationsMatch(_currentMedia?.Location, episode.FilePath);

    private bool CanScheduleStopAfterEpisode =>
        CurrentMediaIsEpisode &&
        _mediaPlayer.State is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Buffering &&
        MediaLocationsMatch(_currentMedia?.Location, _mediaPlayer.LoadedLocation);

    private bool CanShuffleCurrentQueue => Playlist.Count > 1 && !_librarySeriesContinuousPlayback;

    private bool BlocksPreparedPlayerAdvance =>
        StopAfterCurrentEpisode || _repeatPlayback || (_shufflePlayback && CanShuffleCurrentQueue);

    private bool TryClearPreparedPlayerAdvance()
    {
        if (_enhancedQueuedInMpvLocation is null)
            return true;

        // Remove the mpv successor, not the real Fuze queue or its discovery.
        // A successful acknowledgement is needed before displaying the new mode.
        if (!_mediaPlayer.TryClearQueuedMediaImmediately())
        {
            ShowToast(LocalizationService.Get("Impossible de modifier le mode de lecture."));
            return false;
        }

        // Keep the old transition identity if mpv already switched files.
        if (!MediaLocationsMatch(_currentMedia?.Location, _mediaPlayer.LoadedLocation))
            return false;

        _enhancedQueuedInMpvLocation = null;
        _enhancedPendingAutoAdvanceIndex = -1;
        _enhancedPreloadStarted = false;
        return true;
    }

    private void ToggleStopAfterCurrentEpisode()
    {
        if (StopAfterCurrentEpisode)
        {
            ClearScheduledEpisodeStop();
            ShowToast(LocalizationService.Get("Arrêt après cet épisode annulé"));
            return;
        }

        if (!CanScheduleStopAfterEpisode || !TryClearPreparedPlayerAdvance())
            return;
        // EOF can occur while the engine is acknowledging playlist-clear.
        if (!CanScheduleStopAfterEpisode)
            return;

        _stopAfterEpisodeMedia = _currentMedia;
        UpdatePlaybackModeButtons();
        ShowToast(LocalizationService.Get("Fuze s’arrêtera après cet épisode"));
    }

    private void ClearScheduledEpisodeStop()
    {
        if (_stopAfterEpisodeMedia is null)
            return;

        _stopAfterEpisodeMedia = null;
        UpdatePlaybackModeButtons();
    }

    private void OpenVideoPlaybackMenu(FrameworkElement target)
    {
        var menu = CreateFuzeContextMenu();
        bool hasMedia = _currentMedia is not null;
        bool hasVideo = hasMedia && _mediaPlayer.VideoTrackCount > 0;

        var speed = new MenuItem
        {
            Header = LocalizationService.Get("Vitesse de lecture"),
            IsEnabled = hasMedia
        };
        speed.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FuzeContextMenuItemStyle");
        PopulatePlaybackSpeedMenu(speed);
        foreach (var separator in speed.Items.OfType<Separator>())
            separator.SetResourceReference(StyleProperty, "FuzeContextMenuSeparatorStyle");
        menu.Items.Add(speed);

        AddContextAction(menu, "Aller à un temps spécifique…",
            () => GoToTimeMenuItem_OnClick(this, new RoutedEventArgs())).IsEnabled =
            hasMedia && _mediaPlayer.Length > 0;
        if (CanShuffleCurrentQueue)
            AddPlaybackMenuToggle(menu, "Lecture aléatoire", _shufflePlayback,
                () => ShuffleButton_OnClick(this, new RoutedEventArgs()));
        AddPlaybackMenuToggle(menu, "Répéter ce média", RepeatCurrentMediaActive,
            () => RepeatButton_OnClick(this, new RoutedEventArgs())).IsEnabled = hasMedia;
        if (CurrentMediaIsEpisode)
            AddPlaybackMenuToggle(menu, "Arrêter après cet épisode", StopAfterCurrentEpisode,
                ToggleStopAfterCurrentEpisode).IsEnabled = StopAfterCurrentEpisode || CanScheduleStopAfterEpisode;
        AddSkipperMenu(menu);

        menu.Items.Add(CreateFuzeContextMenuSeparator());
        AddContextAction(menu, "Synchronisation des pistes…",
            () => OpenTrackSynchronization(TrackSyncTarget.All)).IsEnabled = hasMedia;
        AddPlaybackMenuToggle(menu, LocalizationService.GetKey("Playback.Pan.Action"), _videoPanModeEnabled,
            () => VideoPanButton_OnClick(this, new RoutedEventArgs())).IsEnabled = hasVideo;
        if (_videoPanModeEnabled)
            AddContextAction(menu, LocalizationService.GetKey("Playback.Pan.Recenter"), ResetVideoPanPosition).IsEnabled = hasVideo;

        menu.Items.Add(CreateFuzeContextMenuSeparator());
        AddContextAction(menu, "Capture d’écran", TakeSnapshot).IsEnabled = hasVideo;
        AddContextAction(menu, _isFullscreen ? "Quitter le plein écran" : "Plein écran",
            () => FullscreenFromVideoInput(target));
        AddContextAction(menu, _floatingVideo is null ? "Fenêtre flottante" : "Revenir au lecteur",
            ToggleFloatingVideo).IsEnabled = _floatingVideo is not null || CanFloatVideo;
        AddContextAction(menu, "Ouvrir l’emplacement du fichier", OpenPlayingFileLocation,
            ContextActionIds.OpenLocation).IsEnabled = GetPlayingFileLocation() is not null;
        OpenContextMenu(menu, target, PlacementMode.MousePoint);
    }

    private MenuItem AddPlaybackMenuToggle(ContextMenu menu, string label, bool isChecked, Action toggle)
    {
        var item = AddContextAction(menu, label, toggle);
        item.IsCheckable = true;
        item.IsChecked = isChecked;
        return item;
    }

    private void MediaMenuItem_OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, e.Source))
            OpenPlayingFileLocationItem.IsEnabled = GetPlayingFileLocation() is not null;
    }

    private void OpenPlayingFileLocationItem_OnClick(object sender, RoutedEventArgs e) =>
        OpenPlayingFileLocation();

    private string? GetPlayingFileLocation() =>
        _currentMedia is { } media && MpvPlayer.TryGetLocalFilePath(media.Location, out var path) ? path : null;

    private void OpenPlayingFileLocation()
    {
        var path = GetPlayingFileLocation();
        if (path is null || !File.Exists(path))
        {
            ShowToast(LocalizationService.Get("Le fichier du média n’est pas accessible."));
            return;
        }

        // The current player instance identifies the exact episode or film version.
        OpenLibraryMediaLocation(path);
    }
}
