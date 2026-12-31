using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private const long PhoneVideoSizeLimit = 4L * 1024 * 1024 * 1024;
    private const int PhoneVideoCacheLimit = 2;
    private static readonly Dictionary<string, MobileVideoConversion> MobileVideoConversions = [];
    private static System.Threading.Timer? _mobileVideoCleanup;
    private static bool _mobileVideoEncoding;
    private static string MobileVideoCache => Path.Combine(StorageRootService.AppDataRoot, "PhoneVideoTemp");
    private sealed record PhoneVideoProfile(string Id, int Width, int Height, int VideoKbps, int AudioKbps);
    private static readonly PhoneVideoProfile PhoneVideoFullHd = new("1080p", 1920, 1080, 3800, 160);
    private static readonly PhoneVideoProfile PhoneVideoStandard = new("720p", 1280, 720, 1600, 128);
    private static readonly PhoneVideoProfile PhoneVideoLowBandwidth = new("480p", 854, 480, 800, 96);

    private sealed class MobileVideoConversion(string session, string library,
        (string Path, long Length, DateTime Modified) original, MobileVideoPresentation presentation, long duration,
        PhoneVideoProfile profile, bool offlineDownload, bool segmentedCast, bool isolatedCast)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Session { get; } = session;
        public string Library { get; } = library;
        public (string Path, long Length, DateTime Modified) Original { get; } = original;
        public MobileVideoPresentation Presentation { get; } = presentation;
        public long Duration { get; } = duration;
        public PhoneVideoProfile Profile { get; } = profile;
        public bool OfflineDownload { get; } = offlineDownload;
        public bool SegmentedCast { get; } = segmentedCast;
        public bool IsolatedCast { get; } = isolatedCast;
        public CancellationTokenSource Cancellation { get; } = new(TimeSpan.FromHours(1));
        public DateTime Touched = DateTime.UtcNow;
        public int Percent = -1;
        public int Status;
        public (string Path, long Length, DateTime Modified)? Output;
        public bool Finished;
    }

    private static IResult BeginMobileVideoConversion(string session, string library,
        (string Path, long Length, DateTime Modified) original, MobileVideoPresentation presentation, long duration,
        PhoneVideoProfile profile, bool offlineDownload, bool isolatedCast)
    {
        lock (MobileVideoGate)
        {
            var (status, job) = QueueMobileVideoConversion(session, library, original, presentation, duration,
                profile, offlineDownload, retryFailed: true, isolatedCast: isolatedCast);
            return job is null ? Results.StatusCode(status) : MobileVideoConversionPending(job);
        }
    }

    // Both the authorized phone and a scoped Cast lease share this same bounded encoder.
    // Caller holds MobileVideoGate. Receiver polling never retries a failed job.
    private static (int Status, MobileVideoConversion? Job) QueueMobileVideoConversion(string session, string library,
        (string Path, long Length, DateTime Modified) original, MobileVideoPresentation presentation, long duration,
        PhoneVideoProfile profile, bool offlineDownload, bool retryFailed, bool segmentedCast = false, bool isolatedCast = false)
    {
            if (!MobileVideoEnabled) return (403, null);
            ExpireMobileVideoConversions();
            foreach (var old in MobileVideoConversions.Values.Where(job => job.Session == session &&
                job.Library == library && job.Original == original && job.OfflineDownload && offlineDownload &&
                job.Presentation.DownloadRevision != presentation.DownloadRevision).ToArray())
                RemoveMobileVideoConversion(old);
            var existing = MobileVideoConversions.Values.FirstOrDefault(job =>
                job.Session == session && job.Library == library && job.Original == original &&
                job.Profile == profile && job.OfflineDownload == offlineDownload && job.SegmentedCast == segmentedCast &&
                job.IsolatedCast == isolatedCast);
            if (existing is not null)
            {
                if (existing.Status == 0)
                {
                    existing.Touched = DateTime.UtcNow;
                    return (0, existing);
                }
                if (!retryFailed) return (existing.Status, null);
                RemoveMobileVideoConversion(existing); // An explicit retry after a failed conversion.
            }
            if (!_mobileVideoEncoding && MobileVideoConversions.Count >= PhoneVideoCacheLimit)
            {
                var stale = MobileVideoConversions.Values.Where(job => job.Finished && job.SegmentedCast &&
                    !CastGrants.Values.Any(grant => grant.Expires > Environment.TickCount64 &&
                        grant.SegmentJobs.Values.Contains(job))).MinBy(job => job.Touched);
                if (stale is not null) RemoveMobileVideoConversion(stale);
            }
            if (_mobileVideoEncoding || MobileVideoConversions.Count >= PhoneVideoCacheLimit)
                return (429, null);
            var ffmpeg = FindPhoneVideoFfmpeg();
            if (ffmpeg is null) return (501, null);
            try
            {
                Directory.CreateDirectory(MobileVideoCache);
                if (!IsSafePhoneVideoCache()) return (503, null);
                if (_mobileVideoCleanup is null)
                {
                    foreach (var path in Directory.EnumerateFiles(MobileVideoCache, "*.mp4"))
                        if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var old))
                            DeleteMobileVideoOutput(old.ToString("N"));
                    foreach (var path in Directory.EnumerateDirectories(MobileVideoCache, "cast-*"))
                        if (Guid.TryParseExact(Path.GetFileName(path)[5..], "N", out var old))
                            DeleteCastSegments(old.ToString("N"));
                    _mobileVideoCleanup = new(_ =>
                    {
                        lock (MobileVideoGate) ExpireMobileVideoConversions();
                    }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (503, null); }

            var job = new MobileVideoConversion(session, library, original, presentation, duration, profile, offlineDownload,
                segmentedCast, isolatedCast);
            MobileVideoConversions.Add(job.Id, job);
            _mobileVideoEncoding = true;
            _ = Task.Run(() => RunMobileVideoConversion(job, ffmpeg));
            return (0, job);
    }

    private static IResult MobileVideoConversionPending(MobileVideoConversion job) =>
        Results.Ok(new { conversionId = job.Id, preparing = true, percent = Volatile.Read(ref job.Percent),
            title = job.Presentation.Title, streamMode = "converted", qualityProfile = job.Profile.Id, lowBandwidthSupported = true });

    private static IResult ReadMobileVideoConversion(HttpContext context, string id)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (!MobileVideoEnabled) return Results.StatusCode(403);
        if (context.Request.QueryString.HasValue) return Results.BadRequest();
        MobileVideoConversion? job;
        lock (MobileVideoGate) MobileVideoConversions.TryGetValue(id, out job);
        if (job is null || job.Presentation.Owner != account.IsOwner || job.Session != MobileVideoSession(account))
            return Results.StatusCode(410);
        if (job.Presentation.DownloadRevision is { } download &&
            (!account.CanDownload || account.DownloadRevision != download))
        {
            lock (MobileVideoGate) RemoveMobileVideoConversion(job);
            return Results.StatusCode(403);
        }
        if (!LocalAccounts.IsMobileLaunchTargetShared(bearer, job.Library, job.Original.Path,
                streamOnly: !job.Presentation.Owner, downloadRevision: job.Presentation.DownloadRevision,
                accessRevision: account.AccessRevision) ||
            GetMobileVideoFile(job.Original.Path) != job.Original)
        {
            lock (MobileVideoGate) RemoveMobileVideoConversion(job);
            return Results.StatusCode(410);
        }
        (string Path, long Length, DateTime Modified) output;
        lock (MobileVideoGate)
        {
            if (!MobileVideoConversions.ContainsKey(id)) return Results.StatusCode(410);
            job.Touched = DateTime.UtcNow;
            if (job.Status != 0) return Results.StatusCode(job.Status);
            if (job.Output is not { } file) return MobileVideoConversionPending(job);
            if (account.IsOwner) return IssueMobileVideoTicket(job.Id, job.Session, job.Library, file, job.Presentation, job);
            output = file;
        }
        // Reusing the encoded file is fine. Reusing a prior guest's playback
        // checkpoint, sequence, or consent revision is not.
        var progress = account.CanEditProgress
            ? LocalAccounts.ReadMobileGuestVideoProgress(bearer, job.Library, account.TrackingRevision) : null;
        LocalAccounts.GuestVideoProgress? saved = null;
        progress?.TryGetValue(job.Original.Path, out saved);
        var presentation = job.Presentation with
        {
            PositionMilliseconds = saved is { Watched: false, Position: > 0 } && saved.Position < saved.Duration ? saved.Position : 0,
            DurationMilliseconds = saved?.Duration ?? 0,
            ProgressRevision = saved?.Revision ?? 0,
            ProgressSupported = progress is not null && job.Presentation.CurrentMediaId is not null,
            TrackingRevision = account.TrackingRevision
        };
        lock (MobileVideoGate)
        {
            if (!MobileVideoConversions.TryGetValue(id, out var current) || current != job) return Results.StatusCode(410);
            return IssueMobileVideoTicket(Guid.NewGuid().ToString("N"), job.Session, job.Library, output, presentation, job);
        }
    }

    private static IResult CancelMobileVideoConversion(HttpContext context, string id)
    {
        if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is not { } account)
            return Results.Unauthorized();
        if (context.Request.QueryString.HasValue) return Results.BadRequest();
        lock (MobileVideoGate)
            if (MobileVideoConversions.TryGetValue(id, out var job) && job.Session == MobileVideoSession(account))
                RemoveMobileVideoConversion(job);
        return Results.NoContent();
    }

    private static void ExpireMobileVideoConversions()
    {
        var now = DateTime.UtcNow;
        foreach (var job in MobileVideoConversions.Values.ToArray())
            // The encoder already has a hard deadline. A sleeping phone is
            // not an explicit cancellation and need not poll to keep it alive.
            if (job.Finished && now - job.Touched >= (job.Status != 0 ? TimeSpan.FromMinutes(2) :
                    job.SegmentedCast ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(15)))
                RemoveMobileVideoConversion(job);
    }

    // Must hold MobileVideoGate. An in-flight worker removes its own partial output.
    private static void RemoveMobileVideoConversion(MobileVideoConversion job)
    {
        if (!MobileVideoConversions.Remove(job.Id)) return;
        foreach (var ticket in MobileVideoTickets.Where(pair => pair.Value.Conversion == job).Select(pair => pair.Key).ToArray())
            MobileVideoTickets.Remove(ticket);
        if (!job.Finished) job.Cancellation.Cancel();
        else DeleteConversionOutput(job);
    }

    private static async Task RunMobileVideoConversion(MobileVideoConversion job, string executable)
    {
        var token = job.Cancellation.Token;
        var status = 422;
        (string Path, long Length, DateTime Modified)? output = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var folder = job.SegmentedCast ? CastSegmentDirectory(job.Id) : MobileVideoCache;
            var target = Path.Combine(folder, job.SegmentedCast ? CastPlaylistName(job.Profile) : job.Id + ".mp4");
            using var original = new FileStream(job.Original.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (GetMobileVideoFile(job.Original.Path) != job.Original)
                status = 410;
            else if (!IsSafePhoneVideoCache())
                status = 503;
            else
            {
                if (job.SegmentedCast) EnsureCastSegmentDirectory(folder);
                var useNvenc = job.SegmentedCast && Environment.Is64BitProcess &&
                    File.Exists(Path.Combine(Environment.SystemDirectory, "nvEncodeAPI64.dll"));
                var exitCode = await EncodePhoneVideo(job, executable, target, useNvenc, token).ConfigureAwait(false);
                if (useNvenc && exitCode != 0 &&
                    !File.Exists(Path.Combine(folder, CastProfilePrefix(job.Profile) + "-000001.ts")))
                {
                    // Retrying on the CPU is safe only before there is a published
                    // segment. Don't replace an HLS timeline the receiver may be using.
                    DeleteCastSegments(job.Id);
                    EnsureCastSegmentDirectory(folder);
                    if (Directory.EnumerateFileSystemEntries(folder).Any()) throw new IOException();
                    Volatile.Write(ref job.Percent, -1);
                    UiPerformanceTrace.Event("MOBILE_CAST_ENCODER_FALLBACK",
                        $"quality={job.Profile.Id} from=nvenc to=libx264 exit={exitCode}");
                    exitCode = await EncodePhoneVideo(job, executable, target, false, token).ConfigureAwait(false);
                }
                if (exitCode == 0 && job.SegmentedCast && CastSegmentCacheWithinLimit(job.Id) &&
                    ReadCastPlaylist(job) is { Complete: true, AvailableMilliseconds: > 0 })
                    status = 0;
                else if (!job.SegmentedCast && exitCode == 0 && GetMobileVideoFile(target) is { } file &&
                    file.Length < PhoneVideoSizeLimit - 1_048_576)
                {
                    output = file;
                    status = 0;
                }
            }
        }
        catch (OperationCanceledException) { status = 408; }
        catch (System.ComponentModel.Win32Exception) { status = 501; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { status = 503; }
        finally
        {
            lock (MobileVideoGate)
            {
                _mobileVideoEncoding = false;
                job.Cancellation.Dispose();
                if (!MobileVideoConversions.ContainsKey(job.Id) || status != 0)
                    DeleteConversionOutput(job);
                job.Touched = DateTime.UtcNow; // Give the phone time to return after completion.
                job.Output = output;
                job.Status = status;
                Volatile.Write(ref job.Finished, true);
            }
        }
    }

    private static void EnsureCastSegmentDirectory(string folder)
    {
        var directory = Directory.CreateDirectory(folder);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
    }

    private static async Task<int> EncodePhoneVideo(MobileVideoConversion job, string executable, string target,
        bool useNvenc, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var encoder = Process.Start(PhoneVideoStartInfo(executable, job.Original.Path, target, job.Profile,
            job.SegmentedCast, useNvenc)) ?? throw new InvalidOperationException();
        if (job.SegmentedCast)
            UiPerformanceTrace.Event("MOBILE_CAST_ENCODER_STARTED",
                $"quality={job.Profile.Id} encoder={(useNvenc ? "nvenc" : "libx264")}");
        void StopEncoder()
        {
            try { encoder.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
                                         or AggregateException or NotSupportedException) { }
        }
        using var abort = token.Register(StopEncoder);
        await Task.WhenAll(encoder.WaitForExitAsync(), DrainPhoneVideoErrors(encoder.StandardError),
            ReadPhoneVideoProgress(job, encoder.StandardOutput, job.SegmentedCast ? StopEncoder : null)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return encoder.ExitCode;
    }

    private static async Task ReadPhoneVideoProgress(MobileVideoConversion job, StreamReader stdout, Action? stopSegmentEncoder)
    {
        long nextSizeCheck = 0;
        while (await stdout.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (job.Duration > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var position))
                Volatile.Write(ref job.Percent, (int)Math.Clamp(position / (job.Duration * 10d), 0, 99));
            if (stopSegmentEncoder is not null && line.StartsWith("progress=", StringComparison.Ordinal) &&
                (Environment.TickCount64 >= nextSizeCheck || line == "progress=end"))
            {
                nextSizeCheck = Environment.TickCount64 + 5000;
                if (!CastSegmentCacheWithinLimit(job.Id)) stopSegmentEncoder();
            }
        }
    }

    private static async Task DrainPhoneVideoErrors(StreamReader stderr)
    {
        var buffer = new char[2048];
        while (await stderr.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) != 0) { }
    }

    private static ProcessStartInfo PhoneVideoStartInfo(string executable, string original, string target, PhoneVideoProfile profile,
        bool segmentedCast, bool useNvenc)
    {
        var start = WindowsMediaRuntime.CreateFfmpegStartInfo(executable, MobileVideoCache);
        // Only self-contained media demuxers and local I/O; never hand FFmpeg a
        // URL, playlist, script, image sequence or arbitrary client argument.
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1",
            "-n", "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            "-threads", "2", "-i", original, "-map", "0:V:0", "-map", "0:a:0?", "-sn", "-dn",
            "-map_metadata", "-1", "-map_chapters", "-1", "-filter_threads", "2",
            "-vf", FormattableString.Invariant($"scale=w='min({profile.Width},iw)':h='min({profile.Height},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuv420p")];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // Keep the same H.264/AAC format, resolution and bitrate ceiling.
        // Only the video encoder changes; decoding stays compatible in software.
        string[] encoder = useNvenc
            ? ["-c:v", "h264_nvenc", "-preset", "p4", "-tune", "hq", "-rc", "vbr", "-cq", "23",
                "-b:v", "0", "-forced-idr", "1"]
            : ["-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-threads:v", "2"];
        foreach (var arg in encoder) start.ArgumentList.Add(arg);
        string[] rates = [
            "-maxrate", FormattableString.Invariant($"{profile.VideoKbps}k"),
            "-bufsize", FormattableString.Invariant($"{profile.VideoKbps * 2}k"),
            "-c:a", "aac", "-b:a", FormattableString.Invariant($"{profile.AudioKbps}k"),
            "-ac", "2", "-abort_on", "empty_output"];
        foreach (var arg in rates) start.ArgumentList.Add(arg);
        string[] output = segmentedCast
            ? ["-force_key_frames", "expr:gte(t,n_forced*4)", "-f", "hls", "-hls_time", "4", "-hls_playlist_type", "event",
                "-hls_flags", "independent_segments+temp_file", "-start_number", "1",
                "-hls_segment_filename", Path.Combine(Path.GetDirectoryName(target)!, CastProfilePrefix(profile) + "-%06d.ts"), target]
            : ["-fs", PhoneVideoSizeLimit.ToString(CultureInfo.InvariantCulture), "-movflags", "+faststart", "-f", "mp4", target];
        foreach (var arg in output) start.ArgumentList.Add(arg);
        return start;
    }

    internal static string? FindPhoneVideoFfmpeg(bool includeBundled = true)
    {
        var here = AppContext.BaseDirectory;
        var bundled = WindowsMediaRuntime.BundledFfmpeg;
        if (includeBundled && GetMobileVideoFile(bundled) is { } packaged) return packaged.Path;
        string[] local = [Path.Combine(here, "ffmpeg.exe"), @"C:\FFMPEG Program\ffmpeg.exe"];
        foreach (var path in local)
            if (GetMobileVideoFile(path) is { } executable && (includeBundled ||
                !string.Equals(executable.Path, bundled, StringComparison.OrdinalIgnoreCase)))
                return executable.Path;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = directory.Trim('"');
            if (GetMobileVideoFile(Path.Combine(candidate, "ffmpeg.exe")) is { } executable && (includeBundled ||
                !string.Equals(executable.Path, bundled, StringComparison.OrdinalIgnoreCase)))
                return executable.Path;
        }
        return null;
    }

    private static bool IsSafePhoneVideoCache()
    {
        try
        {
            for (var dir = new DirectoryInfo(MobileVideoCache); dir is not null; dir = dir.Parent)
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void DeleteMobileVideoOutput(string id)
    {
        if (!IsSafePhoneVideoCache()) return;
        try { File.Delete(Path.Combine(MobileVideoCache, id + ".mp4")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void DeleteConversionOutput(MobileVideoConversion job)
    {
        if (job.SegmentedCast) DeleteCastSegments(job.Id);
        else DeleteMobileVideoOutput(job.Id);
    }
}
