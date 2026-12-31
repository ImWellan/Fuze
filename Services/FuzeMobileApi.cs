using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FusePlayer.Services;

/// <summary>Opt-in HTTPS restricted to the PC's private IPv4 subnets.</summary>
internal static partial class FuzeMobileApi
{
    internal const int Port = 47731;
    private static readonly SemaphoreSlim Lifecycle = new(1, 1);
    private static WebApplication? _server;
    private static FuzeMobileLan? _lan;
    private static FuzeMobileRelay? _relay;
    internal static bool IsRunning => Volatile.Read(ref _server) is not null;
    // Kept in diagnostics for older clients; QR enrollment needs no UDP discovery.
    internal static bool DiscoveryAvailable => false;
    private sealed class GuestRoute { }
    private static readonly GuestRoute GuestAccess = new();

    internal static async Task<(LocalAccounts.PairingInvitation Invitation, string Code)> ApproveRemotePairingAsync(
        string scope, string[]? guestLibraries = null, bool guestTracking = true, bool guestDownloads = false,
        bool windowsGuest = false, string? linkedDeviceId = null)
    {
        var lan = Volatile.Read(ref _lan);
        var relay = Volatile.Read(ref _relay);
        if (lan is null || relay is null || lan.Addresses.FirstOrDefault() is not { } host)
            throw new InvalidOperationException(LocalizationService.Get("Settings.Phone.RemotePairing.Offline"));
        var digits = FuzeRemotePairingCode.NewDigits();
        var lookup = FuzeRemotePairingCode.Derive(digits, "lookup");
        var grant = FuzeRemotePairingCode.Derive(digits, "authorization");
        LocalAccounts.PairingInvitation? invitation = null;
        var prepared = false;
        try
        {
            invitation = LocalAccounts.ApproveDeviceLocally(scope, grant, guestLibraries,
                guestTracking, guestDownloads, windowsGuest, linkedDeviceId);
            var capsule = FuzeRemotePairingCode.Seal(digits, lookup, host.ToString(), lan.Fingerprint, relay.Descriptor, windowsGuest);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            if (!await relay.PublishInvitationAsync(lookup, capsule, timeout.Token).ConfigureAwait(false) ||
                !await FuzeRemotePairingCode.DirectoryHasAsync(lookup, capsule, timeout.Token).ConfigureAwait(false) ||
                !ReferenceEquals(relay, Volatile.Read(ref _relay)))
                throw new InvalidOperationException(LocalizationService.Get("Settings.Phone.RemotePairing.Offline"));
            prepared = true;
            return (invitation, string.Join(" ", Enumerable.Range(0, 6).Select(i => digits.Substring(i * 5, 5))));
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            throw new InvalidOperationException(LocalizationService.Get("Settings.Phone.RemotePairing.Offline"), error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(lookup);
            CryptographicOperations.ZeroMemory(grant);
            if (!prepared && invitation is not null) LocalAccounts.CancelDeviceInvitation(invitation.Id);
        }
    }
    private static readonly SemaphoreSlim Requests = new(8, 8);
    private static readonly FixedWindowRateLimiter PairingRequests = new(new()
    {
        PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
    });

    private static async Task StartAsync(CancellationToken cancellation = default)
    {
        await Lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_server is not null) return;
            cancellation.ThrowIfCancellationRequested();
            LocalAccounts.PreparePhonePairing();
            var lan = new FuzeMobileLan();
            var relay = FuzeMobileRelay.TryCreate(lan.Certificate);
            WebApplication? app = null;
            try
            {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [], ApplicationName = typeof(FuzeMobileApi).Assembly.FullName,
                EnvironmentName = Environments.Production
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders(); // no request headers, payload or URL logging
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                var listenAddresses = relay is null ? lan.Addresses : lan.Addresses.Append(IPAddress.Loopback);
                foreach (var address in listenAddresses)
                    options.Listen(address, Port, listener =>
                    {
                        listener.Protocols = HttpProtocols.Http1;
                        listener.UseHttps(https =>
                        {
                            https.ServerCertificate = lan.Certificate;
                            https.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 |
                                System.Security.Authentication.SslProtocols.Tls13;
                        });
                    });
                options.Limits.MaxRequestBodySize = 4096;
                options.Limits.MaxConcurrentConnections = 24;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
                options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            });
                app = builder.Build();
                app.Use(async (context, next) =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    var currentRelay = Volatile.Read(ref _relay);
                    var localAgent = currentRelay is not null && IPAddress.Loopback.Equals(context.Connection.LocalIpAddress)
                        && IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress)
                        && currentRelay.AuthorizesLocal(context.Request.Headers["X-Fuze-Local-Agent"].ToString(), context.Request.Path,
                            context.Request.QueryString, context.Request.Method);
                    if (!context.Request.IsHttps || (!localAgent && !lan.Contains(context.Connection.RemoteIpAddress)) ||
                        context.Request.Headers.ContainsKey("Origin"))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    var diagnostic = FuzeMobileDiagnosticTrace.Begin(context, localAgent);
                    if (!Requests.Wait(0))
                    {
                        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        FuzeMobileDiagnosticTrace.Complete(diagnostic, 429);
                        return;
                    }
                    try { await next(context).ConfigureAwait(false); }
                    catch (UnauthorizedAccessException) { if (!context.Response.HasStarted) context.Response.StatusCode = 403; }
                    catch (NotSupportedException) { if (!context.Response.HasStarted) context.Response.StatusCode = 403; }
                    catch (ArgumentException) { if (!context.Response.HasStarted) context.Response.StatusCode = 400; }
                    catch (Exception)
                    {
                        FuzeMobileDiagnosticTrace.Complete(diagnostic, context.RequestAborted.IsCancellationRequested ? 499 : 500, "exception");
                        diagnostic = null;
                        throw;
                    }
                    finally { Requests.Release(); FuzeMobileDiagnosticTrace.Complete(diagnostic, context.Response.StatusCode); }
                });
                var api = app.MapGroup("/api/v1");
                // New routes require explicit review before guests can use them.
                api.AddEndpointFilter(async (invocation, next) =>
                {
                    var context = invocation.HttpContext;
                    if (context.GetEndpoint()?.Metadata.GetMetadata<GuestRoute>() is null &&
                        MobileBearer(context) is { } bearer &&
                        LocalAccounts.ReadConnectedAccount(bearer) is { IsOwner: false })
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    return await next(invocation).ConfigureAwait(false);
                });
                MapCatalogAndPlayer(api);
                api.MapPost("/device-status", (HttpContext context, DeviceStatusReport report) =>
                    ReceiveDeviceStatus(context, report)).WithMetadata(GuestAccess);
                api.MapPost("/pair-remote", (HttpContext context, RemotePairingRequest request) =>
                {
                    var currentRelay = Volatile.Read(ref _relay);
                    if (currentRelay is null || !IPAddress.Loopback.Equals(context.Connection.LocalIpAddress) ||
                        !IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) ||
                        !currentRelay.AuthorizesLocal(context.Request.Headers["X-Fuze-Local-Agent"].ToString(),
                            context.Request.Path, context.Request.QueryString, context.Request.Method))
                        return Results.StatusCode(403);
                    using var permit = PairingRequests.AttemptAcquire();
                    if (!permit.IsAcquired) return Results.StatusCode(429);
                    var session = LocalAccounts.RedeemRemoteInvitation(request.Authorization, request.DeviceName,
                        request.WindowsGuest, request.AndroidDeviceKey);
                    return session is null ? Results.Unauthorized() : Results.Ok(new { token = session.Bearer, expiresUtc = session.ExpiresUtc });
                });
                api.MapGet("/me", (HttpContext context) => ForDevice(context, bearer =>
                {
                    var account = LocalAccounts.ReadConnectedAccount(bearer);
                    if (account is null) return Results.Unauthorized();
                    return Results.Ok(new
                    {
                        account.DisplayName, account.IsOwner, account.CanEditProgress, account.CanDownload, account.WindowsGuest,
                        guestProfileId = account.WindowsGuest ? account.AccountId : null, account.TrackingRevision,
                        relay = IPAddress.Loopback.Equals(context.Connection.LocalIpAddress) ? null : Volatile.Read(ref _relay)?.Descriptor
                    });
                })).WithMetadata(GuestAccess);
                api.MapPost("/sign-out", (HttpContext context) => ForDevice(context, bearer =>
                {
                    if (LocalAccounts.ReadConnectedAccount(bearer) is { } account)
                        ForgetDeviceCloseActivity(account.SessionId);
                    LocalAccounts.SignOutDevice(bearer);
                    return Results.NoContent();
                })).WithMetadata(GuestAccess);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                await app.StartAsync(deadline.Token).ConfigureAwait(false);
                Volatile.Write(ref _lan, lan);
                await StartCastListenerAsync(lan, cancellation).ConfigureAwait(false);
                Volatile.Write(ref _server, app);
                Volatile.Write(ref _relay, relay);
                relay?.Start();
                if (relay is not null)
                {
                    WriteRelayPowerConfiguration();
                    StartRelayConfigurationMonitor(lan.Certificate);
                }
            }
            catch
            {
                await StopCastListenerAsync().ConfigureAwait(false);
                try { if (app is not null) await app.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    if (relay is not null) await relay.DisposeAsync().ConfigureAwait(false);
                    lan.Dispose();
                }
                throw;
            }
        }
        finally { Lifecycle.Release(); }
    }

    private static IResult ForDevice(HttpContext context, Func<string, IResult> action)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.Length != 71 || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Results.Unauthorized();
        var bearer = header[7..];
        if (LocalAccounts.ReadConnectedAccount(bearer) is null) return Results.Unauthorized();
        return action(bearer);
    }

    private static async Task StopAsync()
    {
        await Lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _server, null) is not { } app) return;
            await StopCastListenerAsync().ConfigureAwait(false);
            ClearMobileVideoTickets();
            LocalAccounts.ClearPendingDeviceInvitations();
            await StopRelayConfigurationMonitorAsync().ConfigureAwait(false);
            var lan = Interlocked.Exchange(ref _lan, null);
            var relay = Interlocked.Exchange(ref _relay, null);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                if (relay is not null) await relay.DisposeAsync().ConfigureAwait(false);
                await app.StopAsync(deadline.Token).ConfigureAwait(false);
            }
            finally
            {
                try { await app.DisposeAsync().ConfigureAwait(false); }
                finally { lan?.Dispose(); }
            }
        }
        finally { Lifecycle.Release(); }
    }

    internal sealed record RemotePairingRequest(string? Authorization, string? DeviceName, bool WindowsGuest = false,
        string? AndroidDeviceKey = null);

}
