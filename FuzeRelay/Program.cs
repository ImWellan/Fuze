using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Threading.RateLimiting;

var installedApp = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
using var installerPresence = File.Exists(Path.Combine(installedApp, "fuze-stable.install"))
    ? new Mutex(false, args is ["--supervise", _]
        ? @"Local\Fuze.Relay.Installed.Supervisor" : @"Local\Fuze.Relay.Installed.Server")
    : null;

if (args is ["--supervise", var gatewayExecutable])
{
    await RelaySupervisor.RunAsync(gatewayExecutable);
    return;
}

// Only the gateway can reach this loopback listener. The mobile envelope is
// opaque here: the host alone can decrypt it and authorize the action.
var registrations = (Environment.GetEnvironmentVariable("FUZE_RELAY_HOSTS") ?? "")
    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
    .Where(ValidId).Distinct(StringComparer.Ordinal).Take(32)
    .ToDictionary(id => id, _ => new HostQueue(), StringComparer.Ordinal);
if (registrations.Count == 0) throw new InvalidOperationException("Aucun hôte Fuze inscrit.");
Console.Error.WriteLine("Initialisation du relais Fuze.");
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 1_600_000;
    options.Limits.MaxConcurrentConnections = 80;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(20);
    options.Listen(IPAddress.Loopback, 47732);
});
var app = builder.Build();
using var castGateway = new FuzeCastGateway();
using var budget = new TokenBucketRateLimiter(new()
{
    TokenLimit = 100, TokensPerPeriod = 50, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
    QueueLimit = 0, AutoReplenishment = true
});
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    using var permit = budget.AttemptAcquire();
    if (!permit.IsAcquired) { context.Response.StatusCode = 429; return; }
    if (context.Request.Headers.ContainsKey("Origin") && !context.Request.Path.StartsWithSegments("/v1/cast"))
    { context.Response.StatusCode = 403; return; }
    await next(context);
});
app.MapGet("/healthz", () => Results.NoContent());
app.MapMethods("/v1/cast/{lease}/{asset}", ["GET", "HEAD", "OPTIONS"], castGateway.ForwardAsync);
// Only registered agents can publish. Read requests contain a 256-bit derived
// index; the AES-GCM capsule is opaque to this process. One entry per host.
const string InviteMediaType = "application/octet-stream";
app.MapPost("/v1/invite/publish", async (HttpContext context) =>
{
    var host = Resolve(context, agent: true);
    if (host is null || context.Request.ContentType != InviteMediaType) return Results.NotFound();
    var data = await Read(context, 4096, context.RequestAborted);
    if (data is not { Length: > 60 }) return Results.BadRequest();
    Volatile.Write(ref host.Invitation, new RelayInvitation(data[..32], data[32..], Environment.TickCount64 + 300_000));
    return Results.NoContent();
});
app.MapPost("/v1/invite/open", async (HttpContext context) =>
{
    if (context.Request.ContentType != InviteMediaType) return Results.NotFound();
    var lookup = await Read(context, 32, context.RequestAborted);
    if (lookup is not { Length: 32 }) return Results.BadRequest();
    var now = Environment.TickCount64;
    foreach (var host in registrations.Values)
    {
        var entry = Volatile.Read(ref host.Invitation);
        if (entry is null) continue;
        if (entry.Expires <= now)
        {
            Interlocked.CompareExchange(ref host.Invitation, null, entry);
            continue;
        }
        if (CryptographicOperations.FixedTimeEquals(entry.Lookup, lookup))
            return Results.Bytes(entry.Capsule, InviteMediaType);
    }
    return Results.NotFound();
});
app.MapPost("/v1/power", async (HttpContext context) =>
{
    var host = Resolve(context, agent: false);
    if (host is null) return Results.NotFound();
    using var permit = host.ClientBudget.AttemptAcquire();
    if (!permit.IsAcquired || !LocalPower.TryEnter()) return Results.StatusCode(429);
    try
    {
        var envelope = await Read(context, 2048, context.RequestAborted);
        var reply = envelope is not null ? LocalPower.Handle(envelope, context.RequestAborted) : null;
        return reply is null ? Results.NotFound() : Results.Bytes(reply, "application/octet-stream");
    }
    finally { LocalPower.Exit(); }
});
app.MapPost("/v1/request", async (HttpContext context) =>
{
    var host = Resolve(context, agent: false);
    if (host is null) return Results.NotFound();
    using var permit = host.ClientBudget.AttemptAcquire();
    if (!permit.IsAcquired || !host.RequestSlots.Wait(0)) return Results.StatusCode(429);
    try
    {
        if (Environment.TickCount64 - Interlocked.Read(ref host.LastPoll) > 15_000)
            return Results.StatusCode(503);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(11));
        var envelope = await Read(context, 8192, deadline.Token);
        if (envelope is not { Length: >= 285 }) return Results.BadRequest();
        var job = new RelayJob(envelope);
        host.Pending[job.Id] = job;
        try
        {
            if (!host.Queue.Writer.TryWrite(job)) return Results.StatusCode(429);
            var answer = await job.Reply.Task.WaitAsync(deadline.Token);
            return answer.Length == 0 ? Results.BadRequest() : Results.Bytes(answer, "application/octet-stream");
        }
        finally { host.Pending.TryRemove(job.Id, out _); }
    }
    catch (OperationCanceledException) { return Results.StatusCode(504); }
    finally { host.RequestSlots.Release(); }
});
app.MapPost("/v1/next", async (HttpContext context) =>
{
    var host = Resolve(context, agent: true);
    if (host is null) return Results.NotFound();
    if (!host.PollSlots.Wait(0)) return Results.StatusCode(429);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    deadline.CancelAfter(TimeSpan.FromSeconds(8));
    try
    {
        Interlocked.Exchange(ref host.LastPoll, Environment.TickCount64);
        while (true)
        {
            var job = await host.Queue.Reader.ReadAsync(deadline.Token);
            if (!host.Pending.ContainsKey(job.Id)) continue;
            context.Response.Headers["X-Fuze-Job"] = job.Id;
            return Results.Bytes(job.Envelope, "application/octet-stream");
        }
    }
    catch (OperationCanceledException) { return Results.NoContent(); }
    finally { host.PollSlots.Release(); }
});
app.MapPost("/v1/reply", async (HttpContext context) =>
{
    var host = Resolve(context, agent: true);
    var jobId = context.Request.Headers["X-Fuze-Job"].ToString();
    if (host is null || !Guid.TryParseExact(jobId, "N", out _) || !host.Pending.TryGetValue(jobId, out var job))
        return Results.NotFound();
    var answer = await Read(context, 1_600_000, context.RequestAborted);
    if (answer is null || answer.Length is > 0 and < 30) return Results.BadRequest();
    job.Reply.TrySetResult(answer);
    return Results.NoContent();
});
await app.StartAsync();
Console.Error.WriteLine("Relais Fuze prêt sur la boucle locale.");
await app.WaitForShutdownAsync();

