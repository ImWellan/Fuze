using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    // Never expose the authenticated phone API on the Cast HTTP port.
    internal const int CastPort = 47734;
    private const string CastPrefix = "/v1/cast/";
    private const int MaximumCastGrants = 8;
    private static readonly ConcurrentDictionary<string, CastGrant> CastGrants = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim CastReaders = new(4);
    private static WebApplication? _castServer;

    private sealed class CastGrant(string session, string bearer, string library, IPAddress receiver, bool relayed,
        (string Path, long Length, DateTime Modified) original, MobileVideoPresentation presentation,
        string originalMime, MobileVideoConversion? conversion)
    {
        internal readonly string Session = session, Bearer = bearer, Library = library, OriginalMime = originalMime;
        internal readonly IPAddress Receiver = receiver;
        internal readonly bool Relayed = relayed;
        internal readonly (string Path, long Length, DateTime Modified) Original = original;
        internal readonly MobileVideoPresentation Presentation = presentation;
        internal readonly long Expires = Environment.TickCount64 + (long)TimeSpan.FromHours(6).TotalMilliseconds;
        internal readonly SemaphoreSlim Readers = new(2);
        // Only accessed while holding MobileVideoGate.
        internal readonly Dictionary<string, MobileVideoConversion> Jobs = conversion is null
            ? new(StringComparer.Ordinal) : new(StringComparer.Ordinal) { [conversion.Profile.Id] = conversion };
        internal readonly Dictionary<string, MobileVideoConversion> SegmentJobs = new(StringComparer.Ordinal);
        internal FuzeMobileLan? DesktopLan { get; init; }
        internal IPAddress? DesktopAddress { get; init; }
        private IPAddress? _desktopReceiver;

        internal bool AcceptDesktopPeer(IPAddress? peer, IPAddress? local, bool loopback, bool preflight)
        {
            if (loopback || peer is null || local is null || !local.Equals(DesktopAddress) ||
                !local.Equals(DesktopLan?.AddressForCastReceiver(peer))) return false;
            var first = Volatile.Read(ref _desktopReceiver);
            if (first is not null) return first.Equals(peer);
            // The Web Sender SDK does not expose the receiver's IP. The scoped
            // URL is handed to the selected receiver, then bound to its first peer.
            return preflight || (Interlocked.CompareExchange(ref _desktopReceiver, peer, null) ?? peer).Equals(peer);
        }
    }

    internal sealed record CastOpenRequest(string? Receiver, bool ViaRelay, string? OriginalMime, string? SegmentProfile);
    internal sealed record CastReleaseRequest(string? Lease);

    private static async Task StartCastListenerAsync(FuzeMobileLan lan, CancellationToken cancellation)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(FuzeMobileApi).Assembly.FullName,
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders(); // URLs contain scoped media capabilities.
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 24;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            foreach (var address in lan.Addresses.Append(IPAddress.Loopback)) options.Listen(address, CastPort);
        });
        var app = builder.Build();
        app.MapMethods(CastPrefix + "{lease}/{asset}", ["GET", "HEAD", "OPTIONS"], ServeCastAsync);
        MapDesktopCastControls(app);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            await app.StartAsync(deadline.Token).ConfigureAwait(false);
            Volatile.Write(ref _castServer, app);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            UiPerformanceTrace.Event("MOBILE_CAST_LISTENER_UNAVAILABLE", $"error={error.GetType().Name}");
        }
    }

    private static async Task StopCastListenerAsync()
    {
        CloseDesktopCast();
        CastGrants.Clear();
        if (Interlocked.Exchange(ref _castServer, null) is not { } app) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await app.StopAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { await app.DisposeAsync().ConfigureAwait(false); }
    }

    private static void MapCastControls(RouteGroupBuilder api)
    {
        api.MapPost("/video/{ticket:guid}/cast", (HttpContext c, Guid ticket, CastOpenRequest request) =>
            OpenCast(c, ticket.ToString("N"), request));
        api.MapPost("/video/cast/prepare", (HttpContext c, CastPrepareRequest request) => ReadPairedCastPreparation(c, request));
        api.MapPost("/video/cast/release", (HttpContext c, CastReleaseRequest request) =>
        {
            if (MobileBearer(c) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { IsOwner: true } account)
                return Results.Unauthorized();
            if (request.Lease is { } id)
                lock (MobileVideoGate)
                {
                    if (CastGrants.TryGetValue(id, out var grant) && grant.Session == MobileVideoSession(account) &&
                        CastGrants.TryRemove(id, out _))
                    {
                        ForgetCloseWork(account.SessionId, id);
                        foreach (var job in grant.SegmentJobs.Values.Distinct())
                            if (!job.Finished && !CastGrants.Values.Any(other => other.Expires > Environment.TickCount64 &&
                                    other.SegmentJobs.Values.Contains(job)))
                                RemoveMobileVideoConversion(job);
                    }
                }
            return Results.NoContent();
        });
    }

    private static IResult OpenCast(HttpContext context, string ticketId, CastOpenRequest request)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { IsOwner: true } account)
            return Results.Unauthorized();
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (context.Request.QueryString.HasValue || request.Receiver is not { Length: >= 7 and <= 15 } address ||
            !IPAddress.TryParse(address, out var receiver) || receiver.ToString() != address ||
            !IsPrivateCastAddress(receiver))
            return Results.BadRequest();
        if (Volatile.Read(ref _castServer) is null || Volatile.Read(ref _lan) is not { } lan)
            return Results.StatusCode(501);
        // Trust only the observed incoming transport, not headers supplied by a public request.
        bool relayed = request.ViaRelay || IPAddress.Loopback.Equals(context.Connection.LocalIpAddress);
        string authority;
        if (relayed && Volatile.Read(ref _relay) is { } relay)
            authority = relay.CastGateway.GetLeftPart(UriPartial.Authority);
        else if (!relayed && lan.AddressForCastReceiver(receiver) is { } local)
            authority = $"http://{local}:{CastPort}";
        else return Results.StatusCode(409);

        MobileVideoTicket? ticket;
        var session = MobileVideoSession(account);
        lock (MobileVideoGate) MobileVideoTickets.TryGetValue(ticketId, out ticket);
        if (ticket is null || ticket.Session != session || ticket.ExpiresUtc <= DateTime.UtcNow)
            return Results.StatusCode(410);
        var original = ticket.Conversion?.Original ?? (ticket.Path, ticket.Length, ticket.LastWriteUtc);
        if (!LocalAccounts.IsMobileLaunchTargetShared(bearer, ticket.Library, original.Path, accessRevision: account.AccessRevision) ||
            GetMobileVideoFile(original.Path) != original) return Results.NotFound();
        var mime = request.OriginalMime is "video/mp4" or "video/webm" ? request.OriginalMime : "";
        var segmentProfile = ParseCastProfile(request.SegmentProfile);
        if (ticket.CastOnly != (segmentProfile is not null) || (request.SegmentProfile is not null && segmentProfile is null))
            return Results.StatusCode(415);
        if (!ticket.CastOnly && ticket.Conversion is null && mime.Length == 0) return Results.StatusCode(415);
        var asset = segmentProfile is not null ? CastPlaylistName(segmentProfile) : ticket.Conversion is { } job
            ? job.Profile.Id switch { "1080p" => "1080.mp4", "720p" => "720.mp4", _ => null }
            : mime == "video/webm" ? "original.webm" : "original.mp4";
        if (asset is null) return Results.StatusCode(415);

        var lease = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var grant = new CastGrant(session, bearer, ticket.Library, receiver, relayed, original,
            ticket.Presentation, !ticket.CastOnly && ticket.Conversion is null ? mime : "", ticket.Conversion);
        lock (MobileVideoGate)
        {
            if (!MobileVideoEnabled || Volatile.Read(ref _castServer) is null) return Results.StatusCode(403);
            foreach (var old in CastGrants)
                if (old.Value.Expires <= Environment.TickCount64)
                    CastGrants.TryRemove(old.Key, out _);
            // Allow the live stream plus one replacement while the receiver
            // changes quality; the sender releases the superseded lease.
            foreach (var old in CastGrants.Where(item => item.Value.Session == session)
                .OrderByDescending(item => item.Value.Expires).Skip(1).ToArray())
                CastGrants.TryRemove(old.Key, out _);
            if (CastGrants.Count >= MaximumCastGrants || !CastGrants.TryAdd(lease, grant)) return Results.StatusCode(429);
        }
        var leaseBase = authority + CastPrefix + lease + "/";
        return Results.Ok(new { lease, leaseBase, url = leaseBase + asset, relayed });
    }

    private static bool IsPrivateCastAddress(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31);
    }

    private static bool CastAvailable(string lease, CastGrant grant) => CastAvailable(lease, grant, out _);

    private static bool CastAvailable(string lease, CastGrant grant, out LocalAccounts.ConnectedAccount? pairedDevice)
    {
        pairedDevice = null;
        if (grant.Expires <= Environment.TickCount64 || !MobileVideoEnabled ||
            !CastGrants.TryGetValue(lease, out var live) || !ReferenceEquals(grant, live)) return false;
        if (grant.DesktopLan is { } lan)
        {
            if (!ReferenceEquals(lan, Volatile.Read(ref _lan))) return false;
        }
        else
        {
            if (LocalAccounts.ReadConnectedAccount(grant.Bearer) is not { IsOwner: true } account ||
                grant.Session != MobileVideoSession(account) ||
                !LocalAccounts.IsMobileLaunchTargetShared(grant.Bearer, grant.Library, grant.Original.Path, accessRevision: account.AccessRevision))
                return false;
            pairedDevice = account;
        }
        return GetMobileVideoFile(grant.Original.Path) == grant.Original;
    }

    private static async Task ServeCastAsync(HttpContext context, string lease, string asset)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store, no-transform";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        var peer = context.Connection.RemoteIpAddress;
        bool loopback = IPAddress.Loopback.Equals(peer) && IPAddress.Loopback.Equals(context.Connection.LocalIpAddress);
        if (lease.Length != 48 || lease.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            request.QueryString.HasValue || !CastGrants.TryGetValue(lease, out var grant) ||
            (grant.DesktopLan is not null
                ? !AcceptDesktopCastAsset(asset, grant) || !CastAvailable(lease, grant) ||
                  !grant.AcceptDesktopPeer(peer, context.Connection.LocalIpAddress, loopback, HttpMethods.IsOptions(request.Method))
                : (grant.Relayed ? !loopback : loopback || !grant.Receiver.Equals(peer)) || !CastAvailable(lease, grant)))
        {
            response.StatusCode = 404;
            return;
        }
        // These headers apply only to the scoped stream, not the phone API.
        response.Headers.AccessControlAllowOrigin = "*";
        response.Headers.AccessControlAllowMethods = "GET, HEAD, OPTIONS";
        response.Headers.AccessControlAllowHeaders = "Range, Content-Type, Accept-Encoding";
        response.Headers.AccessControlExposeHeaders = "Accept-Ranges, Content-Range, Content-Length";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
        if (HttpMethods.IsOptions(request.Method) || asset is "probe" or "hls-probe") { response.StatusCode = 204; return; }
        if (await ServeCastSegmentsAsync(context, lease, asset, grant).ConfigureAwait(false)) return;
        if (asset is "1080.json" or "720.json")
        {
            var profile = asset == "1080.json" ? PhoneVideoFullHd : PhoneVideoStandard;
            MobileVideoConversion? ready;
            int status;
            lock (MobileVideoGate) (status, ready) = FindCastConversion(grant, profile, prepare: true);
            if (status != 0) { response.StatusCode = status; return; }
            await response.WriteAsJsonAsync(new { ready = ready?.Output is not null,
                percent = ready is null ? -1 : Volatile.Read(ref ready.Percent) }, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        (string Path, long Length, DateTime Modified)? file = null;
        MobileVideoConversion? conversion = null;
        string mime = "video/mp4";
        if (asset == "original.mp4" && grant.OriginalMime == mime ||
            asset == "original.webm" && grant.OriginalMime == "video/webm")
        {
            file = grant.Original;
            mime = grant.OriginalMime;
        }
        else if (asset is "1080.mp4" or "720.mp4")
        {
            lock (MobileVideoGate)
            {
                (_, conversion) = FindCastConversion(grant, asset == "1080.mp4" ? PhoneVideoFullHd : PhoneVideoStandard,
                    prepare: false);
                file = conversion?.Output;
            }
        }
        if (file is not { } expected || GetMobileVideoFile(expected.Path) != expected)
        {
            response.StatusCode = 404;
            return;
        }
        if (!CastReaders.Wait(0)) { response.StatusCode = 429; return; }
        try
        {
            if (!grant.Readers.Wait(0)) { response.StatusCode = 429; return; }
            try { await SendCastFileAsync(context, lease, grant, expected, conversion, mime).ConfigureAwait(false); }
            finally { grant.Readers.Release(); }
        }
        finally { CastReaders.Release(); }
    }

    private static (int Status, MobileVideoConversion? Job) FindCastConversion(CastGrant grant, PhoneVideoProfile profile, bool prepare,
        bool segmented = false)
    {
        if (grant.DesktopLan is not null && !ReferenceEquals(_desktopCast?.Grant, grant)) return (410, null);
        var jobs = segmented ? grant.SegmentJobs : grant.Jobs;
        if (!jobs.TryGetValue(profile.Id, out var job) ||
            !MobileVideoConversions.TryGetValue(job.Id, out var live) || live != job)
        {
            if (!prepare) return (404, null);
            var (status, queued) = QueueMobileVideoConversion(grant.Session, grant.Library, grant.Original,
                grant.Presentation, grant.Presentation.DurationMilliseconds, profile, offlineDownload: false, retryFailed: false,
                segmentedCast: segmented);
            if (status != 0 || queued is null) return (status == 0 ? 503 : status, null);
            jobs[profile.Id] = job = queued;
        }
        if (job.Status != 0) return (job.Status, null);
        job.Touched = DateTime.UtcNow;
        return (0, job);
    }

    private static async Task SendCastFileAsync(HttpContext context, string lease, CastGrant grant,
        (string Path, long Length, DateTime Modified) file, MobileVideoConversion? job, string mime)
    {
        var response = context.Response;
        var range = context.Request.Headers.Range;
        var length = file.Length;
        long first = 0, last = length - 1;
        if (range.Count != 0)
        {
            if (range.Count != 1 || range.ToString().Length > 60 ||
                !RangeHeaderValue.TryParse(range.ToString(), out var parsed) ||
                !parsed.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || parsed.Ranges.Count != 1 ||
                !TryCastRange(parsed.Ranges.Single(), length, out first, out last))
            {
                response.StatusCode = 416;
                response.Headers.ContentRange = FormattableString.Invariant($"bytes */{length}");
                return;
            }
            response.StatusCode = 206;
            response.Headers.ContentRange = FormattableString.Invariant($"bytes {first}-{last}/{length}");
        }
        response.Headers.AcceptRanges = "bytes";
        response.ContentType = mime;
        response.ContentLength = last - first + 1;
        if (HttpMethods.IsHead(context.Request.Method)) return;
        try
        {
            await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
                job is null ? FileShare.Read : FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != length || GetMobileVideoFile(file.Path) != file) { context.Abort(); return; }
            input.Position = first;
            var buffer = new byte[128 * 1024];
            long recheckAt = 0;
            LocalAccounts.ConnectedAccount? pairedDevice = null;
            for (var left = last - first + 1; left > 0;)
            {
                var now = Environment.TickCount64;
                if (now >= recheckAt)
                {
                    if (!CastAvailable(lease, grant, out pairedDevice)) { context.Abort(); return; }
                    if (pairedDevice is not null)
                    {
                        RecordCloseActivity(pairedDevice, lease, grant.Presentation.Title, CloseActivityKind.Cast);
                        await RefreshHostPlaybackPriorityAsync(context).ConfigureAwait(false);
                    }
                    recheckAt = now + 3000;
                    if (job is not null)
                        lock (MobileVideoGate)
                        {
                            if (!MobileVideoConversions.TryGetValue(job.Id, out var live) || live != job)
                            { context.Abort(); return; }
                            job.Touched = DateTime.UtcNow;
                        }
                }
                var size = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)),
                    context.RequestAborted).ConfigureAwait(false);
                if (size == 0) { context.Abort(); return; }
                if (pairedDevice is { } device && !await DeviceTransferLimits.WaitAsync(device.SessionId,
                        device.TransferMbps, size, download: false, ownerPlayback: device.IsOwner,
                        cancellation: context.RequestAborted, cast: true).ConfigureAwait(false))
                {
                    context.Abort();
                    return;
                }
                await response.Body.WriteAsync(buffer.AsMemory(0, size), context.RequestAborted).ConfigureAwait(false);
                if (!context.RequestAborted.IsCancellationRequested)
                    DeviceTransferHistory.RecordSent(DeviceTransferHistory.Operation.Cast, size);
                left -= size;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        { context.Abort(); }
    }

    private static bool TryCastRange(RangeItemHeaderValue requested, long length, out long first, out long last)
    {
        first = requested.From ?? Math.Max(0, length - (requested.To ?? 0));
        last = requested.From.HasValue && requested.To is { } end ? Math.Min(end, length - 1) : length - 1;
        return first >= 0 && first <= last && first < length;
    }
}
