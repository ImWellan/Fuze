using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private const int CastEarlyStartPercent = 30;
    private const string CastPlaylistMime = "application/vnd.apple.mpegurl";
    private sealed record CastPlaylist(byte[] Bytes, long AvailableMilliseconds, bool Complete);
    internal sealed record CastPrepareRequest(string? Lease, string? Profile, long PositionMilliseconds);

    private static PhoneVideoProfile? ParseCastProfile(string? profile) => profile switch
    {
        "1080p" => PhoneVideoFullHd,
        "720p" => PhoneVideoStandard,
        _ => null
    };

    private static string CastProfilePrefix(PhoneVideoProfile profile) => profile == PhoneVideoFullHd ? "1080" : "720";
    private static string CastPlaylistName(PhoneVideoProfile profile) => CastProfilePrefix(profile) + ".m3u8";
    private static string CastSegmentDirectory(string id) => Path.Combine(MobileVideoCache, "cast-" + id);

    private static bool IsCastSegment(string name, string prefix) =>
        name.StartsWith(prefix + "-", StringComparison.Ordinal) && name.Length == prefix.Length + 10 &&
        name.EndsWith(".ts", StringComparison.Ordinal) &&
        name.AsSpan(prefix.Length + 1, 6).IndexOfAnyExceptInRange('0', '9') < 0;

    private static IResult ReadPairedCastPreparation(HttpContext context, CastPrepareRequest request)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { IsOwner: true } account)
            return Results.Unauthorized();
        if (context.Request.QueryString.HasValue || ParseCastProfile(request.Profile) is not { } profile ||
            request.PositionMilliseconds < 0 || request.Lease is not { Length: 48 } lease)
            return Results.BadRequest();
        if (!CastGrants.TryGetValue(lease, out var grant) || grant.Session != MobileVideoSession(account) ||
            !CastAvailable(lease, grant)) return Results.StatusCode(410);
        return ReadCastPreparation(grant, profile, request.PositionMilliseconds);
    }

    private static IResult ReadCastPreparation(CastGrant grant, PhoneVideoProfile profile, long position)
    {
        MobileVideoConversion? job;
        int status;
        lock (MobileVideoGate) (status, job) = FindCastConversion(grant, profile, prepare: true, segmented: true);
        if (status != 0 || job is null) return Results.StatusCode(status == 0 ? 503 : status);
        var list = ReadCastPlaylist(job);
        var available = list?.AvailableMilliseconds ?? 0;
        var complete = list?.Complete == true && Volatile.Read(ref job.Finished) && job.Status == 0;
        var percent = CastPreparedPercent(job.Duration, list, complete);
        // A resume past the prepared region still needs a little room to play.
        var canStart = complete || (list?.Complete == false && percent >= CastEarlyStartPercent && available > position &&
            (position == 0 || available - position >= 8000));
        return Results.Ok(new { canStart, complete, percent, availableMilliseconds = available });
    }

    private static int CastPreparedPercent(long duration, CastPlaylist? list, bool complete) =>
        list is null ? (duration > 0 ? 0 : -1) : complete ? 100 :
        duration <= 0 ? -1 : (int)Math.Clamp(list.AvailableMilliseconds / (double)duration * 100, 0, 99);

    private static async Task<bool> ServeCastSegmentsAsync(HttpContext context, string lease, string asset, CastGrant grant)
    {
        var prefix = asset.StartsWith("1080", StringComparison.Ordinal) ? "1080" :
            asset.StartsWith("720", StringComparison.Ordinal) ? "720" : null;
        if (prefix is null) return false;
        var profile = prefix == "1080" ? PhoneVideoFullHd : PhoneVideoStandard;
        if (asset == prefix + ".hls.json")
        {
            await ReadCastPreparation(grant, profile, 0).ExecuteAsync(context).ConfigureAwait(false);
            return true;
        }
        var manifest = asset == CastPlaylistName(profile);
        if (!manifest && !IsCastSegment(asset, prefix)) return false;

        MobileVideoConversion? job;
        lock (MobileVideoGate) (_, job) = FindCastConversion(grant, profile, prepare: false, segmented: true);
        if (job is null) { context.Response.StatusCode = 404; return true; }
        if (manifest)
        {
            var list = ReadCastPlaylist(job);
            if (list is null || (list.Complete
                    ? !Volatile.Read(ref job.Finished) || job.Status != 0
                    : CastPreparedPercent(job.Duration, list, false) < CastEarlyStartPercent))
            { context.Response.StatusCode = 404; return true; }
            context.Response.ContentType = CastPlaylistMime;
            context.Response.ContentLength = list.Bytes.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.Body.WriteAsync(list.Bytes, context.RequestAborted).ConfigureAwait(false);
            return true;
        }
        if (GetMobileVideoFile(Path.Combine(CastSegmentDirectory(job.Id), asset)) is not { } file)
        { context.Response.StatusCode = 404; return true; }
        if (!CastReaders.Wait(0)) { context.Response.StatusCode = 429; return true; }
        try
        {
            if (!grant.Readers.Wait(0)) { context.Response.StatusCode = 429; return true; }
            try { await SendCastFileAsync(context, lease, grant, file, job, "video/mp2t").ConfigureAwait(false); }
            finally { grant.Readers.Release(); }
        }
        finally { CastReaders.Release(); }
        return true;
    }

    private static CastPlaylist? ReadCastPlaylist(MobileVideoConversion job)
    {
        var prefix = CastProfilePrefix(job.Profile);
        var path = Path.Combine(CastSegmentDirectory(job.Id), CastPlaylistName(job.Profile));
        if (GetMobileVideoFile(path) is null) return null;
        try
        {
            // FFmpeg publishes the manifest and each segment by rename. Read a
            // whole old or new snapshot, never a file still being encoded.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 512_000) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || lines[0] != "#EXTM3U") return null;
            double total = 0, pending = 0;
            var expected = 1;
            foreach (var line in lines)
            {
                if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                {
                    var comma = line.IndexOf(',');
                    if (comma < 9 || pending > 0 ||
                        !double.TryParse(line.AsSpan(8, comma - 8), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out pending) ||
                        !double.IsFinite(pending) || pending <= 0) return null;
                }
                else if (!line.StartsWith('#'))
                {
                    if (pending <= 0 || line != FormattableString.Invariant($"{prefix}-{expected:D6}.ts")) return null;
                    total += pending;
                    pending = 0;
                    expected++;
                }
            }
            return pending == 0 && expected > 1
                ? new(bytes, (long)(total * 1000), lines[^1] == "#EXT-X-ENDLIST") : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool CastSegmentCacheWithinLimit(string id)
    {
        try
        {
            var directory = new DirectoryInfo(CastSegmentDirectory(id));
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            long bytes = 0;
            foreach (var file in directory.EnumerateFiles())
                if ((bytes += file.Length) >= PhoneVideoSizeLimit) return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void DeleteCastSegments(string id)
    {
        if (!IsSafePhoneVideoCache()) return;
        try
        {
            var directory = new DirectoryInfo(CastSegmentDirectory(id));
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var file in directory.EnumerateFiles())
            {
                var name = file.Name.EndsWith(".tmp", StringComparison.Ordinal) ? file.Name[..^4] : file.Name;
                if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    (name is "1080.m3u8" or "720.m3u8" || IsCastSegment(name, "1080") || IsCastSegment(name, "720")))
                    file.Delete();
            }
            if (!directory.EnumerateFileSystemInfos().Any()) directory.Delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
