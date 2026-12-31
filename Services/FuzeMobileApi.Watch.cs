using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private sealed class WatchPlan(LocalAccounts.MobileWatchSelection selection, LocalAccounts.MobileWatchItem[] before)
    {
        internal readonly string Token = Guid.NewGuid().ToString("N");
        internal readonly DateTime Expires = DateTime.UtcNow.AddMinutes(10);
        internal readonly LocalAccounts.MobileWatchSelection Selection = selection;
        internal readonly LocalAccounts.MobileWatchItem[] Before = before;
        internal LocalAccounts.MobileWatchItem[]? After;
        internal string? Journal;
        internal bool? AppliedValue;
        internal string Status = "prepared";
    }
    internal sealed class MobileWatchCommand
    {
        public string? Token { get; init; }
        public bool? Watched { get; init; }
    }
    private static readonly SemaphoreSlim WatchSlots = new(1);
    private static readonly Dictionary<string, WatchPlan> WatchPlans = [];

    private static void MapMobileWatch(RouteGroupBuilder api)
    {
        const string route = "/libraries/{libraryId}/media/{mediaId:guid}/watch";
        api.MapGet(route, async (HttpContext context, string libraryId, Guid mediaId, int? season, string? scope) =>
        {
            if (scope is not (null or "series") || scope is not null && season is not null) return Results.BadRequest();
            return await MobileWatchAsync(context, libraryId, mediaId, season, null, null, scope == "series").ConfigureAwait(false);
        }).WithMetadata(GuestAccess);
        api.MapPost(route, (HttpContext context, string libraryId, Guid mediaId, MobileWatchCommand command) =>
            MobileWatchAsync(context, libraryId, mediaId, null, command, "apply")).WithMetadata(GuestAccess);
        api.MapPost(route + "/undo", (HttpContext context, string libraryId, Guid mediaId, MobileWatchCommand command) =>
            MobileWatchAsync(context, libraryId, mediaId, null, command, "undo")).WithMetadata(GuestAccess);
        api.MapGet(route + "/result", (HttpContext context, string libraryId, Guid mediaId, string token) =>
            MobileWatchAsync(context, libraryId, mediaId, null, new MobileWatchCommand { Token = token }, "result")).WithMetadata(GuestAccess);
    }

    private static object WatchReply(WatchPlan plan)
    {
        var items = plan.Status == "undone" ? plan.Before : plan.After ?? plan.Before;
        var count = items.Count(item => item.Watched);
        return new { token = plan.Token, status = plan.Status, canEdit = plan.Selection.CanEdit,
            count = items.Length, watchedCount = count,
            scope = plan.Selection.AllSeasons ? "series" : plan.Selection.Season is not null ? "season" : "media",
            watched = plan.Selection.Season is null && !plan.Selection.AllSeasons ? count > 0 : count == items.Length,
            canUndo = plan.Status == "applied", expiresUtc = plan.Expires };
    }

    private static async Task<IResult> MobileWatchAsync(HttpContext context, string libraryId, Guid mediaId,
        int? season, MobileWatchCommand? command, string? action, bool allSeasons = false)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (!account.IsOwner && !account.CanEditProgress) return Results.StatusCode(403);
        if (!IsLibraryId(libraryId) || season is < 0 || command is not null &&
            (!Guid.TryParseExact(command.Token, "N", out _) || action == "apply" && command.Watched is null)) return Results.BadRequest();
        if (!await WatchSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
            return Results.StatusCode(503);
        try
        {
            foreach (var expired in WatchPlans.Where(pair => pair.Value.Expires < DateTime.UtcNow).Select(pair => pair.Key).ToArray())
                WatchPlans.Remove(expired);
            var library = await OnMainWindow(context, main => main.CaptureMobileLibrary(libraryId)).ConfigureAwait(false);
            if (library is null) return Results.NotFound();
            WatchPlan plan;
            if (command is null)
            {
                if (WatchPlans.Count >= 256) return Results.StatusCode(429);
                var selection = LocalAccounts.ReadMobileWatchSelection(bearer, libraryId, library, mediaId.ToString("N"), season, context.RequestAborted, allSeasons);
                if (selection is null) return Results.NotFound();
                if (!selection.Owner && !selection.CanEdit) return Results.StatusCode(403);
                // Discard old previews, never an undo or uncertain-write receipt.
                foreach (var old in WatchPlans.Where(pair => pair.Value.Selection.SessionId == selection.SessionId &&
                    pair.Value.Status == "prepared").Take(Math.Max(0, WatchPlans.Values.Count(p =>
                        p.Selection.SessionId == selection.SessionId && p.Status == "prepared") - 15)).Select(pair => pair.Key).ToArray())
                    WatchPlans.Remove(old);
                var before = selection.Owner ? await OnMainWindow(context, main => main.CaptureMobileOwnerWatch(selection)).ConfigureAwait(false)
                    : selection.Items;
                if (before is null) return Results.StatusCode(503);
                plan = new(selection, before);
                WatchPlans.Add(plan.Token, plan);
                return Results.Ok(WatchReply(plan));
            }
            if (!WatchPlans.TryGetValue(command.Token!, out plan!) || plan.Selection.LibraryId != libraryId ||
                plan.Selection.MediaId != mediaId.ToString("N")) return Results.StatusCode(410);
            if (!LocalAccounts.AuthorizeMobileWatch(bearer, plan.Selection, action != "result")) return Results.StatusCode(403);
            if (action == "result") return Results.Ok(WatchReply(plan));
            if (action == "apply" && plan.Status != "prepared")
                return plan.AppliedValue == command.Watched ? Results.Ok(WatchReply(plan)) : Results.Conflict();
            if (action == "undo" && plan.Status == "undone") return Results.Ok(WatchReply(plan));
            if (action == "undo" && plan.Status != "applied") return Results.Conflict();
            var currentSelection = LocalAccounts.ReadMobileWatchSelection(bearer, libraryId, library, mediaId.ToString("N"),
                plan.Selection.Season, context.RequestAborted, plan.Selection.AllSeasons);
            if (currentSelection is null || !currentSelection.Items.Select(item => (item.Id, item.Path))
                .SequenceEqual(plan.Selection.Items.Select(item => (item.Id, item.Path)))) return Results.Conflict();
            var expected = action == "undo" ? plan.After! : plan.Before;
            var observed = plan.Selection.Owner
                ? await OnMainWindow(context, main => main.CaptureMobileOwnerWatch(plan.Selection)).ConfigureAwait(false)
                : currentSelection.Items;
            if (observed is null || !observed.SequenceEqual(expected)) return Results.Conflict();
            var desired = action == "undo" ? plan.Before : plan.Before.Select(item =>
            {
                if (plan.Selection.Season is null && !plan.Selection.AllSeasons && command.Watched == true && item.Id != plan.Selection.MediaId) return item;
                var duration = item.Duration > 0 ? item.Duration : item.Runtime;
                return item with { HasProgress = item.HasProgress || command.Watched == true,
                    Position = command.Watched == true ? duration : 0,
                    Duration = command.Watched == true ? duration : item.Duration, Watched = command.Watched == true };
            }).ToArray();
            if (action == "apply" && desired.SequenceEqual(expected))
            {
                plan.AppliedValue = command.Watched; plan.Status = "unchanged";
                return Results.Ok(WatchReply(plan));
            }
            var after = plan.Selection.Owner
                ? await OnMainWindow(context, main => main.ApplyMobileOwnerWatch(bearer, plan.Selection,
                    expected, desired, id => plan.Journal = id, action == "undo" ? plan.Journal : null)).ConfigureAwait(false)
                : LocalAccounts.WriteMobileGuestWatch(bearer, plan.Selection, expected, desired);
            if (after is null) return Results.Conflict();
            if (action == "undo") plan.Status = "undone";
            else { plan.After = after; plan.AppliedValue = command.Watched; plan.Status = "applied"; }
            return Results.Ok(WatchReply(plan));
        }
        catch (OperationCanceledException) { return Results.StatusCode(503); }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            UiPerformanceTrace.Event("MOBILE_WATCH_FAILED", error.ToString());
            return Results.StatusCode(503);
        }
        catch (System.IO.IOException error)
        {
            UiPerformanceTrace.Event("MOBILE_WATCH_FAILED", error.ToString());
            return Results.StatusCode(503);
        }
        finally { WatchSlots.Release(); }
    }
}
