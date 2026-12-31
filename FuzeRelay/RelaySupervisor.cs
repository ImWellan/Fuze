using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>Per-user, non-elevated guardian. Never starts Fuze or touches another tunnel.</summary>
internal static class RelaySupervisor
{
    internal sealed record Child(int Id, long StartedUtcTicks);
    internal sealed record OwnedState(int Version, Child? Relay, Child? Gateway, string? Origin);
    private static readonly string DataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fuze");
    private static readonly string Folder = Path.Combine(DataRoot, "RelayTrial");
    private static readonly string StatePath = Path.Combine(Folder, "supervisor-state.json");
    private static readonly string DisabledPath = Path.Combine(Folder, "disabled");
    private static readonly string ConfigPath = Path.Combine(DataRoot, "mobile-relay.json");
    private static readonly string RegistrationPath = Path.Combine(Folder, "registration.dpapi");
    private static readonly byte[] Entropy = "Fuze.Mobile.Relay.Registration.v1"u8.ToArray();
    private static readonly string RelayPath = Environment.ProcessPath ?? throw new InvalidOperationException();
    private static readonly Regex TemporaryOrigin = new(
        @"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static async Task RunAsync(string gatewayPath)
    {
        gatewayPath = Path.GetFullPath(gatewayPath);
        if (!File.Exists(gatewayPath) || Path.GetFileName(gatewayPath) != "cloudflared.exe") return;
        using var singleton = new Mutex(true, @"Local\Fuze.RelaySupervisor." +
            WindowsIdentity.GetCurrent().User!.Value, out var created);
        if (!created) return; // OS releases it on exit; no thread-affine ReleaseMutex across awaits.
        Directory.CreateDirectory(Folder);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(3) };
        OwnedState state = ReadState();
        var relay = Find(state.Relay, RelayPath);
        var gateway = Find(state.Gateway, gatewayPath);
        var localFailures = 0;
        var retrySeconds = 5;
        var failures = 0;
        while (true)
        {
            if (File.Exists(DisabledPath))
            {
                Stop(relay, RelayPath);
                Stop(gateway, gatewayPath);
                SaveState(new(1, null, null, state.Origin));
                Note("Désactivé volontairement.");
                return;
            }
            try
            {
                if (!Alive(relay))
                {
                    relay?.Dispose();
                    relay = null;
                    if (!PortInUse(47732))
                    {
                        var config = ReadConfiguration();
                        var start = StartInfo(RelayPath);
                        start.Environment["FUZE_RELAY_HOSTS"] = config.Host;
                        relay = Process.Start(start) ?? throw new IOException("Démarrage du relais impossible.");
                        _ = Drain(relay.StandardOutput, null);
                        _ = Drain(relay.StandardError, null);
                        state = state with { Relay = Identity(relay) };
                        SaveState(state);
                        Note("Relais démarré.");
                        await Task.Delay(TimeSpan.FromSeconds(3));
                    }
                    else throw new IOException("Port du relais occupé par un processus non géré.");
                }

                if (!Alive(gateway))
                {
                    gateway?.Dispose();
                    gateway = null;
                    if (PortInUse(47733)) throw new IOException("Port de la passerelle occupé par un processus non géré.");
                    // Ignore profiles of unrelated Cloudflare tunnels on this PC.
                    var quickConfig = Path.Combine(Folder, "quick-tunnel.yml");
                    Atomic(quickConfig, "{}\n");
                    var start = StartInfo(gatewayPath);
                    foreach (string key in start.Environment.Keys.Where(key =>
                        key.StartsWith("TUNNEL_", StringComparison.OrdinalIgnoreCase) ||
                        key.StartsWith("CLOUDFLARED_", StringComparison.OrdinalIgnoreCase)).ToArray())
                        start.Environment.Remove(key);
                    foreach (var argument in new[] { "tunnel", "--config", quickConfig, "--no-autoupdate", "--protocol", "http2",
                        "--url", "http://127.0.0.1:47732", "--metrics", "127.0.0.1:47733" })
                        start.ArgumentList.Add(argument);
                    var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    gateway = Process.Start(start) ?? throw new IOException("Démarrage de la passerelle impossible.");
                    var stdout = Drain(gateway.StandardOutput, address);
                    var stderr = Drain(gateway.StandardError, address);
                    state = state with { Gateway = Identity(gateway) };
                    SaveState(state); // Persist ownership even if provisioning fails.
                    try
                    {
                        var origin = await address.Task.WaitAsync(TimeSpan.FromSeconds(45));
                        WriteOrigin(origin);
                        state = state with { Origin = origin };
                        SaveState(state);
                        Note("Passerelle démarrée; adresse actualisée.");
                    }
                    catch
                    {
                        Stop(gateway, gatewayPath);
                        gateway = null;
                        throw;
                    }
                }
                using var result = await http.GetAsync("http://127.0.0.1:47732/healthz");
                if (result.StatusCode != HttpStatusCode.NoContent) throw new HttpRequestException();
                localFailures = 0;
                retrySeconds = 5;
                failures = 0;
                await Task.Delay(TimeSpan.FromSeconds(15));
            }
            catch (Exception error) when (error is IOException or HttpRequestException or TaskCanceledException
                or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception
                or UnauthorizedAccessException or JsonException or KeyNotFoundException or FormatException
                or System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                failures++;
                if (failures == 1 || failures % 12 == 0) Note("Attente ou récupération : " + error.GetType().Name);
                if (error is HttpRequestException or TaskCanceledException)
                {
                    if (++localFailures >= 5)
                    {
                        Stop(relay, RelayPath);
                        relay = null;
                        localFailures = 0;
                        Note("Relais local sans réponse; récupération demandée.");
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds));
                retrySeconds = Math.Min(60, retrySeconds * 2);
            }
        }
    }

