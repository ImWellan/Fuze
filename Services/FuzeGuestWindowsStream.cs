using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FusePlayer.Services;

/// <summary>Provides byte ranges to libmpv without exposing the host bearer to the player.</summary>
internal sealed class FuzeGuestWindowsStream : IAsyncDisposable
{
    private readonly WebApplication _app;
    internal string Location { get; }
    private FuzeGuestWindowsStream(WebApplication app, string location) => (_app, Location) = (app, location);

    internal static async Task<FuzeGuestWindowsStream> StartAsync(FuzeGuestWindowsClient client,
        FuzeGuestWindowsClient.Video video, CancellationToken cancellation)
    {
        var route = "/media/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + video.Extension;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 4;
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        app.MapMethods(route, ["GET", "HEAD"], (RequestDelegate)(async context =>
        {
            var request = context.Request;
            var response = context.Response;
            if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) ||
                request.Host.Host != "127.0.0.1" || request.Headers.ContainsKey("Origin") || request.QueryString.HasValue)
            {
                response.StatusCode = 403;
                return;
            }
            response.Headers["Accept-Ranges"] = "bytes";
            response.Headers["Cache-Control"] = "no-store";
            response.ContentType = "application/octet-stream";
            long start = 0, end = video.Length - 1;
            if (request.Headers.TryGetValue("Range", out var header))
            {
                var range = RangeHeaderValue.TryParse(header.ToString(), out var parsed) &&
                    parsed.Unit == "bytes" && parsed.Ranges.Count == 1 ? parsed.Ranges.Single() : null;
                if (range is { From: long from }) { start = from; end = Math.Min(end, range.To ?? end); }
                else if (range is { To: > 0 } suffix) start = Math.Max(0, video.Length - suffix.To!.Value);
                else start = video.Length;
                if (start > end)
                {
                    response.StatusCode = 416;
                    response.Headers["Content-Range"] = FormattableString.Invariant($"bytes */{video.Length}");
                    return;
                }
                response.StatusCode = 206;
                response.Headers["Content-Range"] = FormattableString.Invariant($"bytes {start}-{end}/{video.Length}");
            }
            response.ContentLength = end - start + 1;
            if (HttpMethods.IsHead(request.Method)) return;
            try
            {
                for (long offset = start; offset <= end;)
                {
                    var blockStart = offset / video.BlockSize * video.BlockSize;
                    var block = await client.ReadBlockAsync(video, blockStart, context.RequestAborted).ConfigureAwait(false);
                    var skip = (int)(offset - blockStart);
                    var count = (int)Math.Min(block.Length - skip, end - offset + 1);
                    await response.Body.WriteAsync(block.AsMemory(skip, count), context.RequestAborted).ConfigureAwait(false);
                    offset += count;
                }
            }
            catch (OperationCanceledException) { context.Abort(); }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                if (response.HasStarted) context.Abort();
                else
                {
                    response.Headers.Clear();
                    response.StatusCode = 502;
                    response.ContentLength = 0;
                }
            }
        }));
        try
        {
            await app.StartAsync(cancellation).ConfigureAwait(false);
            return new(app, app.Urls.Single().TrimEnd('/') + route);
        }
        catch { await app.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _app.StopAsync(deadline.Token).ConfigureAwait(false); }
        finally { await _app.DisposeAsync().ConfigureAwait(false); }
    }
}
