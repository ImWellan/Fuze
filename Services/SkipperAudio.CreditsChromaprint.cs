using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    private const int CreditsChromaSampleRate = 11_025;
    private const int CreditsChromaStepSamples = 1_365;
    private const double CreditsChromaStepMs = CreditsChromaStepSamples * 1000.0 / CreditsChromaSampleRate;
    // Chromaprint algorithm 1, chromaprint_get_delay(): 5 coefficients, a
    // maximum filter width of 16, and a 4096-sample frame. Fingerprint count
    // alone omits this context even when the decoder supplied the full tail.
    // https://github.com/acoustid/chromaprint/blob/master/src/fingerprinter_configuration.h
    private const int CreditsChromaDelaySamples = (5 - 1 + 16 - 1) * CreditsChromaStepSamples + (4096 - CreditsChromaStepSamples);
    private const double CreditsChromaDelayMs = CreditsChromaDelaySamples * 1000.0 / CreditsChromaSampleRate;
    private const int CreditsChromaTailToleranceMs = 500; // Includes fingerprint quantization and container padding.
    private const int CreditsChromaProbe = 80;
    private const int CreditsChromaHop = 24;
    private const int CreditsChromaEdge = 16;
    private const double CreditsChromaThreshold = .885;

    private static string? FindCreditsChromaprintDecoder()
    {
        // The packaged FFmpeg is not built with the Chromaprint muxer.
#if FUZE_LITE_PLAYER
        return LiteAudioIntro.FindFfmpeg(includeBundled: false);
#else
        return FuzeMobileApi.FindPhoneVideoFfmpeg(includeBundled: false);
#endif
    }

    private static async Task<CreditsTail> ReadChromaprintCreditsTailAsync(string executable, string file,
        long seek, long window, CancellationToken token)
    {
#if FUZE_LITE_PLAYER
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
#else
        var start = WindowsMediaRuntime.CreateFfmpegStartInfo(executable);
#endif
        static string Seconds(long ms) => (ms / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            seek < 0 ? "-sseof" : "-ss", Seconds(seek), "-threads", "1", "-i", file, "-t", Seconds(window),
            "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", CreditsChromaSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "chromaprint", "-algorithm", "1", "-fp_format", "raw", "pipe:1"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start FFmpeg.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var bytes = new byte[((int)(window / CreditsChromaStepMs) + 16) * sizeof(uint)];
            var count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length,
                false, token).ConfigureAwait(false);
            if (count == bytes.Length) return new(null, "chromaprint_output_too_large", $"bytes={count}");
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) return new(null, "chromaprint_decoder_rejected_audio", $"exit_code={process.ExitCode}");
            if (count == 0 || count % sizeof(uint) != 0)
                return new(null, "chromaprint_invalid_output", $"bytes={count}");
            var frameCount = count / sizeof(uint);
            var estimatedAudioMs = frameCount * CreditsChromaStepMs + CreditsChromaDelayMs;
            if (estimatedAudioMs < window - CreditsChromaTailToleranceMs)
                return new(null, "chromaprint_tail_incomplete",
                    $"expected_ms={window} estimated_audio_ms={(long)Math.Round(estimatedAudioMs)} frames={frameCount} delay_ms={(long)Math.Round(CreditsChromaDelayMs)}");
            var result = new uint[frameCount];
            for (var i = 0; i < result.Length; i++)
                result[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)));
            return new(result);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    private static SkipperRange[] FindChromaprintCredits(uint[] current, uint[] first, uint[] second, long window,
        CancellationToken token, uint[]? currentSound, uint[]? firstSound, uint[]? secondSound,
        out int trimmedAtSilence, out int confirmedAtEof)
    {
        var ranges = new List<SkipperRange>();
        var appliedSilenceCaps = 0;
        var confirmedCurrentEof = 0;
        AlignedRun? active = null;
        for (var anchor = 0; anchor + CreditsChromaProbe <= current.Length; anchor += CreditsChromaHop)
        {
            token.ThrowIfCancellationRequested();
            if (active is { } previous && anchor - previous.LastAnchor > 2 * CreditsChromaHop)
                Finish();
            var probe = current.AsSpan(anchor, CreditsChromaProbe);
            var a = FindAnchor(probe, first);
            var b = a >= 0 ? FindAnchor(probe, second) : -1;
            if (b < 0) continue;
            if (active is { } run && (Math.Abs(a - anchor - run.FirstDelta) > 2 ||
                Math.Abs(b - anchor - run.SecondDelta) > 2))
                Finish();
            active = active is { } existing ? existing with { LastAnchor = anchor } : new(anchor, anchor, a - anchor, b - anchor);
        }
        Finish();
        trimmedAtSilence = appliedSilenceCaps;
        confirmedAtEof = confirmedCurrentEof;
        return ranges.Distinct().OrderBy(range => range.Start).ToArray();

        int FindAnchor(ReadOnlySpan<uint> probe, uint[] peer)
        {
            var best = -1;
            double highest = CreditsChromaThreshold;
            var close = new List<(int Offset, double Score)>();
            for (var i = 0; i + probe.Length <= peer.Length; i++)
            {
                if ((i & 127) == 0) token.ThrowIfCancellationRequested();
                if (Similarity(probe, peer, i, 5) < .80) continue;
                var score = Similarity(probe, peer, i, 1);
                if (score >= CreditsChromaThreshold - .028) close.Add((i, score));
                if (score < highest) continue;
                best = i;
                highest = score;
            }
            return best < 0 || close.Any(hit => Math.Abs(hit.Offset - best) > 8 && hit.Score >= highest - .028) ? -1 : best;
        }

        void Finish()
        {
            if (active is not { } run) return;
            active = null;
            if ((run.LastAnchor + CreditsChromaProbe - run.Start) * CreditsChromaStepMs < MinLearnedMs) return;

            bool Supported(int index, int count, double minimum)
            {
                if (index < 0 || index + count > current.Length) return false;
                var part = current.AsSpan(index, count);
                return NearbyMatch(part, first, index + run.FirstDelta, minimum) &&
                       NearbyMatch(part, second, index + run.SecondDelta, minimum);
            }

            // Refine from the centres of the outer probes. Their average score alone does not
            // prove that the first/last seconds are still the song rather than the bonus scene.
            var begin = run.Start + CreditsChromaProbe / 2;
            var end = run.LastAnchor + CreditsChromaProbe / 2;
            // Chromaprint can give a high score to two runs of silence.
            // Cap refinement using independent PCM activity already decoded
            // for the spectral pass. Project the peer boundaries onto the
            // current timeline and never extend through a sustained silence.
            var endLimit = Math.Min(SoundBoundary(currentSound, begin, 0),
                Math.Min(SoundBoundary(firstSound, begin, run.FirstDelta),
                    SoundBoundary(secondSound, begin, run.SecondDelta)));
            if (endLimit <= begin) return;
            if (endLimit != int.MaxValue)
            {
                appliedSilenceCaps++;
                end = Math.Min(end, endLimit);
                var minimumEdge = Math.Max(begin, end - CreditsChromaEdge);
                while (end > minimumEdge && !Supported(end, CreditsChromaEdge, .87)) --end;
            }
            if (!Supported(begin, CreditsChromaEdge, .87) || !Supported(end, CreditsChromaEdge, .87)) return;
            while (Supported(begin - 1, CreditsChromaEdge, .87)) --begin;
            while (end < endLimit && Supported(end + 1, CreditsChromaEdge, .87)) ++end;
            if (begin < CreditsChromaEdge || begin + run.FirstDelta < CreditsChromaEdge ||
                begin + run.SecondDelta < CreditsChromaEdge) return;
            if (end + CreditsChromaEdge + 2 + run.FirstDelta >= first.Length ||
                end + CreditsChromaEdge + 2 + run.SecondDelta >= second.Length) return;
            bool currentEof = end + CreditsChromaEdge + 2 >= current.Length;
            if (currentEof && (end >= endLimit || currentSound is null ||
                currentSound.LongLength * FrameMs < window - CreditsDecodedEofToleranceMs)) return;

            var startMs = (long)Math.Ceiling(begin * CreditsChromaStepMs) + 680;
            // 'end' is the start of the final confirmed slice, not its far edge.
            var endMs = (long)Math.Floor(end * CreditsChromaStepMs) - 250;
            if (currentEof) endMs = Math.Min(endMs, window - CreditsTruncatedEofMarginMs);
            if (endMs - startMs is < MinLearnedMs or > MaximumLearnedIntroMs || endMs > window - CreditsEofMarginMs)
                return;
            var sample = current.AsSpan(begin, end - begin).ToArray();
            if (sample.Distinct().Take(32).Count() < 32) return;

            // Confirm the entire passage, including the interior, rather than treating two
            // similar musical fragments as one longer skip across an intervening scene.
            for (var i = begin; i + CreditsChromaEdge <= end; i += CreditsChromaEdge / 2)
            {
                token.ThrowIfCancellationRequested();
                if (!Supported(i, CreditsChromaEdge, .82)) return;
            }
            ranges.Add(new(startMs, endMs));
            if (currentEof) confirmedCurrentEof++;
        }

        static int SoundBoundary(uint[]? sound, int begin, int delta)
        {
            if (sound is null) return int.MaxValue;
            const int sustained = (1000 + FrameMs - 1) / FrameMs;
            var from = Math.Max(0, (int)Math.Floor((begin + delta) * CreditsChromaStepMs / FrameMs));
            var until = Math.Min(sound.Length, from + MaximumLearnedIntroMs / FrameMs + sustained);
            var silence = 0;
            for (var frame = from; frame < until; frame++)
            {
                silence = sound[frame] == 0 ? silence + 1 : 0;
                if (silence == sustained)
                    return (int)Math.Floor((frame - sustained + 1) * FrameMs / CreditsChromaStepMs) - delta;
            }
            return int.MaxValue;
        }

        static bool NearbyMatch(ReadOnlySpan<uint> part, uint[] peer, int index, double minimum)
        {
            for (var delta = -1; delta <= 1; delta++)
            {
                var at = index + delta;
                if (at >= 0 && at + part.Length <= peer.Length && Similarity(part, peer, at, 1) >= minimum)
                    return true;
            }
            return false;
        }

        static double Similarity(ReadOnlySpan<uint> part, uint[] peer, int index, int stride)
        {
            var bits = 0;
            for (var i = 0; i < part.Length; i += stride)
                bits += BitOperations.PopCount(part[i] ^ peer[index + i]);
            return 1 - bits / (32.0 * ((part.Length + stride - 1) / stride));
        }
    }
}
