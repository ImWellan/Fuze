using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    private const int CreditsLeadWindowMs = 8_000;
    private const int CreditsLeadSampleMs = 125;
    private const int CreditsLeadBlock = 4; // Half-second blocks, no gaps.
    private const int CreditsLeadPixels = 32 * 18;

    private static async Task<long> RefineCreditsLeadAsync(LearnedIntro match, string currentPath, string firstPath,
        string secondPath, long windowOffset, long window, uint[] audio, uint[] firstAudio, uint[] secondAudio,
        CancellationToken token)
    {
        var original = match.Range.Start;
        if (match.CreditsOffsets is not { } offsets) return original;
        var firstAt = original + offsets.FirstMs;
        var secondAt = original + offsets.SecondMs;
        var available = Math.Min(CreditsLeadWindowMs, Math.Min(original, Math.Min(firstAt, secondAt)));
        var count = (int)(available / (CreditsLeadBlock * CreditsLeadSampleMs)) * CreditsLeadBlock;
        if (count < CreditsLeadBlock || firstAt >= window - 750 || secondAt >= window - 750) return original;
#if FUZE_LITE_PLAYER
        var ffmpeg = LiteAudioIntro.FindFfmpeg();
#else
        var ffmpeg = FuzeMobileApi.FindPhoneVideoFfmpeg();
#endif
        if (ffmpeg is null) return original;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var back = count * CreditsLeadSampleMs;
            int frames = count + CreditsLeadBlock;
            var current = await ReadCreditsLeadPicturesAsync(ffmpeg, currentPath, windowOffset + original - back,
                frames, deadline.Token).ConfigureAwait(false);
            if (current is null) return original;
            var first = await ReadCreditsLeadPicturesAsync(ffmpeg, firstPath, firstAt - window - back,
                frames, deadline.Token).ConfigureAwait(false);
            if (first is null) return original;
            var second = await ReadCreditsLeadPicturesAsync(ffmpeg, secondPath, secondAt - window - back,
                frames, deadline.Token).ConfigureAwait(false);
            if (second is null) return original;

            var confirmed = count;
            for (int block = count - CreditsLeadBlock; block >= 0; block -= CreditsLeadBlock)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var time = original - back + block * CreditsLeadSampleMs;
                if (!CreditsLeadAudioMatches(audio, firstAudio, time, offsets.FirstMs) ||
                    !CreditsLeadAudioMatches(audio, secondAudio, time, offsets.SecondMs) ||
                    !CreditsLeadPicturesMatch(current, first, block) ||
                    !CreditsLeadPicturesMatch(current, second, block)) break;
                confirmed = block;
            }
            // Keep a small margin after the first confirmed frame. A block
            // with new footage or a break in evidence is never skipped.
            return confirmed < count ? original - (count - confirmed) * CreditsLeadSampleMs + 2 * CreditsLeadSampleMs :
                original;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or Win32Exception)
        { return original; } // Optional refinement cannot erase an existing match.
    }

    private static bool CreditsLeadAudioMatches(uint[] current, uint[] peer, long time, long delta)
    {
        const int blockFrames = 8; // 512 ms of spectral evidence.
        var start = (int)(time / FrameMs);
        var target = (int)((time + delta) / FrameMs);
        if (start < 0 || start + blockFrames > current.Length) return false;
        var part = current.AsSpan(start, blockFrames);
        int audible = 0;
        foreach (var frame in part)
            if (frame != 0) audible++;
        if (audible < 6) return false;
        for (int adjust = -1; adjust <= 1; adjust++)
        {
            int at = target + adjust;
            if (at >= 0 && at + blockFrames <= peer.Length && Score(part, peer, at, 1) >= .82)
                return true;
        }
        return false;
    }

    private static bool CreditsLeadPicturesMatch(byte[] current, byte[] peer, int block)
    {
        // A small consistent shift allows for audio/video timestamps and frame
        // quantization without matching two unrelated shots across a gap.
        for (int shift = -2; shift <= 2; shift++)
        {
            if (block + shift < 0 || (block + shift + CreditsLeadBlock) * CreditsLeadPixels > peer.Length)
                continue;
            double total = 0;
            bool supported = true;
            for (int i = 0; i < CreditsLeadBlock; i++)
            {
                var score = PictureScore(current.AsSpan((block + i) * CreditsLeadPixels, CreditsLeadPixels),
                    peer.AsSpan((block + i + shift) * CreditsLeadPixels, CreditsLeadPixels));
                if (score < .78) { supported = false; break; }
                total += score;
            }
            if (supported && total / CreditsLeadBlock >= .88) return true;
        }
        return false;
    }

    private static double PictureScore(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long sa = 0, sb = 0, aa = 0, bb = 0, ab = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int x = a[i], y = b[i];
            sa += x; sb += y; aa += x * x; bb += y * y; ab += x * y;
        }
        long n = a.Length, va = n * aa - sa * sa, vb = n * bb - sb * sb;
        // Flat/black pictures do not independently identify a credit shot.
        if (va < n * n * 64 || vb < n * n * 64) return 0;
        return (n * ab - sa * sb) / Math.Sqrt((double)va * vb);
    }

    private static async Task<byte[]?> ReadCreditsLeadPicturesAsync(string executable, string path, long seek,
        int frames, CancellationToken token)
    {
#if FUZE_LITE_PLAYER
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
#else
        var info = WindowsMediaRuntime.CreateFfmpegStartInfo(executable);
#endif
        var time = (seek / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            seek < 0 ? "-sseof" : "-ss", time, "-threads", "1", "-filter_threads", "1", "-i", path,
            "-map", "0:V:0", "-vf", "fps=8,scale=32:18:flags=area,format=gray", "-frames:v",
            frames.ToString(CultureInfo.InvariantCulture), "-an", "-sn", "-dn", "-c:v", "rawvideo", "-threads", "1",
            "-f", "rawvideo", "pipe:1"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start FFmpeg.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var data = new byte[frames * CreditsLeadPixels];
            var count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(data.AsMemory(), data.Length,
                false, token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return process.ExitCode == 0 && count == data.Length ? data : null;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
    }
}