HostQueue? Resolve(HttpContext context, bool agent)
{
    var id = context.Request.Headers["X-Fuze-Host"].ToString();
    if (!ValidId(id) || !registrations.TryGetValue(id, out var host)) return null;
    if (!agent) return host;
    var secret = context.Request.Headers.Authorization.ToString();
    if (secret.Length != 71 || !secret.StartsWith("Bearer ", StringComparison.Ordinal) ||
        !ValidId(secret[7..])) return null;
    return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Convert.FromHexString(secret[7..])),
        Convert.FromHexString(id)) ? host : null;
}

static bool ValidId(string value) => value.Length == 64 &&
    value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

static async Task<byte[]?> Read(HttpContext context, int limit, CancellationToken cancellation)
{
    // Both clients send a known size. No unbounded buffering or slow chunked uploads.
    if (context.Request.ContentLength is not long length || length < 0 || length > limit) return null;
    var bytes = new byte[(int)length];
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(TimeSpan.FromSeconds(5));
    try { await context.Request.Body.ReadExactlyAsync(bytes.AsMemory(), deadline.Token); return bytes; }
    catch (Exception error) when (error is IOException or OperationCanceledException) { return null; }
}

sealed class HostQueue
{
    internal RelayInvitation? Invitation;
    internal long LastPoll = long.MinValue / 2;
    internal SemaphoreSlim RequestSlots { get; } = new(5);
    internal SemaphoreSlim PollSlots { get; } = new(2);
    internal TokenBucketRateLimiter ClientBudget { get; } = new(new()
    {
        TokenLimit = 16, TokensPerPeriod = 8, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        QueueLimit = 0, AutoReplenishment = true
    });
    internal Channel<RelayJob> Queue { get; } = Channel.CreateBounded<RelayJob>(8);
    internal ConcurrentDictionary<string, RelayJob> Pending { get; } = new(StringComparer.Ordinal);
}

sealed record RelayInvitation(byte[] Lookup, byte[] Capsule, long Expires);

sealed record RelayJob(byte[] Envelope)
{
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal TaskCompletionSource<byte[]> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
