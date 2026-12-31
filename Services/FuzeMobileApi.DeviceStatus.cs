using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private sealed record DeviceStatusReport(string? Version, string? State, string? Ticket);
    internal sealed record PairedDeviceStatus(string Version, string State, string? Title, DateTime SeenUtc);
    private static readonly Dictionary<string, PairedDeviceStatus> DeviceStatuses = new(StringComparer.Ordinal);
    private static readonly object DeviceStatusGate = new();

    internal static PairedDeviceStatus? ReadLiveDeviceStatus(string id)
    {
        lock (DeviceStatusGate) return DeviceStatuses.GetValueOrDefault(id);
    }

    private static IResult ReceiveDeviceStatus(HttpContext context, DeviceStatusReport report)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (report.Version is not { Length: >= 1 and <= 40 } version || !char.IsAsciiDigit(version[0]) ||
            !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ||
            report.State is not ("present" or "ready" or "idle" or "playing" or "paused"))
            return Results.BadRequest();

        string? title = null;
        var state = report.State;
        if (state is "playing" or "paused")
        {
            if (!Guid.TryParseExact(report.Ticket, "N", out var key)) return Results.BadRequest();
            lock (MobileVideoGate)
                if (MobileVideoEnabled && MobileVideoTickets.TryGetValue(key.ToString("N"), out var ticket) &&
                    !ticket.Presentation.OfflineDownload && ticket.ExpiresUtc > DateTime.UtcNow &&
                    ticket.Session == MobileVideoSession(account)) title = ticket.Presentation.Title;
            if (title is null) return Results.StatusCode(410);
        }
        else if (!string.IsNullOrEmpty(report.Ticket)) return Results.BadRequest();
        RecordReportedCloseActivity(account, state, title);

        var now = DateTime.UtcNow;
        bool saveVersion;
        lock (DeviceStatusGate)
        {
            var old = DeviceStatuses.GetValueOrDefault(account.SessionId);
            saveVersion = old?.Version != version;
            // A version-only report must not erase an active player or keep old playback alive.
            DeviceStatuses[account.SessionId] = old is not null && now - old.SeenUtc <= TimeSpan.FromSeconds(55) &&
                (state == "present" || state == "ready" && (old.State is "playing" or "paused"))
                ? old with { Version = version }
                : new(version, state == "ready" ? "idle" : state, title, now);
            if (DeviceStatuses.Count > 256)
                foreach (var entry in DeviceStatuses.OrderBy(pair => pair.Value.SeenUtc)
                    .Take(DeviceStatuses.Count - 256).ToArray())
                    DeviceStatuses.Remove(entry.Key);
        }
        if (saveVersion)
            try { LocalAccounts.RememberClientVersion(account.SessionId, version); }
            catch (Exception error) when (error is SqliteException or System.IO.IOException or UnauthorizedAccessException)
            { /* A transient database problem must not interrupt playback. */ }
        return Results.NoContent();
    }
}
