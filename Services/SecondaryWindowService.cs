using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FusePlayer.Services;

/// <summary>
/// The only opening/placement policy for user-facing secondary windows.
/// Win32 rectangles and positions stay in physical pixels; only WPF size limits
/// are converted using the secondary HWND's current per-monitor DPI.
/// </summary>
public static class SecondaryWindowService
{
    private const uint PlacementFlags = 0x0004 | 0x0010 | 0x0200;
    private const uint NoSize = 0x0001;
    private const int MarginDip = 12;
    private static readonly ConditionalWeakTable<Window, PlacementState> States = new();
    private static readonly HashSet<Window> OpenWindows = [];
    private static readonly List<Window> ModalWindows = [];
    private static int _nativeDialogDepth;
    private static bool _initialized;

    // The transparent player compositor is not a secondary user-facing window.
    public static readonly DependencyProperty ExemptProperty =
        DependencyProperty.RegisterAttached("Exempt", typeof(bool),
            typeof(SecondaryWindowService), new PropertyMetadata(false));
    public static bool GetExempt(DependencyObject value) => (bool)value.GetValue(ExemptProperty);
    public static void SetExempt(DependencyObject value, bool exempt) => value.SetValue(ExemptProperty, exempt);

    public static readonly DependencyProperty ManagedProperty =
        DependencyProperty.RegisterAttached("Managed", typeof(bool),
            typeof(SecondaryWindowService), new PropertyMetadata(false,
                (value, args) => { if (value is Window window && args.NewValue is true) Prepare(window); }));
    public static bool GetManaged(DependencyObject value) => (bool)value.GetValue(ManagedProperty);
    public static void SetManaged(DependencyObject value, bool managed) => value.SetValue(ManagedProperty, managed);

    // A content-sized dialog can provide its own body viewport. The central
    // work-area policy then constrains that body, never its title bar/footer.
    public static readonly DependencyProperty ContentViewportProperty = DependencyProperty.RegisterAttached(
        "ContentViewport", typeof(ScrollViewer), typeof(SecondaryWindowService), new PropertyMetadata(null));
    public static ScrollViewer? GetContentViewport(DependencyObject value) => (ScrollViewer?)value.GetValue(ContentViewportProperty);
    public static void SetContentViewport(DependencyObject value, ScrollViewer viewport) => value.SetValue(ContentViewportProperty, viewport);

    // Responsive shells own their bounded body/list scrolling. Do not wrap
    // their title bar and footer in the small-monitor fallback viewport.
    public static readonly DependencyProperty AdaptiveContentProperty = DependencyProperty.RegisterAttached(
        "AdaptiveContent", typeof(bool), typeof(SecondaryWindowService), new PropertyMetadata(false));
    public static bool GetAdaptiveContent(DependencyObject value) => (bool)value.GetValue(AdaptiveContentProperty);
    public static void SetAdaptiveContent(DependencyObject value, bool enabled) => value.SetValue(AdaptiveContentProperty, enabled);

    // Dynamic disclosure dialogs follow WPF's content height without being
    // recentered on their owner after every layout. Native sizing overrides
    // the automatic size for that opening only.
    public static readonly DependencyProperty StableContentHeightProperty = DependencyProperty.RegisterAttached(
        "StableContentHeight", typeof(bool), typeof(SecondaryWindowService), new PropertyMetadata(false));
    public static bool GetStableContentHeight(DependencyObject value) => (bool)value.GetValue(StableContentHeightProperty);
    public static void SetStableContentHeight(DependencyObject value, bool enabled) => value.SetValue(StableContentHeightProperty, enabled);

