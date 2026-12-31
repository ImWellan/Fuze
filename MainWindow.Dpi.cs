using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _chromeDpiDiagnosticQueued;
    private string _chromeDpiDiagnosticReason = "loaded";

    private void TitleBar_OnLoaded(object sender, RoutedEventArgs e) =>
        QueueChromeDpiDiagnostics("loaded");

    private void TitleBar_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        QueueChromeDpiDiagnostics("title-size");

    private void QueueChromeDpiDiagnostics(string reason)
    {
        if (!UiPerformanceTrace.IsEnabled || _isClosing || Dispatcher.HasShutdownStarted) return;
        _chromeDpiDiagnosticReason = reason;
        if (_chromeDpiDiagnosticQueued) return;
        _chromeDpiDiagnosticQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            _chromeDpiDiagnosticQueued = false;
            if (_isClosing || !IsLoaded || WindowState == WindowState.Minimized) return;
            var dpi = VisualTreeHelper.GetDpi(TitleBar);
            var nativeDpi = _windowHandle != IntPtr.Zero ? GetDpiForWindow(_windowHandle) : 0;
            var nativeKnown = ChromeClientArea.TryGetVisibleNativeBounds(out var client, out var window, out var work,
                out var frame, out var nativeVisible);
            var chromePolicy = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            var titleBounds = TitleBar.IsVisible && TitleBar.ActualWidth > 0 && TitleBar.ActualHeight > 0
                ? new Rect(TitleBar.PointToScreen(new Point()),
                    TitleBar.PointToScreen(new Point(TitleBar.ActualWidth, TitleBar.ActualHeight)))
                : Rect.Empty;
            var contained = true;
            var titleVisible = titleBounds.IsEmpty || !nativeKnown ? Rect.Empty : Rect.Intersect(titleBounds, nativeVisible);
            string Caption(Button button)
            {
                var chrome = FindChrome(button);
                var detail = $"{button.Name}:{button.ActualWidth:0.##}x{button.ActualHeight:0.##}";
                if (TitleBar.IsVisible && !titleBounds.IsEmpty && nativeKnown)
                {
                    contained &= WindowClientArea.IsFullyVisible(button, titleVisible,
                        out var hit, out var visible, out var clips);
                    detail += $",hit_px={hit},visible_px={visible},clips=[{clips}]";
                    if (chrome is not null)
                    {
                        contained &= WindowClientArea.IsFullyVisible(chrome, titleVisible,
                            out var visual, out var visualVisible, out var visualClips);
                        var ink = WindowClientArea.ScreenBounds(chrome, VisualTreeHelper.GetDescendantBounds(chrome));
                        var allowed = hit;
                        allowed.Inflate(1e-6, 1e-6);
                        contained &= ink.IsEmpty || allowed.Contains(ink);
                        detail += $",visual_px={visual},visual_visible_px={visualVisible},ink_px={ink},visual_clips=[{visualClips}]";
                    }
                }
                return detail;
            }
            var captions = $"{Caption(WindowMinimizeCaption)};{Caption(MaximizeButton)};{Caption(WindowCloseCaption)}";
            if (!titleBounds.IsEmpty && nativeKnown)
            {
                contained &= WindowClientArea.IsFullyVisible(TitleBar, nativeVisible, out _, out _, out _);
                contained &= WindowClientArea.IsFullyVisible(WindowBrandLogo, titleVisible, out _, out _, out _);
            }
            UiPerformanceTrace.Event("WINDOW_CHROME_DPI",
                $"reason={_chromeDpiDiagnosticReason} hwnd={_windowHandle} native_dpi={nativeDpi} " +
                $"wpf_dpi={dpi.PixelsPerInchX:0.##}/{dpi.PixelsPerInchY:0.##} pixels_per_dip={dpi.PixelsPerDip:0.###} " +
                $"visibility={TitleBar.Visibility} row_dip={TitleRow.ActualHeight:0.##} header_dip={TitleBar.RenderSize} " +
                $"header_px={TitleBar.ActualWidth * dpi.DpiScaleX:0.##}x{TitleBar.ActualHeight * dpi.DpiScaleY:0.##} " +
                $"logo_dip={WindowBrandLogo.RenderSize} caption_host_dip={WindowCaptionButtons.RenderSize} " +
                $"state={WindowState} fullscreen={_isFullscreen} native_maximized={IsZoomed(_windowHandle)} " +
                $"client_px={client} window_px={window} work_px={work} dwm_frame_px={frame} native_visible_px={nativeVisible} " +
                $"title_px={titleBounds} title_visible_px={titleVisible} title_border_dip={TitleBar.BorderThickness} " +
                $"safe_insets_dip={ChromeClientArea.Insets} caption_height={chromePolicy?.CaptionHeight} " +
                $"resize_border={chromePolicy?.ResizeBorderThickness} glass={chromePolicy?.GlassFrameThickness} " +
                $"children_contained={contained} captions=[{captions}]");
            if (!contained)
                UiPerformanceTrace.Event("WINDOW_CHROME_CONTAINMENT_VIOLATION",
                    $"state={WindowState} title_px={titleBounds} title_visible_px={titleVisible} client_px={client} work_px={work} captions=[{captions}]");
            System.Diagnostics.Debug.Assert(contained,
                "CaptionButtonBounds must be contained in TopBarVisibleBounds; see WINDOW_CHROME_CONTAINMENT_VIOLATION.");
        }));
    }

    private static ButtonChrome? FindChrome(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ButtonChrome chrome) return chrome;
            if (FindChrome(child) is { } nested) return nested;
        }
        return null;
    }
}
