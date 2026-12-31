using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly DisplayRefreshService _displayRefreshService = DisplayRefreshService.Shared;
    private DisplayRefreshSettings _displayRefreshSettings = new();
    private bool _displayRefreshTransitionPending;
    private bool _displayRefreshCloseInProgress, _displayRefreshClosePrepared;

    private void ConfigureDisplayRefresh(DisplayRefreshSettings? settings)
    {
        _displayRefreshSettings = (settings ?? new DisplayRefreshSettings()).ValidatedCopy();
        _displayRefreshService.Configure(_displayRefreshSettings);
        _mediaPlayer.DisplayCadenceDetectionEnabled = _displayRefreshSettings.Mode != DisplayRefreshMode.Disabled;
        if (_currentMedia is not null && !_displayRefreshCloseInProgress &&
            _mediaPlayer.State is FusePlayer.Playback.PlaybackState.Playing or
                FusePlayer.Playback.PlaybackState.Paused or FusePlayer.Playback.PlaybackState.Buffering)
        {
            _displayRefreshService.BeginMedia(_currentMedia.Location, _windowHandle, _isFullscreen);
            _mediaPlayer.RequestVideoCadence();
        }
    }

    private void BeginDisplayRefreshMedia(string location)
    {
        _displayRefreshTransitionPending = true;
        _displayRefreshService.BeginMedia(location, _windowHandle, _isFullscreen);
    }

    private void StopDisplayRefreshSession(string reason)
    {
        _displayRefreshTransitionPending = false;
        _displayRefreshService.EndSession(reason);
    }
}
