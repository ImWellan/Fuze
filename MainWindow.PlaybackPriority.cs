using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private PlaybackStallMonitor? _playbackStallMonitor;
    private bool _homeRefreshDeferredForPlayback;
    private bool _libraryWatchPresentationDirty;
    private volatile bool _schedulerMediaSessionActive;

    private bool HasActiveVideoPlayback => _mediaPlayer.State is
        PlaybackState.Playing or PlaybackState.Buffering or PlaybackState.Opening;

    // Native state alone can report Playing before any file is open. For
    // Home, only a real opening/playing session may delay the catalogue UI.
    private bool ShouldDeferHomeForPlayback =>
        _schedulerMediaSessionActive && HasActiveVideoPlayback;

    private void InitializePlaybackPriority()
    {
        _healthCenterService.ObserveSchedulerDiagnostics();
        void PointerInput(object sender, MouseButtonEventArgs e)
        {
            if (HasActiveVideoPlayback) UiPerformanceTrace.RecordInput("player.click:" + e.ChangedButton, "player");
        }
        void KeyboardInput(object sender, KeyEventArgs e)
        {
            // Record the interaction kind, never text typed in a search field.
            if (HasActiveVideoPlayback) UiPerformanceTrace.RecordInput("player.keyboard", "player");
        }
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(PointerInput), true);
        VideoOverlay.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(PointerInput), true);
        AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(KeyboardInput), true);
        VideoOverlay.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(KeyboardInput), true);
        // Set the cross-process signal ON THE NATIVE EVENT THREAD, before any
        // WPF callback can be delayed by layout/input. Never infer stopped from
        // minimized, Home visibility or the auto-hide state.
        _mediaPlayer.Opening += (_, _) =>
        {
            _schedulerMediaSessionActive = true;
            _backgroundTaskScheduler.SetPlaybackMode(PlaybackPriorityMode.Active);
        };
        void ActiveHint(PlaybackPriorityMode mode)
        {
            // mpv can report cache-fill after stop/end-file. An idle cache
            // notification is not a new playback session. Opening or confirmed
            // Playing can arm it again, never a cache/Buffering notification.
            // No native queries, UI dispatch or change to playback.
            _backgroundTaskScheduler.SetPlaybackMode(_schedulerMediaSessionActive ? mode : PlaybackPriorityMode.Stopped);
        }
        void StoppedHint()
        {
            _schedulerMediaSessionActive = false;
            _backgroundTaskScheduler.SetPlaybackMode(PlaybackPriorityMode.Stopped);
        }
        _mediaPlayer.Buffering += (_, _) => ActiveHint(PlaybackPriorityMode.Active);
        _mediaPlayer.Playing += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_mediaPlayer.LoadedLocation)) _schedulerMediaSessionActive = true;
            ActiveHint(PlaybackPriorityMode.Active);
        };
        _mediaPlayer.Paused += (_, _) => ActiveHint(PlaybackPriorityMode.Paused);
        _mediaPlayer.Stopped += (_, _) => StoppedHint();
        _mediaPlayer.EndReached += (_, _) => StoppedHint();
        _mediaPlayer.SessionLost += (_, _) => StoppedHint();
        _mediaPlayer.EncounteredError += (_, _) => StoppedHint();
        _playbackStallMonitor = new PlaybackStallMonitor(Dispatcher, _backgroundTaskScheduler,
            () => HasActiveVideoPlayback, _mediaPlayer.PassivePlaybackDiagnostic, () =>
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var item = _currentIndex >= 0 && _currentIndex < Playlist.Count ? Playlist[_currentIndex] : null;
                var monitor = _windowHandle == IntPtr.Zero ? IntPtr.Zero : MonitorFromWindow(_windowHandle, MonitorDefaultToNearest);
                var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };
                var screen = monitor != IntPtr.Zero && GetMonitorInfoEx(monitor, ref info) ? info.Device : "unavailable";
                var context = new PlaybackStallContext(item?.PlaybackContext?.MediaId ?? string.Empty,
                    item is null ? string.Empty : Path.GetFileName(item.Location),
                    $"state={WindowState} fullscreen={_isFullscreen} monitor={screen} minimized={WindowState == WindowState.Minimized}",
                    $"hwnd={VideoView.NativeHandle} visible={VideoView.Visibility} ready={_videoSurfaceReady} " +
                    $"overlay={_videoOverlayHandle} transparent={_videoOverlayWindow?.AllowsTransparency} " +
                    $"home={_isLibraryHomeVisible} mini={_isLibraryMiniPlayerVisible}",
                    dpi.DpiScaleX * 96, dpi.DpiScaleY * 96, VideoViewport.ActualWidth, VideoViewport.ActualHeight, DateTime.UtcNow);
                _mediaPlayer.SamplePlaybackDiagnosticContext(context, _backgroundTaskScheduler.PlaybackDiagnosticSnapshot());
                return context;
            }, _mediaPlayer.PlaybackFlightSnapshot);
        Closed += (_, _) => _playbackStallMonitor?.Dispose();
    }

    private void ResumeDeferredHomeAfterPlayback()
    {
        ResumeDeferredCollectionFilter();
        if (!HasActiveVideoPlayback && !_isClosing) QueuePendingLibrarySynchronizationPrompt();
        if (!_homeRefreshDeferredForPlayback || ShouldDeferHomeForPlayback || _isClosing) return;
        _homeRefreshDeferredForPlayback = false;
        if (IsLibraryHomePageVisible())
            Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => RefreshLibraryHomeSections("playback_deferred")));
    }
}
