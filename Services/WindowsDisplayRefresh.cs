using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FusePlayer.Services;

/// <summary>
/// The only Windows display writer. DXGI enumerates supported rational rates;
/// CCD applies a temporary rate with every current source/layout held fixed.
/// No registry persistence, resolution fallback, HDR toggle or driver options.
/// </summary>
internal static class WindowsDisplayRefresh
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rate
    {
        public uint Numerator, Denominator;
        public readonly double Hz => Denominator == 0 ? 0 : (double)Numerator / Denominator;
        public readonly bool Same(Rate other) => Math.Abs(Hz - other.Hz) < .002;
        public override readonly string ToString() => $"{Hz:0.###} Hz ({Numerator}/{Denominator})";
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Size { public uint Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Signal
    {
        public ulong PixelRate;
        public Rate HSync, VSync;
        public Size Active, Total;
        public uint Standard, Scanline;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct SourceMode
    {
        public uint Width, Height, PixelFormat;
        public Point Position;
    }
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct Mode
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public Signal Signal;
        [FieldOffset(16)] public SourceMode Source;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct SourcePath { public Luid Adapter; public uint Id, ModeIndex, Status; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct TargetPath
    {
        public Luid Adapter;
        public uint Id, ModeIndex, Technology, Rotation, Scaling;
        public Rate Refresh;
        public uint Scanline, Available, Status;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayPath { public SourcePath Source; public TargetPath Target; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public uint Type, Size; public Luid Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public Header Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ColorInfo { public Header Header; public uint Flags, Encoding, Bits; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public Rect Bounds;
        public int Attached;
        public uint Rotation;
        public IntPtr Monitor;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiMode
    {
        public uint Width, Height;
        public Rate Rate;
        public uint Format, Scanline, Scaling;
    }

    internal sealed record Display(string Id, string Name, string GdiName, int Index,
        SourceMode Source, Signal Signal, uint Rotation, uint Scaling,
        uint ColorFlags, uint ColorEncoding, uint ColorBits, bool Primary)
    {
        public Rate Refresh => Signal.VSync;
        public bool GeometryMatches(Display other) =>
            Id.Equals(other.Id, StringComparison.OrdinalIgnoreCase) &&
            Source.Width == other.Source.Width && Source.Height == other.Source.Height &&
            Source.Position.X == other.Source.Position.X && Source.Position.Y == other.Source.Position.Y &&
            Signal.Active.Width == other.Signal.Active.Width && Signal.Active.Height == other.Signal.Active.Height &&
            Signal.Scanline == other.Signal.Scanline &&
            Source.PixelFormat == other.Source.PixelFormat && Rotation == other.Rotation &&
            Scaling == other.Scaling && (ColorFlags & 14) == (other.ColorFlags & 14) &&
            ColorEncoding == other.ColorEncoding && ColorBits == other.ColorBits;
        public bool SameMode(Display other) => GeometryMatches(other) && Refresh.Same(other.Refresh);
    }
    internal sealed record Configuration(DisplayPath[] Paths, Mode[] Modes, Display[] Displays);

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths,
        [Out] DisplayPath[] pathArray, ref uint modes, [Out] Mode[] modeArray, IntPtr topology);
    [DllImport("user32.dll")] private static extern int SetDisplayConfig(uint paths, DisplayPath[] pathArray,
        uint modes, Mode[] modeArray, uint flags);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetTargetName(ref TargetName packet);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetSourceName(ref SourceName packet);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetColor(ref ColorInfo packet);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory(ref Guid iid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumObject(IntPtr owner, uint index, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescription(IntPtr output, out OutputDesc description);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetModes(IntPtr output, uint format, uint flags, ref uint count, IntPtr modes);

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    internal static Configuration Read()
    {
        // Monitor hot-plug can change the required buffer sizes between calls.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Check(GetDisplayConfigBufferSizes(2, out var pathCount, out var modeCount));
            var paths = new DisplayPath[pathCount];
            var modes = new Mode[modeCount];
            var result = QueryDisplayConfig(2, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == 122) continue;
            Check(result);
            Array.Resize(ref paths, (int)pathCount);
            Array.Resize(ref modes, (int)modeCount);
            var displays = new List<Display>();
            for (var i = 0; i < paths.Length; i++)
            {
                var path = paths[i];
                if (path.Target.Available == 0 || path.Source.ModeIndex >= modes.Length ||
                    path.Target.ModeIndex >= modes.Length) continue;
                var target = new TargetName { Header = new Header { Type = 2,
                    Size = (uint)Marshal.SizeOf<TargetName>(), Adapter = path.Target.Adapter, Id = path.Target.Id } };
                var source = new SourceName { Header = new Header { Type = 1,
                    Size = (uint)Marshal.SizeOf<SourceName>(), Adapter = path.Source.Adapter, Id = path.Source.Id } };
                if (GetTargetName(ref target) != 0 || GetSourceName(ref source) != 0 ||
                    string.IsNullOrWhiteSpace(target.DevicePath)) continue;
                var color = new ColorInfo { Header = new Header { Type = 9,
                    Size = (uint)Marshal.SizeOf<ColorInfo>(), Adapter = path.Target.Adapter, Id = path.Target.Id } };
                var colorResult = GetColor(ref color);
                var sourceMode = modes[path.Source.ModeIndex].Source;
                displays.Add(new Display(target.DevicePath,
                    string.IsNullOrWhiteSpace(target.Friendly) ? source.Name : target.Friendly,
                    source.Name, i, sourceMode, modes[path.Target.ModeIndex].Signal,
                    path.Target.Rotation, path.Target.Scaling,
                    colorResult == 0 ? color.Flags : 0, color.Encoding, color.Bits,
                    sourceMode.Position.X == 0 && sourceMode.Position.Y == 0));
            }
            return new Configuration(paths, modes, displays.ToArray());
        }
        throw new Win32Exception(122, "La topologie d’affichage change actuellement.");
    }

    internal static string? PlayerDisplayName(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        var monitor = MonitorFromWindow(window, 2); // Largest intersection, otherwise nearest.
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? info.Device : null;
    }

    internal static IReadOnlyList<Rate> SupportedRates(Display display)
    {
        var iid = new Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369"); // IDXGIFactory
        CheckHResult(CreateDXGIFactory(ref iid, out var factory));
        try
        {
            for (uint a = 0; ; a++)
            {
                var adapterResult = Method<EnumObject>(factory, 7)(factory, a, out var adapter);
                if (adapterResult == unchecked((int)0x887A0002)) break;
                CheckHResult(adapterResult);
                try
                {
                    for (uint o = 0; ; o++)
                    {
                        var outputResult = Method<EnumObject>(adapter, 7)(adapter, o, out var output);
                        if (outputResult == unchecked((int)0x887A0002)) break;
                        CheckHResult(outputResult);
                        try
                        {
                            CheckHResult(Method<GetDescription>(output, 7)(output, out var desc));
                            if (!desc.Name.Equals(display.GdiName, StringComparison.OrdinalIgnoreCase)) continue;
                            var getModes = Method<GetModes>(output, 8);
                            // Enumeration is of display timing capabilities, not a request
                            // to change the color format. CCD keeps current advanced color.
                            var format = display.ColorBits > 8 ? 24u : 28u;
                            uint count = 0;
                            CheckHResult(getModes(output, format, 0, ref count, IntPtr.Zero));
                            if (count == 0 || count > 65536) return [];
                            var memory = Marshal.AllocHGlobal(checked((int)count * Marshal.SizeOf<DxgiMode>()));
                            try
                            {
                                CheckHResult(getModes(output, format, 0, ref count, memory));
                                var rates = new List<Rate>();
                                var width = display.Signal.Active.Width;
                                var height = display.Signal.Active.Height;
                                for (var m = 0; m < count; m++)
                                {
                                    var mode = Marshal.PtrToStructure<DxgiMode>(memory + m * Marshal.SizeOf<DxgiMode>());
                                    if (mode.Width == width && mode.Height == height &&
                                        mode.Scanline is 0 or 1 && mode.Rate.Hz > 0 &&
                                        !rates.Any(r => r.Same(mode.Rate))) rates.Add(mode.Rate);
                                }
                                return rates;
                            }
                            finally { Marshal.FreeHGlobal(memory); }
                        }
                        finally { Marshal.Release(output); }
                    }
                }
                finally { Marshal.Release(adapter); }
            }
            return [];
        }
        finally { Marshal.Release(factory); }
    }

    internal static Rate? SelectRate(double fps, IEnumerable<Rate> supported)
    {
        var rates = supported.ToArray();
        var preferences = Math.Abs(fps - 25) < .005 ? new[] { 50d, 25d } : new[] { fps };
        foreach (var preferred in preferences)
        {
            var exact = rates.Where(r => Math.Abs(r.Hz - preferred) < .005)
                .OrderBy(r => Math.Abs(r.Hz - preferred)).ToArray();
            if (exact.Length > 0) return exact[0];
        }
        // Prefer an exact regular multiple over a fractional/integer compromise.
        var multiples = rates.Where(r => r.Hz >= fps &&
            Math.Abs(r.Hz / fps - Math.Round(r.Hz / fps)) < .0002)
            .OrderBy(r => r.Hz).ToArray();
        if (multiples.Length > 0) return multiples[0];
        if (Math.Abs(fps - 24000d / 1001) < .005)
        {
            var compatible = rates.Where(r => Math.Abs(r.Hz - 24) < .005).ToArray();
            if (compatible.Length > 0) return compatible[0];
        }
        return null;
    }

    internal static Display Change(Configuration current, Display display, Rate refresh, Signal? exactSignal = null)
    {
        var paths = (DisplayPath[])current.Paths.Clone();
        var modes = (Mode[])current.Modes.Clone();
        var path = paths[display.Index];
        // Cloned displays share a source. Refuse instead of affecting its partner.
        if (paths.Count(p => p.Source.Adapter.Low == path.Source.Adapter.Low &&
                p.Source.Adapter.High == path.Source.Adapter.High && p.Source.Id == path.Source.Id) != 1 ||
            (path.Flags & 0x10) != 0 || display.Signal.Scanline > 1)
            throw new InvalidOperationException("Écran cloné ou fréquence dynamique : changement automatique non sûr.");
        if (exactSignal is { } signal)
            modes[path.Target.ModeIndex].Signal = signal;
        else
            path.Target.ModeIndex = uint.MaxValue; // Driver selects a supported timing, never a new source resolution.
        path.Target.Refresh = refresh;
        path.Target.Scanline = exactSignal?.Scanline ?? 1u;
        paths[display.Index] = path;
        Check(SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes, 0x20 | 0x40));
        Check(SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes, 0x20 | 0x80));
        var after = Read();
        var changed = after.Displays.SingleOrDefault(d => d.Id.Equals(display.Id, StringComparison.OrdinalIgnoreCase));
        var preserved = changed is not null && display.GeometryMatches(changed) &&
            changed.Refresh.Same(refresh) && after.Paths.Length == current.Paths.Length &&
            current.Displays.All(before => after.Displays.Any(d => before.Id == d.Id &&
                (before.Id == display.Id ? before.GeometryMatches(d) : before.SameMode(d))));
        if (!preserved)
        {
            // Windows must not silently substitute another resolution, color
            // mode or another monitor's rate. Roll back the just-captured state.
            Check(SetDisplayConfig((uint)current.Paths.Length, current.Paths,
                (uint)current.Modes.Length, current.Modes, 0x20 | 0x80));
            throw new InvalidOperationException("Le pilote n’a pas préservé le mode demandé; état initial rétabli.");
        }
        return changed!;
    }

    private static void Check(int result) { if (result != 0) throw new Win32Exception(result); }
    private static void CheckHResult(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
}
