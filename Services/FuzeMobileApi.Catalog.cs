using System.Net;
using System.Windows;
using System.Windows.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private static void MapCatalogAndPlayer(RouteGroupBuilder api)
    {
        MapMobileWatch(api);
        MapMobileResume(api);
        MapMobileVideo(api);
        MapMobileQueue(api);
        MapMobileDiagnostics(api);
        api.MapGet("/home", (Func<HttpContext, Task<IResult>>)MobileHomeAsync).WithMetadata(GuestAccess);
        api.MapPost("/libraries/search", async (HttpContext context, MobileLibrarySearchQuery query) =>
        {
            if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
            if (!query.IsValid) return Results.BadRequest();
            var libraries = await OnMainWindow(context, main => main.CaptureMobileSearchLibraries()).ConfigureAwait(false);
            if (libraries is null) return Results.StatusCode(503);
            if (!await CatalogSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
                return Results.StatusCode(503);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(7));
                return Results.Ok(LocalAccounts.SearchMobileLibraries(bearer, libraries, query, deadline.Token));
            }
            catch (OperationCanceledException) { return Results.StatusCode(503); }
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 9)
            { return Results.StatusCode(503); }
            finally { CatalogSlots.Release(); }
        }).WithMetadata(GuestAccess);
        api.MapPost("/libraries/{libraryId}/catalog",
            async (HttpContext context, string libraryId, MobileCatalogQuery query) =>
            {
                if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
                if (!IsLibraryId(libraryId) || !query.IsValid) return Results.BadRequest();
                var library = await OnMainWindow(context, main => main.CaptureMobileLibrary(libraryId)).ConfigureAwait(false);
                if (library is null) return Results.NotFound();
                if (!await CatalogSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
                    return Results.StatusCode(503);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    deadline.CancelAfter(TimeSpan.FromSeconds(7));
                    var result = LocalAccounts.ReadMobileCatalogue(bearer, libraryId, library, query, deadline.Token);
                    return result is null ? Results.NotFound() : Results.Ok(result);
                }
                catch (OperationCanceledException) { return Results.StatusCode(503); }
                catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 9)
                { return Results.StatusCode(503); }
                finally { CatalogSlots.Release(); }
            }).WithMetadata(GuestAccess);
        api.MapGet("/libraries", (Func<HttpContext, Task<IResult>>)(async context =>
        {
            if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
            var libraries = await OnMainWindow(context, main => main.GetMobileLibraries()).ConfigureAwait(false);
            if (libraries is null) return Results.StatusCode(503);
            var allowed = LocalAccounts.ReadMobileLibraries(bearer, libraries, out var showRecent);
            return Results.Ok(new { libraries = allowed, searchByField = true, showRecent });
        })).WithMetadata(GuestAccess);
        api.MapGet("/libraries/{libraryId}/media", async (HttpContext context, string libraryId, int? offset) =>
        {
            if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
            if (!IsLibraryId(libraryId) || offset is < 0 or > 1000000) return Results.BadRequest();
            var libraries = await OnMainWindow(context, main => main.GetMobileLibraries()).ConfigureAwait(false);
            if (libraries is null) return Results.StatusCode(503);
            return LocalAccounts.ReadMobileMedia(bearer, libraryId, offset ?? 0,
                       libraries.Any(library => library.Id == libraryId)) is { } page
                ? Results.Ok(page) : Results.NotFound();
        }).WithMetadata(GuestAccess);
        api.MapGet("/player", (Func<HttpContext, Task<IResult>>)(context => PlayerAsync(context, null)));
        api.MapPost("/app/close", (HttpContext context, MobileCloseRequest request) =>
            CloseWindowsAsync(context, request));
        api.MapGet("/player/artwork/{playbackId}", (HttpContext context, string playbackId) =>
            PlayerArtworkAsync(context, playbackId));
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/detail",
            (HttpContext context, string libraryId, Guid mediaId) => MediaDetailAsync(context, libraryId, mediaId, null)).WithMetadata(GuestAccess);
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/artwork/{kind}",
            (HttpContext context, string libraryId, Guid mediaId, string kind) => MediaDetailAsync(context, libraryId, mediaId, kind)).WithMetadata(GuestAccess);
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/episodes", MobileEpisodesAsync).WithMetadata(GuestAccess);
        api.MapPost("/player", (HttpContext context, MobilePlayerCommand command) => PlayerAsync(context, command));
        api.MapPost("/libraries/{libraryId}/media/{mediaId:guid}/play",
            (HttpContext context, string libraryId, Guid mediaId, MobileLaunchCommand? command) =>
                command is null || command.Token is null && command.Mode is null ? LaunchMobileAsync(context, libraryId, mediaId, false)
                    : MobileResumeAsync(context, libraryId, mediaId, false, command, false));
        api.MapPost("/libraries/{libraryId}/media/{mediaId:guid}/play-episode",
            (HttpContext context, string libraryId, Guid mediaId, MobileLaunchCommand? command) =>
                command is null || command.Token is null && command.Mode is null ? LaunchMobileAsync(context, libraryId, mediaId, true)
                    : MobileResumeAsync(context, libraryId, mediaId, true, command, false));
    }

    private static async Task<IResult> MobileHomeAsync(HttpContext context)
    {
        if (MobileBearer(context) is not { } bearer ||
            LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        // The guest feed reads its own rows, never the desktop snapshot.
        var source = account.IsOwner ? await OnMainWindow(context, main => main.CaptureMobileHome()).ConfigureAwait(false) : null;
        var guestLibraries = !account.IsOwner
            ? await OnMainWindow(context, main => main.CaptureMobileSearchLibraries(includeRecent: true)).ConfigureAwait(false) : null;
        if (source is null && guestLibraries is null) return Results.StatusCode(503);
        if (!await CatalogSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
            return Results.StatusCode(503);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(7));
            if (guestLibraries is not null)
            {
                var guest = LocalAccounts.ReadMobileGuestHome(bearer, guestLibraries, deadline.Token);
                return guest is null ? Results.Unauthorized() : Results.Ok(guest);
            }
            var home = LocalAccounts.ReadMobileHome(bearer, source!, deadline.Token, out var preparing);
            if (preparing)
            {
                UiPerformanceTrace.Event("MOBILE_HOME_SNAPSHOT", "source=pending");
                return Results.StatusCode(503);
            }
            return home is null ? Results.Unauthorized() : Results.Ok(home);
        }
        catch (OperationCanceledException) { return Results.StatusCode(503); }
        catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 9)
        { return Results.StatusCode(503); }
        finally { CatalogSlots.Release(); }
    }

    private static async Task<IResult> LaunchMobileAsync(HttpContext context, string libraryId, Guid mediaId, bool exactEpisode)
    {
        if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
        if (!IsLibraryId(libraryId)) return Results.BadRequest();
        var path = LocalAccounts.ResolveMobileLaunch(bearer, libraryId, mediaId.ToString("N"));
        if (path is null) return Results.NotFound();
        var launch = await OnMainWindow(context, main => main.ResolveMobileMediaLaunch(libraryId, path, exactEpisode)).ConfigureAwait(false);
        if (launch is null || !LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, launch.Path)) return Results.NotFound();
        var result = await OnMainWindow(context, main => main.LaunchMobileMedia(libraryId, launch)).ConfigureAwait(false);
        return result switch
        {
            "accepted" => Results.Ok(new { accepted = true }),
            "missing" => Results.NotFound(),
            "busy" => Results.Conflict(),
            _ => Results.StatusCode(503)
        };
    }

    private static async Task<IResult> MobileEpisodesAsync(HttpContext context, string libraryId, Guid mediaId, int? season, int? offset, string? focus)
    {
        if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
        if (!IsLibraryId(libraryId) || season is < 0 || offset is < 0 or > 1_000_000 ||
            (focus is not null && (season.HasValue || offset.HasValue || !Guid.TryParseExact(focus, "N", out _))))
            return Results.BadRequest();
        var library = await OnMainWindow(context, main => main.CaptureMobileLibrary(libraryId)).ConfigureAwait(false);
        if (library is null) return Results.NotFound();
        if (!await CatalogSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
            return Results.StatusCode(503);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(7));
            var result = LocalAccounts.ReadMobileSeries(bearer, libraryId, library, mediaId.ToString("N"),
                season, offset ?? 0, deadline.Token, focus);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (OperationCanceledException) { return Results.StatusCode(503); }
        catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 9)
        { return Results.StatusCode(503); }
        finally { CatalogSlots.Release(); }
    }

    private static readonly SemaphoreSlim CatalogSlots = new(2);

    private static async Task<IResult> PlayerAsync(HttpContext context, MobilePlayerCommand? request)
    {
        if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
        if (request is not null &&
            (!Guid.TryParseExact(request.PlaybackId, "N", out _) ||
             request.Action is not ("play" or "pause" or "back" or "forward" or "quieter" or "louder" or "mute"
                 or "muted" or "unmute" or "seek" or "volume" or "audio" or "subtitles" or "stop" or "fullscreen" or "windowed" or "previous" or "next") ||
             (request.Action == "seek" && (request.Value is null or < 0 or > int.MaxValue)) ||
             (request.Action == "volume" && (request.Value is null or < 0 or > 125)) ||
             (request.Action is "audio" or "subtitles" && (request.Value is null or < -1 or > int.MaxValue))))
            return Results.BadRequest();

        var snapshot = await OnMainWindow(context, main => main.CaptureMobilePlayback()).ConfigureAwait(false);
        if (snapshot is null) return Results.StatusCode(503);
        var sagaLibrary = snapshot.Saga is { } saga ? LibraryIndexStore.GetLibraryKey(saga.Library) : null;
        var grant = LocalAccounts.AuthorizeMobilePlayback(bearer, snapshot.Path, snapshot.Previous, snapshot.Next,
            snapshot.Libraries, includeLocation: true, originLibraryId: sagaLibrary ?? snapshot.OriginLibraryId,
            previousTargets: snapshot.PreviousTargets, nextTargets: snapshot.NextTargets,
            navigationLibraryId: sagaLibrary);
        MainWindow.MobilePlayerState Describe(MainWindow.MobilePlayerState state)
        {
            // The authenticated desktop appearance is valid even without an active/shared media.
            state = state with { Accent = state.Accent ?? snapshot.Accent };
            return grant.IsOwner ? state with
            {
                PowerInstance = MobilePowerInstance.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Relay = IPAddress.Loopback.Equals(context.Connection.LocalIpAddress) ? null : Volatile.Read(ref _relay)?.Descriptor
            }
            : state;
        }
        if (!grant.Current)
            return request is null ? Results.Ok(Describe(new(false))) : Results.Conflict();
        if (request is not null && request.PlaybackId != snapshot.PlaybackId) return Results.Conflict();
        // Recheck the item identity on the dispatcher immediately before any side effect.
        var state = await OnMainWindow(context,
            main => main.ApplyMobilePlayback(snapshot, grant, request?.Action, request?.Value)).ConfigureAwait(false);
        if (state is not null) return Results.Ok(Describe(state.Available ? state with { Location = grant.Location } : state));
        return request is null ? Results.Ok(Describe(new(false))) : Results.Conflict();
    }

    private static bool IsLibraryId(string value) => value.Length == 64 &&
        value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F'));

    private static string? MobileBearer(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.Length == 71 && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : null;
    }

    private static async Task<T?> OnMainWindow<T>(HttpContext context, Func<MainWindow, T?> action) where T : class
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await app.Dispatcher.InvokeAsync(
                () => !deadline.IsCancellationRequested && IsRunning && app.MainWindow is MainWindow main
                    ? action(main) : null, DispatcherPriority.Background, deadline.Token).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
    }

    internal sealed class MobilePlayerCommand
    {
        public MobilePlayerCommand() { }
        public string? PlaybackId { get; init; }
        public string? Action { get; init; }
        public long? Value { get; init; }
    }
}
