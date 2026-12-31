using System.IO;
using System.Runtime.InteropServices;

namespace FusePlayer.Services;

internal sealed record WindowsAudioEndpoint(string Id, uint State, int Sessions,
    int ActiveSessions, bool SessionsChecked, string? Error);

internal sealed record WindowsAudioSnapshot(WindowsAudioEndpoint[] Endpoints,
    string? DefaultConsole, string? DefaultMultimedia, string? Error)
{
    internal string Topology => $"{DefaultConsole}|{DefaultMultimedia}|" +
        string.Join('|', Endpoints.OrderBy(e => e.Id).Select(e => $"{e.Id}:{e.State}"));
    internal WindowsAudioEndpoint? Selected(string device)
    {
        if (device == "auto") return Endpoints.FirstOrDefault(e => e.Id == DefaultMultimedia);
        if (!device.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase)) return null;
        var id = device[7..];
        return Endpoints.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase) ||
            e.Id.EndsWith('.' + id, StringComparison.OrdinalIgnoreCase));
    }
    internal string Describe(string device) =>
        $"default_console={DefaultConsole ?? "none"} default_multimedia={DefaultMultimedia ?? "none"} " +
        $"selected={device} endpoint={Selected(device)?.Id ?? "unresolved"} error={Error ?? "none"} " +
        "endpoints=[" + string.Join(';', Endpoints.Select(e =>
            $"id={e.Id} state=0x{e.State:X} sessions={e.Sessions} active_sessions={e.ActiveSessions} checked={e.SessionsChecked} error={e.Error ?? "none"}")) + "]";
}

