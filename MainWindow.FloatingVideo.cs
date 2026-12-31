using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private FloatingVideoWindow? _floatingVideo;
    private FloatingVideoWindow? _floatingWindowCache;
    private bool _floatingRestoreFullscreen;
    private bool _floatingOpening;
    private bool _floatingReturnPending;
    private bool _minimizingPrimaryForFloatingVideo;

    private bool IsPrimaryPlaybackSuspendedForFloatingVideo => _floatingVideo is not null || _floatingReturnPending;

    private bool CanFloatVideo => !_isClosing && _currentMedia is not null &&
        (_mediaPlayer.State is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Buffering) &&
        _mediaPlayer.VideoTrack > 0;

    private void FloatingVideoButton_OnClick(object sender, RoutedEventArgs e) => ToggleFloatingVideo();

    private void ToggleFloatingVideo()
    {
        if (_isClosing || _floatingOpening || _floatingReturnPending) return;
        if (_floatingVideo is { } existing)
        {
            existing.Close();
            return;
        }

        if (_fullscreenTransitionInProgress) return;
        if (!CanFloatVideo)
        {
            ShowToast(LocalizationService.Get("Lance une vidéo pour ouvrir la fenêtre flottante."));
            return;
        }

        if (_floatingWindowCache is null)
        {
            _floatingWindowCache = new FloatingVideoWindow(this, FloatingVideoStorageRoot,
                new FloatingVideoWindow.PlayerChrome(ControlsPanel, NowPlayingTitle, PreviousButton, RewindButton, PlayButton,
                    ForwardButton, NextButton, FullscreenButton, PlayPreviousMedia, PlayNextMedia,
                    new FloatingVideoWindow.PlayerVolume(VolumeSlider, MuteButton, VolumeHitArea, VolumeFillPath,
                        VolumeText, InlineVolumeSlider, VolumeInlineBarText, VolumeIndicatorOverlay, VolumeIndicatorTrack,
                        VolumeIndicatorFill, VolumePopup, VolumePopupSlider, () => _volumeControlStyle,
                        () => _volumeIndicatorHideDelayMilliseconds, () => _volumePopupHideDelayMilliseconds,
                        delta =>
                        {
                            if (!_mouseWheelVolumeEnabled) return false;
                            ChangeVolume(delta);
                            return true;
                        }),
                    new FloatingVideoWindow.PlayerPointer(VideoView_OnMouseLeftButtonDown, VideoOverlay_OnMouseLeftButtonUp,
                        VideoOverlay_OnMouseMove, VideoView_OnMouseRightButtonUp, VideoOverlay_OnMouseWheel,
                        CancelVideoPointerClick, EndVideoPanDrag)));
            _floatingWindowCache.Closing += FloatingVideo_OnClosing;
            _floatingWindowCache.LocationChanged += (_, _) => QueueAdaptiveAudioDeviceUpdate();
        }
        var window = _floatingWindowCache;
        _floatingOpening = true;
        try { OpenFloatingVideo(window); }
        finally { _floatingOpening = false; }
    }

    private void OpenFloatingVideo(FloatingVideoWindow window)
    {
        CancelVideoPointerClick();
        EndVideoPanDrag();
        var previousWindowState = window.WindowState;
        try { window.ShowForPlayback(); }
        catch (InvalidOperationException error)
        {
            // The renderer is still on the main window; a WPF visibility
            // failure must not tear down playback or the application.
            if (window.IsVisible) window.Hide();
            WriteDiagnosticLog($"FLOATING_VIDEO_OPEN_FAILED state_before={previousWindowState} error={error.Message}");
            ShowToast(LocalizationService.Get("Impossible d’ouvrir la fenêtre flottante."));
            return;
        }

        _floatingVideo = window;
        _floatingRestoreFullscreen = _isFullscreen;
        if (window.VideoHandle == IntPtr.Zero || !AttachFloatingVideoOutput() ||
            _mediaPlayer.Hwnd != window.VideoHandle)
        {
            _floatingVideo = null;
            _floatingRestoreFullscreen = false;
            window.Hide();
            AttachVideoOutput();
            RestorePrimaryPlaybackChromeAfterFloatingVideo();
            ShowToast(LocalizationService.Get("Impossible d’ouvrir la fenêtre flottante."));
            return;
        }

        _cursorHideTimer.Stop();
        _cursorIsHidden = false;
        SetPlaybackCursorVisibility(true);
        ReleaseActiveTopmost();
        UpdateVideoOverlayPresentationState();
        // Move the renderer before leaving full screen, rather than exposing
        // the desktop during another full-screen transition on the popup.
        if (_isFullscreen) ToggleFullscreen();
        else MinimizePrimaryWindowForFloatingVideo();
        UpdateActiveTopmostProtection();
        QueueAdaptiveAudioDeviceUpdate();
    }

    private bool AttachFloatingVideoOutput()
    {
        if (_floatingVideo is not { } floating) return false;
        if (floating.VideoHandle != IntPtr.Zero) _mediaPlayer.AttachWindow(floating.VideoHandle);
        return true;
    }

    private void CancelVideoPointerClick()
    {
        _videoClickTimer.Stop();
        _lastVideoClickTick = -1;
    }

    private bool IsFloatingVideoInput(object? source) =>
        _floatingVideo is { } floating && ReferenceEquals(source, floating.VideoInputSurface);

    private void FullscreenFromVideoInput(object? source)
    {
        if (IsFloatingVideoInput(source) && _floatingVideo is { } floating)
        {
            _floatingRestoreFullscreen = true;
            floating.Close();
            return;
        }
        ToggleFullscreen();
    }

    // Run after the fullscreen exit has finished restoring the native frame.
    // Only the primary player is minimized; the independent video popup stays on top.
    private void MinimizePrimaryWindowForFloatingVideo()
    {
        if (_isClosing || _floatingVideo is null || _floatingReturnPending ||
            _isFullscreen || _fullscreenTransitionInProgress)
            return;
        if (WindowState == WindowState.Minimized && (_windowHandle == IntPtr.Zero || IsIconic(_windowHandle)))
            return;

        _minimizingPrimaryForFloatingVideo = true;
        try
        {
            if (WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
            if (_windowHandle != IntPtr.Zero && !IsIconic(_windowHandle))
                ShowWindow(_windowHandle, SwMinimize);
        }
        finally { _minimizingPrimaryForFloatingVideo = false; }
    }

    private bool HidePrimaryPlaybackOverlayForFloatingVideo()
    {
        if (!IsPrimaryPlaybackSuspendedForFloatingVideo) return false;
        VideoOverlay.IsHitTestVisible = false;
        if (_videoOverlayHandle != IntPtr.Zero && IsWindowVisible(_videoOverlayHandle))
            ShowWindow(_videoOverlayHandle, SwHide);
        return true;
    }

    private void FloatingVideo_OnClosing(object? sender, CancelEventArgs e)
    {
        if ((_floatingOpening || _floatingReturnPending) && !_isClosing)
        {
            e.Cancel = true;
            return;
        }
        if (sender is not FloatingVideoWindow window || !ReferenceEquals(window, _floatingVideo))
            return;
        if (_isClosing)
        {
            _floatingVideo = null;
            window.SavePlacement();
            return;
        }

        e.Cancel = true;
        CancelVideoPointerClick();
        EndVideoPanDrag();
        _floatingReturnPending = true;
        // The native child must stay alive until mpv accepts the original
        // surface. Restore a minimized window first so WPF can lay out its HWND.
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        PrepareFloatingVideoReturn();
        UpdateLayout();
        _floatingVideo = null;
        AttachVideoOutput();
        if (_mediaPlayer.Hwnd == window.VideoHandle)
        {
            _floatingVideo = window;
            _floatingReturnPending = false;
            MinimizePrimaryWindowForFloatingVideo();
            ShowToast(LocalizationService.Get("Impossible de revenir au lecteur."));
            return;
        }

        // Keep the detached native target alive but hidden. libmpv may
        // finish reconfiguring its video output asynchronously.
        window.SavePlacement();
        var restoreFullscreen = _floatingRestoreFullscreen;
        _floatingRestoreFullscreen = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            try
            {
                if (_isClosing || _floatingVideo is not null) return;
                window.Hide();
                Activate();
            }
            finally { _floatingReturnPending = false; }
            UpdateActiveTopmostProtection();
            QueueAdaptiveAudioDeviceUpdate();
            if (restoreFullscreen && !_isFullscreen && !_fullscreenTransitionInProgress && CanFloatVideo)
                ToggleFullscreen();
            else
                RestorePrimaryPlaybackChromeAfterFloatingVideo();
        }));
    }

    private void CloseFloatingVideoOnShutdown()
    {
        var window = _floatingWindowCache;
        _floatingWindowCache = null;
        window?.Close();
    }

}
