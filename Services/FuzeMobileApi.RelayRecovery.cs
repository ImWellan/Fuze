using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private static CancellationTokenSource? _relayMonitorCancellation;
    private static Task? _relayMonitor;

    private static void StartRelayConfigurationMonitor(X509Certificate2 certificate)
    {
        var cancellation = _relayMonitorCancellation = new();
        var signature = RelayConfigurationSignature();
        _relayMonitor = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try
            {
                while (await timer.WaitForNextTickAsync(cancellation.Token).ConfigureAwait(false))
                {
                    var updated = RelayConfigurationSignature();
                    if (updated == signature || updated is null) continue;
                    await Lifecycle.WaitAsync(cancellation.Token).ConfigureAwait(false);
                    try
                    {
                        if (!IsRunning || cancellation.IsCancellationRequested) break;
                        signature = updated;
                        var replacement = FuzeMobileRelay.TryCreate(certificate);
                        if (replacement is null) continue; // Retain the last valid route on a partial/invalid write.
                        var previous = Interlocked.Exchange(ref _relay, replacement);
                        replacement.Start();
                        if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
                        UiPerformanceTrace.Event("MOBILE_RELAY_CONFIGURATION_RELOADED", "route=updated");
                    }
                    finally { Lifecycle.Release(); }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        });
    }

    private static string? RelayConfigurationSignature()
    {
        try
        {
            var path = Path.Combine(StorageRootService.AppDataRoot, "mobile-relay.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 16_384) return null;
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task StopRelayConfigurationMonitorAsync()
    {
        var cancellation = Interlocked.Exchange(ref _relayMonitorCancellation, null);
        if (cancellation is null) return;
        try
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            if (Interlocked.Exchange(ref _relayMonitor, null) is { } task)
                await task.ConfigureAwait(false);
        }
        finally { cancellation.Dispose(); }
    }
}
