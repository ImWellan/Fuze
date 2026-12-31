using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private sealed record MobileOfflineProgress(string? FileVersion, long Revision, long PositionMilliseconds,
        long DurationMilliseconds, bool Completed, long? TrackingRevision = null, string? GuestProfileId = null);

    private static void MapMobileOffline(RouteGroupBuilder api)
    {
        const string media = "/libraries/{libraryId}/media/{mediaId:guid}";
        api.MapGet(media + "/download-plan", (HttpContext c, string libraryId, Guid mediaId) =>
            PrepareMobileOfflinePlan(c, libraryId, mediaId, "file")).WithMetadata(GuestAccess);
        api.MapGet(media + "/download-next", (HttpContext c, string libraryId, Guid mediaId) =>
            PrepareMobileOfflinePlan(c, libraryId, mediaId, "next")).WithMetadata(GuestAccess);
        api.MapGet(media + "/download-episode", (HttpContext c, string libraryId, Guid mediaId) =>
            PrepareMobileOfflinePlan(c, libraryId, mediaId, "exact")).WithMetadata(GuestAccess);
        api.MapGet(media + "/offline-video", (HttpContext c, string libraryId, Guid mediaId) =>
            PrepareMobileVideo(c, libraryId, mediaId, true, exactDownload: true)).WithMetadata(GuestAccess);
        api.MapPost(media + "/offline-progress", (HttpContext c, string libraryId, Guid mediaId, MobileOfflineProgress checkpoint) =>
            SaveMobileOfflineProgress(c, libraryId, mediaId, checkpoint)).WithMetadata(GuestAccess);
    }

    private static string MobileOfflineFileVersion((string Path, long Length, DateTime Modified) file) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{file.Path.ToUpperInvariant()}\n{file.Length}\n{file.Modified.Ticks}"))));

    private static async Task<IResult> PrepareMobileOfflinePlan(HttpContext context, string libraryId, Guid mediaId, string scope)
    {
        if (MobileBearer(context) is not { } bearer ||
            LocalAccounts.ReadConnectedAccount(bearer) is not { } account) return Results.Unauthorized();
        if (!account.CanDownload) return Results.StatusCode(403);
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (!IsLibraryId(libraryId)) return Results.BadRequest();
        const int pageSize = 24;
        var paged = context.Request.QueryString.HasValue;
        var offset = 0;
        if (paged && (scope != "next" || context.Request.Query.Count != 1 ||
            !context.Request.Query.TryGetValue("offset", out var value) || value.Count != 1 ||
            !int.TryParse(value[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out offset) || offset > 9_999_999))
            return Results.BadRequest();
        long? grant = account.IsOwner ? null : account.DownloadRevision;
        var path = LocalAccounts.ResolveMobileLaunch(bearer, libraryId, mediaId.ToString("N"),
            streamOnly: !account.IsOwner, downloadRevision: grant);
        if (path is null) return Results.NotFound();
        var progress = !account.IsOwner && account.CanEditProgress
            ? LocalAccounts.ReadMobileGuestVideoProgress(bearer, libraryId, account.TrackingRevision) : null;
        var candidates = await OnMainWindow(context, main => main.CaptureMobileOfflineCandidates(
                libraryId, path, scope, offset, paged ? pageSize + 1 : 12, guest: !account.IsOwner, guestProgress: progress))
            .ConfigureAwait(false);
        if (candidates is null) return Results.StatusCode(503);
        var items = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in paged ? candidates.Take(pageSize) : candidates.AsEnumerable())
        {
            var exactPath = candidate.Preview.Launch.Path;
            if (!seen.Add(exactPath) || !MainWindow.IsPhoneVideoConversionCandidate(exactPath) ||
                GetMobileVideoFile(exactPath) is not { } file) continue;
            if (!account.IsOwner && !LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, exactPath,
                    streamOnly: true, downloadRevision: grant)) continue;
            // Resolve the file ID through the same shared-library grant as the player.
            if (LocalAccounts.ReadMobileVideoNeighbours(bearer, libraryId, exactPath, null).Previous is not { } id) continue;
            items.Add(new
            {
                mediaId = id,
                title = MobileText(candidate.Preview.Title, 300),
                edition = MobileText(candidate.Edition, 200),
                bytes = file.Length,
                fileVersion = MobileOfflineFileVersion(file),
                extension = System.IO.Path.GetExtension(file.Path),
                guest = !account.IsOwner,
                compatibleRequired = !SupportsPhoneVideoExtension(file.Path)
            });
            if (!paged && scope == "next" && items.Count == 3) break; // Compatibility with older phones.
        }
        int? nextOffset = paged && candidates.Length > pageSize ? offset + pageSize : null;
        return Results.Ok(new { items, nextOffset });
    }

    private static async Task<IResult> SaveMobileOfflineProgress(HttpContext context, string libraryId, Guid mediaId,
        MobileOfflineProgress checkpoint)
    {
        if (MobileBearer(context) is not { } bearer ||
            LocalAccounts.ReadConnectedAccount(bearer) is not { } account) return Results.Unauthorized();
        // An outbox submission from Windows is explicitly bound to a guest profile.
        // An owner (or a different guest) must never be able to apply it.
        if ((account.WindowsGuest || checkpoint.GuestProfileId is not null) &&
            (!account.WindowsGuest || account.IsOwner || checkpoint.GuestProfileId != account.AccountId))
            return Results.StatusCode(403);
        if (!account.IsOwner && (!account.CanEditProgress || checkpoint.TrackingRevision != account.TrackingRevision))
            return Results.StatusCode(403);
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (!IsLibraryId(libraryId) || context.Request.QueryString.HasValue ||
            checkpoint.FileVersion is not { Length: 64 } version || !version.All(char.IsAsciiHexDigit) ||
            checkpoint.Revision < 0 || checkpoint.DurationMilliseconds is <= 0 or > int.MaxValue ||
            checkpoint.PositionMilliseconds < 0 || checkpoint.PositionMilliseconds > checkpoint.DurationMilliseconds ||
            (checkpoint.Completed && checkpoint.PositionMilliseconds != checkpoint.DurationMilliseconds)) return Results.BadRequest();
        var path = LocalAccounts.ResolveMobileLaunch(bearer, libraryId, mediaId.ToString("N"), streamOnly: !account.IsOwner);
        if (path is null) return Results.NotFound();
        if (GetMobileVideoFile(path) is not { } file || version != MobileOfflineFileVersion(file))
            return Results.StatusCode(410);
        var request = new MobileVideoProgressRequest(checkpoint.PositionMilliseconds, checkpoint.DurationMilliseconds,
            checkpoint.Completed, 1);
        if (!account.IsOwner)
        {
            var status = LocalAccounts.RecordMobileGuestVideoProgress(bearer, libraryId, mediaId.ToString("N"), path,
                request, checkpoint.Revision, account.TrackingRevision, out var revision);
            return status == 200 ? Results.Ok(new { revision }) : Results.StatusCode(status);
        }
        var result = await OnMainWindow<IResult>(context, main =>
        {
            if (!MobileVideoEnabled) return Results.StatusCode(403);
            if (!LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, path, accessRevision: account.AccessRevision))
                return Results.NotFound();
            var status = main.RecordMobileVideoProgress(path, request, checkpoint.Revision, out var revision);
            return status == 200 ? Results.Ok(new { revision }) : Results.StatusCode(status);
        }).ConfigureAwait(false);
        return result ?? Results.StatusCode(503);
    }
}
