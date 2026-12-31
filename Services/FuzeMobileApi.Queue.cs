using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    internal sealed class MobileQueueCommand
    {
        public string? Revision { get; init; }
        public string? ItemId { get; init; }
        public string? RequestId { get; init; }
    }
    private sealed record QueueReceipt(string Session, string ItemId, string Revision, DateTime Expires);
    private static readonly Dictionary<string, QueueReceipt> QueueReceipts = [];
    private static readonly SemaphoreSlim QueueWriteSlot = new(1);
    private static string QueueSession(string bearer) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));

    private static void MapMobileQueue(RouteGroupBuilder api)
    {
        api.MapGet("/player/queue", (HttpContext context, int? offset) => QueueReadGuard(() => MobileQueueAsync(context, offset)));
        api.MapPost("/player/queue", SelectMobileQueueAsync);
        api.MapGet("/player/queue/result", (HttpContext context, string requestId) => QueueReadGuard(() => QueueResultAsync(context, requestId)));
    }
    private static async Task<IResult> QueueReadGuard(Func<Task<IResult>> read)
    {
        try { return await read().ConfigureAwait(false); }
        catch (OperationCanceledException) { return Results.StatusCode(503); }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        { UiPerformanceTrace.Event("MOBILE_QUEUE_FAILED", error.ToString()); return Results.StatusCode(503); }
    }
    private static async Task<IResult> MobileQueueAsync(HttpContext context, int? offset)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is null) return Results.Unauthorized();
        if (offset is < 0 or > 1_000_000) return Results.BadRequest();
        var source = await OnMainWindow(context, main => main.CaptureMobileQueue()).ConfigureAwait(false);
        if (source is null) return Results.StatusCode(503);
        var access = LocalAccounts.AuthorizeMobileQueue(bearer, source);
        var visible = source.Items.Where(item => access.Paths.Contains(item.Path)).ToArray();
        // A sharing change must also invalidate cached pages, even if the PC
        // playlist itself has not changed.
        var visibleOrder = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            source.OrderRevision + string.Join("", visible.Select(item => item.Id)))));
        var currentIndex = Array.FindIndex(visible, item => item.Id == source.CurrentId);
        const int size = 40;
        var start = Math.Min(offset ?? Math.Max(0, currentIndex) / size * size, Math.Max(0, (visible.Length - 1) / size * size));
        return Results.Ok(new
        {
            revision = source.Revision, orderRevision = visibleOrder, total = visible.Length, offset = start,
            previousOffset = start > 0 ? (int?)Math.Max(0, start - size) : null,
            nextOffset = start + size < visible.Length ? (int?)(start + size) : null,
            currentItemId = currentIndex >= 0 ? source.CurrentId : null,
            shuffle = source.Shuffle, repeat = source.Repeat, state = source.State,
            canSelect = access.CanSelect,
            items = visible.Skip(start).Take(size).Select(item => new
            { id = item.Id, title = MobileText(item.Title, 300), durationMilliseconds = item.Duration })
        });
    }
    private static async Task<IResult> SelectMobileQueueAsync(HttpContext context, MobileQueueCommand command)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is null) return Results.Unauthorized();
        if (!Guid.TryParseExact(command.RequestId, "N", out _) || !Guid.TryParseExact(command.ItemId, "N", out _) ||
            command.Revision is not { Length: 64 } || !command.Revision.All(Uri.IsHexDigit)) return Results.BadRequest();
        if (!await QueueWriteSlot.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false)) return Results.StatusCode(503);
        try
        {
            foreach (var old in QueueReceipts.Where(pair => pair.Value.Expires < DateTime.UtcNow).Select(pair => pair.Key).ToArray()) QueueReceipts.Remove(old);
            var session = QueueSession(bearer);
            if (QueueReceipts.TryGetValue(command.RequestId, out var receipt))
            {
                if (receipt.Session != session || receipt.ItemId != command.ItemId || receipt.Revision != command.Revision) return Results.Conflict();
                // Authorization is still required when reading an accepted receipt.
                var snapshot = await OnMainWindow(context, main => main.CaptureMobileQueue()).ConfigureAwait(false);
                if (snapshot is null) return Results.StatusCode(503);
                LocalAccounts.AuthorizeMobileQueue(bearer, snapshot);
                return Results.Ok(new { accepted = true });
            }
            if (QueueReceipts.Count >= 128) return Results.StatusCode(429);
            var outcome = await OnMainWindow(context, main =>
            {
                var result = main.SelectMobileQueue(bearer, command.Revision, command.ItemId);
                if (result == "accepted") QueueReceipts.Add(command.RequestId,
                    new(session, command.ItemId, command.Revision, DateTime.UtcNow.AddMinutes(10)));
                return result;
            }).ConfigureAwait(false);
            return outcome switch
            {
                "accepted" => Results.Ok(new { accepted = true }),
                "changed" or "busy" => Results.Conflict(),
                "missing" => Results.NotFound(),
                _ => Results.StatusCode(503)
            };
        }
        catch (OperationCanceledException) { return Results.StatusCode(503); }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        { UiPerformanceTrace.Event("MOBILE_QUEUE_FAILED", error.ToString()); return Results.StatusCode(503); }
        finally { QueueWriteSlot.Release(); }
    }
    private static async Task<IResult> QueueResultAsync(HttpContext context, string requestId)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is null) return Results.Unauthorized();
        if (!Guid.TryParseExact(requestId, "N", out _)) return Results.BadRequest();
        var snapshot = await OnMainWindow(context, main => main.CaptureMobileQueue()).ConfigureAwait(false);
        if (snapshot is null) return Results.StatusCode(503);
        LocalAccounts.AuthorizeMobileQueue(bearer, snapshot);
        if (!await QueueWriteSlot.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false)) return Results.StatusCode(503);
        try
        {
            return Results.Ok(new { accepted = QueueReceipts.TryGetValue(requestId, out var receipt) &&
                receipt.Session == QueueSession(bearer) && receipt.Expires > DateTime.UtcNow });
        }
        finally { QueueWriteSlot.Release(); }
    }
}
