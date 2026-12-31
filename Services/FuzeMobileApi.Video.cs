using System.Globalization;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    internal const int MobileVideoBlockSize = 1_048_576;
    internal const string MobileVideoFullHdQuery = "?compatible=1&quality=1080p";
    internal const string MobileCastMp4Query = "?compatible=1&cast=1";
    internal const string MobileCastFullHdQuery = MobileVideoFullHdQuery + "&cast=1";
    private static readonly SemaphoreSlim MobileVideoReads = new(2, 2);
    private static readonly object MobileVideoGate = new();
    private static readonly Dictionary<string, MobileVideoTicket> MobileVideoTickets = [];
    private static readonly Dictionary<string, MobileVideoProgressTicket> MobileVideoProgressTickets = [];
    private static string MobileVideoPreferencePath => Path.Combine(StorageRootService.AppDataRoot, "mobile-video.txt");
    private static int _mobileVideo = -1;

    private sealed record MobileVideoTicket(string Session, string Library, string Path, long Length,
        DateTime LastWriteUtc, DateTime CreatedUtc, MobileVideoPresentation Presentation)
    {
        public MobileVideoConversion? Conversion { get; init; }
        public bool CastOnly { get; init; }
        public DateTime ExpiresUtc => CreatedUtc.AddHours(6);
    }
    private sealed record MobileVideoPresentation(string Title, long PositionMilliseconds, int RewindSeconds,
        int ForwardSeconds, string? PreviousMediaId, string? NextMediaId, string? CurrentMediaId,
        long ProgressRevision, long DurationMilliseconds, bool Owner = true, bool ProgressSupported = true,
        long TrackingRevision = 0, long? DownloadRevision = null, bool Watched = false, bool MovieSaga = false,
        bool OfflineDownload = false);

    // A final checkpoint may arrive just after the converted stream was released.
    // Keep this short-lived, session-bound handle independent of the conversion cache.
    private sealed class MobileVideoProgressTicket(string session, string library,
        (string Path, long Length, DateTime Modified) original, DateTime created, MobileVideoPresentation presentation)
    {
        public string Session { get; } = session;
        public string Library { get; } = library;
        public (string Path, long Length, DateTime Modified) Original { get; } = original;
        public DateTime Created { get; } = created;
        public bool Owner { get; } = presentation.Owner;
        public string? MediaId { get; } = presentation.CurrentMediaId;
        public long TrackingRevision { get; } = presentation.TrackingRevision;
        public long Revision = presentation.ProgressRevision;
        public long Sequence;
    }

    internal sealed record MobileVideoProgressRequest(long PositionMilliseconds, long DurationMilliseconds,
        bool Completed, long Sequence);

    internal static bool MobileVideoEnabled
    {
        get
        {
            if (Volatile.Read(ref _mobileVideo) >= 0) return Volatile.Read(ref _mobileVideo) == 1;
            lock (MobileVideoGate)
            {
                if (_mobileVideo < 0)
                {
                    var enabled = false;
                    try { enabled = File.ReadAllText(MobileVideoPreferencePath).Trim() == "on"; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    Volatile.Write(ref _mobileVideo, enabled ? 1 : 0);
                }
                return _mobileVideo == 1;
            }
        }
    }

    internal static void SetMobileVideoEnabled(bool enabled)
    {
        lock (MobileVideoGate)
        {
            var path = MobileVideoPreferencePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, enabled ? "on" : "off");
                File.Move(temporary, path, overwrite: true);
                Volatile.Write(ref _mobileVideo, enabled ? 1 : 0);
                if (!enabled) { CloseDesktopCast(); CastGrants.Clear(); ClearMobileVideoTickets(); }
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void MapMobileVideo(RouteGroupBuilder api)
    {
        MapMobileOffline(api);
        MapCastControls(api);
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/video",
            (HttpContext c, string libraryId, Guid mediaId) => PrepareMobileVideo(c, libraryId, mediaId, false)).WithMetadata(GuestAccess);
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/video-episode",
            (HttpContext c, string libraryId, Guid mediaId) => PrepareMobileVideo(c, libraryId, mediaId, true)).WithMetadata(GuestAccess);
        api.MapGet("/libraries/{libraryId}/media/{mediaId:guid}/video-film",
            (HttpContext c, string libraryId, Guid mediaId) => PrepareMobileVideo(c, libraryId, mediaId, false, exactFilm: true))
            .WithMetadata(GuestAccess);
        api.MapGet("/video/{ticket:guid}/block", (HttpContext c, Guid ticket) => ReadMobileVideoBlock(c, ticket.ToString("N"))).WithMetadata(GuestAccess);
        api.MapPost("/video/{ticket:guid}/progress", (HttpContext c, Guid ticket, MobileVideoProgressRequest request) =>
            WriteMobileVideoProgress(c, ticket.ToString("N"), request)).WithMetadata(GuestAccess);
        api.MapGet("/video-conversion/{id:guid}", (HttpContext c, Guid id) => ReadMobileVideoConversion(c, id.ToString("N"))).WithMetadata(GuestAccess);
        api.MapPost("/video-conversion/{id:guid}/cancel", (HttpContext c, Guid id) => CancelMobileVideoConversion(c, id.ToString("N"))).WithMetadata(GuestAccess);
    }

    private static void ClearMobileVideoTickets()
    {
        ClearCloseActivities();
        lock (MobileVideoGate)
        {
            MobileVideoTickets.Clear();
            MobileVideoProgressTickets.Clear();
            foreach (var job in MobileVideoConversions.Values.ToArray()) RemoveMobileVideoConversion(job);
        }
    }

    private static async Task<IResult> PrepareMobileVideo(HttpContext context, string libraryId, Guid mediaId, bool episode,
        bool exactDownload = false, bool exactFilm = false)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (!IsLibraryId(libraryId)) return Results.BadRequest();
        var query = context.Request.QueryString.Value;
        var lowBandwidth = !exactDownload && string.Equals(query, "?compatible=1&quality=480p", StringComparison.Ordinal);
        var isolatedCast = !exactDownload && (query is MobileCastMp4Query or MobileCastFullHdQuery);
        var fullHd = !exactDownload && (query is MobileVideoFullHdQuery or MobileCastFullHdQuery);
        var compatible = fullHd || lowBandwidth || isolatedCast || string.Equals(query, "?compatible=1", StringComparison.Ordinal);
        var resumeOnly = string.Equals(context.Request.QueryString.Value, "?resume=1", StringComparison.Ordinal);
        // Windows guests receive original bytes; they never schedule CPU work on the host.
        if (account.WindowsGuest && compatible) return Results.StatusCode(415);
        if (exactDownload && !resumeOnly && !account.CanDownload) return Results.StatusCode(403);
        long? downloadGrant = exactDownload && !resumeOnly && !account.IsOwner ? account.DownloadRevision : null;
        var castOnly = !exactDownload && string.Equals(query, "?cast=1", StringComparison.Ordinal);
        if ((castOnly || isolatedCast) && !account.IsOwner) return Results.StatusCode(403);
        if (!compatible && !resumeOnly && !castOnly && context.Request.QueryString.HasValue) return Results.BadRequest();
        var source = LocalAccounts.ResolveMobileLaunch(bearer, libraryId, mediaId.ToString("N"),
            streamOnly: !account.IsOwner, downloadRevision: downloadGrant);
        if (source is null) return Results.NotFound();
        var guestProgress = !account.IsOwner && account.CanEditProgress
            ? LocalAccounts.ReadMobileGuestVideoProgress(bearer, libraryId, account.TrackingRevision) : null;
        var console = await OnMainWindow(context, main => exactDownload || account.WindowsGuest
            ? main.CaptureMobileOfflineVideo(libraryId, source, guest: !account.IsOwner, guestProgress: guestProgress)
            : main.CaptureMobileVideoConsole(libraryId, source, episode, guest: !account.IsOwner,
                guestProgress: guestProgress, exactFilm: exactFilm))
            .ConfigureAwait(false);
        if (console is null || !LocalAccounts.IsMobileLaunchTargetShared(bearer, libraryId, console.Preview.Launch.Path,
                streamOnly: !account.IsOwner, downloadRevision: downloadGrant, accessRevision: account.AccessRevision))
            return Results.NotFound();
        var preview = console.Preview;
        if (!(compatible || resumeOnly || castOnly || account.WindowsGuest ? MainWindow.IsPhoneVideoConversionCandidate(preview.Launch.Path)
                         : SupportsPhoneVideoExtension(preview.Launch.Path)))
            return Results.StatusCode(415);
        var verified = GetMobileVideoFile(preview.Launch.Path);
        if (verified is null) return Results.NotFound();
        var neighbours = LocalAccounts.ReadMobileVideoNeighbours(bearer, libraryId,
            AvailableMobileVideoNeighbour(console.PreviousPath), AvailableMobileVideoNeighbour(console.NextPath),
            verified.Value.Path);

        var session = MobileVideoSession(account);
        var presentation = new MobileVideoPresentation(MobileText(preview.Title, 300),
            preview.CanResume ? preview.Position : 0L, console.RewindSeconds, console.ForwardSeconds,
            neighbours.Previous, neighbours.Next, neighbours.Current, console.ProgressRevision, preview.Duration, account.IsOwner,
            account.IsOwner || guestProgress is not null && neighbours.Current is not null, account.TrackingRevision, downloadGrant,
            guestProgress is not null && guestProgress.TryGetValue(verified.Value.Path, out var saved) && saved.Watched,
            console.MovieSaga, OfflineDownload: exactDownload);
        if (resumeOnly) return Results.Ok(new
        {
            fileVersion = MobileOfflineFileVersion(verified.Value), progressRevision = console.ProgressRevision,
            presentation.ProgressSupported, presentation.TrackingRevision, presentation.Watched,
            presentation.PositionMilliseconds,
            previousEpisodeId = presentation.MovieSaga ? null : presentation.PreviousMediaId,
            nextEpisodeId = presentation.MovieSaga ? null : presentation.NextMediaId,
            previousFilmId = presentation.MovieSaga ? presentation.PreviousMediaId : null,
            nextFilmId = presentation.MovieSaga ? presentation.NextMediaId : null,
            presentation.MovieSaga,
            presentation.DurationMilliseconds, cast1080Supported = account.IsOwner, castSegmentsSupported = account.IsOwner,
            castDedicatedConversion = account.IsOwner
        });
        if (compatible) return BeginMobileVideoConversion(session, libraryId, verified.Value, presentation, preview.Duration,
            fullHd ? PhoneVideoFullHd : lowBandwidth ? PhoneVideoLowBandwidth : PhoneVideoStandard, exactDownload, isolatedCast);
        return IssueMobileVideoTicket(Guid.NewGuid().ToString("N"), session, libraryId, verified.Value, presentation, castOnly: castOnly);
    }

    // Caller may already hold MobileVideoGate when issuing a converted file.
    private static IResult IssueMobileVideoTicket(string ticket, string session, string libraryId,
        (string Path, long Length, DateTime Modified) file, MobileVideoPresentation presentation, MobileVideoConversion? job = null,
        bool castOnly = false)
    {
        var now = DateTime.UtcNow;
        lock (MobileVideoGate)
        {
            if (!MobileVideoEnabled) return Results.StatusCode(403);
            foreach (var old in MobileVideoTickets.Where(item => item.Value.ExpiresUtc <= now).Select(item => item.Key).ToArray())
                MobileVideoTickets.Remove(old);
            if (!MobileVideoTickets.ContainsKey(ticket))
            {
                foreach (var old in MobileVideoTickets.Where(item => item.Value.Session == session)
                    .OrderByDescending(item => item.Value.CreatedUtc).Skip(2).Select(item => item.Key).ToArray())
                    MobileVideoTickets.Remove(old);
                if (MobileVideoTickets.Count >= 32) return Results.StatusCode(429);
                MobileVideoTickets.Add(ticket, new(session, libraryId, file.Path, file.Length, file.Modified, now, presentation)
                { Conversion = job, CastOnly = castOnly });
            }
            if (presentation.ProgressSupported && presentation.DownloadRevision is null && !MobileVideoProgressTickets.ContainsKey(ticket))
            {
                foreach (var old in MobileVideoProgressTickets.Where(item => item.Value.Created <= now.AddHours(-6))
                    .Select(item => item.Key).ToArray()) MobileVideoProgressTickets.Remove(old);
                foreach (var old in MobileVideoProgressTickets.Where(item => item.Value.Session == session)
                    .OrderByDescending(item => item.Value.Created).Skip(7).Select(item => item.Key).ToArray())
                    MobileVideoProgressTickets.Remove(old);
                if (MobileVideoProgressTickets.Count >= 64)
                    MobileVideoProgressTickets.Remove(MobileVideoProgressTickets.MinBy(item => item.Value.Created).Key);
                MobileVideoProgressTickets.Add(ticket, new(session, libraryId, job?.Original ?? file, now,
                    presentation));
            }
        }
        return Results.Ok(new
        {
            ticket,
            length = file.Length,
            blockSize = MobileVideoBlockSize,
            extension = Path.GetExtension(file.Path),
            streamMode = job is null ? "direct" : "converted",
            qualityProfile = job?.Profile.Id ?? "original",
            cast1080Supported = presentation.Owner,
            castSegmentsSupported = presentation.Owner,
            castDedicatedConversion = presentation.Owner,
            lowBandwidthSupported = true,
            progressSupported = presentation.ProgressSupported,
            presentation.TrackingRevision,
            presentation.Watched,
            fileVersion = MobileOfflineFileVersion(job?.Original ?? file),
            progressRevision = presentation.ProgressRevision,
            presentation.Title,
            presentation.DurationMilliseconds,
            presentation.PositionMilliseconds,
            presentation.RewindSeconds,
            presentation.ForwardSeconds,
            previousEpisodeId = presentation.MovieSaga ? null : presentation.PreviousMediaId,
            nextEpisodeId = presentation.MovieSaga ? null : presentation.NextMediaId,
            previousFilmId = presentation.MovieSaga ? presentation.PreviousMediaId : null,
            nextFilmId = presentation.MovieSaga ? presentation.NextMediaId : null,
            presentation.MovieSaga,
            presentation.CurrentMediaId
        });
    }

    private static async Task<IResult> WriteMobileVideoProgress(HttpContext context, string key,
        MobileVideoProgressRequest request)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (!account.IsOwner && !account.CanEditProgress) return Results.StatusCode(403);
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (context.Request.QueryString.HasValue || request.DurationMilliseconds is <= 0 or > int.MaxValue ||
            request.PositionMilliseconds < 0 || request.PositionMilliseconds > request.DurationMilliseconds ||
            request.Sequence is <= 0 or > int.MaxValue ||
            (request.Completed && request.PositionMilliseconds != request.DurationMilliseconds))
            return Results.BadRequest();

        MobileVideoProgressTicket? ticket;
        lock (MobileVideoGate) MobileVideoProgressTickets.TryGetValue(key, out ticket);
        if (ticket is null || ticket.Session != MobileVideoSession(account) || ticket.Owner != account.IsOwner ||
            ticket.TrackingRevision != account.TrackingRevision || ticket.Created <= DateTime.UtcNow.AddHours(-6))
            return Results.StatusCode(410);
        if (GetMobileVideoFile(ticket.Original.Path) != ticket.Original)
            return Results.StatusCode(410);

        if (!account.IsOwner)
        {
            if (ticket.MediaId is not { } mediaId) return Results.StatusCode(410);
            lock (ticket)
            {
                lock (MobileVideoGate)
                    if (!MobileVideoEnabled || !MobileVideoProgressTickets.TryGetValue(key, out var live) || live != ticket)
                        return Results.StatusCode(410);
                if (request.Sequence <= ticket.Sequence) return Results.Ok(new { saved = true });
                var status = LocalAccounts.RecordMobileGuestVideoProgress(bearer, ticket.Library, mediaId,
                    ticket.Original.Path, request, ticket.Revision, ticket.TrackingRevision, out var revision);
                if (status != 200) return Results.StatusCode(status);
                ticket.Revision = revision;
                ticket.Sequence = request.Sequence;
                return Results.Ok(new { saved = true });
            }
        }

        var result = await OnMainWindow<IResult>(context, main =>
        {
            // The dispatcher serializes revision checks with Windows playback and manual watched edits.
            lock (MobileVideoGate)
                if (!MobileVideoEnabled || !MobileVideoProgressTickets.TryGetValue(key, out var live) || live != ticket)
                    return Results.StatusCode(410);
            if (!LocalAccounts.IsMobileLaunchTargetShared(bearer, ticket.Library, ticket.Original.Path, accessRevision: account.AccessRevision))
                return Results.NotFound();
            if (request.Sequence <= ticket.Sequence) return Results.Ok(new { saved = true });
            var status = main.RecordMobileVideoProgress(ticket.Original.Path, request, ticket.Revision, out var revision);
            if (status != 200) return Results.StatusCode(status);
            ticket.Revision = revision;
            ticket.Sequence = request.Sequence;
            return Results.Ok(new { saved = true });
        }).ConfigureAwait(false);
        return result ?? Results.StatusCode(503);
    }

    private static bool SupportsPhoneVideoExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".m4v" or ".mkv" or ".webm" or ".mov";

    private static string? AvailableMobileVideoNeighbour(string? path) =>
        path is not null && MainWindow.IsPhoneVideoConversionCandidate(path) && GetMobileVideoFile(path) is not null ? path : null;

    private static async Task RefreshHostPlaybackPriorityAsync(HttpContext context)
    {
        if (!DeviceTransferLimits.ShouldSamplePlayback()) return;
        var active = await OnMainWindow(context, main => main.ShouldPrioritizeHostPlayback() ? "busy" : "idle")
            .ConfigureAwait(false);
        DeviceTransferLimits.SetHostPlayback(active != "idle");
    }

    private static async Task<IResult> ReadMobileVideoBlock(HttpContext context, string key)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (context.Request.Query.Count != 1 || !context.Request.Query.TryGetValue("offset", out var value) || value.Count != 1 ||
            !long.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset < 0 || offset % MobileVideoBlockSize != 0) return Results.BadRequest();
        MobileVideoTicket? ticket;
        lock (MobileVideoGate) MobileVideoTickets.TryGetValue(key, out ticket);
        if (ticket is null || ticket.CastOnly || ticket.Presentation.Owner != account.IsOwner ||
            ticket.ExpiresUtc <= DateTime.UtcNow || ticket.Session != MobileVideoSession(account))
            return Results.StatusCode(410);
        if (ticket.Presentation.DownloadRevision is { } download &&
            (!account.CanDownload || account.DownloadRevision != download)) return Results.StatusCode(403);
        if (offset >= ticket.Length) return Results.StatusCode(416);
        var count = (int)Math.Min(MobileVideoBlockSize, ticket.Length - offset);
        var job = ticket.Conversion;
        var original = job?.Original.Path ?? ticket.Path;
        if (!LocalAccounts.IsMobileLaunchTargetShared(bearer, ticket.Library, original, streamOnly: !ticket.Presentation.Owner,
                downloadRevision: ticket.Presentation.DownloadRevision, accessRevision: account.AccessRevision))
            return Results.NotFound();
        // Owner downloads have no guest permission revision but must still
        // count against the download budget.
        var downloading = ticket.Presentation.OfflineDownload;
        RecordCloseActivity(account, key, ticket.Presentation.Title,
            downloading ? CloseActivityKind.Download : CloseActivityKind.RecentStream);
        await RefreshHostPlaybackPriorityAsync(context).ConfigureAwait(false);
        if (!await DeviceTransferLimits.WaitAsync(account.SessionId, account.TransferMbps, count, downloading,
                ownerPlayback: account.IsOwner && !downloading, cancellation: context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.Headers["Retry-After"] = "1";
            return Results.StatusCode(429);
        }
        if (!await MobileVideoReads.WaitAsync(TimeSpan.FromMilliseconds(800), context.RequestAborted).ConfigureAwait(false))
            return Results.StatusCode(429);
        try
        {
            if (job is not null && GetMobileVideoFile(original) != job.Original)
                return Results.StatusCode(410);
            var disk = GetMobileVideoFile(ticket.Path);
            if (disk is null || disk.Value.Length != ticket.Length || disk.Value.Modified != ticket.LastWriteUtc)
                return Results.StatusCode(410);
            await using var file = new FileStream(ticket.Path, FileMode.Open, FileAccess.Read,
                job is null ? FileShare.Read : FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (file.Length != ticket.Length) return Results.StatusCode(410);
            file.Position = offset;
            var bytes = new byte[count];
            await file.ReadExactlyAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            if (!MobileVideoEnabled || !LocalAccounts.IsMobileLaunchTargetShared(bearer, ticket.Library, original,
                    streamOnly: !ticket.Presentation.Owner, downloadRevision: ticket.Presentation.DownloadRevision,
                    accessRevision: account.AccessRevision))
                return Results.StatusCode(403);
            if (job is not null)
            {
                lock (MobileVideoGate)
                {
                    if (!MobileVideoConversions.TryGetValue(job.Id, out var current) || current != job)
                        return Results.StatusCode(410);
                    job.Touched = DateTime.UtcNow;
                }
            }
            return new MeteredMobileVideoBlock(Results.Bytes(bytes, "application/octet-stream"), bytes.Length,
                downloading ? DeviceTransferHistory.Operation.Download : DeviceTransferHistory.Operation.Playback,
                downloading && offset + count == ticket.Length ? account.SessionId : null, key);
        }
        catch (IOException) { return Results.StatusCode(410); }
        finally { MobileVideoReads.Release(); }
    }

    private sealed class MeteredMobileVideoBlock(IResult inner, int bytes, DeviceTransferHistory.Operation operation,
        string? finishedDownloadDevice, string ticket) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            await inner.ExecuteAsync(context).ConfigureAwait(false);
            if (!context.RequestAborted.IsCancellationRequested)
            {
                DeviceTransferHistory.RecordSent(operation, bytes);
                if (finishedDownloadDevice is not null) ForgetCloseWork(finishedDownloadDevice, ticket);
            }
        }
    }

    private static string MobileVideoSession(LocalAccounts.ConnectedAccount account) =>
        MobileVideoSession(account.SessionId, account.AccessRevision);

    private static string MobileVideoSession(string sessionId, long accessRevision) =>
        FormattableString.Invariant($"{sessionId}:{accessRevision}");

    internal static void DiscardPriorDeviceAccess(string sessionId, long accessRevision)
    {
        ForgetDeviceCloseActivity(sessionId);
        var session = MobileVideoSession(sessionId, accessRevision);
        lock (MobileVideoGate)
        {
            foreach (var entry in MobileVideoTickets.Where(x => x.Value.Session == session).ToArray())
                MobileVideoTickets.Remove(entry.Key);
            foreach (var entry in MobileVideoProgressTickets.Where(x => x.Value.Session == session).ToArray())
                MobileVideoProgressTickets.Remove(entry.Key);
            foreach (var job in MobileVideoConversions.Values.Where(x => x.Session == session).ToArray())
                RemoveMobileVideoConversion(job);
            foreach (var entry in CastGrants.Where(x => x.Value.Session == session).ToArray())
                CastGrants.TryRemove(entry.Key, out _);
        }
    }

    private static (string Path, long Length, DateTime Modified)? GetMobileVideoFile(string path)
    {
        try
        {
            // Only the exact indexed, shared local file. Reject UNC, devices,
            // alternate streams, and junctions/symlinks in the path.
            if (path.Length < 4 || !Path.IsPathFullyQualified(path) || path[1] != ':' ||
                !char.IsAsciiLetter(path[0]) || path.IndexOf(':', 2) >= 0) return null;
            var full = Path.GetFullPath(path);
            var file = new FileInfo(full);
            if (!file.Exists || file.Length <= 0) return null;
            for (FileSystemInfo? node = file; node is not null;
                node = node is FileInfo item ? item.Directory : ((DirectoryInfo)node).Parent)
                if (node.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return (full, file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
