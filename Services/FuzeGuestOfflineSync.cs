using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Only runs while Fuze is open, and only contacts the host if a guest checkpoint is waiting.</summary>
internal static class FuzeGuestOfflineSync
{
    private static readonly CancellationTokenSource Shutdown = new();
    private static readonly SemaphoreSlim Work = new(0, 1);
    private static int _started;

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _ = Task.Run(() => RunAsync(Shutdown.Token));
    }

    internal static void Stop() => Shutdown.Cancel();

    internal static void Signal()
    {
        if (Work.CurrentCount != 0) return;
        try { Work.Release(); }
        catch (SemaphoreFullException) { }
    }

    private static async Task RunAsync(CancellationToken cancellation)
    {
        try
        {
            bool pending = true;
            while (!cancellation.IsCancellationRequested)
            {
                try { pending = await SyncOnceAsync(cancellation).ConfigureAwait(false); }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // Preserve checkpoints; wait until this guest reconnects instead of polling a revoked session.
                    pending = false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                    or JsonException or InvalidDataException or HttpRequestException or OperationCanceledException)
                {
                    if (cancellation.IsCancellationRequested) return;
                    // An unavailable relay, busy host or failed file write is retried; the outbox is retained.
                    pending = true;
                }
                if (pending)
                {
                    // Another checkpoint should not create a tight reconnect loop.
                    await Task.Delay(TimeSpan.FromSeconds(20), cancellation).ConfigureAwait(false);
                    Work.Wait(0);
                }
                else await Work.WaitAsync(cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static async Task<bool> SyncOnceAsync(CancellationToken cancellation)
    {
        using var client = FuzeGuestWindowsClient.Load();
        if (client?.OfflineScope is not { } scope) return false;
        if (!FuzeGuestOfflineStore.List(scope).Any(x => x.Pending is not null)) return false;

        // Never submit a queued checkpoint with an owner session or for a different guest.
        var profile = await client.ReadProfileAsync(cancellation).ConfigureAwait(false);
        FuzeGuestOfflineStore.SetTracking(scope, profile.CanEditProgress, profile.TrackingRevision);
        if (!profile.CanEditProgress) return false;
        var pending = FuzeGuestOfflineStore.List(scope)
            .Where(x => x.Pending is not null && x.Tracking && x.TrackingRevision == profile.TrackingRevision)
            .Reverse().Take(8);
        foreach (var item in pending)
        {
            cancellation.ThrowIfCancellationRequested();
            var checkpoint = item.Pending!;
            try
            {
                var revision = await client.SyncOfflineProgressAsync(item.Library, item.Media, item.FileVersion, item.Revision,
                    item.TrackingRevision, checkpoint.Position, checkpoint.Duration, checkpoint.Completed, cancellation)
                    .ConfigureAwait(false);
                FuzeGuestOfflineStore.Resolve(scope, item, FuzeGuestOfflineStore.SyncState.Synced, revision);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
            {
                await ResolveConflictAsync(client, scope, item, checkpoint, cancellation).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                FuzeGuestOfflineStore.Resolve(scope, item, FuzeGuestOfflineStore.SyncState.Unavailable);
            }
        }
        return FuzeGuestOfflineStore.List(scope).Any(x => x.Pending is not null);
    }

    private static async Task ResolveConflictAsync(FuzeGuestWindowsClient client, string scope,
        FuzeGuestOfflineStore.Download item, FuzeGuestOfflineStore.Checkpoint checkpoint, CancellationToken cancellation)
    {
        FuzeGuestWindowsClient.OfflineSnapshot state;
        try { state = await client.ReadOfflineSnapshotAsync(item.Library, item.Media, cancellation).ConfigureAwait(false); }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            FuzeGuestOfflineStore.Resolve(scope, item, FuzeGuestOfflineStore.SyncState.Unavailable);
            return;
        }
        if (!string.Equals(state.FileVersion, item.FileVersion, StringComparison.Ordinal))
        {
            FuzeGuestOfflineStore.Resolve(scope, item, FuzeGuestOfflineStore.SyncState.Unavailable);
            return;
        }
        if (!state.ProgressSupported || state.TrackingRevision != item.TrackingRevision) return;
        if (state.ProgressRevision < item.Revision) throw new InvalidDataException();
        // A reply can be lost after a successful write. Otherwise the host has a newer checkpoint:
        // leave that checkpoint alone and keep the guest's local resume position.
        var alreadyApplied = checkpoint.Completed ? state.Watched :
            !state.Watched && state.PositionMilliseconds == checkpoint.Position &&
            state.DurationMilliseconds == checkpoint.Duration;
        FuzeGuestOfflineStore.Resolve(scope, item, alreadyApplied
            ? FuzeGuestOfflineStore.SyncState.Synced : FuzeGuestOfflineStore.SyncState.Conflict, state.ProgressRevision);
    }
}
