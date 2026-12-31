using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    // One observer both records AND handles each physical movement. Returning
    // a consumable "moved" flag to competing WPF/polling handlers loses input.
    // This tracker remains independent of the bottom bar and cursor timers.
    private NativePoint _topBarPointerPosition;
    private bool _hasTopBarPointerPosition;
    private DispatcherTimer? _topBarPointerTimer;
    private MouseEventHandler? _topBarPointerHandler;
    private bool _processingTopBarPointer;
    private long _lastTopBarPointerTraceTick;
    private long _lastTopBarBlockedTraceTick;
    private string? _lastTopBarBlockedReason;
    private bool _preserveTopBarForCurrentMedia;
    // A hidden presentation snapshot is NOT proof that native geometry is
    // still changing. It can be deferred while the library/startup is visible.
    private int _displayGeometryReadyGeneration;
    private int _displayGeometryPreparedGeneration;
    private long _displayGeometryPresentationDeadline;
    private long _nextPlayerOverlayRecoveryTick;
    private bool _restoringPlayerOverlay;
    private bool IsDisplayGeometryReady =>
        _displayGeometryReadyGeneration == _displayTransitionGeneration;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    private void InitializeTopBarPointerDetection()
    {
        _topBarPointerHandler = (_, _) => ProcessTopBarPointer("wpf-preview", routedInput: true);
        // VideoOverlay is reparented into its own HWND; listening only on the
        // main Window misses that input. handledEventsToo covers child controls.
        AddHandler(Mouse.PreviewMouseMoveEvent, _topBarPointerHandler, true);
        VideoOverlay.AddHandler(Mouse.PreviewMouseMoveEvent, _topBarPointerHandler, true);
        _topBarPointerTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        // Native mpv airspace/non-client areas can bypass WPF mouse routing.
        // No MPV getter, timeline refresh, hit-test overlay or focus is needed.
        _topBarPointerTimer.Tick += (_, _) =>
        {
            RecoverPlayerOverlayIfNeeded();
            ProcessTopBarPointer("native-position");
            // Share the native input observer, never the timeline/MPV refresh.
            // Both observers process their own physical-position baseline once.
            TrackPointerProximity();
        };
        Loaded += (_, _) => UpdateTopBarPointerDetection();
    }

    private void UpdateTopBarPointerDetection()
    {
        if (_topBarPointerTimer is null) return;
        if (_isClosing || _isLibraryHomeVisible || !IsLoaded)
            _topBarPointerTimer.Stop();
        else if (!_topBarPointerTimer.IsEnabled)
        {
            SeedTopBarPointerPosition();
            _topBarPointerTimer.Start();
        }
    }

    private void StopTopBarPointerDetection()
    {
        _topBarPointerTimer?.Stop();
        if (_topBarPointerHandler is null) return;
        RemoveHandler(Mouse.PreviewMouseMoveEvent, _topBarPointerHandler);
        VideoOverlay.RemoveHandler(Mouse.PreviewMouseMoveEvent, _topBarPointerHandler);
        _topBarPointerHandler = null;
    }

    private void SeedTopBarPointerPosition()
    {
        _hasTopBarPointerPosition = GetCursorPos(out _topBarPointerPosition);
    }

    private void ProcessTopBarPointer(string source, bool routedInput = false)
    {
        if (_processingTopBarPointer || _isClosing || _isLibraryHomeVisible || IsPrimaryPlaybackSuspendedForFloatingVideo) return;
        RefreshPlaybackBarAutoHide(top: true);
        _processingTopBarPointer = true;
        try
        {
            if (!GetCursorPos(out var cursor))
            {
                TraceTopBarPointerBlocked(source, "cursor_unavailable");
                return;
            }

            var moved = _hasTopBarPointerPosition &&
                (cursor.X != _topBarPointerPosition.X || cursor.Y != _topBarPointerPosition.Y);
            _topBarPointerPosition = cursor;
            _hasTopBarPointerPosition = true;
            if (!moved)
            {
                // Reparenting, focus and layout can emit MouseMove/MouseEnter
                // with an immobile physical cursor. Never reveal from these.
                if (routedInput && ToolBarHost.Visibility != Visibility.Visible)
                    TraceTopBarPointerBlocked(source, "no_physical_movement", synthetic: true);
                return;
            }

            var blockedReason = GetTopBarPointerBlockReason();
            if (blockedReason is not null)
            {
                TraceTopBarPointerBlocked(source, blockedReason, synthetic:
                    _fullscreenTransitionInProgress || _topBarHiddenForDisplayChange ||
                    _isLiveWindowResize || _playbackBarsHiddenForResize);
                return;
            }
            if (!TryGetTopActivationPosition(cursor, out var position, out var inTopZone,
                    out var coordinateSpace))
            {
                TraceTopBarPointerBlocked(source, "viewport_geometry_unavailable");
                return;
            }

            var wasInTopZone = _pointerWasInTopZone;
            _pointerWasInTopZone = inTopZone;
            var now = Environment.TickCount64;
            var traceMovement = wasInTopZone != inTopZone ||
                now - _lastTopBarPointerTraceTick >= 500 ||
                inTopZone && (ToolBarHost.Visibility != Visibility.Visible || _toolBarFadeOutInProgress);
            if (traceMovement && UiPerformanceTrace.IsEnabled)
            {
                _lastTopBarPointerTraceTick = now;
                var dpi = VisualTreeHelper.GetDpi(VideoOverlay);
                UiPerformanceTrace.Event("PLAYER_POINTER_SOURCE", $"source={source}");
                UiPerformanceTrace.Event("PLAYER_POINTER_POSITION",
                    $"source={source} screen_px={cursor.X},{cursor.Y} space={coordinateSpace} " +
                    $"position_dip={position.X:F1},{position.Y:F1} " +
                    $"zone_dip={TopActivationZone.ActualWidth:F1}x{TopActivationZone.ActualHeight:F1} " +
                    $"dpi={dpi.PixelsPerInchX:F0},{dpi.PixelsPerInchY:F0} fullscreen={_isFullscreen}");
            }
            if (wasInTopZone != inTopZone)
            {
                UiPerformanceTrace.Event(inTopZone ? "PLAYER_TOP_ZONE_ENTER" : "PLAYER_TOP_ZONE_LEAVE",
                    $"source={source} space={coordinateSpace}");
                if (!inTopZone) RestartToolBarHideTimer();
            }
            if (!inTopZone) return;

            // A timer must not treat movement over a dialog/other application
            // that happens to overlap the player as input to the player.
            var inputWindow = WindowFromPoint(cursor);
            var rootWindow = GetAncestor(inputWindow, 2 /* GA_ROOT */);
            if (rootWindow == IntPtr.Zero ||
                rootWindow != _windowHandle && rootWindow != _videoOverlayHandle)
            {
                TraceTopBarPointerBlocked(source, "pointer_over_other_window_or_popup");
                return;
            }

            if (traceMovement)
                UiPerformanceTrace.Event("PLAYER_TOPBAR_SHOW_REQUEST",
                    $"source={source} visibility={ToolBarHost.Visibility} pinned={_toolBarPinnedOpen} " +
                    $"suppressed={_suppressToolBarActivation} fade_out={_toolBarFadeOutInProgress}");
            _lastTopBarBlockedReason = null;
            _suppressToolBarActivation = false;
            ExpandToolBar(!_toolBarPinnedOpen);
            if (_toolBarPinnedOpen) _toolBarHideTimer.Stop();
            else RestartToolBarHideTimer();
            // Do not require an outside -> inside transition: a new movement
            // while already in the top zone also reverses auto-hide/fade-out.
        }
        finally
        {
            _processingTopBarPointer = false;
        }
    }

    private string? GetTopBarPointerBlockReason()
    {
        if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized) return "player_not_visible";
        if (_fullscreenTransitionInProgress) return "fullscreen_transition";
        if (!IsDisplayGeometryReady) return "display_transition";
        if (_isLiveWindowResize || _playbackBarsHiddenForResize) return "native_resize";
        if (_startupWindowsCloaked) return "startup_cloaked";
        if (_modalDialogDepth > 0 || _settingsDialogOpening || SecondaryWindowService.IsModalOpen)
            return "modal_dialog";
        // A genuine input may arrive after native geometry was completed but
        // before a deferred presentation callback. Restore the SAVED state
        // first (usually Collapsed), never bypass an actual geometry change.
        if (!TryReleaseDeferredPlayerChromePresentation("pointer"))
            return "overlay_presentation_deferred";
        return null;
    }

    private bool TryReleaseDeferredPlayerChromePresentation(string reason)
    {
        if (!_topBarHiddenForDisplayChange && !_videoOverlayHiddenForDisplayChange)
            return true;
        if (!CanRestorePlayerOverlay() || _restoringPlayerOverlay)
            return false;

        var topBarWasDeferred = _topBarHiddenForDisplayChange;
        RestoreTopBarAfterDisplayChange();
        if (!TryRestoreNativePlayerOverlay(reason))
            return false;
        _videoOverlayHiddenForDisplayChange = false;
        UiPerformanceTrace.Event("PLAYER_TOPBAR_TRANSITION_RELEASED",
            $"reason={reason} generation={_displayTransitionGeneration} " +
            $"snapshot_restored={topBarWasDeferred} visibility={ToolBarHost.Visibility} " +
            $"bottom={ControlsPanel.Visibility} overlay_deferred={_videoOverlayHiddenForDisplayChange}");
        return !_topBarHiddenForDisplayChange && !_videoOverlayHiddenForDisplayChange;
    }

    private bool CanRestorePlayerOverlay(bool requireComposition = true) =>
        _applicationStartupReady && !_isClosing && IsLoaded && IsVisible && !_isLibraryHomeVisible &&
        !IsPrimaryPlaybackSuspendedForFloatingVideo &&
        WindowState != WindowState.Minimized && (_windowHandle == IntPtr.Zero || !IsIconic(_windowHandle)) &&
        !_fullscreenTransitionInProgress && !_isLiveWindowResize && !_playbackBarsHiddenForResize &&
        !_videoOverlayHiddenForStartup && !_startupWindowsCloaked &&
        _modalDialogDepth == 0 && !_settingsDialogOpening && !SecondaryWindowService.IsModalOpen &&
        !_auxiliaryDialogs.Any(dialog => dialog.IsVisible) && (!requireComposition || IsDisplayGeometryReady);

    private bool TryRestoreNativePlayerOverlay(string reason)
    {
        if (_restoringPlayerOverlay || _videoOverlayWindow is null || !CanRestorePlayerOverlay() ||
            VideoViewport.ActualWidth < 1 || VideoViewport.ActualHeight < 1 ||
            PresentationSource.FromVisual(VideoViewport) is null)
            return false;

        _restoringPlayerOverlay = true;
        try
        {
            if (!_videoOverlayWindow.IsVisible)
                _videoOverlayWindow.Show();
            AlignVideoOverlayWindow();
            if (_videoOverlayHandle == IntPtr.Zero)
                return false;

            // SW_HIDE ne change pas la propriété WPF IsVisible de cet overlay.
            if (!IsWindowVisible(_videoOverlayHandle))
            {
                ShowWindow(_videoOverlayHandle, SwShowNoActivate);
                if (!IsWindowVisible(_videoOverlayHandle))
                    return false;
                UiPerformanceTrace.Event("PLAYER_NATIVE_OVERLAY_RESTORED",
                    $"reason={reason} generation={_displayTransitionGeneration}");
            }
            UpdateVideoOverlayPresentationState();
            return true;
        }
        finally { _restoringPlayerOverlay = false; }
    }

    private void RecoverPlayerOverlayIfNeeded()
    {
        if (_restoringPlayerOverlay || _videoOverlayWindow is null ||
            !CanRestorePlayerOverlay(requireComposition: false))
            return;
        var pending = _topBarHiddenForDisplayChange || _videoOverlayHiddenForDisplayChange;
        if (IsDisplayGeometryReady && !pending && VideoOverlay.IsHitTestVisible && _videoOverlayHandle != IntPtr.Zero &&
            IsWindowVisible(_videoOverlayHandle))
            return;

        var now = Environment.TickCount64;
        if (now < _nextPlayerOverlayRecoveryTick)
            return;
        if (!IsDisplayGeometryReady)
        {
            // Privilégier la prochaine composition. Si elle ne se déclenche
            // pas, reprendre seulement après la fin du layout natif courant.
            if (_displayGeometryPreparedGeneration != _displayTransitionGeneration ||
                now < _displayGeometryPresentationDeadline)
                return;
            _displayGeometryReadyGeneration = _displayTransitionGeneration;
        }
        _nextPlayerOverlayRecoveryTick = now + 250;
        if (pending ? TryReleaseDeferredPlayerChromePresentation("native-recovery")
                    : TryRestoreNativePlayerOverlay("native-recovery"))
        {
            if (IsActive && _isFullscreen)
                BringFullscreenWindowsAboveTaskbar();
        }
    }

    private bool TryGetTopActivationPosition(NativePoint cursor, out Point position,
        out bool inside, out string coordinateSpace)
    {
        position = default;
        inside = false;
        coordinateSpace = "top_activation_zone";
        if (!VideoOverlay.IsVisible || TopActivationZone.ActualWidth <= 0 ||
            TopActivationZone.ActualHeight <= 0 || PresentationSource.FromVisual(TopActivationZone) is null)
            return false;
        try
        {
            // GetCursorPos uses physical screen pixels. PointFromScreen uses
            // the CURRENT presentation source to convert once into WPF DIPs.
            // This is independent of the decoded video size and bar visibility.
            var screenPosition = new Point(cursor.X, cursor.Y);
            position = TopActivationZone.PointFromScreen(screenPosition);
            inside = position.X >= 0 && position.X < TopActivationZone.ActualWidth &&
                position.Y >= 0 && position.Y < TopActivationZone.ActualHeight;
            if (!inside && !_isFullscreen && TitleBar.IsVisible &&
                PresentationSource.FromVisual(TitleBar) is not null)
            {
                var shellPosition = TitleBar.PointFromScreen(screenPosition);
                if (shellPosition.X >= 0 && shellPosition.X < TitleBar.ActualWidth &&
                    shellPosition.Y >= 0 && shellPosition.Y < TitleBar.ActualHeight)
                {
                    inside = true;
                    position = shellPosition;
                    coordinateSpace = "window_title";
                }
            }
            return true;
        }
        catch (InvalidOperationException)
        {
            // PresentationSource can detach during a window/DPI transition.
            return false;
        }
    }

    private void TraceTopBarPointerBlocked(string source, string reason, bool synthetic = false)
    {
        if (!UiPerformanceTrace.IsEnabled) return;
        var now = Environment.TickCount64;
        if (_lastTopBarBlockedReason == reason && now - _lastTopBarBlockedTraceTick < 1000) return;
        _lastTopBarBlockedReason = reason;
        _lastTopBarBlockedTraceTick = now;
        UiPerformanceTrace.Event("PLAYER_TOPBAR_SHOW_BLOCKED",
            $"source={source} reason={reason} generation={_displayTransitionGeneration} " +
            $"ready_generation={_displayGeometryReadyGeneration} " +
            $"top_snapshot_deferred={_topBarHiddenForDisplayChange} " +
            $"overlay_deferred={_videoOverlayHiddenForDisplayChange} " +
            $"startup_deferred={_videoOverlayHiddenForStartup} fullscreen_transition={_fullscreenTransitionInProgress}");
        if (synthetic)
            UiPerformanceTrace.Event("PLAYER_POINTER_SYNTHETIC_IGNORED", $"source={source} reason={reason}");
    }

    private void PrepareTopBarForMediaChange(bool preserveCurrentState)
    {
        SeedTopBarPointerPosition();
        _preserveTopBarForCurrentMedia = preserveCurrentState;
        if (!preserveCurrentState) ResetTopBarForPlaybackView();
        UiPerformanceTrace.Event("PLAYER_TOP_BAR_MEDIA_CHANGE",
            $"preserve={preserveCurrentState} visibility={ToolBarHost.Visibility} pinned={_toolBarPinnedOpen}");
    }

    private void ResetTopBarForPlaybackView()
    {
        // Initialization is not the user's unpin command (which intentionally
        // shows the bar for the usual auto-hide delay).
        _toolBarPinnedOpen = false;
        _suppressBottomRevealAfterToolBarPin = false;
        _toolBarTemporarilyExpanded = false;
        _suppressToolBarActivation = _hideInterfaceOnVideoStart;
        UpdateToolBarPinVisual();
        HideTopBarImmediately();
    }

    private void HideTopBarImmediately()
    {
        _toolBarHideTimer.Stop();
        _toolBarAnimationVersion++;
        _toolBarFadeOutInProgress = false;
        ToolBarHost.BeginAnimation(OpacityProperty, null);
        ToolBarTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ToolBarHost.IsHitTestVisible = false;
        ToolBarHost.Opacity = 0;
        ToolBarTranslate.Y = -5;
        ToolBarHost.Background = Brushes.Transparent;
        ToolBarHost.Height = 0;
        ToolBarHost.Visibility = Visibility.Collapsed;
        MenuBar.Visibility = Visibility.Collapsed;
        MenuBar.IsHitTestVisible = true;

        // A deferred geometry restore must not resurrect a prior media's bar.
        if (_topBarHiddenForDisplayChange)
        {
            _topBarVisibilityBeforeDisplayChange = Visibility.Collapsed;
            _topBarHitTestBeforeDisplayChange = false;
            _topBarOpacityBeforeDisplayChange = 0;
            _topBarTranslateBeforeDisplayChange = -5;
            _toolBarHideTimerBeforeDisplayChange = false;
        }
        if (_playbackBarsHiddenForResize)
        {
            _topBarVisibilityBeforeResize = Visibility.Collapsed;
            _topBarHitTestBeforeResize = false;
        }
    }

    private void UpdateToolBarPinVisual()
    {
        ToolBarToggleButton.Content = _toolBarPinnedOpen ? "▼" : "▲";
        ToolBarToggleButton.FontFamily = new FontFamily("Segoe UI Symbol");
        ToolBarToggleButton.FontSize = 9 * _interfaceScale;
        ToolBarToggleButton.Foreground = ThemeService.Brush(_toolBarPinnedOpen
            ? "TextPrimaryShade005" : "TextPrimaryShade009");
        ToolBarToggleButton.ToolTip = LocalizationService.Get(_toolBarPinnedOpen
            ? "Replier la barre des outils" : "Garder la barre des outils ouverte");
        OptionsBarPinButton.Content = "▼";
        OptionsBarPinButton.FontFamily = new FontFamily("Segoe UI Symbol");
        OptionsBarPinButton.FontSize = 12 * _interfaceScale;
        OptionsBarPinButton.ToolTip = LocalizationService.Get("Réduire le média");
    }
}
