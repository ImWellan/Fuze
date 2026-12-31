using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace FusePlayer.Services;

/// <summary>Local, time-aligned spectral fingerprints. No audio is written to disk.</summary>
internal static partial class SkipperAudio
{
    private const int SampleRate = 8000;
    private const int FrameSamples = 1024;
    private const int HopSamples = FrameSamples / 2;
    private const int FrameMs = HopSamples * 1000 / SampleRate;
    internal const int MinimumFrames = 192;
    internal const int MaximumFrames = 300_000 / FrameMs;
    internal const long OpeningLimitMs = 15 * 60_000;
    private const uint Valid = 1u << 31;

    internal static async Task<uint[]> DecodeAsync(string path, long start, long duration, CancellationToken cancellation)
    {
        var executable = FuzeMobileApi.FindPhoneVideoFfmpeg()
            ?? throw new FileNotFoundException("FFmpeg");
        // As with the phone converter, do not give the decoder URLs or playlist demuxers.
        var info = WindowsMediaRuntime.CreateFfmpegStartInfo(executable);
        string Seconds(long milliseconds) => (milliseconds / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            start < 0 ? "-sseof" : "-ss", Seconds(start), "-threads", "1", "-i", path, "-t", Seconds(duration),
            "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "8000", "-f", "s16le", "pipe:1"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        using var process = Process.Start(info) ?? throw new IOException("Cannot start FFmpeg.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var frames = new List<uint>(checked((int)(duration / FrameMs)));
            var transform = new Spectrum();
            var bytes = new byte[FrameSamples * 2];
            var stream = process.StandardOutput.BaseStream;
            var frameLimit = (duration + 1000) / FrameMs;
            var next = bytes.AsMemory();
            while (await stream.ReadAtLeastAsync(next, next.Length, false, token).ConfigureAwait(false) == next.Length)
            {
                if (frames.Count >= frameLimit) throw new InvalidDataException("Audio duration exceeds the request.");
                frames.Add(transform.Read(bytes));
                bytes.AsSpan(HopSamples * 2).CopyTo(bytes.AsSpan());
                next = bytes.AsMemory(HopSamples * 2);
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException("Audio cannot be decoded.");
            return frames.ToArray();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("The audio scan timed out.");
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

    internal static bool CanUseReference(uint[] audio) =>
        audio.Length is >= MinimumFrames and <= MaximumFrames &&
        audio.Count(frame => frame != 0) >= audio.Length * 3 / 4 &&
        audio.Where(frame => frame != 0).Distinct().Take(32).Count() == 32;

    internal static SkipperRange? Match(SkipperReference reference, uint[] candidate, long mediaLength,
        CancellationToken token, long openingLimit = OpeningLimitMs)
    {
        var pattern = reference.Audio;
        if (!CanUseReference(pattern)) return null;
        int last = Math.Min(candidate.Length - pattern.Length, (int)(openingLimit / FrameMs));
        long matchingEnd = reference.Range.End - reference.Range.Start;
        double best = 0;
        int bestOffset = -1;
        var scores = new List<(int Offset, double Score)>();
        for (int offset = 0; offset <= last; offset++)
        {
            if ((offset & 63) == 0) token.ThrowIfCancellationRequested();
            var probe = Score(pattern, candidate, offset, stride: Math.Max(1, pattern.Length / 40));
            if (probe < .80) continue;
            var score = Score(pattern, candidate, offset, stride: 1);
            if (score < .77) continue;
            scores.Add((offset, score));
            if (score > best) { best = score; bestOffset = offset; }
        }
        if (best < .86 || bestOffset < 0 ||
            scores.Any(hit => Math.Abs(hit.Offset - bestOffset) * FrameMs > 1000 && hit.Score >= best - .045))
            return null;

        // Require evidence throughout, not just a short repeated sound from the clip.
        for (int i = 0; i < 4; i++)
        {
            var from = i * pattern.Length / 4;
            var to = (i + 1) * pattern.Length / 4;
            if (Score(pattern.AsSpan(from, to - from), candidate, bestOffset + from, 1) < .76)
                return null;
        }
        var start = bestOffset * (long)FrameMs;
        // Leave the last fractions of a second rather than risking the first dialogue.
        var range = new SkipperRange(start, start + matchingEnd - 384);
        return range.IsValid(mediaLength) ? range : null;
    }

    private static double Score(ReadOnlySpan<uint> pattern, uint[] candidate, int offset, int stride)
    {
        int compared = 0, expected = 0, wrong = 0;
        for (int j = 0; j < pattern.Length; j += stride)
        {
            if (pattern[j] == 0) continue;
            ++expected;
            var actual = candidate[offset + j];
            if (actual == 0) continue;
            ++compared;
            wrong += BitOperations.PopCount((pattern[j] ^ actual) & ~Valid);
        }
        return expected == 0 || compared < expected * .80 ? 0 : 1 - wrong / (31.0 * compared);
    }

    private sealed class Spectrum
    {
        // Log-spaced bands (FFT bins); ignore very low frequencies and Nyquist.
        private static readonly int[] BandEdges = [9, 14, 20, 28, 40, 56, 79, 112, 158, 224, 317, 416];
        private static readonly double[] Window = Enumerable.Range(0, FrameSamples)
            .Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / (FrameSamples - 1))).ToArray();
        private static readonly double[] Cos = Enumerable.Range(0, FrameSamples / 2)
            .Select(i => Math.Cos(-2 * Math.PI * i / FrameSamples)).ToArray();
        private static readonly double[] Sin = Enumerable.Range(0, FrameSamples / 2)
            .Select(i => Math.Sin(-2 * Math.PI * i / FrameSamples)).ToArray();
        private static readonly int[] Reversed = Enumerable.Range(0, FrameSamples).Select(Reverse).ToArray();
        private readonly double[] _real = new double[FrameSamples];
        private readonly double[] _imag = new double[FrameSamples];
        private readonly double[] _previous = new double[BandEdges.Length - 1];
        private bool _hasPrevious;

        private static int Reverse(int value)
        {
            int result = 0;
            for (int i = FrameSamples; i > 1; i >>= 1) { result = (result << 1) | (value & 1); value >>= 1; }
            return result;
        }

        internal uint Read(byte[] bytes)
        {
            double energy = 0;
            for (int j = 0; j < FrameSamples; j++)
            {
                var sample = (short)(bytes[j * 2] | (bytes[j * 2 + 1] << 8)) / 32768.0;
                _real[Reversed[j]] = sample * Window[j];
                _imag[Reversed[j]] = 0;
                energy += sample * sample;
            }
            if (energy / FrameSamples < 1e-7) { _hasPrevious = false; return 0; }
            for (int size = 2; size <= FrameSamples; size *= 2)
            {
                int half = size / 2, step = FrameSamples / size;
                for (int start = 0; start < FrameSamples; start += size)
                for (int k = 0; k < half; k++)
                {
                    int a = start + k, b = a + half, twiddle = k * step;
                    double r = _real[b] * Cos[twiddle] - _imag[b] * Sin[twiddle];
                    double x = _real[b] * Sin[twiddle] + _imag[b] * Cos[twiddle];
                    _real[b] = _real[a] - r; _imag[b] = _imag[a] - x;
                    _real[a] += r; _imag[a] += x;
                }
            }
            Span<double> bands = stackalloc double[11];
            double mean = 0;
            for (int b = 0; b < bands.Length; b++)
            {
                double sum = 0;
                for (int j = BandEdges[b]; j < BandEdges[b + 1]; j++)
                    sum += _real[j] * _real[j] + _imag[j] * _imag[j];
                bands[b] = Math.Log(1e-12 + sum / (BandEdges[b + 1] - BandEdges[b]));
                mean += bands[b] / bands.Length;
            }
            uint signature = Valid;
            if (_hasPrevious)
            {
                for (int b = 0; b < 10; b++)
                {
                    if (bands[b] >= bands[b + 1]) signature |= 1u << b;
                    if (bands[b] - bands[b + 1] >= _previous[b] - _previous[b + 1]) signature |= 1u << (10 + b);
                }
                for (int b = 0; b < 11; b++)
                    if (bands[b] >= mean) signature |= 1u << (20 + b);
            }
            else signature = 0;
            bands.CopyTo(_previous);
            _hasPrevious = true;
            return signature;
        }
    }
}
