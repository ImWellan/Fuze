using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    internal sealed class MobileLaunchCommand
    {
        public string? Token { get; init; }
        public string? Mode { get; init; }
    }
    private sealed class ResumePlan(string session, string library, string media, bool exact,
        MainWindow.MobileResumePreview preview)
    {
        internal readonly string Token = Guid.NewGuid().ToString("N");
        internal readonly DateTime Expires = DateTime.UtcNow.AddMinutes(10);
        internal readonly string Session = session, Library = library, Media = media;
        internal readonly bool Exact = exact;
        internal readonly MainWindow.MobileResumePreview Preview = preview;
        internal bool Accepted;
        internal string? Mode;
    }
    private static readonly SemaphoreSlim ResumeSlots = new(1);
    private static readonly Dictionary<string, ResumePlan> ResumePlans = [];

    private static void MapMobileResume(RouteGroupBuilder api)
    {
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/play",
            (HttpContext context, string libraryId, Guid mediaId) => MobileResumeAsync(context, libraryId, mediaId, false, null, false));
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/play-episode",
            (HttpContext context, string libraryId, Guid mediaId) => MobileResumeAsync(context, libraryId, mediaId, true, null, false));
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/play-result",
            (HttpContext context, string libraryId, Guid mediaId, string token) =>
                MobileResumeAsync(context, libraryId, mediaId, false, new MobileLaunchCommand { Token = token }, true));
    }
    private static object ResumeReply(ResumePlan plan) => new
    {
        token = plan.Token, accepted = plan.Accepted, mode = plan.Mode,
        title = MobileText(plan.Preview.Title, 300), canResume = plan.Preview.CanResume,
        positionMilliseconds = plan.Preview.Position, durationMilliseconds = plan.Preview.Duration,
        current = plan.Preview.Current, reason = plan.Preview.Reason,
        source = plan.Preview.Source, expiresUtc = plan.Expires
    };

    private static async Task<IResult> MobileResumeAsync(HttpContext context, string libraryId, Guid mediaId,
        bool exactEpisode, MobileLaunchCommand? command, bool receipt)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is null)
            return Results.Unauthorized();
        if (!IsLibraryId(libraryId) || command is not null &&
            (!Guid.TryParseExact(command.Token, "N", out _) || !receipt && command.Mode is not ("resume" or "start")))
            return Results.BadRequest();
        if (!await ResumeSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
            return Results.StatusCode(503);
        try
        {
            var id = mediaId.ToString("N");
            var session = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
            var path = LocalAccounts.ResolveMobileLaunch(bearer, libraryId, id);
            if (path is null) return Results.NotFound();
            foreach (var old in ResumePlans.Where(pair => pair.Value.Expires < DateTime.UtcNow).Select(pair => pair.Key).ToArray())
                ResumePlans.Remove(old);
            if (command is null)
            {
                foreach (var old in ResumePlans.Where(pair => pair.Value.Session == session && !pair.Value.Accepted)
                    .Take(Math.Max(0, ResumePlans.Values.Count(plan => plan.Session == session && !plan.Accepted) - 7))
                    .Select(pair => pair.Key).ToArray()) ResumePlans.Remove(old);
                if (ResumePlans.Count >= 128) return Results.StatusCode(429);
                var preview = await OnMainWindow(context, main => main.ResolveMobileMediaLaunch(libraryId, path, exactEpisode) is { } launch
                    ? main.CaptureMobileResume(launch) : null).ConfigureAwait(false);
                if (preview is null || !LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, preview.Launch.Path))
                    return Results.NotFound();
                var plan = new ResumePlan(session, libraryId, id, exactEpisode, preview);
                ResumePlans.Add(plan.Token, plan);
                UiPerformanceTrace.Event("MOBILE_RESUME_PREVIEW",
                    $"media={id} source={preview.Source} position={preview.Position} canResume={preview.CanResume}");
                return Results.Ok(ResumeReply(plan));
            }
            if (!ResumePlans.TryGetValue(command.Token!, out var pending) || pending.Library != libraryId ||
                pending.Media != id || pending.Session != session) return Results.StatusCode(410);
            if (!LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, pending.Preview.Launch.Path)) return Results.NotFound();
            if (receipt) return Results.Ok(ResumeReply(pending));
            if (pending.Exact != exactEpisode) return Results.Conflict();
            if (pending.Accepted) return pending.Mode == command.Mode ? Results.Ok(ResumeReply(pending)) : Results.Conflict();
            var outcome = await OnMainWindow(context, main =>
            {
                // Resolve and authorize again at the actual mutation boundary.
                if (!string.Equals(LocalAccounts.ResolveMobileLaunch(bearer, libraryId, id), path, StringComparison.OrdinalIgnoreCase))
                    return "changed";
                var launch = main.ResolveMobileMediaLaunch(libraryId, path, exactEpisode);
                if (launch is null || !ReferenceEquals(launch.Library, pending.Preview.Launch.Library) ||
                    !string.Equals(launch.Path, pending.Preview.Launch.Path, StringComparison.OrdinalIgnoreCase) ||
                    !LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, launch.Path)) return "changed";
                var current = main.CaptureMobileResume(launch);
                if (current.Revision != pending.Preview.Revision || command.Mode == "resume" && !current.CanResume) return "changed";
                var result = main.LaunchMobileMedia(libraryId, launch,
                    command.Mode == "start" ? 0L : current.Current ? null : current.Position);
                if (result == "accepted")
                {
                    // Persist the receipt even if the HTTP caller has gone away.
                    pending.Accepted = true; pending.Mode = command.Mode;
                    UiPerformanceTrace.Event("MOBILE_RESUME_LAUNCH",
                        $"media={id} mode={command.Mode} source={current.Source} position={(command.Mode == "start" ? 0 : current.Position)}");
                }
                return result;
            }).ConfigureAwait(false);
            return outcome switch
            {
                "accepted" => Results.Ok(ResumeReply(pending)),
                "changed" => Results.Conflict(new { reason = "changed" }),
                "busy" => Results.Conflict(new { reason = "busy" }),
                "missing" => Results.NotFound(),
                _ => Results.StatusCode(503)
            };
        }
        catch (OperationCanceledException) { return Results.StatusCode(503); }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        {
            UiPerformanceTrace.Event("MOBILE_RESUME_FAILED", error.ToString());
            return Results.StatusCode(503);
        }
        finally { ResumeSlots.Release(); }
    }
}