    // Opt-in opening sizes are fractions of the owner's monitor work area,
    // never a fixed desktop resolution. Subsequent resizes only clamp bounds.
    public static readonly DependencyProperty OpeningWidthRatioProperty = DependencyProperty.RegisterAttached(
        "OpeningWidthRatio", typeof(double), typeof(SecondaryWindowService), new PropertyMetadata(0d), ValidRatio);
    public static readonly DependencyProperty OpeningHeightRatioProperty = DependencyProperty.RegisterAttached(
        "OpeningHeightRatio", typeof(double), typeof(SecondaryWindowService), new PropertyMetadata(0d), ValidRatio);
    private static bool ValidRatio(object value) => value is double ratio && double.IsFinite(ratio) && ratio is >= 0 and <= 1;
    public static double GetOpeningWidthRatio(DependencyObject value) => (double)value.GetValue(OpeningWidthRatioProperty);
    public static void SetOpeningWidthRatio(DependencyObject value, double ratio) => value.SetValue(OpeningWidthRatioProperty, ratio);
    public static double GetOpeningHeightRatio(DependencyObject value) => (double)value.GetValue(OpeningHeightRatioProperty);
    public static void SetOpeningHeightRatio(DependencyObject value, double ratio) => value.SetValue(OpeningHeightRatioProperty, ratio);
    public static readonly DependencyProperty SizePreferenceKeyProperty = DependencyProperty.RegisterAttached(
        "SizePreferenceKey", typeof(string), typeof(SecondaryWindowService), new PropertyMetadata(""));
    public static string GetSizePreferenceKey(DependencyObject value) => (string)value.GetValue(SizePreferenceKeyProperty);
    public static void SetSizePreferenceKey(DependencyObject value, string key) => value.SetValue(SizePreferenceKeyProperty, key);
    private sealed record WindowSizePreference(double Width, double Height);
    private static Dictionary<string, WindowSizePreference>? _sizes;
    private static string SizePreferencesPath => Path.Combine(StorageRootService.Root, "window-sizes.json");
    private static Dictionary<string, WindowSizePreference> Sizes()
    {
        if (_sizes is not null) return _sizes;
        try { _sizes = File.Exists(SizePreferencesPath)
            ? JsonSerializer.Deserialize<Dictionary<string, WindowSizePreference>>(File.ReadAllText(SizePreferencesPath)) ?? [] : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { Trace("SECONDARY_WINDOW_SIZE_READ_FAILED", error.ToString()); _sizes = []; }
        return _sizes;
    }
    private static void SaveChosenSize(Window window, PlacementState state)
    {
        var key = GetSizePreferenceKey(window);
        if (!state.UserResized || key.Length == 0) return;
        var size = new WindowSizePreference(window.ActualWidth, window.ActualHeight);
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0) return;
        var temporary = SizePreferencesPath + ".tmp";
        try
        {
            var values = new Dictionary<string, WindowSizePreference>(Sizes()) { [key] = size };
            Directory.CreateDirectory(Path.GetDirectoryName(SizePreferencesPath)!);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, values); stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, SizePreferencesPath, overwrite: true);
            _sizes = values;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace("SECONDARY_WINDOW_SIZE_WRITE_FAILED", error.ToString()); }
    }

    public static bool HasOpenWindows => OpenWindows.Count > 0 || IsModalOpen;
    public static bool IsModalOpen => ModalWindows.Count > 0 || _nativeDialogDepth > 0;
    public static event Action? OpenWindowsChanged;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        // A safety net for future windows accidentally opened outside the API.
        // Current XAML windows opt in before HWND creation, not just at Loaded.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is not Window window || IsRootOrExempt(window)) return;
                Prepare(window);
                BeginOpen(window);
                Place(window, center: true);
            }));
    }

    private static bool IsRootOrExempt(Window window) =>
        GetExempt(window) || window is MainWindow or Controls.PlayerOverlayWindow ||
        ReferenceEquals(window, Application.Current?.MainWindow);

    // A Window's implicit style can register handlers before an attached
    // exemption is assigned. Check the role again at every placement boundary,
    // including callbacks already queued before the exemption changed.
    private static bool CanPlace(Window window, PlacementState state) =>
        state.IsRecoveryRoot || !IsRootOrExempt(window);

    public static void Prepare(Window window, Window? reference = null)
    {
        window.VerifyAccess();
        if (IsRootOrExempt(window)) return;
        var state = States.GetValue(window, value => new PlacementState(value));
        if (reference is not null) state.Reference = reference;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Topmost = false;
        var owner = ResolveOwner(reference);
        if (owner is not null && !ReferenceEquals(owner, window)) window.Owner = owner;
    }

    public static void Show(Window window, Window? reference = null)
    {
        Prepare(window, reference);
        BeginOpen(window);
        try
        {
            window.Show();
            EnsureInFront(window);
        }
        catch { EndOpen(window); throw; }
    }

    public static bool? ShowDialog(Window window, Window? reference = null)
    {
        if (window.IsVisible)
            throw new InvalidOperationException("Une fenêtre déjà visible ne peut pas devenir modale.");
        Prepare(window, reference);
        ModalWindows.Add(window);
        BeginOpen(window);
        try { return window.ShowDialog(); }
        finally
        {
            var modalChanged = ModalWindows.Remove(window);
            EndOpen(window, modalChanged);
        }
    }

    /// <summary>Emergency recovery is the root window, not an owned dialog.</summary>
    public static void ShowRoot(Window window)
    {
        SetExempt(window, true);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Topmost = false;
        var state = States.GetValue(window, value => new PlacementState(value));
        state.IsRecoveryRoot = true;
        window.Show();
        Place(window, center: true);
    }

    public static void EnsureInFront(Window window)
    {
        if (!window.IsVisible || GetExempt(window)) return;
        // Ownership establishes ordering relative to Fuse. Never HWND_TOPMOST.
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero) BringWindowToTop(handle);
    }

    public static void RecenterAfterLayout(Window window)
    {
        Prepare(window);
        if (window.IsLoaded) QueuePlacement(window, center: true);
    }

    private static Window? ResolveOwner(Window? reference)
    {
        var modal = ModalWindows.LastOrDefault(window => window.IsVisible);
        if (modal is not null) return modal;
        // A nested prompt must remain above its parent, including a disabled
        // modal window. The chain is still rooted in the main Fuse window.
        if (reference is { IsVisible: true } && !GetExempt(reference) &&
            !ReferenceEquals(reference, Application.Current?.MainWindow)) return reference;
        var main = Application.Current?.MainWindow;
        return main is not null && new WindowInteropHelper(main).Handle != IntPtr.Zero
            ? main : reference;
    }

    private static void BeginOpen(Window window)
    {
        if (GetExempt(window)) return;
        var state = States.GetValue(window, value => new PlacementState(value));
        state.CenterOnNextLayout = true;
        if (OpenWindows.Add(window)) OpenWindowsChanged?.Invoke();
    }

    private static void EndOpen(Window window, bool modalChanged = false)
    {
        // WPF can hide a modal window before Closed / ShowDialog returns.
        // Publish the end of the modal scope even if visibility already removed
        // it, so the player overlay and root's Z-order cannot stay suspended.
        var visibilityChanged = OpenWindows.Remove(window);
        if (visibilityChanged || modalChanged) OpenWindowsChanged?.Invoke();
    }

    private sealed class PlacementState
    {
        public Window? Reference;
        public bool Placing;
        public bool CenterOnNextLayout = true;
        public bool Queued;
        public bool Closed;
        public bool IsRecoveryRoot;
        public bool OpeningSizeApplied;
        public bool UserResized;
        public double OpeningWidth, OpeningHeight;
        public double MinWidth, MinHeight, MaxWidth, MaxHeight;
        public HwndSource? Source;
        public HwndSourceHook? Hook;
        public ScrollViewer? SmallScreenViewport;
        public FrameworkElement? OriginalContent;
        public double ContentMinWidth, ContentMinHeight;
        public bool InNativeSizeMove, NativeSizing;
        public (IntPtr Monitor, int Left, int Top)? ContentAnchor;
        public double PreferredWidth = double.NaN, PreferredManualHeight = double.NaN;
        public double ViewportWidth = double.NaN, ViewportLimit = double.NaN, ViewportChromeHeight;

        public PlacementState(Window window)
        {
            MinWidth = window.MinWidth; MinHeight = window.MinHeight;
            MaxWidth = window.MaxWidth; MaxHeight = window.MaxHeight;
            window.SourceInitialized += (_, _) =>
            {
                if (!CanPlace(window, this)) return;
                // Limits defined in XAML/constructors are now fully initialized.
                MinWidth = window.MinWidth; MinHeight = window.MinHeight;
                MaxWidth = window.MaxWidth; MaxHeight = window.MaxHeight;
                Source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                Hook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (GetStableContentHeight(window))
                    {
                        switch (message)
                        {
                            case 0x0231: // WM_ENTERSIZEMOVE
                                InNativeSizeMove = true;
                                NativeSizing = false;
                                break;
                            case 0x0214: // WM_SIZING: a move alone must not opt out of SizeToContent
                                NativeSizing = true;
                                break;
                            case 0x0232: // WM_EXITSIZEMOVE
                                InNativeSizeMove = false;
                                ContentAnchor = null;
                                if (NativeSizing && GetWindowRect(hwnd, out var chosen))
                                {
                                    var scale = WindowScale(hwnd);
                                    PreferredWidth = chosen.Width / scale;
                                    PreferredManualHeight = chosen.Height / scale;
                                }
                                NativeSizing = false;
                                break;
                        }
                    }
                    // WPF handles WM_DPICHANGED first. Re-clamp after layout;
                    // never mark that message handled or change its DPI policy.
                    if (message is 0x02E0 or 0x007E or 0x001A or 0x0232) QueuePlacement(window, center: false);
                    if (message == 0x0232 && window.ResizeMode == ResizeMode.CanResize &&
                        (Math.Abs(window.ActualWidth - OpeningWidth) > 1 || Math.Abs(window.ActualHeight - OpeningHeight) > 1))
                        UserResized = true;
                    return IntPtr.Zero;
                };
                Source?.AddHook(Hook);
                Place(window, center: true);
            };
            window.Loaded += (_, _) =>
            {
                if (!CanPlace(window, this)) return;
                if (!GetExempt(window)) BeginOpen(window);
                Place(window, center: true);
                CenterOnNextLayout = false;
            };
            window.SizeChanged += (_, _) =>
            {
                if (!Placing && window.IsLoaded)
                    QueuePlacement(window, CenterOnNextLayout ||
                        !GetStableContentHeight(window) && window.SizeToContent != SizeToContent.Manual);
            };
            window.StateChanged += (_, _) =>
            {
                if (GetStableContentHeight(window) && window.WindowState == WindowState.Normal)
                    QueuePlacement(window, center: false);
            };
            window.IsVisibleChanged += (_, _) =>
            {
                if (!window.IsVisible) EndOpen(window);
                else if (window.IsLoaded && !GetExempt(window))
                {
                    BeginOpen(window);
                    Place(window, center: true);
                }
            };
            window.Closed += (_, _) =>
            {
                SaveChosenSize(window, this);
                Closed = true;
                if (Hook is not null && Source is { IsDisposed: false }) Source.RemoveHook(Hook);
                Source = null;
                var modalChanged = ModalWindows.Remove(window);
                EndOpen(window, modalChanged);
            };
        }
    }

    private static void QueuePlacement(Window window, bool center)
    {
        if (!States.TryGetValue(window, out var state) || state.Closed || state.Placing ||
            state.InNativeSizeMove || !CanPlace(window, state)) return;
        state.CenterOnNextLayout |= center;
        if (state.Queued || window.Dispatcher.HasShutdownStarted) return;
        state.Queued = true;
        window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            state.Queued = false;
            if (state.Closed || !window.IsVisible || !CanPlace(window, state)) return;
            var shouldCenter = state.CenterOnNextLayout;
            state.CenterOnNextLayout = false;
            Place(window, shouldCenter);
        }));
    }

    private static void Place(Window window, bool center)
    {
        if (!States.TryGetValue(window, out var state) || state.Closed || state.Placing ||
            state.InNativeSizeMove || !CanPlace(window, state)) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var stableHeight = GetStableContentHeight(window);
        if (stableHeight && window.WindowState != WindowState.Normal) return;
        state.Placing = true;
        try
        {
            var reference = Application.Current?.MainWindow ?? state.Reference ?? window.Owner;
            var referenceHandle = reference is not null && !ReferenceEquals(reference, window)
                ? new WindowInteropHelper(reference).Handle : IntPtr.Zero;
            var monitorHandle = center && referenceHandle != IntPtr.Zero ? referenceHandle : handle;
            if (!TryGetWorkArea(monitorHandle, out var work, out var monitor)) return;
            if (center)
            {
                // Move the not-yet-rendered HWND onto the target monitor first.
                // Its own DPI, not the owner's DPI, now controls WPF dimensions.
                if (MonitorFromWindow(handle, 2) != MonitorFromWindow(monitorHandle, 2))
                    SetWindowPos(handle, IntPtr.Zero, work.Left, work.Top, 0, 0, PlacementFlags | NoSize);
            }
            var scale = stableHeight ? WindowScale(handle) : Math.Max(96u, GetDpiForWindow(handle)) / 96d;
            // Use the same rounded pixel gutter as the native clamp so the
            // content-sized HWND already fits, even with fractional DPI.
            var margin = stableHeight ? GetPlacementMargin(work, scale) / scale : MarginDip;
            var widthLimit = Math.Max(1, work.Width / scale - margin * 2);
            var heightLimit = Math.Max(1, work.Height / scale - margin * 2);
            if (stableHeight && double.IsNaN(state.PreferredWidth)) state.PreferredWidth = window.Width;
            FitOversizedContent(window, state, widthLimit, heightLimit);
            // Relax a dialog's minimum only if that minimum cannot fit this
            // monitor; retain the original constraints for the next monitor.
            window.MinWidth = Math.Min(state.MinWidth, widthLimit);
            var minimumHeight = stableHeight ? Math.Max(state.MinHeight, state.ViewportChromeHeight + 32) : state.MinHeight;
            window.MinHeight = Math.Min(minimumHeight, heightLimit);
            window.MaxWidth = Math.Max(window.MinWidth, Math.Min(state.MaxWidth, widthLimit));
            window.MaxHeight = Math.Max(window.MinHeight, Math.Min(state.MaxHeight, heightLimit));
            if (!state.OpeningSizeApplied)
            {
                var key = GetSizePreferenceKey(window);
                var saved = key.Length > 0 ? Sizes().GetValueOrDefault(key) : null;
                if (saved is not null && double.IsFinite(saved.Width) && double.IsFinite(saved.Height) && saved.Width > 0 && saved.Height > 0)
                {
                    window.Width = Math.Clamp(saved.Width, window.MinWidth, window.MaxWidth);
                    window.Height = Math.Clamp(saved.Height, window.MinHeight, window.MaxHeight);
                }
                else
                {
                    if (GetOpeningWidthRatio(window) is > 0 and var widthRatio)
                        window.Width = Math.Clamp(work.Width / scale * widthRatio, window.MinWidth, window.MaxWidth);
                    if (GetOpeningHeightRatio(window) is > 0 and var heightRatio)
                        window.Height = Math.Clamp(work.Height / scale * heightRatio, window.MinHeight, window.MaxHeight);
                }
                state.OpeningWidth = window.Width; state.OpeningHeight = window.Height;
                state.OpeningSizeApplied = true;
            }
            if (stableHeight)
            {
                if (double.IsFinite(state.PreferredWidth))
                    window.Width = Math.Clamp(state.PreferredWidth, window.MinWidth, window.MaxWidth);
                // WPF switches SizeToContent to Manual on native resizing.
                // Never assign a height during automatic content layout.
                if (window.SizeToContent == SizeToContent.Manual && double.IsFinite(state.PreferredManualHeight))
                    window.Height = Math.Clamp(state.PreferredManualHeight, window.MinHeight, window.MaxHeight);
            }
            else
            {
                if (!double.IsNaN(window.Width) && window.Width > window.MaxWidth) window.Width = window.MaxWidth;
                if (!double.IsNaN(window.Height) && window.Height > window.MaxHeight) window.Height = window.MaxHeight;
            }
            if (window.IsLoaded) window.UpdateLayout();
            var anchor = work;
            if (referenceHandle != IntPtr.Zero && !IsIconic(referenceHandle) &&
                GetWindowRect(referenceHandle, out var ownerBounds)) anchor = ownerBounds;
            var savedAnchor = stableHeight && !center && state.ContentAnchor is { } position && position.Monitor == monitor
                ? ((int Left, int Top)?)(position.Left, position.Top) : null;
            PlaceNative(handle, work, anchor, center, scale, savedAnchor);
            if (stableHeight && savedAnchor is null && GetWindowRect(handle, out var positioned))
                state.ContentAnchor = (monitor, positioned.Left, positioned.Top);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Trace("SECONDARY_WINDOW_PLACEMENT_FAILED",
                $"window={window.GetType().Name} error={error.Message}");
        }
        finally { state.Placing = false; }
    }

    private static void FitOversizedContent(Window window, PlacementState state,
        double widthLimit, double heightLimit)
    {
        // MaxHeight alone cannot keep the footer reachable in an Auto-row or
        // SizeToContent dialog: its natural content may extend below the HWND.
        // Add a viewport only when the screen cannot accommodate that content.
        // Normal-sized windows keep precisely their existing visual tree.
        var original = state.OriginalContent ?? window.Content as FrameworkElement;
        if (original is null) return;
        if (GetAdaptiveContent(window)) return;
        if (GetContentViewport(window) is { } body)
        {
            var stableHeight = GetStableContentHeight(window);
            var requestedWidth = stableHeight ? state.PreferredWidth : window.Width;
            var measuringWidth = double.IsFinite(requestedWidth) && requestedWidth > 0 ? requestedWidth : widthLimit;
            var width = Math.Max(1, Math.Min(
                stableHeight ? Math.Max(measuringWidth, state.MinWidth) : measuringWidth,
                Math.Min(state.MaxWidth, widthLimit)));
            var limit = Math.Min(state.MaxHeight, heightLimit);
            // Section expansion is already a WPF measure invalidation. Don't
            // reset the viewport or remeasure fixed chrome at every disclosure.
            if (stableHeight && width == state.ViewportWidth && limit == state.ViewportLimit) return;
            // Measure the actual fixed chrome, including borders and margins,
            // instead of subtracting a guessed height from the screen size.
            body.MaxHeight = 0;
            original.Measure(new Size(width, double.PositiveInfinity));
            var chromeHeight = original.DesiredSize.Height;
            body.MaxHeight = Math.Max(0, limit - chromeHeight);
            state.ViewportWidth = width;
            state.ViewportLimit = limit;
            state.ViewportChromeHeight = chromeHeight;
            original.Measure(new Size(width, double.PositiveInfinity));
            return;
        }
        var widthOverflow = state.MinWidth > widthLimit;
        var heightOverflow = state.MinHeight > heightLimit;
        if (window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight &&
            state.SmallScreenViewport is null)
        {
            var measuringWidth = !double.IsNaN(window.Width) ? window.Width : window.ActualWidth;
            if (measuringWidth <= 0) measuringWidth = widthLimit;
            original.Measure(new Size(Math.Min(measuringWidth, widthLimit), double.PositiveInfinity));
            heightOverflow |= original.DesiredSize.Height > heightLimit;
        }
        if (state.SmallScreenViewport is null && (widthOverflow || heightOverflow))
        {
            state.OriginalContent = original;
            state.ContentMinWidth = original.MinWidth;
            state.ContentMinHeight = original.MinHeight;
            window.Content = null; // Detach the existing logical child first.
            state.SmallScreenViewport = new ScrollViewer
            {
                Content = original,
                CanContentScroll = false,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Focusable = false
            };
            window.Content = state.SmallScreenViewport;
        }
        if (state.SmallScreenViewport is not null)
        {
            original.MinWidth = Math.Max(state.ContentMinWidth,
                widthOverflow ? state.MinWidth : 0);
            original.MinHeight = Math.Max(state.ContentMinHeight,
                heightOverflow ? state.MinHeight : 0);
            state.SmallScreenViewport.MaxWidth = widthLimit;
            state.SmallScreenViewport.MaxHeight = heightLimit;
        }
    }

    private static bool TryGetWorkArea(IntPtr handle, out NativeRect area) => TryGetWorkArea(handle, out area, out _);

    private static bool TryGetWorkArea(IntPtr handle, out NativeRect area, out IntPtr monitor)
    {
        monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        { area = info.WorkArea; return area.Width > 0 && area.Height > 0; }
        area = default;
        return false;
    }

    private static double WindowScale(IntPtr handle)
    {
        var dpi = GetDpiForWindow(handle);
        return (dpi == 0 ? 96 : dpi) / 96d;
    }

    private static int GetPlacementMargin(NativeRect work, double scale) =>
        Math.Min((int)Math.Ceiling(MarginDip * scale), Math.Min(work.Width, work.Height) / 4);

    private static void PlaceNative(IntPtr handle, NativeRect work, NativeRect anchor, bool center, double scale,
        (int Left, int Top)? preferredPosition = null)
    {
        if (!GetWindowRect(handle, out var bounds) || bounds.Width <= 0 || bounds.Height <= 0) return;
        var margin = GetPlacementMargin(work, scale);
        var width = Math.Min(bounds.Width, Math.Max(1, work.Width - 2 * margin));
        var height = Math.Min(bounds.Height, Math.Max(1, work.Height - 2 * margin));
        var left = center ? anchor.Left + (anchor.Width - width) / 2 : preferredPosition?.Left ?? bounds.Left;
        var top = center ? anchor.Top + (anchor.Height - height) / 2 : preferredPosition?.Top ?? bounds.Top;
        left = Math.Clamp(left, work.Left + margin, work.Right - margin - width);
        top = Math.Clamp(top, work.Top + margin, work.Bottom - margin - height);
        if (left != bounds.Left || top != bounds.Top || width != bounds.Width || height != bounds.Height)
        {
            if (!SetWindowPos(handle, IntPtr.Zero, left, top, width, height, PlacementFlags))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    public static bool? ShowDialog(CommonDialog dialog, Window? reference = null)
    {
        var owner = ResolveOwner(reference);
        using var scope = new NativeDialogScope(owner);
        return owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
    }

    public static MessageBoxResult ShowMessage(string message, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None) =>
        ShowMessage(null, message, caption, buttons, icon, defaultResult);

    public static MessageBoxResult ShowMessage(Window? reference, string message, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var owner = ResolveOwner(reference);
        using var scope = new NativeDialogScope(owner);
        return owner is null ? MessageBox.Show(message, caption, buttons, icon, defaultResult)
            : MessageBox.Show(owner, message, caption, buttons, icon, defaultResult);
    }

    private sealed class NativeDialogScope : IDisposable
    {
        private readonly HookProc _callback;
        private readonly IntPtr _hook;
        private IntPtr _positioned;
        public NativeDialogScope(Window? owner)
        {
            _nativeDialogDepth++;
            OpenWindowsChanged?.Invoke();
            // Hook only this UI thread and only the native dialog being opened.
            // HCBT_ACTIVATE runs before activation, avoiding a visible corner jump.
            _callback = (code, window, data) =>
            {
                if (code == 5 && _positioned == IntPtr.Zero)
                {
                    var className = new StringBuilder(64);
                    GetClassName(window, className, className.Capacity);
                    if (className.ToString() == "#32770")
                    {
                        _positioned = window;
                        try
                        {
                            var main = Application.Current?.MainWindow ?? owner;
                            var referenceHandle = main is null ? IntPtr.Zero : new WindowInteropHelper(main).Handle;
                            if (TryGetWorkArea(referenceHandle == IntPtr.Zero ? window : referenceHandle, out var work))
                            {
                                SetWindowPos(window, IntPtr.Zero, work.Left, work.Top, 0, 0, PlacementFlags | NoSize);
                                var anchor = work;
                                if (referenceHandle != IntPtr.Zero && !IsIconic(referenceHandle) &&
                                    GetWindowRect(referenceHandle, out var ownerBounds)) anchor = ownerBounds;
                                PlaceNative(window, work, anchor, true, Math.Max(96u, GetDpiForWindow(window)) / 96d);
                            }
                        }
                        catch (Exception error)
                        {
                            // Never propagate an exception through a native callback.
                            Trace("SECONDARY_WINDOW_PLACEMENT_FAILED", error.Message);
                        }
                    }
                }
                return CallNextHookEx(_hook, code, window, data);
            };
            _hook = SetWindowsHookEx(5, _callback, IntPtr.Zero, GetCurrentThreadId());
            if (_hook == IntPtr.Zero)
                Trace("SECONDARY_WINDOW_NATIVE_HOOK_FAILED", $"error={Marshal.GetLastWin32Error()}");
        }
        public void Dispose()
        {
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            GC.KeepAlive(_callback);
            _nativeDialogDepth--;
            OpenWindowsChanged?.Invoke();
        }
    }

    private static void Trace(string name, string details)
    {
        try { UiPerformanceTrace.Event(name, details); }
        catch (Exception)
        {
            // Recovery dialogs must still open when the configured storage
            // (and consequently its log directory) is not yet accessible.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public NativeRect Monitor, WorkArea; public uint Flags; }
    private delegate IntPtr HookProc(int code, IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int maxCount);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr window, IntPtr data);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
