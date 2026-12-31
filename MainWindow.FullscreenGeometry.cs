using System.Runtime.InteropServices;
using System.Windows;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private const int WmWindowPosChanging = 0x0046;
    private const int DwmTransitionsForceDisabled = 3;
    private NativeRect? _fullscreenNativeBounds;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowPosition
    {
        public IntPtr Window;
        public IntPtr InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    private bool TryGetFullscreenBounds(out NativeRect bounds)
    {
        bounds = default;
        if (_windowHandle == IntPtr.Zero) return false;
        var monitor = MonitorFromWindow(_windowHandle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
        bounds = info.Monitor;
        return true;
    }

    private bool ApplyFullscreenNativeBounds(NativeRect bounds, IntPtr zOrder, bool entering,
        bool preserveZOrder = false)
    {
        // Windows restores the old normal rectangle while leaving WS_MAXIMIZE.
        // Keep that intermediate native placement on the final monitor instead.
        // The original restore rectangle is already saved by ToggleFullscreen.
        var restoring = WindowState != WindowState.Normal || IsZoomed(_windowHandle);
        var disableTransitions = 1;
        var suppressAnimation = restoring && DwmSetWindowAttribute(_windowHandle,
            DwmTransitionsForceDisabled, ref disableTransitions, sizeof(int)) >= 0;
        var previousBounds = _fullscreenNativeBounds;
        _fullscreenNativeBounds = bounds;
        try
        {
            if (WindowState != WindowState.Normal)
                WindowState = WindowState.Normal;
            if (IsZoomed(_windowHandle))
                ShowWindow(_windowHandle, SwRestore);
            if (entering)
                ResizeMode = ResizeMode.NoResize;
            var flags = SwpNoActivate | SwpNoOwnerZOrder | SwpFrameChanged;
            if (preserveZOrder) flags |= SwpNoZOrder;
            var applied = SetWindowPos(_windowHandle, zOrder, bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                flags);
            UiPerformanceTrace.Event("PLAYER_FULLSCREEN_NATIVE_BOUNDS",
                $"entry={entering} restored_native_state={restoring} applied={applied} " +
                $"monitor_px={bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}");
            return applied;
        }
        finally
        {
            _fullscreenNativeBounds = previousBounds;
            if (suppressAnimation)
            {
                var enableTransitions = 0;
                DwmSetWindowAttribute(_windowHandle, DwmTransitionsForceDisabled, ref enableTransitions, sizeof(int));
            }
        }
    }

    private void KeepFullscreenBoundsDuringNativePlacement(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero || _fullscreenNativeBounds is not { } bounds) return;
        var placement = Marshal.PtrToStructure<NativeWindowPosition>(pointer);
        const uint preserveGeometry = SwpNoMove | SwpNoSize;
        if ((placement.Flags & preserveGeometry) == preserveGeometry) return; // z-order only
        placement.X = bounds.Left;
        placement.Y = bounds.Top;
        placement.Width = bounds.Right - bounds.Left;
        placement.Height = bounds.Bottom - bounds.Top;
        placement.Flags &= ~preserveGeometry;
        Marshal.StructureToPtr(placement, pointer, fDeleteOld: false);
    }
}
