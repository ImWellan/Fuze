using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace FusePlayer.Services;

internal enum FuzeRelayCommand { Activate, Disable, Remove }
internal enum FuzeRelayCommandResult { Completed, Busy, Unavailable, Failed }

/// <summary>Runs the packaged, non-elevated relay task manager without a console.</summary>
internal static class FuzeRelayControl
{
    private static readonly string Script = Path.Combine(AppContext.BaseDirectory, "tools", "ManageFuzeRelayStartup.ps1");
    private static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static bool IsAvailable => File.Exists(Script) && File.Exists(PowerShell);

    internal static async Task<FuzeRelayCommandResult> RunAsync(FuzeRelayCommand command)
    {
        if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return FuzeRelayCommandResult.Busy;
        try
        {
            if (!IsAvailable) return FuzeRelayCommandResult.Unavailable;
            var start = new ProcessStartInfo(PowerShell)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[]
            {
                "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
                "-File", Script, "-Action", command.ToString(),
                "-ApplicationDirectory", Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
            })
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start);
            if (process is null) return FuzeRelayCommandResult.Unavailable;
            // Drain both streams so neither can block the helper. PowerShell
            // output isn't UI text and may contain local paths; do not log it.
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null),
                process.WaitForExitAsync()).ConfigureAwait(false);
            UiPerformanceTrace.Event("RELAY_CONTROL_RESULT", $"action={command} exit_code={process.ExitCode}");
            return process.ExitCode == 0 ? FuzeRelayCommandResult.Completed : FuzeRelayCommandResult.Failed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or Win32Exception)
        {
            UiPerformanceTrace.Event("RELAY_CONTROL_RESULT", $"action={command} error={error.GetType().Name}");
            return FuzeRelayCommandResult.Failed;
        }
        finally { Gate.Release(); }
    }
}
