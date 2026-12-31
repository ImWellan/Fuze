using System.Net;
using System.Net.Http;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Bounded requests, shared cooldown and observable HTTP failures.
/// Never turns a transport error into a missing source field.</summary>
internal static class TmdbHttpTransport
{
    private static readonly SemaphoreSlim Concurrency = new(4);
    private static readonly SemaphoreSlim Cadence = new(1);
    private static long _nextRequestTick;
    private static long _cooldownTick;

    internal static bool IsTransient(HttpStatusCode? status) => status is null || (int)status == 429 || (int)status >= 500;
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> create,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            BackgroundTaskScheduler.ReportNetworkAttempt(attempt + 1);
            while (true)
            {
                long wait;
                using (BackgroundTaskScheduler.EnterExternalWait("WaitingForLock", "Cadence TMDB"))
                    await Cadence.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    wait = Math.Max(Volatile.Read(ref _cooldownTick), _nextRequestTick) - Environment.TickCount64;
                    if (wait <= 0) _nextRequestTick = Environment.TickCount64 + 100;
                }
                finally { Cadence.Release(); }
                if (wait > 30000)
                    throw new HttpRequestException("TMDB : limitation temporaire ; respecter Retry-After avant de reprendre.", null, HttpStatusCode.TooManyRequests);
                if (wait <= 0) break;
                // Recheck after the delay, without reserving the global cadence
                // gate for a sleeping low-priority request.
                using var delayState = BackgroundTaskScheduler.EnterExternalWait("WaitingForTmdbRateLimit",
                    "Limite TMDB — attente avant la prochaine requête", TimeSpan.FromMilliseconds(wait));
                await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
            }

            HttpStatusCode? status = null;
            var retry = TimeSpan.Zero;
            Exception? failure = null;
            using (BackgroundTaskScheduler.EnterExternalWait("WaitingForConcurrencySlot", "Slot réseau TMDB"))
                await Concurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                using var request = create();
                using var networkState = BackgroundTaskScheduler.EnterExternalWait("WaitingForNetwork", "Réponse TMDB");
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return response;
                status = response.StatusCode;
                retry = response.Headers.RetryAfter?.Delta ??
                    (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.Zero);
                if (retry < TimeSpan.Zero) retry = TimeSpan.Zero;
                response.Dispose();
                if ((int)status == 429)
                {
                    var delayMs = (long)Math.Clamp(retry.TotalMilliseconds, 2000, TimeSpan.FromDays(1).TotalMilliseconds);
                    var target = Environment.TickCount64 + delayMs;
                    long previous;
                    do { previous = Volatile.Read(ref _cooldownTick); if (previous >= target) break; }
                    while (Interlocked.CompareExchange(ref _cooldownTick, target, previous) != previous);
                }
                failure = new HttpRequestException($"TMDB HTTP {(int)status} : requête non complétée.", null, status);
            }
            catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
            { failure = new HttpRequestException("TMDB : délai de réponse dépassé.", error); }
            catch (HttpRequestException error)
            { status = error.StatusCode; failure = error; }
            finally { Concurrency.Release(); }

            // No TMDB concurrency permit is retained across retry/backoff.
            if (attempt >= 2 || !IsTransient(status) || retry > TimeSpan.FromSeconds(30)) throw failure!;
            var delay = retry > TimeSpan.Zero ? retry : TimeSpan.FromSeconds(1 << attempt);
            using var retryState = BackgroundTaskScheduler.EnterExternalWait((int?)status == 429
                ? "WaitingForTmdbRateLimit" : "WaitingForRetryDelay", "Nouvelle tentative TMDB différée", delay);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    internal static SourceDataEvidence Failure(Exception error, SourceDataEvidence? previous = null)
    {
        var status = (error as HttpRequestException)?.StatusCode;
        var kind = error is HttpRequestException or TaskCanceledException or TimeoutException
            ? status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? SourceFailureKind.Authentication
                : (int?)status == 429 ? SourceFailureKind.RateLimited
                : status.HasValue ? SourceFailureKind.SourceTemporary : SourceFailureKind.Network
            : SourceFailureKind.LocalFile;
        return new(previous?.Availability == SourceDataAvailability.Available
                ? SourceDataAvailability.Available : SourceDataAvailability.Failed,
            DateTime.UtcNow, SynchronizationFailed: true, FailureKind: kind,
            FailureMessage: error.Message, HttpStatus: (int?)status);
    }
}
