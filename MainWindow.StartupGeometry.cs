using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _startupHomeFullscreen;
    internal bool IsApplicationFullscreen => _isFullscreen;

    internal void RequestStartupMaximizedWindow(bool retryNative = false)
    {
        WindowState = WindowState.Maximized;
        // The native retry is only for the existing, visible startup HWND.
        // The first show is handled entirely by InitialWindowPlacement.
        if (retryNative && IsVisible && _windowHandle != IntPtr.Zero && !IsZoomed(_windowHandle) && !IsIconic(_windowHandle))
            ShowWindow(_windowHandle, SwShowMaximized);
    }

    internal void CommitStartupHomeInput()
    {
        ApplicationStartup.Cancellation.ThrowIfCancellationRequested();
        _applicationStartupReady = true;
        AppShell.IsEnabled = true;
        AppShell.IsHitTestVisible = true;
        AppShell.ClearValue(System.Windows.Input.KeyboardNavigation.TabNavigationProperty);
        AppShell.ClearValue(System.Windows.Input.KeyboardNavigation.ControlTabNavigationProperty);
        AppShell.ClearValue(System.Windows.Input.KeyboardNavigation.DirectionalNavigationProperty);
        if (_startupHomeFullscreen) BringFullscreenWindowsAboveTaskbar();
    }

    internal async Task PrepareStartupFullscreenAsync(CancellationToken cancellation)
    {
        await WaitUntilStartupRestoredAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        // Use the library's fullscreen command while the opaque loading
        // surface is still up. Don't move to the preferred video monitor.
        if (!_isFullscreen) ToggleFullscreen(usePreferredVideoDisplay: false, startupHome: true);
        await Dispatcher.InvokeAsync(() =>
        {
            StartupRoot.UpdateLayout();
            QueueLibraryHomeCardResize("startup_fullscreen_viewport");
        }, DispatcherPriority.Loaded, cancellation);
        await Dispatcher.InvokeAsync(() => StartupRoot.UpdateLayout(), DispatcherPriority.ContextIdle, cancellation);
        await WaitUntilStartupRestoredAsync(cancellation);

        if (_isFullscreen && TryGetFullscreenBounds(out var screen) &&
            GetWindowRect(_windowHandle, out var actual) && actual.Equals(screen))
        {
            ApplicationStartup.SetContext("window.fullscreen", true);
            ApplicationStartup.Diagnostic("STARTUP_HOME_FULLSCREEN",
                $"hwnd={_windowHandle} monitor_px={screen.Left},{screen.Top},{screen.Right},{screen.Bottom} native_bounds_confirmed=true");
            return;
        }

        // If Windows could not apply the full monitor bounds, keep its last
        // usable restored/maximized geometry and leave the toolbar available.
        if (_isFullscreen) ToggleFullscreen();
        await Dispatcher.InvokeAsync(() => StartupRoot.UpdateLayout(), DispatcherPriority.ContextIdle, cancellation);
        ApplicationStartup.SetContext("window.fullscreen", false);
        ApplicationStartup.Diagnostic("STARTUP_HOME_FULLSCREEN_FALLBACK",
            $"hwnd={_windowHandle} state={WindowState} native_bounds_confirmed=false");
    }

    private sealed record StartupHomeGeometry(Rect Client, uint Dpi, Size Size,
        Thickness Insets, double Viewport, string? Cards, object RestoreGlyph, WindowState State);

    private StartupHomeGeometry? CaptureStartupHomeGeometry(bool requireMaximized, bool requireHome)
    {
        if (WindowState == WindowState.Minimized || !StartupRoot.IsMeasureValid || !StartupRoot.IsArrangeValid ||
            ActualWidth <= 0 || ActualHeight <= 0 ||
            !ChromeClientArea.TryGetNativeBounds(out var client, out _, out _)) return null;
        var dpi = VisualTreeHelper.GetDpi(this);
        var nativeDpi = GetDpiForWindow(_windowHandle);
        if (nativeDpi == 0 || IsZoomed(_windowHandle) != (WindowState == WindowState.Maximized) ||
            Math.Abs(dpi.PixelsPerInchX - nativeDpi) > 0.1 ||
            Math.Abs(dpi.PixelsPerInchY - nativeDpi) > 0.1 ||
            requireMaximized && (WindowState != WindowState.Maximized || !IsZoomed(_windowHandle) ||
                !Equals(MaximizeButton.Content, "\uE923"))) return null;
        if (TitleBar.Visibility == Visibility.Visible &&
            (TitleBar.ActualHeight <= 0 || WindowCloseCaption.ActualHeight <= 0)) return null;
        var viewport = LibraryHomeSectionsScrollViewer?.ViewportWidth ?? 0;
        if (requireHome && !_startupHomeDegraded && _libraryHomeLastRenderedSections is { Length: > 0 } &&
            (!TryGetLibraryHomeViewportWidth(out viewport) || _libraryHomeCardLayoutPending ||
                _libraryHomeCardResizeQueued || _libraryHomeRefreshQueued ||
                GetLibraryHomeCardLayoutKey(viewport) != _libraryHomeAppliedCardLayout)) return null;
        return new(client, nativeDpi, RenderSize, ChromeClientArea.Insets,
            double.IsFinite(viewport) ? viewport : 0, _libraryHomeAppliedCardLayout,
            MaximizeButton.Content, WindowState);
    }

    internal async Task WaitForStartupHomeGeometryAsync(bool requireMaximized, bool requireHome, CancellationToken cancellation)
    {
        // Bounded completed layout passes, not a guessed number of milliseconds.
        // A minimized window waits for user restoration without consuming passes.
        for (var pass = 0; pass < 4; pass++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (WindowState == WindowState.Minimized)
            {
                var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler state = (_, _) => { if (WindowState != WindowState.Minimized) restored.TrySetResult(); };
                StateChanged += state;
                try { state(this, EventArgs.Empty); await restored.Task.WaitAsync(cancellation); }
                finally { StateChanged -= state; }
            }
            await Dispatcher.InvokeAsync(() =>
            {
                TitleBar.UpdateMaximizeButton(WindowState == WindowState.Maximized);
                UpdateMaximizedWorkAreaInsets();
                if (_initialized) UpdateResponsiveInterfaceScale();
                StartupRoot.UpdateLayout();
                if (requireHome) QueueLibraryHomeCardResize("startup_maximized_viewport");
            }, DispatcherPriority.Loaded, cancellation);
            await Dispatcher.InvokeAsync(() => StartupRoot.UpdateLayout(), DispatcherPriority.ContextIdle, cancellation);
            var before = CaptureStartupHomeGeometry(requireMaximized, requireHome);
            await Dispatcher.InvokeAsync(StartupRoot.InvalidateVisual, DispatcherPriority.Render, cancellation);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, cancellation);
            var after = CaptureStartupHomeGeometry(requireMaximized, requireHome);
            if (before is not null && before == after)
            {
                await Task.Run(DwmFlush, cancellation).WaitAsync(cancellation);
                if (after != CaptureStartupHomeGeometry(requireMaximized, requireHome)) continue;
                ApplicationStartup.Diagnostic("STARTUP_MAXIMIZED_HOME_LAYOUT",
                    $"state={WindowState} native_maximized={IsZoomed(_windowHandle)} dpi={after!.Dpi} client={after.Client} " +
                    $"size={after.Size} columns={_libraryGridColumns} viewport={after.Viewport} cards={after.Cards} home={requireHome}");
                return;
            }
        }
        throw new InvalidOperationException($"La géométrie de démarrage n’est pas stabilisée : state={WindowState}, " +
            $"native_maximized={IsZoomed(_windowHandle)}, dpi={GetDpiForWindow(_windowHandle)}, " +
            $"size={ActualWidth}x{ActualHeight}, home={requireHome}.");
    }
}
