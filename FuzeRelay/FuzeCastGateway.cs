using System.Net;

/// <summary>The existing same-PC tunnel can serve a scoped Cast lease. This is not a general proxy.</summary>
internal sealed class FuzeCastGateway : IDisposable
{
    private static readonly HashSet<string> Assets = new(StringComparer.Ordinal)
        { "probe", "hls-probe", "original.mp4", "original.webm", "1080.json", "1080.mp4", "720.json", "720.mp4",
            "1080.hls.json", "720.hls.json", "1080.m3u8", "720.m3u8" };
    private static bool IsSegment(string name)
    {
        if (!name.EndsWith(".ts", StringComparison.Ordinal)) return false;
        var digits = name.Length == 14 && name.StartsWith("1080-", StringComparison.Ordinal) ? 5 :
            name.Length == 13 && name.StartsWith("720-", StringComparison.Ordinal) ? 4 : -1;
        return digits >= 0 && name.AsSpan(digits, 6).IndexOfAnyExceptInRange('0', '9') < 0;
    }
    private static readonly string[] ResponseHeaders =
    [
        "Content-Type", "Content-Length", "Content-Range", "Accept-Ranges", "Access-Control-Allow-Origin",
        "Access-Control-Allow-Headers", "Access-Control-Allow-Methods", "Access-Control-Expose-Headers",
        "Access-Control-Allow-Private-Network", "Referrer-Policy"
    ];
    private readonly HttpClient _pc = new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(2), MaxConnectionsPerServer = 12
    }) { BaseAddress = new Uri("http://127.0.0.1:47734/"), Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _slots = new(8);

    internal async Task ForwardAsync(HttpContext context, string lease, string asset)
    {
        if (lease.Length != 48 || lease.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            (!Assets.Contains(asset) && !IsSegment(asset)) || context.Request.QueryString.HasValue)
        { context.Response.StatusCode = 404; return; }
        if (!_slots.Wait(0)) { context.Response.StatusCode = 429; return; }
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), $"v1/cast/{lease}/{asset}");
            if (context.Request.Headers.Range is { Count: 1 } range && range.ToString().Length <= 60)
                request.Headers.TryAddWithoutValidation("Range", range.ToString());
            else if (context.Request.Headers.Range.Count != 0)
            { context.Response.StatusCode = 416; return; }
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            headers.CancelAfter(TimeSpan.FromSeconds(6));
            using var media = await _pc.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token)
                .ConfigureAwait(false);
            context.Response.StatusCode = (int)media.StatusCode;
            context.Response.Headers.CacheControl = "no-store, no-transform";
            foreach (var name in ResponseHeaders)
            {
                if (media.Headers.TryGetValues(name, out var values) ||
                    media.Content.Headers.TryGetValues(name, out values)) context.Response.Headers[name] = values.ToArray();
            }
            if (!HttpMethods.IsHead(context.Request.Method) && media.StatusCode != HttpStatusCode.NoContent)
                await media.Content.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = 503;
        }
        finally { _slots.Release(); }
    }

    public void Dispose() => _pc.Dispose();
}
