using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace FusePlayer.Controls;

public sealed partial class WindowClientArea
{
    private const int DwmExtendedFrameBounds = 9;
    private const int SizeFrameXMetric = 32, SizeFrameYMetric = 33, PaddedBorderMetric = 92;
    internal bool TryGetVisibleNativeBounds(out Rect client, out Rect window, out Rect work,
        out Rect frame, out Rect visible)
    {
        frame = visible = Rect.Empty;
        if (!TryGetNativeBounds(out client, out window, out work)) return false;
        visible = client;
        if (IsFullscreen) return true;
        var hwnd = _source!.Handle;
        // GetWindowRect/GetClientRect may include invisible native frame pixels.
        // DWM reports the actually visible outer frame, in PHYSICAL screen pixels.
        if (DwmGetWindowAttribute(hwnd, DwmExtendedFrameBounds, out var native, Marshal.SizeOf<NativeRect>()) == 0)
        {
            var candidate = ToRect(native);
            var dpi = GetDpiForWindow(hwnd);
            var borderX = GetSystemMetricsForDpi(SizeFrameXMetric, dpi) + GetSystemMetricsForDpi(PaddedBorderMetric, dpi);
            var borderY = GetSystemMetricsForDpi(SizeFrameYMetric, dpi) + GetSystemMetricsForDpi(PaddedBorderMetric, dpi);
            // A compositor sample from the OLD resize/monitor is not a new
            // layout constraint. Accept only frame-sized insets of this HWND.
            if (candidate.Width > 0 && candidate.Height > 0 && window.Contains(candidate) &&
                candidate.Left - window.Left <= borderX && window.Right - candidate.Right <= borderX &&
                candidate.Top - window.Top <= borderY && window.Bottom - candidate.Bottom <= borderY)
            {
                frame = candidate;
                visible.Intersect(frame);
            }
        }
        if (IsZoomed(hwnd) || IsMaximizedPresentation) visible.Intersect(work);
        return !visible.IsEmpty && visible.Width > 0 && visible.Height > 0;
    }

    internal static Rect ScreenBounds(FrameworkElement element, Rect local)
    {
        if (local.IsEmpty) return Rect.Empty;
        return new Rect(element.PointToScreen(local.TopLeft), element.PointToScreen(local.BottomRight));
    }

    /// <summary>Physical client/frame AND WPF ancestor clips. This is a
    /// diagnostic, not an extra clip or a per-button corrective translation.</summary>
    internal static bool IsFullyVisible(FrameworkElement element, Rect nativeVisible,
        out Rect bounds, out Rect visible, out string clipDescription)
    {
        bounds = ScreenBounds(element, new Rect(element.RenderSize));
        visible = Rect.Intersect(bounds, nativeVisible);
        if (nativeVisible.IsEmpty) { clipDescription = "native geometry unavailable"; return false; }
        // Only floating-point tolerance (one millionth of a physical pixel).
        // The former one-pixel allowance could hide a real clipping defect.
        var allowed = nativeVisible;
        allowed.Inflate(1e-6, 1e-6);
        var contained = !bounds.IsEmpty && allowed.Contains(bounds);
        var clips = new List<string>();
        for (Visual? ancestor = element; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor) as Visual)
        {
            if (ancestor is not FrameworkElement parent || VisualTreeHelper.GetClip(parent) is not { } clip) continue;
            var clipBounds = ScreenBounds(parent, clip.Bounds);
            visible.Intersect(clipBounds);
            var localBounds = ReferenceEquals(parent, element) ? new Rect(element.RenderSize)
                : element.TransformToAncestor(parent).TransformBounds(new Rect(element.RenderSize));
            var detail = clip.FillContainsWithDetail(new RectangleGeometry(localBounds), 1e-6, ToleranceType.Absolute);
            contained &= detail == IntersectionDetail.FullyContains;
            clips.Add($"{parent.GetType().Name}#{parent.Name}:{clipBounds}/{detail}");
        }
        clipDescription = clips.Count > 0 ? string.Join(";", clips) : "none";
        return contained;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect value, int size);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
