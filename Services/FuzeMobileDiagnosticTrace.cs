using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

/// <summary>Bounded, redacted request evidence. Never stores headers, URLs, bodies or exceptions.</summary>
internal static class FuzeMobileDiagnosticTrace
{
    internal sealed record Entry(DateTime Utc, string TraceId, string Operation, string Method,
        string Transport, int Status, long Milliseconds, string Outcome);
    internal sealed record Pending(string Session, string TraceId, string Operation, string Method, string Transport, long Started);
    private static readonly object Gate = new();
    private static readonly List<(string Session, Entry Entry)> Entries = [];
    internal static string Session(string bearer) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
    internal static string? Operation(string path) => path switch
    {
        "/api/v1/me" => "identity", "/api/v1/player" => "player", "/api/v1/home" => "home",
        "/api/v1/libraries" => "libraries", "/api/v1/libraries/search" => "search",
        "/api/v1/sign-out" => "sign_out", "/api/v1/app/close" => "app_close",
        "/api/v1/player/queue" => "queue", "/api/v1/player/queue/result" => "queue_result",
        "/api/v1/diagnostics/report" => "diagnostics",
        _ when path.StartsWith("/api/v1/libraries/", StringComparison.Ordinal) => path.Split('/').LastOrDefault() switch
        {
            "catalog" => "catalog", "media" => "media", "detail" => "detail", "episodes" => "episodes",
            "play" => "launch", "play-episode" => "launch_episode", "play-result" => "launch_result",
            "watch" => "watch", "undo" => "watch_undo", "result" => "watch_result",
            "poster" or "backdrop" or "still" => "artwork", _ => null
        },
        _ => null
    };
    internal static Pending? Begin(HttpContext context, bool relay)
    {
        var trace = context.Request.Headers["X-Fuze-Trace"].ToString();
        var header = context.Request.Headers.Authorization.ToString();
        var operation = Operation(context.Request.Path.Value ?? "");
        if (!Guid.TryParseExact(trace, "N", out _) || operation is null || header.Length != 71 ||
            !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Method is not ("GET" or "POST" or "PUT")) return null;
        try
        {
            var bearer = header[7..];
            return LocalAccounts.ReadConnectedAccount(bearer) is null ? null :
                new(Session(bearer), trace, operation, context.Request.Method, relay ? "relay" : "local", Stopwatch.GetTimestamp());
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return null; } // Diagnostics cannot block a business request.
    }
    internal static void Complete(Pending? pending, int status, string outcome = "http")
    {
        if (pending is null || pending.Operation == "diagnostics") return;
        var entry = new Entry(DateTime.UtcNow, pending.TraceId, pending.Operation, pending.Method, pending.Transport,
            status, Math.Clamp((long)Stopwatch.GetElapsedTime(pending.Started).TotalMilliseconds, 0, 3_600_000), outcome);
        lock (Gate)
        {
            Entries.RemoveAll(item => item.Entry.Utc < DateTime.UtcNow.AddMinutes(-15));
            if (status < 400 && pending.Operation == "artwork") return;
            if (status < 400 && pending.Method == "GET" && (pending.Operation is "player" or "identity") &&
                Entries.LastOrDefault(item => item.Session == pending.Session && item.Entry.Operation == pending.Operation &&
                    item.Entry.Transport == pending.Transport && item.Entry.Method == "GET" && item.Entry.Status < 400).Entry is { } last &&
                entry.Utc - last.Utc < TimeSpan.FromMinutes(1)) return;
            Entries.Add((pending.Session, entry));
            if (Entries.Count > 512) Entries.RemoveAt(0);
        }
        // Reuse the existing asynchronous Windows diagnostic sink. No raw message or URL.
        UiPerformanceTrace.Event("MOBILE_REQUEST_TRACE",
            $"trace={entry.TraceId} op={entry.Operation} method={entry.Method} transport={entry.Transport} status={entry.Status} ms={entry.Milliseconds} outcome={entry.Outcome}");
    }
    internal static Entry[] Read(string bearer)
    {
        var session = Session(bearer);
        lock (Gate) return Entries.Where(item => item.Session == session && item.Entry.Utc >= DateTime.UtcNow.AddMinutes(-15))
            .TakeLast(128).Select(item => item.Entry).ToArray();
    }
}
