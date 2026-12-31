using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private enum PlaybackBarInteractionType { Normal, Jump }

    private sealed class PlaybackBarActivity
    {
        public long LastInteractionTick = Environment.TickCount64;
        public PlaybackBarInteractionType LastInteractionType;
        public string? HoldReason;
        public long LastTraceTick;
        public DependencyObject? HoveredControl;
    }

    private readonly PlaybackBarActivity _bottomBarActivity = new();
    private readonly PlaybackBarActivity _topBarActivity = new();
    private readonly HashSet<ContextMenu> _playbackOpenContextMenus = [];
    private bool _processingPlaybackPointer;
    private bool _seekPreviewPointerMoved;
    private int _playbackJumpInteractionVersion;
    private KeyEventArgs? _playbackJumpKeyInput;

    private void NotifyPlaybackJumpInteraction(string reason)
    {
        // Only real user commands call this, never position/progress callbacks.
        unchecked { _playbackJumpInteractionVersion++; }
        if (_currentIndex < 0 || _isLibraryHomeVisible || _isClosing)
            return;
        if (!_showControlsOnJump)
        {
            if (ControlsPanel.Visibility == Visibility.Visible && ControlsPanel.IsHitTestVisible)
                RestartControlsHideTimer(reason, interactionType: PlaybackBarInteractionType.Jump);
            return;
        }
        // Reuses the existing bottom-bar interaction timestamp, timer and
        // fade cancellation. A visible bar is not reanimated; the top is untouched.
        RevealPlaybackControls(reason, PlaybackBarInteractionType.Jump);
    }

    private bool IsPlaybackJumpWheelInput(object source)
    {
        if (_currentIndex < 0 || source is not DependencyObject element) return false;
        return _mouseWheelTimelineEnabled && IsWithinPlayerElement(element, SeekSurface) ||
            !_videoPanModeEnabled && !_centerWheelVolumeEnabled && _centerWheelTimelineEnabled &&
            IsFreeVideoArea(element);
    }

    private void InitializePlaybackBarInputTracking()
    {
        MouseEventHandler movement = (_, _) => TrackPointerProximity("wpf-preview");
        MouseButtonEventHandler click = (_, e) => ObservePlaybackBarInput(e.OriginalSource, "mouse-button");
        MouseWheelEventHandler wheel = (_, e) =>
        {
            if (e.Delta != 0 && !IsPlaybackJumpWheelInput(e.OriginalSource))
                ObservePlaybackBarInput(e.OriginalSource, "mouse-wheel");
        };
        KeyEventHandler key = (_, e) =>
        {
            // Shortcut dispatch runs during PreProcessInput, before this observer.
            // Do not let the generic keyboard wake bypass an opted-out jump.
            if (!ReferenceEquals(e, _playbackJumpKeyInput))
            {
                _playbackJumpKeyInput = null;
                ObservePlaybackBarInput(e.OriginalSource, "keyboard");
            }
        };
        foreach (UIElement root in new UIElement[] { this, VideoOverlay })
        {
            // The video overlay has a separate HWND; handled child input must
            // still reach the observer. No input is consumed or focus changed.
            root.AddHandler(Mouse.PreviewMouseMoveEvent, movement, true);
            root.AddHandler(Mouse.PreviewMouseDownEvent, click, true);
            root.AddHandler(Mouse.PreviewMouseWheelEvent, wheel, true);
            root.AddHandler(Keyboard.PreviewKeyDownEvent, key, true);
        }
        SeekSurface.LostMouseCapture += (_, _) =>
        {
            if (!_isSeeking || SeekSurface.IsMouseCaptured) return;
            _isSeeking = false;
            SeekPreviewPopup.Visibility = Visibility.Collapsed;
            RestartControlsHideTimer("seek-capture-ended");
        };
        VolumeHitArea.LostMouseCapture += (_, _) =>
        {
            if (!_isAdjustingVolume || VolumeHitArea.IsMouseCaptured) return;
            _isAdjustingVolume = false;
            RestartControlsHideTimer("volume-capture-ended");
        };
        SeedPlaybackPointerPosition();
    }

    private void SeedPlaybackPointerPosition() =>
        _hasLastCursorPosition = GetCursorPos(out _lastCursorPosition);

    private bool CanObservePlaybackBarInput() =>
        IsLoaded && IsVisible && !_isClosing && !_isLibraryHomeVisible && !IsPrimaryPlaybackSuspendedForFloatingVideo &&
        WindowState != WindowState.Minimized && !_fullscreenTransitionInProgress &&
        !_isLiveWindowResize && !_playbackBarsHiddenForResize && IsDisplayGeometryReady &&
        !(_videoOverlayHiddenForStartup && _startupWindowsCloaked) &&
        _modalDialogDepth == 0 && !_settingsDialogOpening && !SecondaryWindowService.IsModalOpen;

    private bool IsPointerOverPlayerWindow(NativePoint cursor)
    {
        var root = GetAncestor(WindowFromPoint(cursor), 2 /* GA_ROOT */);
        return root != IntPtr.Zero && (root == _windowHandle || root == _videoOverlayHandle);
    }

    private void ObservePlaybackBarInput(object source, string reason)
    {
        if (!CanObservePlaybackBarInput() || source is not DependencyObject element) return;
        _lastCursorMovementTick = Environment.TickCount64;
        if (_cursorIsHidden)
        {
            _cursorIsHidden = false;
            SetPlaybackCursorVisibility(true);
        }
        if (IsWithinPlayerElement(element, ToolBarHost))
        {
            CapturePlaybackControlHover();
            RestartToolBarHideTimer(reason);
            return;
        }
        if (IsWithinPlayerElement(element, VideoOverlay) ||
            IsWithinPlayerElement(element, VideoViewport) || source == this)
        {
            RevealPlaybackControls(reason);
            CapturePlaybackControlHover();
        }
    }

    private static bool IsWithinPlayerElement(DependencyObject element, DependencyObject root)
    {
        for (var node = element; node is not null; node = GetEventParent(node))
            if (ReferenceEquals(node, root)) return true;
        return false;
    }

    private void CapturePlaybackControlHover()
    {
        _bottomBarActivity.HoveredControl = FindPlayerInteractiveElementUnderPointer(ControlsPanel);
        _topBarActivity.HoveredControl = FindPlayerInteractiveElementUnderPointer(ToolBarHost);
    }

    private bool IsPointerOverPlayerInteractiveElement(FrameworkElement container) =>
        FindPlayerInteractiveElementUnderPointer(container) is not null;

    private DependencyObject? FindPlayerInteractiveElementUnderPointer(FrameworkElement container)
    {
        if (!container.IsHitTestVisible || !GetCursorPos(out var cursor) ||
            !IsPointerOverPlayerWindow(cursor) || !TryGetPointerPosition(container, out var position))
            return null;
        // Hit test the current visible content, not the whole transparent bar.
        // Titles, gaps and activation zones do not pin either bar indefinitely.
        for (var node = container.InputHitTest(position) as DependencyObject;
             node is not null && !ReferenceEquals(node, container); node = GetEventParent(node))
        {
            if (node is UIElement { IsEnabled: false }) return null;
            if (node is ButtonBase or Slider or Thumb or MenuItem or ComboBox ||
                ReferenceEquals(node, SeekSurface) || ReferenceEquals(node, VolumeHitArea) ||
                ReferenceEquals(node, ElapsedText) || ReferenceEquals(node, DurationText))
                return node;
        }
        return null;
    }

    private string? GetPlaybackBarHoldReason(bool top)
    {
        if (top && _toolBarPinnedOpen) return "explicit-top-pin";
        if (!top && _bottomBarLayoutPreviewActive) return "layout-editor";
        if (_playbackControlsStartupStabilizing) return "startup";
        if (_modalDialogDepth > 0 || _settingsDialogOpening || SecondaryWindowService.IsModalOpen)
            return "modal-dialog";
        if (_fullscreenTransitionInProgress || _isLiveWindowResize || _playbackBarsHiddenForResize ||
            !IsDisplayGeometryReady) return "geometry-transition";
        if (_playbackOpenContextMenus.Any(menu => menu.IsOpen) || IsTopBarMenuOpen()) return "open-menu";
        if (!top && VolumePopup.Visibility == Visibility.Visible) return "volume-popup";
        FrameworkElement container = top ? ToolBarHost : ControlsPanel;
        if (container.IsMouseCaptureWithin || !top && VolumePopup.IsMouseCaptureWithin) return "mouse-capture";
        var activity = top ? _topBarActivity : _bottomBarActivity;
        if (activity.HoveredControl is not null &&
            ReferenceEquals(activity.HoveredControl, FindPlayerInteractiveElementUnderPointer(container)))
            return "interactive-control-hover";
        // A layout moving a command under an idle pointer is not user input.
        // Clear old hover ownership; only physical movement/click can acquire it.
        activity.HoveredControl = null;
        return null;
    }

    private bool IsPlaybackCursorInteractionActive() =>
        _playbackControlsStartupStabilizing || _fullscreenTransitionInProgress || _isLiveWindowResize ||
        _playbackBarsHiddenForResize || !IsDisplayGeometryReady || _settingsDialogOpening ||
        SecondaryWindowService.IsModalOpen || _playbackOpenContextMenus.Any(menu => menu.IsOpen) ||
        IsTopBarMenuOpen() || VolumePopup.Visibility == Visibility.Visible ||
        ControlsPanel.IsMouseCaptureWithin || ToolBarHost.IsMouseCaptureWithin ||
        VolumePopup.IsMouseCaptureWithin || IsPointerOverPlaybackControl() ||
        IsPointerOverPlayerInteractiveElement(ToolBarHost);

    private int GetControlsAutoHideDelay(bool top) =>
        top ? _topBarAutoHideDelayMilliseconds :
        _bottomBarActivity.LastInteractionType == PlaybackBarInteractionType.Jump && !_useNormalControlsDelayForSeek
            ? _seekControlsAutoHideDelayMilliseconds : _bottomBarAutoHideDelayMilliseconds;

    private void RefreshPlaybackBarAutoHide(bool top, string? interaction = null,
        PlaybackBarInteractionType interactionType = PlaybackBarInteractionType.Normal)
    {
        var timer = top ? _toolBarHideTimer : _controlsHideTimer;
        var activity = top ? _topBarActivity : _bottomBarActivity;
        FrameworkElement container = top ? ToolBarHost : ControlsPanel;
        var now = Environment.TickCount64;
        if (timer is null) return; // XAML callbacks can precede timer initialization.
        if (interaction is not null)
        {
            activity.LastInteractionTick = now;
            activity.LastInteractionType = interactionType;
            TracePlaybackBarActivity(top, "PLAYER_BAR_INTERACTION", interaction);
            timer.Stop();
        }
        if (_isClosing || _isLibraryHomeVisible || container.Visibility != Visibility.Visible ||
            !container.IsHitTestVisible)
        {
            timer.Stop();
            activity.HoldReason = null;
            activity.HoveredControl = null;
            return;
        }
        var hold = GetPlaybackBarHoldReason(top);
        if (hold != activity.HoldReason)
        {
            var previous = activity.HoldReason;
            activity.HoldReason = hold;
            if (previous is not null && hold is null)
                // One grace period when actual interaction ends, not one on
                // every timer poll or synthetic MouseLeave/layout notification.
                activity.LastInteractionTick = now;
            TracePlaybackBarActivity(top, "PLAYER_BAR_AUTOHIDE_STATE", hold ?? $"released:{previous}", force: true);
        }
        if (hold is not null) { timer.Stop(); return; }
        var delay = GetControlsAutoHideDelay(top);
        var remaining = delay - Math.Max(0, now - activity.LastInteractionTick);
        if (remaining <= 0)
        {
            timer.Stop();
            TracePlaybackBarActivity(top, "PLAYER_BAR_AUTOHIDE", "inactivity", force: true);
            if (top) CollapseToolBar(); else HidePlaybackControls();
        }
        else if (!timer.IsEnabled)
        {
            timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, remaining));
            timer.Start();
        }
    }

    private void TracePlaybackBarActivity(bool top, string name, string reason, bool force = false)
    {
        if (!UiPerformanceTrace.IsEnabled) return;
        var activity = top ? _topBarActivity : _bottomBarActivity;
        var now = Environment.TickCount64;
        if (!force && now - activity.LastTraceTick < (name == "PLAYER_POINTER_SYNTHETIC_IGNORED" ? 5000 : 1000)) return;
        activity.LastTraceTick = now;
        UiPerformanceTrace.Event(name,
            $"bar={(top ? "top" : "bottom")} reason={reason} interaction={activity.LastInteractionType} delay_ms={GetControlsAutoHideDelay(top)} idle_ms={Math.Max(0, now - activity.LastInteractionTick)} " +
            $"pointer_px={_lastCursorPosition.X},{_lastCursorPosition.Y} seeking={_isSeeking} volume_drag={_isAdjustingVolume} " +
            $"menus={_playbackOpenContextMenus.Count(menu => menu.IsOpen)} volume_popup={VolumePopup.Visibility}");
    }
}