    private static ProcessStartInfo StartInfo(string executable) => new(executable)
    {
        UseShellExecute = false, CreateNoWindow = true,
        WorkingDirectory = Folder, RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static async Task Drain(StreamReader input, TaskCompletionSource<string>? address)
    {
        try
        {
            string? origin = null;
            var connected = false;
            while (await input.ReadLineAsync() is { } line)
            {
                var match = TemporaryOrigin.Match(line);
                if (match.Success) origin = match.Value;
                if (line.Contains("Registered tunnel connection", StringComparison.Ordinal)) connected = true;
                if (connected && origin is not null) address?.TrySetResult(origin);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private static OwnedState ReadState()
    {
        try
        {
            var state = JsonSerializer.Deserialize<OwnedState>(File.ReadAllBytes(StatePath));
            return state is { Version: 1 } ? state : new(1, null, null, null);
        }
        catch (Exception error) when (error is IOException or JsonException) { return new(1, null, null, null); }
    }

    private static Process? Find(Child? child, string path)
    {
        if (child is null) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(child.Id);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == child.StartedUtcTicks &&
                string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) return process;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process?.Dispose();
        return null;
    }

    private static void Stop(Process? process, string path)
    {
        if (!Alive(process)) return;
        try
        {
            using var owned = Find(Identity(process!), path);
            if (owned is not null && !owned.HasExited) owned.Kill(entireProcessTree: false);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        { Note("Arrêt du processus géré non confirmé."); }
    }

    private static Child Identity(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks);
    private static bool Alive(Process? process)
    {
        try { return process is not null && !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool PortInUse(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);

    private static (string Host, string ProtectedKey) ReadConfiguration()
    {
        string encoded;
        try
        {
            using var configuration = JsonDocument.Parse(File.ReadAllBytes(ConfigPath));
            encoded = configuration.RootElement.GetProperty("key").GetString() ?? "";
        }
        catch (FileNotFoundException)
        {
            encoded = Convert.ToBase64String(ReadOrCreateRegistration());
        }
        var key = ProtectedData.Unprotect(Convert.FromBase64String(encoded), Entropy, DataProtectionScope.CurrentUser);
        try
        {
            if (key.Length != 32) throw new IOException("Inscription du relais invalide.");
            return (Convert.ToHexStringLower(SHA256.HashData(key)), encoded);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] ReadOrCreateRegistration()
    {
        try { return File.ReadAllBytes(RegistrationPath); }
        catch (FileNotFoundException)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var pending = RegistrationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var encrypted = ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(pending, encrypted);
                try { File.Move(pending, RegistrationPath); }
                catch (IOException) when (File.Exists(RegistrationPath))
                { return File.ReadAllBytes(RegistrationPath); }
                return encrypted;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                if (File.Exists(pending)) File.Delete(pending);
            }
        }
    }

    private static void WriteOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            TemporaryOrigin.Match(origin).Value != origin || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/") throw new IOException("Origine inattendue.");
        var config = ReadConfiguration();
        Atomic(ConfigPath, JsonSerializer.Serialize(new { origin, key = config.ProtectedKey }));
    }

    private static void SaveState(OwnedState state) => Atomic(StatePath, JsonSerializer.Serialize(state));
    private static void Atomic(string path, string content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, content); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static void Note(string message)
    {
        var path = Path.Combine(Folder, "supervisor.log");
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 256_000)
                File.Move(path, path + ".previous", true);
            File.AppendAllText(path, DateTime.UtcNow.ToString("O") + " " + message + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