/// <summary>Independent of mpv's AO: notifications work even when opening WASAPI failed.</summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class WindowsAudioEndpointMonitor : IDisposable
{
    private readonly object _gate = new();
    private DeviceEnumerator? _enumerator;
    private readonly NotificationClient _callback;
    private bool _registered;
    private volatile bool _disposed;
    private string? _lastRegistrationError;
    internal event Action<string>? Changed;

    internal WindowsAudioEndpointMonitor() => _callback = new(reason =>
    {
        // COM callbacks must not enumerate, wait, release objects or call mpv.
        if (!_disposed) Changed?.Invoke(reason);
    });

    internal Task Start(string configuredDevice) => Task.Run(() =>
    {
        LogBootContext();
        var snapshot = Capture(includeSessions: false);
        UiPerformanceTrace.Event("AUDIO_ENDPOINTS_AT_STARTUP", snapshot.Describe(configuredDevice));
        if (!_disposed) Changed?.Invoke("startup-enumeration");
    });

    // All callers use a worker. The lock serializes enumeration and disposal,
    // never taken from a Windows notification callback.
    internal WindowsAudioSnapshot Capture(bool includeSessions = true)
    {
        lock (_gate)
        {
            if (_disposed) return new([], null, null, "monitor disposed");
            DeviceCollection? collection = null;
            try
            {
                _enumerator ??= (DeviceEnumerator)Activator.CreateInstance(
                    Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;
                if (!_registered)
                {
                    var hr = _enumerator.RegisterEndpointNotificationCallback(_callback);
                    if (hr >= 0)
                    {
                        _registered = true;
                        _lastRegistrationError = null;
                        UiPerformanceTrace.Event("AUDIO_ENDPOINT_NOTIFICATIONS_READY");
                    }
                    else if (_lastRegistrationError != HResult(hr))
                    {
                        _lastRegistrationError = HResult(hr);
                        UiPerformanceTrace.Event("AUDIO_ENDPOINT_NOTIFICATIONS_FAILED", _lastRegistrationError);
                    }
                }
                var console = DefaultEndpoint(0);
                var multimedia = DefaultEndpoint(1);
                Check(_enumerator.EnumAudioEndpoints(0, 0xF, out collection));
                Check(collection.GetCount(out var count));
                var endpoints = new List<WindowsAudioEndpoint>();
                for (uint i = 0; i < count; i++)
                {
                    Device? endpoint = null;
                    try
                    {
                        Check(collection.Item(i, out endpoint));
                        Check(endpoint.GetId(out var id));
                        Check(endpoint.GetState(out var state));
                        var sessions = includeSessions && state == 1 ? ReadSessions(endpoint) : (0, 0, false, (string?)null);
                        endpoints.Add(new(id, state, sessions.Item1, sessions.Item2, sessions.Item3, sessions.Item4));
                    }
                    finally { Release(endpoint); }
                }
                return new([.. endpoints], console, multimedia, null);
            }
            catch (Exception error)
            {
                return new([], null, null, $"{error.GetType().Name} HRESULT={HResult(error.HResult)} {error.Message}");
            }
            finally { Release(collection); }
        }
    }

    private string? DefaultEndpoint(int role)
    {
        Device? endpoint = null;
        try
        {
            var hr = _enumerator!.GetDefaultAudioEndpoint(0, role, out endpoint);
            if (hr < 0) return $"unavailable:{HResult(hr)}";
            Check(endpoint.GetId(out var id));
            return id;
        }
        finally { Release(endpoint); }
    }

    private static (int, int, bool, string?) ReadSessions(Device endpoint)
    {
        object? managerObject = null;
        SessionEnumerator? sessions = null;
        try
        {
            var iid = typeof(SessionManager).GUID;
            // Enumerate EXISTING sessions. Never activate IAudioClient or open
            // a diagnostic stream that would itself make Fuse appear in Mixer.
            Check(endpoint.Activate(ref iid, 23, IntPtr.Zero, out managerObject));
            Check(((SessionManager)managerObject).GetSessionEnumerator(out sessions));
            Check(sessions.GetCount(out var count));
            var found = 0;
            var active = 0;
            for (var i = 0; i < count; i++)
            {
                object? sessionObject = null;
                try
                {
                    Check(sessions.GetSession(i, out sessionObject));
                    if (sessionObject is not SessionControl control) continue;
                    Check(control.GetProcessId(out var pid));
                    if (pid != Environment.ProcessId) continue;
                    Check(control.GetState(out var state));
                    if (state != 2) found++;
                    if (state == 1) active++;
                }
                finally { Release(sessionObject); }
            }
            return (found, active, true, null);
        }
        catch (Exception error) { return (0, 0, false, $"HRESULT={HResult(error.HResult)} {error.Message}"); }
        finally { Release(sessions); Release(managerObject); }
    }

    private static void LogBootContext()
    {
        try
        {
            var now = DateTime.UtcNow;
            var boot = now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var previousThisBoot = Directory.Exists(StorageRootService.LogsRoot) &&
                Directory.EnumerateFiles(StorageRootService.LogsRoot, "Fuse_Performance_*.log")
                    .Any(path => path != UiPerformanceTrace.FilePath && File.GetCreationTimeUtc(path) >= boot);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            UiPerformanceTrace.Event("AUDIO_BOOT_CONTEXT",
                $"process_started_utc={process.StartTime.ToUniversalTime():O} " +
                $"os_uptime_ms={Environment.TickCount64} estimated_boot_utc={boot:O} " +
                $"first_fuse_since_boot_likely={!previousThisBoot} " +
                $"Audiosrv={ServiceState("Audiosrv")} AudioEndpointBuilder={ServiceState("AudioEndpointBuilder")}");
        }
        catch (Exception error) { UiPerformanceTrace.Event("AUDIO_BOOT_CONTEXT_FAILED", error.Message); }
    }

    private static string ServiceState(string name)
    {
        var scm = OpenSCManager(null, null, 1);
        if (scm == IntPtr.Zero) return $"unavailable:win32={Marshal.GetLastWin32Error()}";
        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenService(scm, name, 4);
            if (service == IntPtr.Zero || !QueryServiceStatus(service, out var state))
                return $"unavailable:win32={Marshal.GetLastWin32Error()}";
            return $"state={state.CurrentState},exit={state.ExitCode}";
        }
        finally { if (service != IntPtr.Zero) CloseServiceHandle(service); CloseServiceHandle(scm); }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate)
        {
            if (_registered && _enumerator is not null)
            {
                try
                {
                    var hr = _enumerator.UnregisterEndpointNotificationCallback(_callback);
                    if (hr < 0) UiPerformanceTrace.Event("AUDIO_ENDPOINT_UNREGISTER_FAILED", HResult(hr));
                }
                catch (Exception error) { UiPerformanceTrace.Event("AUDIO_ENDPOINT_UNREGISTER_FAILED", HResult(error.HResult)); }
            }
            _registered = false;
            Release(_enumerator);
            _enumerator = null;
        }
    }

    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    private static string HResult(int hr) => $"0x{hr:X8}";
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }

    [StructLayout(LayoutKind.Sequential)] private struct ServiceStatus
    { internal uint Type, CurrentState, Accepted, ExitCode, SpecificExitCode, Checkpoint, WaitHint; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseServiceHandle(IntPtr handle);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface DeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out DeviceCollection collection);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out Device device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out Device device);
        [PreserveSig] int RegisterEndpointNotificationCallback(Notification callback);
        [PreserveSig] int UnregisterEndpointNotificationCallback(Notification callback);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface DeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out Device device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Device
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object value);
        [PreserveSig] int OpenPropertyStore(uint access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }
    [ComVisible(true), Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Notification
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
    }
    [StructLayout(LayoutKind.Sequential)] public struct PropertyKey { public Guid Format; public uint Id; }
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class NotificationClient(Action<string> notify) : Notification
    {
        public int OnDeviceStateChanged(string id, uint state) { notify($"state:{id}:0x{state:X}"); return 0; }
        public int OnDeviceAdded(string id) { notify($"added:{id}"); return 0; }
        public int OnDeviceRemoved(string id) { notify($"removed:{id}"); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string? id) { if (flow == 0) notify($"default:role={role}:{id}"); return 0; }
        public int OnPropertyValueChanged(string id, PropertyKey key) { notify($"property:{id}"); return 0; }
    }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionManager
    {
        [PreserveSig] int GetAudioSessionControl(ref Guid session, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(ref Guid session, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out SessionEnumerator sessions);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(ref Guid group, ref Guid context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
