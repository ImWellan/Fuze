using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;
using FusePlayer.Playback;
using Microsoft.Win32;

namespace FusePlayer.Services;

internal sealed record AdaptivePhysicalDisplay(string Id, string FriendlyName);

/// <summary>Only the monitor interface identifies an adaptive audio route.
/// GDI display names are used to locate the monitor of the current window,
/// never as persisted audio keys.</summary>
internal static class AdaptiveAudioDisplays
{
    internal const int DeviceChangeMessage = 0x0219;
    private const uint AttachedOrActive = 1;
    private const uint GetDeviceInterfaceName = 1;
    private const string MonitorPrefix = @"\\?\DISPLAY#";
    private const string MonitorInterfaceClass = "{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly object Gate = new();
    private static IReadOnlyDictionary<string, AdaptivePhysicalDisplay>? _snapshot;
    private static long _snapshotTick;

    internal static bool IsPhysicalKey(string? key) =>
        key?.StartsWith(MonitorPrefix, StringComparison.OrdinalIgnoreCase) == true &&
        key.EndsWith("#" + MonitorInterfaceClass, StringComparison.OrdinalIgnoreCase) &&
        key.Split('#') is { Length: 4 } parts &&
        parts[1].Length > 0 && parts[2].Length > 0;

    internal static void Invalidate()
    {
        lock (Gate) _snapshot = null;
    }

    internal static IReadOnlyDictionary<string, AdaptivePhysicalDisplay> ReadActive()
    {
        lock (Gate)
        {
            // Window moves can fire frequently. Device/display messages
            // invalidate immediately; the short TTL is a fallback only.
            if (_snapshot is not null && Environment.TickCount64 - _snapshotTick < 2000)
                return _snapshot;

            var displays = new Dictionary<string, AdaptivePhysicalDisplay>(KeyComparer);
            for (uint sourceIndex = 0; ; sourceIndex++)
            {
                var source = NewDisplayDevice();
                if (!ReadSource(IntPtr.Zero, sourceIndex, ref source, 0)) break;
                if ((source.Flags & AttachedOrActive) == 0 || string.IsNullOrWhiteSpace(source.Name)) continue;

                var candidates = new List<DisplayDevice>();
                for (uint targetIndex = 0; ; targetIndex++)
                {
                    var target = NewDisplayDevice();
                    if (!ReadTarget(source.Name, targetIndex, ref target, GetDeviceInterfaceName)) break;
                    if ((target.Flags & AttachedOrActive) != 0) candidates.Add(target);
                }

                // Clones can share one GDI source. Do not route sound to
                // an arbitrary output if the physical target is ambiguous.
                if (candidates.Count != 1 || !IsPhysicalKey(candidates[0].Id)) continue;
                var id = candidates[0].Id!;
                displays[source.Name] = new(id, ReadEdidName(id));
            }

            var duplicated = displays.Values.GroupBy(display => display.Id, KeyComparer)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(KeyComparer);
            foreach (var source in displays.Where(entry => duplicated.Contains(entry.Value.Id))
                         .Select(entry => entry.Key).ToArray())
                displays.Remove(source);

            _snapshot = displays;
            _snapshotTick = Environment.TickCount64;
            return displays;
        }
    }

    internal static List<AdaptiveAudioDisplayMappingData> LoadMappings(
        IEnumerable<AdaptiveAudioDisplayMappingData> saved, string profileRoot)
    {
        var mappings = Merge(saved, []);
        // Optional local recovery input. An existing physical choice,
        // including explicit Automatic, always wins in later launches.
        var file = Path.Combine(profileRoot, "adaptive-audio-recovery.json");
        try
        {
            if (File.Exists(file) && new FileInfo(file).Length <= 65536 &&
                JsonSerializer.Deserialize<AdaptiveAudioDisplayMappingData[]>(File.ReadAllText(file)) is { } recovered)
            {
                var existing = mappings.Select(mapping => mapping.DisplayId).ToHashSet(KeyComparer);
                mappings = Merge(mappings, recovered.Where(mapping => mapping is not null &&
                    IsPhysicalKey(mapping.DisplayId) && !existing.Contains(mapping.DisplayId) &&
                    !string.IsNullOrWhiteSpace(mapping.AudioDevice)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A broken recovery file must not prevent playback or startup.
        }
        return MigrateLegacy(mappings, ReadActive().Values);
    }

    internal static List<AdaptiveAudioDisplayMappingData> MigrateLegacy(
        IEnumerable<AdaptiveAudioDisplayMappingData> saved, IEnumerable<AdaptivePhysicalDisplay> active)
    {
        var rows = Merge(saved, []);
        var current = active.Where(display => !string.IsNullOrWhiteSpace(display.FriendlyName))
            .GroupBy(display => display.FriendlyName, KeyComparer)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), KeyComparer);
        var legacy = rows.Where(mapping => !IsPhysicalKey(mapping.DisplayId))
            .Select(mapping => (Mapping: mapping, Name: LegacyFriendlyName(mapping.DisplayName)))
            .Where(row => row.Name.Length > 0).GroupBy(row => row.Name, KeyComparer)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Mapping, KeyComparer);
        var result = rows.ToDictionary(mapping => mapping.DisplayId, KeyComparer);
        foreach (var (name, mapping) in legacy)
        {
            if (!current.TryGetValue(name, out var display)) continue;
            result.TryAdd(display.Id, new AdaptiveAudioDisplayMappingData
            {
                DisplayId = display.Id, DisplayName = display.FriendlyName, AudioDevice = mapping.AudioDevice,
                AudioDeviceLabel = mapping.AudioDeviceLabel
            });
            result.Remove(mapping.DisplayId);
        }
        return result.Values.ToList();
    }

