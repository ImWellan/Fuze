using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private const string DesktopOrigin = "http://127.0.0.1:47734";
    private const string DesktopPrefix = "/desktop-cast/";
    private static DesktopCast? _desktopCast;

    private sealed record DesktopCast(string Key, string Lease, CastGrant Grant, Action OnPlaying);
    internal sealed record DesktopCastLaunch(Uri Controller, string Key);
    internal static bool DesktopCastReady => MobileVideoEnabled &&
        Volatile.Read(ref _castServer) is not null && Volatile.Read(ref _lan) is not null;

    // Called from the Windows player's explicit user action only. This is not a
    // mobile account, cannot create other media URLs, and is never relayed.
    internal static DesktopCastLaunch? CreateDesktopCast(string path, string title, long position, long duration,
        Action onPlaying)
    {
        if (!MainWindow.IsPhoneVideoConversionCandidate(path) || GetMobileVideoFile(path) is not { } source)
            return null;
        var mime = System.IO.Path.GetExtension(source.Path).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            _ => ""
        };
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var lease = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        lock (MobileVideoGate)
        {
            if (!MobileVideoEnabled || Volatile.Read(ref _castServer) is null ||
                Volatile.Read(ref _lan) is not { } lan || lan.Addresses.FirstOrDefault() is not { } address)
                return null;
            foreach (var old in CastGrants)
                if (old.Value.Expires <= Environment.TickCount64) CastGrants.TryRemove(old.Key, out _);
            CloseDesktopCast();
            var info = new MobileVideoPresentation(MobileText(title, 300), Math.Clamp(position, 0, Math.Max(0, duration)),
                15, 25, null, null, null, 0, Math.Max(0, duration), ProgressSupported: false);
            var grant = new CastGrant("desktop:" + key, "", "", address, false, source, info, mime, null)
            {
                DesktopLan = lan,
                DesktopAddress = address
            };
            if (CastGrants.Count >= MaximumCastGrants || !CastGrants.TryAdd(lease, grant)) return null;
            Volatile.Write(ref _desktopCast, new(key, lease, grant, onPlaying));
            return new(new Uri(DesktopOrigin + DesktopPrefix + key + "/"), key);
        }
    }

    internal static void CloseDesktopCast(string? key = null)
    {
        lock (MobileVideoGate)
        {
            if (_desktopCast is not { } current || key is not null && current.Key != key) return;
            Volatile.Write(ref _desktopCast, null);
            CastGrants.TryRemove(current.Lease, out _);
            foreach (var job in MobileVideoConversions.Values.Where(job => job.Session == current.Grant.Session).ToArray())
                RemoveMobileVideoConversion(job);
        }
    }

    private static bool AcceptDesktopCastAsset(string asset, CastGrant grant) =>
        asset is "probe" or "hls-probe" or "1080.json" or "1080.mp4" or "720.json" or "720.mp4"
            or "1080.hls.json" or "1080.m3u8" or "720.hls.json" or "720.m3u8" ||
        asset == "original.mp4" && grant.OriginalMime == "video/mp4" ||
        asset == "original.webm" && grant.OriginalMime == "video/webm" ||
        IsCastSegment(asset, "1080") || IsCastSegment(asset, "720");

    private static void MapDesktopCastControls(WebApplication app)
    {
        app.MapGet(DesktopPrefix + "{key}/", (HttpContext c, string key) =>
            DesktopAsset(c, key, "index.html", "text/html; charset=utf-8"));
        app.MapGet(DesktopPrefix + "{key}/control.js", (HttpContext c, string key) =>
            DesktopAsset(c, key, "control.js", "text/javascript; charset=utf-8"));
        app.MapGet(DesktopPrefix + "{key}/style.css", (HttpContext c, string key) =>
            DesktopAsset(c, key, "style.css", "text/css; charset=utf-8"));
        app.MapGet(DesktopPrefix + "{key}/state", (HttpContext c, string key) =>
        {
            if (AuthorizeDesktopCast(c, key, command: true) is not { } cast) return Results.NotFound();
            var grant = cast.Grant;
            return Results.Ok(new
            {
                Base = $"http://{grant.DesktopAddress}:{CastPort}{CastPrefix}{cast.Lease}/",
                grant.OriginalMime, grant.Presentation.Title,
                French = LocalizationService.CurrentCulture.TwoLetterISOLanguageName == "fr",
                grant.Presentation.PositionMilliseconds, grant.Presentation.DurationMilliseconds
            });
        });
        app.MapPost(DesktopPrefix + "{key}/prepare/{profile}", (HttpContext c, string key, string profile) =>
        {
            if (AuthorizeDesktopCast(c, key, command: true) is not { } cast ||
                ParseCastProfile(profile) is not { } quality) return Results.NotFound();
            return ReadCastPreparation(cast.Grant, quality, cast.Grant.Presentation.PositionMilliseconds);
        });
        app.MapPost(DesktopPrefix + "{key}/playing", (HttpContext c, string key) =>
        {
            if (AuthorizeDesktopCast(c, key, command: true) is not { } cast) return Results.NotFound();
            cast.OnPlaying();
            return Results.NoContent();
        });
        app.MapPost(DesktopPrefix + "{key}/release", (HttpContext c, string key) =>
        {
            if (AuthorizeDesktopCast(c, key, command: true) is null) return Results.NotFound();
            CloseDesktopCast(key);
            return Results.NoContent();
        });
    }

    private static IResult DesktopAsset(HttpContext context, string key, string name, string contentType)
    {
        if (AuthorizeDesktopCast(context, key, command: false) is null) return Results.NotFound();
        var stream = typeof(FuzeMobileApi).Assembly.GetManifestResourceStream("Fuze.DesktopCast." + name);
        return stream is null ? Results.NotFound() : Results.Stream(stream, contentType);
    }

    private static DesktopCast? AuthorizeDesktopCast(HttpContext context, string key, bool command)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self' https://www.gstatic.com; " +
            "style-src 'self'; connect-src 'self' https://www.gstatic.com; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        var origin = request.Headers.Origin;
        if (request.Host.Value != $"127.0.0.1:{CastPort}" || request.QueryString.HasValue ||
            !Equals(context.Connection.LocalIpAddress, IPAddress.Loopback) ||
            !Equals(context.Connection.RemoteIpAddress, IPAddress.Loopback) ||
            (origin.Count != 0 && (origin.Count != 1 || origin[0] != DesktopOrigin)) ||
            (command && (request.Headers["X-Fuze-Desktop"] != "1" ||
                HttpMethods.IsPost(request.Method) && origin.Count != 1)) ||
            Volatile.Read(ref _desktopCast) is not { } desktop || desktop.Key != key ||
            !CastAvailable(desktop.Lease, desktop.Grant))
            return null;
        return desktop;
    }
}
