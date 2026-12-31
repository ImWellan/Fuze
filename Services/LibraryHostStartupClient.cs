using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Real local readiness handshake, not a fire-and-forget GUI client.
/// Startup/catalog maintenance reuse the host pipe rather than launching
/// transient WinExe clients that retrigger Windows startup feedback.</summary>
internal static class LibraryHostStartupClient
{
    private const string PipeName = "Fuze.Library.Commands.v1";
    private static readonly SemaphoreSlim LaunchGate = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Request(int ProtocolVersion, string[] Arguments);
    private sealed record Response(string Type, string? Text, int? ExitCode);

    internal static async Task<bool> EnsureAsync(CancellationToken token = default)
    {
        await LaunchGate.WaitAsync(token).ConfigureAwait(false);
        var elapsed = Stopwatch.StartNew();
        try
        {
            if (await PingAsync(TimeSpan.FromMilliseconds(120), token).ConfigureAwait(false))
            {
                UiPerformanceTrace.Event("STARTUP_HOST_READY", $"elapsed_ms={elapsed.ElapsedMilliseconds} existing=true protocol=ping");
                return true;
            }
            var executable = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Runtime", "FuzeLibrary", "FuzeLibrary.exe"),
                Path.Combine(AppContext.BaseDirectory, "FuzeLibrary.exe"),
                Path.Combine(AppContext.BaseDirectory, "FuzeLibrary", "FuzeLibrary.exe")
            }.FirstOrDefault(File.Exists);
            if (executable is null)
            {
                UiPerformanceTrace.Event("STARTUP_HOST_OFFLINE", "reason=executable_missing local_catalog_usable=true");
                return false;
            }
            await Task.Run(() => StartWindowlessHost(executable), token).ConfigureAwait(false);
            var ready = await PingAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            UiPerformanceTrace.Event(ready ? "STARTUP_HOST_READY" : "STARTUP_HOST_OFFLINE",
                $"elapsed_ms={elapsed.ElapsedMilliseconds} protocol=ping local_catalog_usable=true");
            return ready;
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or JsonException)
        {
            UiPerformanceTrace.Event("STARTUP_HOST_OFFLINE", $"elapsed_ms={elapsed.ElapsedMilliseconds} error={error}");
            return false; // Existing local/offline behavior remains supported.
        }
        finally { LaunchGate.Release(); }
    }

    private static async Task<bool> PingAsync(TimeSpan timeout, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            var ready = false;
            await foreach (var line in RunAsync(["--ping"], limit.Token).ConfigureAwait(false))
                if (line.StartsWith("READY\t", StringComparison.Ordinal)) ready = true;
            return ready;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (IOException) { }
        return false;
    }

    // Does not spawn or own the host; EnsureAsync is an explicit separate phase.
    internal static async IAsyncEnumerable<string> RunAsync(string[] arguments,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
        connectLimit.CancelAfter(TimeSpan.FromSeconds(10));
        try { await pipe.ConnectAsync(connectLimit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("Le moteur de médiathèque ne répond pas à la connexion locale."); }
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new Request(1, arguments), Json).AsMemory(), token).ConfigureAwait(false);
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } raw)
        {
            var response = JsonSerializer.Deserialize<Response>(raw, Json)
                ?? throw new IOException("Réponse vide du moteur de médiathèque.");
            if (response.Type == "exit")
            {
                if (response.ExitCode != 0)
                    throw new IOException($"Le moteur de médiathèque a échoué (code {response.ExitCode}).");
                yield break;
            }
            if (response.Type == "stderr")
                UiPerformanceTrace.Event("CATALOG_HOST_DIAGNOSTIC", response.Text ?? "");
            else if (response.Type == "stdout" && response.Text is { } text)
                yield return text;
        }
        throw new IOException("La connexion au moteur de médiathèque a été interrompue.");
    }

    private static void StartWindowlessHost(string executable)
    {
        // This helper has NO UI/message loop. STARTF_FORCEOFFFEEDBACK is the
        // Windows launch contract for it, not an override of Fuse's cursor.
        // Main UI stalls are still measured, and readiness still needs ping.
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x80 | 0x01 };
        var command = new StringBuilder("\"" + executable + "\" --background");
        if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false,
                0x08000000, IntPtr.Zero, Path.GetDirectoryName(executable), ref startup, out var process))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try { UiPerformanceTrace.Event("STARTUP_HOST_LAUNCHED", $"pid={process.ProcessId} windowless=true"); }
        finally { CloseHandle(process.Thread); CloseHandle(process.Process); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedPointer, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