    internal static List<AdaptiveAudioDisplayMappingData> Merge(
        IEnumerable<AdaptiveAudioDisplayMappingData> previous, IEnumerable<AdaptiveAudioDisplayMappingData> changes)
    {
        var result = new Dictionary<string, AdaptiveAudioDisplayMappingData>(KeyComparer);
        foreach (var item in previous.Concat(changes))
        {
            if (item is null || string.IsNullOrWhiteSpace(item.DisplayId)) continue;
            var key = item.DisplayId.Trim();
            var device = string.IsNullOrWhiteSpace(item.AudioDevice) ? "auto" : item.AudioDevice.Trim();
            var label = item.AudioDeviceLabel?.Trim();
            if (string.IsNullOrWhiteSpace(label) && result.TryGetValue(key, out var previousRoute) &&
                KeyComparer.Equals(previousRoute.AudioDevice, device))
                label = previousRoute.AudioDeviceLabel;
            result[key] = new AdaptiveAudioDisplayMappingData
            {
                DisplayId = key,
                DisplayName = item.DisplayName?.Trim() ?? "",
                AudioDevice = device,
                AudioDeviceLabel = IsWasapi(device) ? label : null
            };
        }
        return result.Values.ToList();
    }

    internal static List<AdaptiveAudioDisplayMappingData> ReconcileAudioEndpoints(
        IReadOnlyList<AdaptiveAudioDisplayMappingData> mappings, IEnumerable<AudioDeviceDescription> available,
        out bool changed)
    {
        changed = false;
        var devices = available.Where(device => IsWasapi(device.Name))
            .DistinctBy(device => device.Name, KeyComparer).ToArray();
        var result = new List<AdaptiveAudioDisplayMappingData>(mappings.Count);
        foreach (var mapping in mappings)
        {
            var resolved = mapping;
            if (IsWasapi(mapping.AudioDevice))
            {
                var match = devices.FirstOrDefault(device => KeyComparer.Equals(device.Name, mapping.AudioDevice));
                // A new WASAPI ID for the same HDMI/USB endpoint is common
                // after a driver/topology change. Match only the full saved
                // endpoint label, never the screen number, a partial name
                // or another device with an ambiguous label.
                var savedLabel = NormalizeAudioLabel(mapping.AudioDeviceLabel);
                if (match is null && savedLabel.Length > 0)
                {
                    var equivalent = devices.Where(device =>
                        KeyComparer.Equals(NormalizeAudioLabel(device.Description), savedLabel)).Take(2).ToArray();
                    if (equivalent.Length == 1) match = equivalent[0];
                }
                if (match is not null && !string.IsNullOrWhiteSpace(match.Description) &&
                    !KeyComparer.Equals(match.Description, match.Name) &&
                    (!KeyComparer.Equals(match.Name, mapping.AudioDevice) ||
                     !KeyComparer.Equals(match.Description, mapping.AudioDeviceLabel)))
                {
                    resolved = new AdaptiveAudioDisplayMappingData
                    {
                        DisplayId = mapping.DisplayId,
                        DisplayName = mapping.DisplayName,
                        AudioDevice = match.Name,
                        AudioDeviceLabel = match.Description
                    };
                    changed = true;
                }
            }
            result.Add(resolved);
        }
        return result;
    }

    private static bool IsWasapi(string device) =>
        device.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeAudioLabel(string? label) =>
        string.Join(" ", (label ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string LegacyFriendlyName(string? description)
    {
        var parts = (description ?? "").Split('•', StringSplitOptions.TrimEntries);
        return parts.Length switch
        {
            >= 3 => parts[^1],
            2 when parts[^1] is not ("primary" or "principal") => parts[^1],
            _ => ""
        };
    }

    private static string ReadEdidName(string id)
    {
        var parts = id.Split('#');
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters");
            if (key?.GetValue("EDID") is not byte[] edid) return "";
            for (var offset = 54; offset + 18 <= edid.Length && offset < 126; offset += 18)
            {
                if (edid[offset] == 0 && edid[offset + 1] == 0 && edid[offset + 2] == 0 && edid[offset + 3] == 0xFC)
                    return Encoding.ASCII.GetString(edid, offset + 5, 13).Trim('\0', '\n', '\r', ' ');
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
        return "";
    }

    private static DisplayDevice NewDisplayDevice() => new() { Size = (uint)Marshal.SizeOf<DisplayDevice>() };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Key;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadSource(IntPtr name, uint index, ref DisplayDevice result, uint flags);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadTarget(string name, uint index, ref DisplayDevice result, uint flags);
}
