using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private DispatcherTimer? _playerLayoutDiagnosticTimer;
    private readonly HashSet<string> _playerLayoutDiagnosticReasons = [];
    private string? _lastPlayerRootLayout;
    private string? _lastPlayerTopBarLayout;
    private string? _lastPlayerBottomBarLayout;
    private bool _playerLayoutFullscreenChanged;
    private readonly HashSet<string> _playerLayoutDpiChanges = [];
    private string? _lastPlayerBarMonitorDevice;

    private void PlayerLayout_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        QueuePlayerLayoutDiagnostics(sender is FrameworkElement element ? element.Name : "size");

    private void QueuePlayerDpiLayoutDiagnostics(string source, DpiChangedEventArgs e)
    {
        // WPF owns the scale. Invalidate only logical visual measurement, even
        // when diagnostics are disabled; never recreate a playback component.
        BottomBarFreeLayoutCanvas?.InvalidateMeasure();
        if (ElapsedText is not null && DurationText is not null)
            UpdatePlayerTimeFieldWidths(_playerTimeCapacityMilliseconds, _playerTimeCapacityMilliseconds);
        if (VolumeInlineBarText is not null)
            ApplyPlayerVolumeLayoutWidth(Math.Clamp(_volumeControlStyle, 0, 3));
        if (!UiPerformanceTrace.IsEnabled || _isClosing) return;
        _playerLayoutDpiChanges.Add($"{source}:old={LayoutNumber(e.OldDpi.PixelsPerInchX)}x{LayoutNumber(e.OldDpi.PixelsPerInchY)}" +
            $",new={LayoutNumber(e.NewDpi.PixelsPerInchX)}x{LayoutNumber(e.NewDpi.PixelsPerInchY)}");
        QueuePlayerLayoutDiagnostics("dpi");
    }

    private void QueuePlayerLayoutDiagnostics(string reason, bool fullscreenChanged = false)
    {
        if (!UiPerformanceTrace.IsEnabled || _isClosing || Dispatcher.HasShutdownStarted) return;
        _playerLayoutDiagnosticReasons.Add(reason);
        _playerLayoutFullscreenChanged |= fullscreenChanged;
        // Read settled layout, without UpdateLayout, measurements or mutations.
        // Coalesce resize/DPI notifications; never log on every rendered frame.
        if (_playerLayoutDiagnosticTimer is null)
        {
            _playerLayoutDiagnosticTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _playerLayoutDiagnosticTimer.Tick += (_, _) => CapturePlayerLayoutDiagnostics();
        }
        if (!_playerLayoutDiagnosticTimer.IsEnabled) _playerLayoutDiagnosticTimer.Start();
    }

    private void CapturePlayerLayoutDiagnostics()
    {
        _playerLayoutDiagnosticTimer?.Stop();
        if (_isClosing || !IsLoaded) return;
        var reason = string.Join(",", _playerLayoutDiagnosticReasons.Order(StringComparer.Ordinal));
        _playerLayoutDiagnosticReasons.Clear();
        try
        {
            var overlay = _videoOverlayWindow;
            var dpi = VisualTreeHelper.GetDpi(this);
            var overlayDpi = overlay is not null ? VisualTreeHelper.GetDpi(overlay) : dpi;
            var monitor = MonitorFromWindow(_windowHandle, MonitorDefaultToNearest);
            var monitorInfo = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };
            var screen = monitor != IntPtr.Zero && GetMonitorInfoEx(monitor, ref monitorInfo)
                ? $"monitor={monitorInfo.Device} work_px={LayoutNativeRect(monitorInfo.WorkArea)}"
                : "monitor=unavailable";
            if (!string.IsNullOrWhiteSpace(monitorInfo.Device) && _lastPlayerBarMonitorDevice != monitorInfo.Device)
            {
                UiPerformanceTrace.Event("PLAYER_BAR_MONITOR_CHANGED",
                    $"source={_lastPlayerBarMonitorDevice ?? "startup"} destination={monitorInfo.Device} " +
                    $"dpi={LayoutNumber(dpi.PixelsPerInchX)}x{LayoutNumber(dpi.PixelsPerInchY)}");
                _lastPlayerBarMonitorDevice = monitorInfo.Device;
            }
            var nativeOverlay = _videoOverlayHandle != IntPtr.Zero && GetWindowRect(_videoOverlayHandle, out var overlayRect)
                ? LayoutNativeRect(overlayRect) : "unavailable";
            var root = $"mode={(_isFullscreen ? "fullscreen" : "windowed")} state={WindowState} {screen}" +
                $" player_dip={LayoutNumber(ActualWidth)}x{LayoutNumber(ActualHeight)}" +
                $" player_dpi={LayoutNumber(dpi.PixelsPerInchX)}x{LayoutNumber(dpi.PixelsPerInchY)}" +
                $" overlay_dpi={LayoutNumber(overlayDpi.PixelsPerInchX)}x{LayoutNumber(overlayDpi.PixelsPerInchY)}" +
                $" shell_margin={LayoutThickness(AppShell.Margin)}" +
                $" viewport=[{LayoutElement(VideoViewport)}] video_container=[{LayoutElement(VideoView)}]" +
                $" compositor=[{LayoutElement(VideoOverlay)}] overlay_hwnd_px={nativeOverlay}" +
                (overlay is null ? " overlay=absent" :
                    $" overlay_window_dip={LayoutNumber(overlay.ActualWidth)}x{LayoutNumber(overlay.ActualHeight)}" +
                    $" overlay_max_dip={LayoutNumber(overlay.MaxWidth)}x{LayoutNumber(overlay.MaxHeight)}" +
                    $" overlay_exempt={SecondaryWindowService.GetExempt(overlay)} content_alignment={overlay.HorizontalContentAlignment}/{overlay.VerticalContentAlignment}");
            LogPlayerLayoutChange("PLAYER_LAYOUT_ROOT", root, reason, ref _lastPlayerRootLayout);
            var top = LayoutBar(ToolBarHost);
            var bottom = LayoutBar(ControlsPanel);
            bottom += $" command_height_dip={LayoutNumber(BottomBarCustomLayoutGrid.CommandHeight)}" +
                $" required_content_height_dip={LayoutNumber(BottomBarCustomLayoutGrid.RequiredContentHeight)}" +
                $" content_height_dip={LayoutNumber(ControlsLayoutRoot.ActualHeight)}" +
                $" command_offset_dip={LayoutNumber(BottomBarCustomLayoutGrid.CenterOffset)}";
            if (BottomBarFreeLayoutCanvas.CurrentPlan is { } plan)
            {
                string Zone(Services.PlayerCommandZone zone)
                {
                    var commands = plan.Commands.Where(command => command.Zone == zone).ToArray();
                    return commands.Length == 0 ? "empty" :
                        $"x={LayoutNumber(commands.Min(command => command.X))},width=" +
                        LayoutNumber(commands.Max(command => command.X + command.Width) - commands.Min(command => command.X));
                }
                string Position(FrameworkElement element)
                {
                    if (!element.IsVisible || PresentationSource.FromVisual(element) is null) return "hidden";
                    var point = element.TranslatePoint(new Point(), BottomBarFreeLayoutCanvas);
                    return $"{LayoutNumber(point.X)},{LayoutNumber(point.Y)},width={LayoutNumber(element.ActualWidth)}";
                }
                bottom += $" density={plan.Density} rows_height_dip={LayoutNumber(plan.Height)} gap_dip={LayoutNumber(plan.Gap)}" +
                    $" commands=[{string.Join(",", plan.Commands.Select(command => command.Id))}]" +
                    $" left_zone=[{Zone(Services.PlayerCommandZone.Left)}] center_zone=[{Zone(Services.PlayerCommandZone.Center)}]" +
                    $" right_zone=[{Zone(Services.PlayerCommandZone.Right)}] center_target_dip={LayoutNumber(plan.CenterX)}" +
                    $" bounds_valid={plan.HasValidBounds} overlaps={plan.HasOverlaps} constraints={BottomBarFreeLayoutCanvas.ConstraintsSatisfied}" +
                    $" elapsed_dip=[{Position(ElapsedText)}] quit_dip=[{Position(QuitMediaButton)}] duration_dip=[{Position(DurationText)}]" +
                    $" percentage_dip=[{Position(VolumeInlineBarText)}]";
                Rect Bounds(FrameworkElement element) =>
                    element.IsVisible && BottomBarFreeLayoutCanvas.IsAncestorOf(element)
                        ? new Rect(element.TranslatePoint(new Point(), BottomBarFreeLayoutCanvas), element.RenderSize)
                        : Rect.Empty;
                bool Overlaps(FrameworkElement first, FrameworkElement second)
                {
                    var intersection = Rect.Intersect(Bounds(first), Bounds(second));
                    return !intersection.IsEmpty && intersection.Width > .001 && intersection.Height > .001;
                }
                var elapsedOverlap = Overlaps(ElapsedText, QuitMediaButton);
                var durationOverlap = Overlaps(DurationText, TrackSynchronizationButton);
                var slider = Bounds(InlineVolumeSlider);
                var percent = Bounds(VolumeInlineBarText);
                var volumeGap = slider.IsEmpty || percent.IsEmpty ? double.NaN : percent.Left - slider.Right;
                var transport = plan.Commands.Where(command => command.Zone == PlayerCommandZone.Center).ToArray();
                var exitBounds = Bounds(QuitMediaButton);
                var durationBounds = Bounds(DurationText);
                var exitTransportGap = exitBounds.IsEmpty || transport.Length == 0 ? double.NaN :
                    transport.Min(command => command.X) - exitBounds.Right;
                var transportDurationGap = durationBounds.IsEmpty || transport.Length == 0 ? double.NaN :
                    durationBounds.Left - transport.Max(command => command.X + command.Width);
                bottom += $" elapsed_exit_overlap={elapsedOverlap} duration_sync_overlap={durationOverlap}" +
                    $" elapsed_capacity_dip={LayoutNumber(ElapsedText.Width)} duration_capacity_dip={LayoutNumber(DurationText.Width)}" +
                    $" title_width_dip={LayoutNumber(NowPlayingTitleHost.ActualWidth)} volume_label_gap_dip={LayoutNumber(volumeGap)}" +
                    $" exit_transport_gap_dip={LayoutNumber(exitTransportGap)} transport_duration_gap_dip={LayoutNumber(transportDurationGap)}";
                System.Diagnostics.Debug.Assert(!elapsedOverlap && !durationOverlap,
                    "Player time bounds must not overlap Exit or Track Sync.");
                System.Diagnostics.Debug.Assert(double.IsNaN(volumeGap) ||
                    volumeGap >= -.001 && volumeGap <= PlayerControlMetrics.VolumeLabelGap + .001,
                    "Volume slider and percentage must share the standard gap.");
            }
            LogPlayerLayoutChange("PLAYER_TOPBAR_LAYOUT", top, reason, ref _lastPlayerTopBarLayout);
            LogPlayerLayoutChange("PLAYER_BOTTOMBAR_LAYOUT", bottom, reason, ref _lastPlayerBottomBarLayout);
            if (_playerLayoutFullscreenChanged)
                UiPerformanceTrace.Event("PLAYER_FULLSCREEN_LAYOUT_CHANGED", $"reason={reason} {root}");
            if (_playerLayoutDpiChanges.Count > 0)
                UiPerformanceTrace.Event("PLAYER_DPI_LAYOUT_CHANGED",
                    $"changes={string.Join(";", _playerLayoutDpiChanges.Order(StringComparer.Ordinal))} {root}");
        }
        catch (Exception error)
        {
            // Diagnostics must never interfere with playback or layout.
            UiPerformanceTrace.Event("PLAYER_LAYOUT_DIAGNOSTIC_FAILED", $"reason={reason} {error}");
        }
        finally
        {
            _playerLayoutFullscreenChanged = false;
            _playerLayoutDpiChanges.Clear();
        }
    }

    private static void LogPlayerLayoutChange(string operation, string layout, string reason, ref string? previous)
    {
        if (string.Equals(layout, previous, StringComparison.Ordinal)) return;
        previous = layout;
        UiPerformanceTrace.Event(operation, $"reason={reason} {layout}");
    }

    private string LayoutBar(FrameworkElement bar)
    {
        var gaps = "edges=unavailable";
        if (bar.Visibility != Visibility.Collapsed && PresentationSource.FromVisual(bar) is not null &&
            PresentationSource.FromVisual(VideoViewport) is not null)
        {
            var viewportStart = VideoViewport.PointToScreen(new Point());
            var viewportEnd = VideoViewport.PointToScreen(new Point(VideoViewport.ActualWidth, VideoViewport.ActualHeight));
            var start = bar.PointToScreen(new Point());
            var end = bar.PointToScreen(new Point(bar.ActualWidth, bar.ActualHeight));
            gaps = $"left_gap_px={LayoutNumber(start.X - viewportStart.X)} right_gap_px={LayoutNumber(viewportEnd.X - end.X)}" +
                $" bottom_gap_px={LayoutNumber(viewportEnd.Y - end.Y)}";
        }
        var translation = bar.RenderTransform as TranslateTransform;
        return $"{LayoutElement(bar)} row={System.Windows.Controls.Grid.GetRow(bar)}" +
            $" margin={LayoutThickness(bar.Margin)} alignment={bar.HorizontalAlignment}/{bar.VerticalAlignment}" +
            $" render_translation_dip={LayoutNumber(translation?.X ?? 0)},{LayoutNumber(translation?.Y ?? 0)}" +
            $" content_scale={LayoutNumber(ReferenceEquals(bar, ControlsPanel) ? 1 : _interfaceScale)} {gaps}";
    }

    private static string LayoutElement(FrameworkElement element)
    {
        var bounds = "screen_px=unavailable";
        if (PresentationSource.FromVisual(element) is not null)
        {
            var start = element.PointToScreen(new Point());
            var end = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            bounds = $"screen_px={LayoutNumber(start.X)},{LayoutNumber(start.Y)}," +
                $"{LayoutNumber(end.X - start.X)}x{LayoutNumber(end.Y - start.Y)}";
        }
        return $"size_dip={LayoutNumber(element.ActualWidth)}x{LayoutNumber(element.ActualHeight)}" +
            $" visibility={element.Visibility} {bounds}";
    }

    private static string LayoutNumber(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string LayoutThickness(Thickness value) =>
        $"{LayoutNumber(value.Left)},{LayoutNumber(value.Top)},{LayoutNumber(value.Right)},{LayoutNumber(value.Bottom)}";

    private static string LayoutNativeRect(NativeRect value) =>
        $"{value.Left},{value.Top},{value.Right - value.Left}x{value.Bottom - value.Top}";
}
