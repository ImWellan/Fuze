using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    // Chromaprint's algorithm 1 uses a 4096-sample frame with 1365-sample
    // steps at 11025 Hz. Keep exact time here instead of rounding each frame.
    private const double ChromaStepMs = 1365 * 1000.0 / 11025;
    private const int ChromaProbeFrames = 40;
    private const int ChromaProbeStep = 24;
    private const int ChromaEdgeFrames = 12;
    private const int ChromaStartMarginMs = 680;
    private const int ChromaEndMarginMs = 250;

    private static int ChromaFrame(long milliseconds) => (int)Math.Floor(milliseconds / ChromaStepMs);
    private static long ChromaTime(int frame) => (long)Math.Round(frame * ChromaStepMs);

    // The bundled FFmpeg supports the spectral detector, but does not include
    // the optional Chromaprint muxer. Keep external FFmpeg support for it.
    internal static async Task<uint[]?> TryReadChromaprintAsync(string path, long duration, CancellationToken cancellation)
    {
        var ffmpeg = FuzeMobileApi.FindPhoneVideoFfmpeg(includeBundled: false);
        if (ffmpeg is null) return null;
        var start = WindowsMediaRuntime.CreateFfmpegStartInfo(ffmpeg);
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            "-threads", "1", "-i", path, "-t", (duration / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
            "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "11025",
            "-f", "chromaprint", "-algorithm", "1", "-fp_format", "raw", "pipe:1"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        using var process = Process.Start(start) ?? throw new IOException("Cannot start FFmpeg.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            using var result = new MemoryStream();
            var bytes = new byte[4096];
            var source = process.StandardOutput.BaseStream;
            var byteLimit = (ChromaFrame(duration) + 16) * 4;
            int read;
            while ((read = await source.ReadAsync(bytes, token).ConfigureAwait(false)) > 0)
            {
                if (result.Length + read > byteLimit) throw new InvalidDataException("Chromaprint output exceeds duration.");
                result.Write(bytes, 0, read);
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || result.Length < 4 || result.Length % 4 != 0) return null;
            var values = new uint[(int)(result.Length / 4)];
            var buffer = result.GetBuffer();
            for (int i = 0; i < values.Length; i++) values[i] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i * 4, 4));
            return values;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("Chromaprint analysis timed out.");
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    internal static bool CanUseLearnedReference(LearnedIntro intro) =>
        intro.Chromaprint ? CanUseChroma(intro.Fingerprint) : CanUseReference(intro.Fingerprint);

    private static bool CanUseChroma(uint[] audio) =>
        audio.Length >= ChromaFrame(MinLearnedMs) && audio.Length <= ChromaFrame(MaximumLearnedIntroMs) + ChromaEdgeFrames &&
        audio.Distinct().Take(32).Count() == 32;

    internal static LearnedIntro? DiscoverChromaprint(uint[] episode, uint[] first, uint[] second,
        long openingLimit, long length, CancellationToken cancellation)
    {
        int limit = Math.Min(episode.Length, ChromaFrame(openingLimit + MaximumLearnedIntroMs));
        int lastStart = ChromaFrame(openingLimit) + ChromaProbeStep;
        var candidates = new List<AlignedRun>();
        AlignedRun? run = null;
        for (int anchor = 0; anchor + ChromaProbeFrames <= limit; anchor += ChromaProbeStep)
        {
            cancellation.ThrowIfCancellationRequested();
            if (run is null && anchor > lastStart) break;
            var probe = episode.AsSpan(anchor, ChromaProbeFrames);
            int a = FindChroma(probe, first, first.Length - probe.Length, .88, cancellation);
            int b = a < 0 ? -1 : FindChroma(probe, second, second.Length - probe.Length, .88, cancellation);
            if (a < 0 || b < 0)
            {
                if (run is not null && anchor - run.LastAnchor >= 2 * ChromaProbeStep)
                    FinishRun(); // Allow one weak overlapping probe, not an arbitrary gap.
                continue;
            }
            if (run is not null && (Math.Abs(a - anchor - run.FirstDelta) > 2 || Math.Abs(b - anchor - run.SecondDelta) > 2))
                FinishRun();
            if (run is null && anchor > lastStart) break;
            run = run is null ? new(anchor, anchor, a - anchor, b - anchor) : run with { LastAnchor = anchor };
        }
        FinishRun();
        if (candidates.Count != 1) return null;
        var selected = candidates[0];

        bool Supported(int index)
        {
            if (index < 0 || index + ChromaEdgeFrames > limit) return false;
            var phrase = episode.AsSpan(index, ChromaEdgeFrames);
            return BestChromaEdge(phrase, first, index + selected.FirstDelta) >= .88 &&
                   BestChromaEdge(phrase, second, index + selected.SecondDelta) >= .88;
        }

        // Recover the opening boundaries from acoustic evidence around the
        // sustained shared section, not from its name or a fixed offset.
        int begin = selected.Start;
        int last = selected.LastAnchor;
        while (begin > 0 && Supported(begin - 1))
            --begin;
        while (last + ChromaEdgeFrames < limit && Supported(last + 1))
        {
            cancellation.ThrowIfCancellationRequested();
            ++last;
        }
        var end = last + ChromaEdgeFrames;
        if (end >= limit || end + selected.FirstDelta >= first.Length || end + selected.SecondDelta >= second.Length)
            return null; // The shared section may have run off the end of the scan.
        long startMs = ChromaTime(begin) + (begin == 0 ? 0 : ChromaStartMarginMs);
        long endMs = ChromaTime(end) - ChromaEndMarginMs;
        if (startMs > openingLimit || endMs - startMs is < MinLearnedMs or > MaximumLearnedIntroMs ||
            endMs > length - 90_000 ||
            ChromaTime(begin + selected.FirstDelta) + ChromaStartMarginMs > openingLimit ||
            ChromaTime(begin + selected.SecondDelta) + ChromaStartMarginMs > openingLimit)
            return null;
        var pattern = episode.AsSpan(begin, end - begin).ToArray();
        return CanUseChroma(pattern) ? new(new(startMs, endMs), pattern, Chromaprint: true) : null;

        void FinishRun()
        {
            if (run is not null && ChromaTime(run.LastAnchor + ChromaProbeFrames - run.Start) >= MinLearnedMs)
                candidates.Add(run);
            run = null;
        }
    }

    internal static SkipperRange? MatchChromaprint(SkipperReference reference, uint[] audio,
        long length, CancellationToken cancellation, long openingLimit)
    {
        var pattern = reference.Audio;
        if (!CanUseChroma(pattern)) return null;
        int anchor = FindChroma(pattern, audio, ChromaFrame(openingLimit), .88, cancellation);
        if (anchor < 0) return null;
        for (int part = 0; part < 4; part++)
        {
            int begin = pattern.Length * part / 4, end = pattern.Length * (part + 1) / 4;
            if (ChromaScore(pattern.AsSpan(begin, end - begin), audio, anchor + begin, 1) < .82)
                return null;
        }
        var first = ChromaTime(anchor) + (anchor == 0 ? 0 : ChromaStartMarginMs);
        var endTime = ChromaTime(anchor + pattern.Length) - ChromaEndMarginMs;
        var range = new SkipperRange(first, endTime);
        return first <= openingLimit && endTime <= length - 90_000 && range.IsValid(length) ? range : null;
    }

    private static int FindChroma(ReadOnlySpan<uint> pattern, uint[] candidate, int last, double threshold, CancellationToken token)
    {
        last = Math.Min(last, candidate.Length - pattern.Length);
        var scores = new List<(int Index, double Score)>();
        double highest = threshold;
        int best = -1;
        int stride = Math.Max(4, pattern.Length / 30);
        for (int offset = 0; offset <= last; offset++)
        {
            if ((offset & 127) == 0) token.ThrowIfCancellationRequested();
            if (ChromaScore(pattern, candidate, offset, stride) < .81) continue;
            var score = ChromaScore(pattern, candidate, offset, 1);
            if (score > threshold - .035) scores.Add((offset, score));
            if (score >= highest) { highest = score; best = offset; }
        }
        return best < 0 || scores.Any(hit => Math.Abs(hit.Index - best) > 8 && hit.Score >= highest - .035) ? -1 : best;
    }

    private static double BestChromaEdge(ReadOnlySpan<uint> pattern, uint[] other, int offset)
    {
        double best = 0;
        for (int drift = -1; drift <= 1; drift++)
        {
            int index = offset + drift;
            if (index >= 0 && index + pattern.Length <= other.Length)
                best = Math.Max(best, ChromaScore(pattern, other, index, 1));
        }
        return best;
    }

    private static double ChromaScore(ReadOnlySpan<uint> pattern, uint[] other, int offset, int stride)
    {
        int wrong = 0, n = 0;
        for (int i = 0; i < pattern.Length; i += stride)
        {
            wrong += BitOperations.PopCount(pattern[i] ^ other[offset + i]);
            ++n;
        }
        return 1 - wrong / (32.0 * n);
    }
}
