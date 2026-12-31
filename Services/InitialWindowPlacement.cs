using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FusePlayer.Services;

// Local geometry only: no theme, session, catalogue or video-fullscreen state.
internal sealed record InitialWindowState(string Monitor, bool Maximized,
    double Left, double Top, double Width, double Height);

internal static class InitialWindowPlacement
{
    // Display placement is machine-local bootstrap data, not part of a library
    // or portable settings export, and must not wait for a storage migration.
    private static string StatePath => Path.Combine(StorageRootService.AppDataRoot, "window-state.json");

    internal static InitialWindowState? Load()
    {
        string statePath;
        try { statePath = StatePath; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { UiPerformanceTrace.Event("STARTUP_WINDOW_STATE_FALLBACK", error.GetType().Name); return null; }
        foreach (var path in new[] { statePath, statePath + ".bak" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                if (new FileInfo(path).Length > 16_384) continue; // This envelope is only a few hundred bytes.
                var state = JsonSerializer.Deserialize<InitialWindowState>(File.ReadAllText(path));
                if (state is not null && Valid(state)) return state;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { UiPerformanceTrace.Event("STARTUP_WINDOW_STATE_FALLBACK", $"file={Path.GetFileName(path)} cause={error.GetType().Name}"); }
        }
        return null;
    }

    private static bool Valid(InitialWindowState state) =>
        double.IsFinite(state.Left) && double.IsFinite(state.Top) &&
        double.IsFinite(state.Width) && double.IsFinite(state.Height) &&
        state.Width >= 100 && state.Height >= 100 && state.Width <= 100_000 && state.Height <= 100_000;

    internal static void Restore(Window window, InitialWindowState? saved)
    {
        window.VerifyAccess();
        void Trace(string step, string detail)
        {
            if (Application.Current is FusePlayer.App app)
            {
                app.StartupCoordinator.SetContext("window.substep", step);
                app.StartupCoordinator.SetContext("window." + step, detail);
                app.StartupCoordinator.Diagnostic("STARTUP_WINDOW_SUBSTEP", $"step={step} {detail}");
            }
        }
        Trace("RestoreBounds", $"requested={saved} visible={window.IsVisible}");
        try { RestoreCore(window, saved is not null && Valid(saved) ? saved : null, Trace); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or Win32Exception or ExternalException)
        {
            Trace("RestoreBoundsFallback", $"requested={saved} error={error}");
            // Preserve the invalid preference/diagnostic. Never rewrite it as
            // though the user had explicitly selected this fallback geometry.
            // No retry with the same monitor, bounds or saved scaling.
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowActivated = true;
            window.MinWidth = 0;
            window.MinHeight = 0;
            window.Width = 1280;
            window.Height = 748;
            window.WindowState = WindowState.Maximized;
            Trace("ApplyWindowState", "fallback=windows_safe state=Maximized show_activated=true");
        }
    }

    private static void RestoreCore(Window window, InitialWindowState? saved, Action<string, string> trace)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        // WPF rejects an initially Maximized window with ShowActivated=false.
        // Activation is not geometry: the opaque startup owner stays above it.
        window.ShowActivated = true;
        window.WindowState = WindowState.Normal;
        trace("ResolveMonitor", $"requested={saved?.Monitor ?? "default"}");
        var monitors = Monitors();
        monitors.RemoveAll(m => m.Info.Work.Right <= m.Info.Work.Left || m.Info.Work.Bottom <= m.Info.Work.Top);
        var target = monitors.FirstOrDefault(item => string.Equals(item.Device, saved?.Monitor, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            target = monitors.FirstOrDefault(item => (item.Info.Flags & 1) != 0) ?? monitors.FirstOrDefault();
        }
        if (target is null) throw new Win32Exception("Aucun moniteur exploitable ; géométrie Windows de secours nécessaire.");
        trace("ResolveMonitor", $"target={target.Device} work_px={target.Info.Work.Left},{target.Info.Work.Top},{target.Info.Work.Right},{target.Info.Work.Bottom} saved={saved}");

        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var work = target.Info.Work;
        // Seed the HIDDEN HWND on its final monitor. This delivers WM_DPICHANGED
        // before converting any persisted DIP bounds to native screen pixels.
        trace("ApplyDpi", $"hwnd={hwnd} target={target.Device} hidden={!window.IsVisible}");
        if (!SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0, 0x0001 | 0x0004 | 0x0010))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Placement sur le moniteur cible refusé.");
        var nativeDpi = GetDpiForWindow(hwnd);
        var scale = nativeDpi > 0 ? nativeDpi / 96d : VisualTreeHelper.GetDpi(window).DpiScaleX;
        if (!double.IsFinite(scale) || scale <= 0) throw new InvalidOperationException("DPI de fenêtre invalide.");
        trace("ApplyDpi", $"hwnd={hwnd} dpi={nativeDpi} effective_scale={scale} source=current_window");
        var workWidth = Math.Max(1, (work.Right - work.Left) / scale);
        var workHeight = Math.Max(1, (work.Bottom - work.Top) / scale);
        window.MinWidth = Math.Min(window.MinWidth, workWidth);
        window.MinHeight = Math.Min(window.MinHeight, workHeight);
        var width = Math.Clamp(saved?.Width ?? 1280, window.MinWidth, workWidth);
        var height = Math.Clamp(saved?.Height ?? 748, window.MinHeight, workHeight);
        var left = Math.Clamp(saved?.Left ?? (workWidth - width) / 2, 0, workWidth - width);
        var top = Math.Clamp(saved?.Top ?? (workHeight - height) / 2, 0, workHeight - height);
        trace("RestoreBounds", $"property=Width/Height/normal_bounds dip={left},{top},{width},{height} monitor={target.Device} dpi={nativeDpi}");
        window.Width = width;
        window.Height = height;
        if (!SetWindowPos(hwnd, IntPtr.Zero,
            work.Left + (int)Math.Round(left * scale), work.Top + (int)Math.Round(top * scale),
            (int)Math.Round(width * scale), (int)Math.Round(height * scale), 0x0004 | 0x0010))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Application des dimensions restaurées refusée.");
        // Remember the monitor and restored size, not whether the last session
        // ended in a small window. The main shell starts maximized on that
        // monitor from its first Show; do not reveal the hidden HWND here.
        window.WindowState = WindowState.Maximized;
        trace("ApplyWindowState", $"requested=Maximized previous={saved?.Maximized.ToString() ?? "none"} applied={window.WindowState} visible={window.IsVisible} show_activated={window.ShowActivated}");
        UiPerformanceTrace.Event("STARTUP_WINDOW_RESTORED",
            $"hwnd={hwnd} monitor={target.Device} dpi={nativeDpi} saved={saved?.Maximized.ToString() ?? "default"} " +
            $"applied={window.WindowState} normal_dip={left},{top},{width},{height} visible={window.IsVisible}");
    }

    internal static InitialWindowState? Capture(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var monitor = Monitors().FirstOrDefault(item => item.Handle == MonitorFromWindow(hwnd, 2));
        if (hwnd == IntPtr.Zero || monitor is null) return null;
        var placement = new Placement { Length = Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(hwnd, ref placement)) return null;
        var bounds = placement.Normal;
        // WINDOWPLACEMENT is in WORKSPACE coordinates, not screen coordinates.
        // Account for taskbars at the top/left before forming monitor-relative DIPs.
        bounds.Left += monitor.Info.Work.Left - monitor.Info.Monitor.Left;
        bounds.Right += monitor.Info.Work.Left - monitor.Info.Monitor.Left;
        bounds.Top += monitor.Info.Work.Top - monitor.Info.Monitor.Top;
        bounds.Bottom += monitor.Info.Work.Top - monitor.Info.Monitor.Top;
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96d : VisualTreeHelper.GetDpi(window).DpiScaleX;
        var state = new InitialWindowState(monitor.Device,
            IsZoomed(hwnd) || window.WindowState == WindowState.Maximized || IsIconic(hwnd) && (placement.Flags & 2) != 0,
            (bounds.Left - monitor.Info.Work.Left) / scale, (bounds.Top - monitor.Info.Work.Top) / scale,
            (bounds.Right - bounds.Left) / scale, (bounds.Bottom - bounds.Top) / scale);
        return Valid(state) ? state : null;
    }

    internal static async Task SaveAsync(InitialWindowState? state)
    {
        if (state is null || !Valid(state)) return;
        await Task.Run(() =>
        {
            var path = StatePath;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(temporary, JsonSerializer.Serialize(state));
                if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { UiPerformanceTrace.Event("WINDOW_STATE_SAVE_FAILED", error.ToString()); }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { UiPerformanceTrace.Event("WINDOW_STATE_TEMP_CLEANUP_FAILED", error.GetType().Name); }
            }
        });
    }

    private sealed record Display(IntPtr Handle, MonitorInfo Info) { internal string Device => Info.Device; }
    private static List<Display> Monitors()
    {
        var result = new List<Display>();
        bool Collect(IntPtr handle, IntPtr dc, ref NativeRect bounds, IntPtr data)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = "" };
            if (GetMonitorInfo(handle, ref info)) result.Add(new Display(handle, info));
            return true;
        }
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Collect, IntPtr.Zero);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Placement { public int Length, Flags, Show; public NativePoint Min, Max; public NativeRect Normal; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, ref NativeRect bounds, IntPtr data);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement placement);
    [DllImport("user32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
