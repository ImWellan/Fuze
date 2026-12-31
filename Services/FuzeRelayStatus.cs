using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FusePlayer.Services;

internal enum FuzeRelayPhase { Inactive, Connecting, Active, Stopping, Unknown }
internal enum FuzeRelayStartup { Unknown, NotRegistered, Disabled, Enabled }

/// <summary>Read-only view of the current user's relay, including one started by a different Fuze installation.</summary>
internal sealed record FuzeRelayStatus(FuzeRelayPhase Phase, string? Executable, string? Address,
    FuzeRelayStartup Startup, string? ScheduledExecutable)
{
    private sealed record Child(int Id, long StartedUtcTicks);
    private sealed record SupervisorState(int Version, Child? Relay, Child? Gateway, string? Origin);
    private readonly record struct ScheduledRelay(string? Executable, bool Starting, FuzeRelayStartup Startup);

    private static readonly string RelayData = Path.Combine(StorageRootService.AppDataRoot, "RelayTrial");
    private static readonly Uri LocalHealth = new("http://127.0.0.1:47732/healthz");
    private static readonly Uri TunnelReady = new("http://127.0.0.1:47733/ready");
    private static readonly HttpClient Probe = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(2) };

    private static readonly string ThisExecutable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "Runtime", "FuzeRelay", "FuzeRelay.exe"));

    internal bool FromAnotherInstallation => IsOtherExecutable(Executable) || IsOtherExecutable(ScheduledExecutable);
    private static bool IsOtherExecutable(string? path) => path is not null &&
        !string.Equals(path, ThisExecutable, StringComparison.OrdinalIgnoreCase);

    internal static async Task<FuzeRelayStatus> ReadAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var scheduled = ReadScheduledRelay();
        var state = ReadSupervisorState();
        var relay = ResolveRunningChild(state?.Relay, "FuzeRelay.exe");
        var gateway = ResolveRunningChild(state?.Gateway, "cloudflared.exe");
        var location = relay ?? scheduled.Executable;
        var disabledMarker = Path.Combine(RelayData, "disabled");
        FuzeRelayStatus Result(FuzeRelayPhase phase, string? address = null) =>
            new(phase, location, address, scheduled.Startup, scheduled.Executable);
        FuzeRelayStatus Disabled() => Result(relay is not null || gateway is not null || IsSupervisorPresent()
            ? FuzeRelayPhase.Stopping : FuzeRelayPhase.Inactive);
        if (File.Exists(disabledMarker))
            return Disabled();

        if (relay is not null && gateway is not null)
        {
            var checks = await Task.WhenAll(
                ProbeAsync(LocalHealth, HttpStatusCode.NoContent, cancellation),
                ProbeAsync(TunnelReady, HttpStatusCode.OK, cancellation)).ConfigureAwait(false);
            if (File.Exists(disabledMarker))
                return Disabled();
            // Do not reuse the previous generation's URL if the gateway rotated during the checks.
            var confirmed = ReadSupervisorState();
            if (checks[0] && checks[1] && confirmed is not null && state is not null &&
                confirmed.Relay == state.Relay && confirmed.Gateway == state.Gateway && confirmed.Origin == state.Origin)
                return Result(FuzeRelayPhase.Active, ReadPublicAddress(confirmed.Origin, confirmed.Gateway));
        }

        if (relay is not null || gateway is not null || scheduled.Starting || IsSupervisorPresent())
            return Result(FuzeRelayPhase.Connecting);
        return Result(scheduled.Startup == FuzeRelayStartup.Unknown ? FuzeRelayPhase.Unknown : FuzeRelayPhase.Inactive);
    }

    private static SupervisorState? ReadSupervisorState()
    {
        try
        {
            using var file = new FileStream(Path.Combine(RelayData, "supervisor-state.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is 0 or > 16_384) return null;
            var value = JsonSerializer.Deserialize<SupervisorState>(file);
            return value is { Version: 1 } ? value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return null; }
    }

    private static string? ResolveRunningChild(Child? child, string filename)
    {
        if (child is null || child.Id <= 0 || child.StartedUtcTicks <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(child.Id);
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != child.StartedUtcTicks)
                return null;
            var path = process.MainModule?.FileName;
            return string.Equals(Path.GetFileName(path), filename, StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or NotSupportedException)
        { return null; }
    }

    private static string? ReadPublicAddress(string? origin, Child? gateway)
    {
        if (gateway is null || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !Regex.IsMatch(uri.IdnHost, @"\A[a-z0-9-]{1,63}\.trycloudflare\.com\z", RegexOptions.CultureInvariant))
            return null;
        try
        {
            // A restarting supervisor can keep an old address in its state until the new tunnel is registered.
            // Only check the config timestamp: no pairing key or certificate is read here.
            if (File.GetLastWriteTimeUtc(Path.Combine(StorageRootService.AppDataRoot, "mobile-relay.json")).Ticks <
                gateway.StartedUtcTicks)
                return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static async Task<bool> ProbeAsync(Uri endpoint, HttpStatusCode expected, CancellationToken cancellation)
    {
        try
        {
            using var response = await Probe.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            return response.StatusCode == expected;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
    }

    private static bool IsSupervisorPresent()
    {
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (user.User is not { } sid || !Mutex.TryOpenExisting(@"Local\Fuze.RelaySupervisor." + sid.Value,
                    out var supervisor))
                return false;
            supervisor.Dispose();
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException
            or Win32Exception or IOException)
        { return false; }
    }

    private static ScheduledRelay ReadScheduledRelay()
    {
        object? service = null, root = null, task = null;
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (user.User is not { } sid || Type.GetTypeFromProgID("Schedule.Service") is not { } type)
                return default;
            service = Activator.CreateInstance(type);
            if (service is null) return default;
            ((dynamic)service).Connect();
            root = ((dynamic)service).GetFolder(@"\");
            task = ((dynamic)root).GetTask("Fuze-Relay-" + sid.Value);
            var state = (int)((dynamic)task).State;
            var enabled = (bool)((dynamic)task).Enabled;
            var xml = XDocument.Parse((string)((dynamic)task).Xml);
            var ns = xml.Root?.Name.Namespace ?? XNamespace.None;
            var action = xml.Root?.Element(ns + "Actions")?.Elements().SingleOrDefault();
            var path = (string?)action?.Element(ns + "Command");
            var arguments = (string?)action?.Element(ns + "Arguments");
            if (action?.Name != ns + "Exec" || path is null || !Path.IsPathFullyQualified(path) ||
                !string.Equals(Path.GetFileName(path), "FuzeRelay.exe", StringComparison.OrdinalIgnoreCase) ||
                arguments is null || !arguments.StartsWith("--supervise \"", StringComparison.Ordinal))
                return default;
            // Scheduler states: 2 = queued, 4 = running. Neither alone proves the tunnel is ready.
            return new(Path.GetFullPath(path), state is 2 or 4,
                enabled ? FuzeRelayStartup.Enabled : FuzeRelayStartup.Disabled);
        }
        catch (COMException error) when (error.HResult == unchecked((int)0x80070002)) // no task
        { return new(null, false, FuzeRelayStartup.NotRegistered); }
        catch (Exception error) when (error is COMException or InvalidCastException or UnauthorizedAccessException
            or System.Xml.XmlException or ArgumentException or IOException or InvalidOperationException or
            Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or System.Security.SecurityException)
        { return default; }
        finally
        {
            Release(task);
            Release(root);
            Release(service);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
}
