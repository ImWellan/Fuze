using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    private const long SilentCreditsMinimumMs = 15_000;
    private const double SilentCreditsPeakThresholdDbFs = -110.0;
    private const int SilentCreditsRequiredPeers = 2;
    private const long SilentCreditsContextMs = 5_000;
    private const long SilentCreditsStartMarginMs = 80;
    private const long MaxMeterGapMs = 160;

    internal sealed record SilentCreditsScan(SkipperRange[] Ranges, string Reason);

    private static long SilentCreditsStart(long length) => length - length / 10;

    internal static bool ValidSilentCreditsRange(SkipperRange range, long length) =>
        length >= 120_000 && range.Start >= SilentCreditsStart(length) &&
        length - range.Start >= SilentCreditsMinimumMs &&
        range.End == length - CreditsEofMarginMs;

    internal static SkipperRange? ChooseSilentCredits(IEnumerable<SkipperRange> candidates,
        IReadOnlyList<SkipperRange> plannedCredits, long length)
    {
        var eligible = candidates.Where(range => ValidSilentCreditsRange(range, length)).Take(2).ToArray();
        if (eligible.Length != 1) return null;
        // Never extend or merge an ordinary credit. If it ends on the quiet
        // block, allow playback to cross the silent skip's start naturally.
        var silent = eligible[0];
        var previousEnd = plannedCredits.Select(range => range.End).DefaultIfEmpty(0).Max();
        var start = Math.Max(silent.Start, previousEnd + SecondCreditsAfterSeekLeadMs);
        var separate = new SkipperRange(start, silent.End);
        return ValidSilentCreditsRange(separate, length) ? separate : null;
    }

    internal static async Task<SilentCreditsScan> DetectSilentCreditsAsync(string path,
        IReadOnlyList<string> candidates, long length, CancellationToken cancellation)
    {
        if (length < 120_000) return new([], "episode_too_short");
        var offset = Math.Max(SilentCreditsStart(length) - SilentCreditsContextMs,
            length - CreditsWindowMs);
        var window = length - offset;
        var peers = candidates.Where(file => !string.Equals(file, path, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
        if (peers.Length < SilentCreditsRequiredPeers) return new([], "not_enough_other_episodes");
        if (SilentCreditsStamp(path) is not { } stamp) return new([], "file_unavailable");
#if FUZE_LITE_PLAYER
        var ffmpeg = LiteAudioIntro.FindFfmpeg();
#else
        var ffmpeg = FuzeMobileApi.FindPhoneVideoFfmpeg();
#endif
        if (ffmpeg is null) return new([], "decoder_not_found");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        var token = deadline.Token;
        try
        {
            var current = await ReadSilentAudioTailAsync(ffmpeg, path, offset, window, length, token)
                .ConfigureAwait(false);
            if (current is null) return new([], "audio_tail_not_confirmed");
            var start = Math.Max(SilentCreditsStart(length), current.Value + SilentCreditsStartMarginMs);
            var range = new SkipperRange(start, length - CreditsEofMarginMs);
            if (!ValidSilentCreditsRange(range, length)) return new([], "silence_too_short");

            var confirmations = new List<(string Path, (long Size, long Modified) Stamp)>();
            foreach (var file in peers)
            {
                token.ThrowIfCancellationRequested();
                if (SilentCreditsStamp(file) is not { } peerStamp) continue;
                long? peerSilence;
                try { peerSilence = await ReadSilentAudioTailAsync(ffmpeg, file, -window, window, null, token).ConfigureAwait(false); }
                catch (Exception error) when (IsSilentDecodeError(error)) { continue; }
                if (peerSilence is not null && SilentCreditsStamp(file) == peerStamp)
                    confirmations.Add((file, peerStamp));
                // Only the existence of terminal silence is compared. Its
                // start time, duration and accompanying picture may differ.
                if (confirmations.Count(peer => SilentCreditsStamp(peer.Path) == peer.Stamp) >= SilentCreditsRequiredPeers) break;
            }

            if (SilentCreditsStamp(path) != stamp) return new([], "file_changed_during_scan");
            return confirmations.Count(peer => SilentCreditsStamp(peer.Path) == peer.Stamp) >= SilentCreditsRequiredPeers
                ? new([range], "silent_credits_confirmed") : new([], "no_silent_peer_confirmation");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { return new([], "silent_scan_timeout"); }
        catch (Exception error) when (IsSilentDecodeError(error))
        { return new([], "silent_decode_failed"); }
    }

    private static bool IsSilentDecodeError(Exception error) =>
        error is IOException or UnauthorizedAccessException or Win32Exception;

    private static (long Size, long Modified)? SilentCreditsStamp(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    private static readonly Regex SilentDurationPattern = new(@"^\s*Duration:\s*(\d+:\d{2}:\d{2}(?:\.\d+)?)",
        RegexOptions.CultureInvariant);
    private static readonly Regex SilentOutputTrackPattern = new(@"^\s*Stream #0:\d+\s*->\s*#0:(\d+)\b",
        RegexOptions.CultureInvariant);
    private static readonly Regex SilentMeterPattern = new(
        @"\[\s*(?:Parsed_)?ametadata(?:_\d+)?\s+@\s+(\w+)\]\s*(?:frame:\s*\d+\s+pts:\s*\S+\s+pts_time:\s*(\S+)|lavfi\.astats\.Overall\.Peak_level=(\S+))",
        RegexOptions.CultureInvariant);

    private sealed class SilentTrackMeter
    {
        internal long? Frame, Previous, SilentSince;
        internal bool Interrupted, HadSignal, Invalid;

        internal void Add(long time, bool silent)
        {
            if (Previous is { } last && (time < last || time - last > MaxMeterGapMs))
                SilentSince = null; // A timestamp gap isn't proven silence.
            if (!silent)
            {
                if (SilentSince is { } start && time - start >= SilentCreditsMinimumMs)
                    Interrupted = true;
                HadSignal = true;
                SilentSince = null;
            }
            else SilentSince ??= time;
            Previous = time;
        }
    }

    private static async Task<long?> ReadSilentAudioTailAsync(string ffmpeg, string file,
        long seek, long window, long? expectedLength, CancellationToken token)
    {
#if FUZE_LITE_PLAYER
        var info = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ffmpeg)!,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
#else
        var info = WindowsMediaRuntime.CreateFfmpegStartInfo(ffmpeg);
#endif
        static string Seconds(long ms) => (ms / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        // Meter every native channel and stream without resampling or mixing.
        // Treat peaks at or below the noise floor as silence, including exact zero.
        const string Filter = "asetnsamples=n=1024:p=0,astats=metadata=1:reset=1:measure_perchannel=none:measure_overall=Peak_level,ametadata=mode=print:key=lavfi.astats.Overall.Peak_level";
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "info", "-nostats", "-xerror",
            "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            seek < 0 ? "-sseof" : "-ss", Seconds(seek), "-threads", "1", "-i", file,
            "-map", "0:a", "-vn", "-sn", "-dn", "-filter_threads", "1", "-af", Filter,
            "-t", Seconds(window + 2_000), "-f", "null", "NUL"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start FFmpeg.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }

            var meters = new Dictionary<string, SilentTrackMeter>(StringComparer.Ordinal);
            var mapped = new HashSet<string>(StringComparer.Ordinal);
            long duration = 0;
            while (await process.StandardError.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (duration == 0 && SilentDurationPattern.Match(line) is { Success: true } durationMatch &&
                    TimeSpan.TryParse(durationMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var parsed))
                    duration = (long)Math.Round(parsed.TotalMilliseconds);
                if (SilentOutputTrackPattern.Match(line) is { Success: true } outputTrack)
                    mapped.Add(outputTrack.Groups[1].Value);

                var mark = SilentMeterPattern.Match(line);
                if (!mark.Success) continue;
                var id = mark.Groups[1].Value;
                if (!meters.TryGetValue(id, out var meter))
                    meters[id] = meter = new SilentTrackMeter();
                if (mark.Groups[2].Success)
                {
                    if (meter.Frame is not null ||
                        !double.TryParse(mark.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                        !double.IsFinite(seconds) || seconds < 0 || seconds > (window + 3_000) / 1000.0)
                        meter.Invalid = true;
                    else meter.Frame = (long)Math.Round(seconds * 1000);
                }
                else if (meter.Frame is not { } frame)
                    meter.Invalid = true;
                else
                {
                    var peak = mark.Groups[3].Value;
                    if (peak.Equals("-inf", StringComparison.OrdinalIgnoreCase))
                        meter.Add(frame, silent: true);
                    else if (double.TryParse(peak, NumberStyles.Float, CultureInfo.InvariantCulture, out var level) &&
                             double.IsFinite(level))
                        meter.Add(frame, silent: level <= SilentCreditsPeakThresholdDbFs);
                    else
                        meter.Invalid = true;
                    meter.Frame = null;
                }
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (process.ExitCode != 0 || duration < 120_000 || mapped.Count == 0 || mapped.Count != meters.Count ||
                (expectedLength is { } expected && Math.Abs(duration - expected) > MaxMeterGapMs))
                return null;

            var start = seek < 0 ? Math.Max(0, duration + seek) : seek;
            var end = duration - start;
            // Reject missing tracks, undecoded endings, and a real sound after
            // a long pause. A completely silent file isn't credit evidence.
            if (meters.Values.Any(meter => meter.Invalid || meter.Interrupted ||
                    meter.Frame is not null || meter.SilentSince is null || meter.Previous is not { } last ||
                    last < end - MaxMeterGapMs || last > end + MaxMeterGapMs) ||
                !meters.Values.Any(meter => meter.HadSignal))
                return null;
            var commonStart = Math.Max(start + meters.Values.Max(meter => meter.SilentSince!.Value), SilentCreditsStart(duration));
            return duration - commonStart >= SilentCreditsMinimumMs ? commonStart : null;
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }
    }
}
