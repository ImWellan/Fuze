using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>
/// One owner for the drawable bounds of a custom-chrome window. Windows can
/// maximize its HWND beyond the work area; that invisible frame is not usable
/// space for a WPF title bar. Never compensate individual controls for it.
/// </summary>
public sealed partial class WindowClientArea : Decorator
{
    public static readonly DependencyProperty IsFullscreenProperty = DependencyProperty.Register(
        nameof(IsFullscreen), typeof(bool), typeof(WindowClientArea),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    // The startup presentation follows the main HWND's outer rectangle while
    // itself being Normal. It must use the same safe bounds as its owner.
    public static readonly DependencyProperty IsMaximizedPresentationProperty = DependencyProperty.Register(
        nameof(IsMaximizedPresentation), typeof(bool), typeof(WindowClientArea),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public bool IsFullscreen { get => (bool)GetValue(IsFullscreenProperty); set => SetValue(IsFullscreenProperty, value); }
    public bool IsMaximizedPresentation { get => (bool)GetValue(IsMaximizedPresentationProperty); set => SetValue(IsMaximizedPresentationProperty, value); }
    public Thickness Insets { get; private set; }
    private HwndSource? _source;
    private bool _refreshQueued;
    private Size _childMeasure = Size.Empty;

    public WindowClientArea()
    {
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        PresentationSource.AddSourceChangedHandler(this, SourceChanged);
        Loaded += (_, _) => RefreshGeometry();
    }

    private void SourceChanged(object sender, SourceChangedEventArgs e)
    {
        if (_source is { IsDisposed: false }) _source.RemoveHook(WindowMessage);
        _source = e.NewSource as HwndSource;
        _source?.AddHook(WindowMessage);
        RefreshGeometry(requeryAfterNativeMessage: true);
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0047 && lParam != IntPtr.Zero)
        {
            var position = Marshal.PtrToStructure<NativeWindowPosition>(lParam);
            // A z-order-only operation is not a new layout. FRAMECHANGED can
            // change the client even with NOMOVE/NOSIZE and must still pass.
            if ((position.Flags & 0x0003) == 0x0003 && (position.Flags & 0x0020) == 0)
                return IntPtr.Zero;
        }
        // React to committed native geometry, including changes for which WPF
        // StateChanged precedes WM_WINDOWPOSCHANGED. No LayoutUpdated/polling.
        if (message is 0x0047 or 0x0005 or 0x02E0 or 0x007E or 0x001A or 0x031E or 0x031A)
            RefreshGeometry(requeryAfterNativeMessage: true);
        return IntPtr.Zero; // Never take ownership of chrome/input messages.
    }

    public void RefreshGeometry(bool requeryAfterNativeMessage = false)
    {
        var next = ReadInsets(RenderSize);
        if (Insets != next)
        {
            Insets = next;
            InvalidateMeasure();
            if (TryGetVisibleNativeBounds(out var client, out var window, out var work, out var frame, out var visible))
                UiPerformanceTrace.Event("WINDOW_CLIENT_SAFE_AREA",
                    $"hwnd={_source?.Handle} maximized={IsZoomed(_source?.Handle ?? IntPtr.Zero)} " +
                    $"fullscreen={IsFullscreen} dpi={VisualTreeHelper.GetDpi(this).PixelsPerInchX} " +
                    $"client_px={client} window_px={window} work_px={work} dwm_frame_px={frame} visible_px={visible} insets_dip={Insets}");
        }
        if (!requeryAfterNativeMessage || _refreshQueued || Dispatcher.HasShutdownStarted) return;
        _refreshQueued = true;
        // Requery after WM_DPICHANGED and WPF's native chrome processing have
        // completed, before the next significant presentation, not at idle.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() =>
        {
            _refreshQueued = false;
            RefreshGeometry();
        }));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Insets = ReadInsets(availableSize);
        var horizontal = Insets.Left + Insets.Right;
        var vertical = Insets.Top + Insets.Bottom;
        _childMeasure = InnerSize(availableSize);
        Child?.Measure(_childMeasure);
        return new Size((Child?.DesiredSize.Width ?? 0) + horizontal, (Child?.DesiredSize.Height ?? 0) + vertical);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        // Native DPI/chrome can commit between Measure and Arrange. Use ONE
        // final sample for both the child's measurement and its placement.
        var latest = ReadInsets(arrangeSize);
        Insets = latest;
        var inner = InnerSize(arrangeSize);
        if (_childMeasure != inner)
        {
            _childMeasure = inner;
            Child?.Measure(inner);
        }
        Child?.Arrange(new Rect(new Point(Insets.Left, Insets.Top), inner));
        return arrangeSize;
    }

    private Size InnerSize(Size available)
    {
        var width = Math.Max(0, available.Width - Insets.Left - Insets.Right);
        var height = Math.Max(0, available.Height - Insets.Top - Insets.Bottom);
        if (Insets != default)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            if (double.IsFinite(width)) width = Math.Floor(width * dpi.DpiScaleX + 1e-7) / dpi.DpiScaleX;
            if (double.IsFinite(height)) height = Math.Floor(height * dpi.DpiScaleY + 1e-7) / dpi.DpiScaleY;
        }
        return new Size(width, height);
    }

    private Thickness ReadInsets(Size availableSize)
    {
        var hwnd = _source?.Handle ?? IntPtr.Zero;
        if (IsFullscreen || hwnd == IntPtr.Zero || IsIconic(hwnd)) return default;
        // A transient failed native query must not expose the cropped frame
        // for one presentation. Retain the last safe bounds until remeasurement.
        if (!TryGetVisibleNativeBounds(out var client, out _, out _, out _, out var visible)) return Insets;
        var dpi = VisualTreeHelper.GetDpi(this);
        var origin = new Point(client.Left, client.Top);
        try { origin = PointToScreen(new Point()); }
        catch (InvalidOperationException) { /* Source not arranged yet: known native origin remains safe. */ }
        var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width * dpi.DpiScaleX : client.Width;
        var height = double.IsFinite(availableSize.Height) && availableSize.Height > 0
            ? availableSize.Height * dpi.DpiScaleY : client.Height;
        return CalculateInsets(new Rect(origin, new Size(width, height)), visible, dpi);
    }

    internal static Thickness CalculateInsets(Rect client, Rect work, DpiScale dpi) => new(
        InwardPixels(work.Left - client.Left) / dpi.DpiScaleX,
        InwardPixels(work.Top - client.Top) / dpi.DpiScaleY,
        InwardPixels(client.Right - work.Right) / dpi.DpiScaleX,
        InwardPixels(client.Bottom - work.Bottom) / dpi.DpiScaleY);

    // Round toward the drawable interior, never to the nearest pixel outside
    // it. Epsilon removes floating-point noise, not a physical safety margin.
    private static double InwardPixels(double value) => Math.Max(0, Math.Ceiling(value - 1e-7));

    internal bool TryGetNativeBounds(out Rect client, out Rect window, out Rect work)
    {
        client = window = work = Rect.Empty;
        var hwnd = _source?.Handle ?? IntPtr.Zero;
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var area) ||
            !GetWindowRect(hwnd, out var bounds) || monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
        var origin = new NativePoint();
        if (!ClientToScreen(hwnd, ref origin)) return false;
        client = new Rect(origin.X, origin.Y, Math.Max(0, area.Right - area.Left), Math.Max(0, area.Bottom - area.Top));
        window = ToRect(bounds);
        work = ToRect(info.Work);
        return true;
    }

    private static Rect ToRect(NativeRect value) => new(value.Left, value.Top,
        Math.Max(0, value.Right - value.Left), Math.Max(0, value.Bottom - value.Top));
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeWindowPosition { public IntPtr Window, InsertAfter; public int X, Y, Width, Height; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect area);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect area);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hwnd);
}
