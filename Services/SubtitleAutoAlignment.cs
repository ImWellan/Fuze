using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using WebRtcVadSharp;

namespace FusePlayer.Services;

internal sealed record SubtitleAlignmentInput(string MediaPath, int AudioStream, int SubtitleStream,
    string? ExternalSubtitle, long Duration);
internal sealed record SubtitleAlignmentResult(string Text, double OffsetMilliseconds, double Drift);
internal sealed record AudioAlignmentEstimate(double OffsetMilliseconds, double Drift, bool AlreadyAligned);

internal static class SubtitleAutoAlignment
{
    private const int BinMs = 120;
    private const int SearchBins = 500; // +/- 60 seconds, limited further by confidence.
    private const int MaxSubtitleBytes = 8 * 1024 * 1024;
    private const int MaximumDurationMs = 4 * 60 * 60 * 1000;
    private sealed record Cue(long Start, long End, string Text, string Position);
    private sealed record Anchor(int Center, int Start, int End, int Shift);
    private sealed record Alignment(List<Cue> Cues, int InputCharacters, double Shift, double Drift, bool AlreadyAligned);
    private static readonly Regex Timing = new(
        @"^(?<start>\d{2,}:\d{2}:\d{2}[,.]\d{3})[ \t]+-->[ \t]+(?<end>\d{2,}:\d{2}:\d{2}[,.]\d{3})(?<position>[ \t].*)?$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
    private static readonly Regex CueSeparator = new(@"\n[ \t]*\n", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static async Task<SubtitleAlignmentResult?> AnalyzeAsync(SubtitleAlignmentInput input, CancellationToken cancellation)
    {
        var result = await AnalyzeTimingsAsync(input, 0, cancellation).ConfigureAwait(false);
        if (result is null || result.AlreadyAligned) return null;
        var output = new StringBuilder(result.InputCharacters);
        int index = 0;
        foreach (var cue in result.Cues)
        {
            var start = (long)Math.Round(cue.Start * (1 + result.Drift) + result.Shift * BinMs);
            var end = (long)Math.Round(cue.End * (1 + result.Drift) + result.Shift * BinMs);
            if (end <= 0 || start >= input.Duration)
                continue;
            start = Math.Max(0, start);
            end = Math.Min(input.Duration, end);
            if (end <= start) continue;
            output.AppendLine((++index).ToString(CultureInfo.InvariantCulture));
            output.Append(FormatTime(start)).Append(" --> ").Append(FormatTime(end)).AppendLine(cue.Position);
            output.AppendLine(cue.Text).AppendLine();
        }
        // Do not use a transform that removes more than a couple of edge cues.
        return index >= result.Cues.Count - 2 ? new(output.ToString(), result.Shift * BinMs, result.Drift) : null;
    }

    internal static async Task<AudioAlignmentEstimate?> EstimateAudioAsync(SubtitleAlignmentInput input,
        long subtitleMinusAudioDelay, CancellationToken cancellation)
    {
        var result = await AnalyzeTimingsAsync(input, subtitleMinusAudioDelay / (double)BinMs, cancellation).ConfigureAwait(false);
        return result is null ? null : new(result.Shift * BinMs, result.Drift, result.AlreadyAligned);
    }

    private static async Task<Alignment?> AnalyzeTimingsAsync(SubtitleAlignmentInput input, double baseline, CancellationToken cancellation)
    {
        if (input.Duration is < 45_000 or > MaximumDurationMs) return null;
        var ffmpeg = FuzeMobileApi.FindPhoneVideoFfmpeg() ?? throw new FileNotFoundException("FFmpeg");
        var text = input.ExternalSubtitle is { } source
            ? await ReadExternalAsync(source, cancellation).ConfigureAwait(false)
            : await DecodeAsync(ffmpeg, input.MediaPath, ["-map", FormattableString.Invariant($"0:{input.SubtitleStream}"),
                "-c:s", "srt", "-f", "srt", "pipe:1"], ReadTextAsync, cancellation).ConfigureAwait(false);
        var cues = ReadCues(text);
        if (cues.Count < 18 || cues[^1].Start > input.Duration + 60_000) return null;
        var speech = await DecodeAsync(ffmpeg, input.MediaPath,
            ["-map", FormattableString.Invariant($"0:{input.AudioStream}"), "-vn", "-sn", "-dn",
                "-af", "aresample=async=1:first_pts=0", "-ac", "1", "-ar", "8000", "-f", "s16le", "pipe:1"],
            ReadSpeechAsync, cancellation).ConfigureAwait(false);
        if (speech.Length < 300 || Math.Abs(speech.Length * (long)BinMs - input.Duration) > 30_000) return null;

        var activity = CueActivity(cues);
        var anchors = FindAnchors(activity, speech, cancellation);
        if (anchors.Count < 2) return null;
        var spread = anchors[^1].Center - anchors[0].Center;
        var subtitleSpan = Math.Max(1.0, (cues[^1].Start - cues[0].Start) / (double)BinMs);
        if (spread < Math.Min(subtitleSpan * .4, 90_000.0 / BinMs)) return null;

        var shift = Median(anchors.Select(anchor => (double)anchor.Shift));
        double drift = 0;
        if (anchors.Any(anchor => Math.Abs(anchor.Shift - shift) > 4))
        {
            // Only learn a gradual drift if at least three separate clips agree.
            if (anchors.Count < 3 || spread < subtitleSpan * .45) return null;
            var slopes = new List<double>();
            for (int start = 0; start < anchors.Count; start++)
                for (int end = start + 1; end < anchors.Count; end++)
                    slopes.Add((anchors[end].Shift - anchors[start].Shift) /
                        (double)(anchors[end].Center - anchors[start].Center));
            drift = Median(slopes);
            if (Math.Abs(drift) > .025) return null;
            shift = Median(anchors.Select(anchor => anchor.Shift - drift * anchor.Center));
        }
        if (anchors.Any(anchor => Math.Abs(shift + drift * anchor.Center - anchor.Shift) > 4))
            return null; // Contradictory clips can mean a different edit.
        bool alreadyAligned = Math.Max(Math.Abs(shift - baseline), Math.Abs(shift + drift * activity.Length - baseline)) < 2;
        var improvement = anchors.Average(anchor =>
            Correlation(activity, speech, anchor.Start, anchor.End, 0, shift, drift) -
            Correlation(activity, speech, anchor.Start, anchor.End, 0, baseline, 0));
        return !alreadyAligned && improvement < .035 ? null : new(cues, text.Length, shift, drift, alreadyAligned);
    }

    private static List<Anchor> FindAnchors(bool[] cues, byte[] speech, CancellationToken token)
    {
        var results = new List<Anchor>();
        var first = Array.FindIndex(cues, value => value);
        var last = Array.FindLastIndex(cues, value => value);
        if (first < 0 || last <= first) return results;
        int workingSpan = last + 1 - first;
        int windowSize = Math.Min(520, workingSpan / 2);
        if (windowSize < 150) return results;
        var starts = Enumerable.Range(0, Math.Min(7, workingSpan / windowSize + 1))
            .Select((_, index) => index).ToArray();
        for (int i = 0; i < starts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int start = first + i * (workingSpan - windowSize) / (starts.Length - 1);
            int end = start + windowSize;
            int changes = 0;
            for (int j = start + 1; j < end; j++)
                if (cues[j] && !cues[j - 1]) ++changes;
            if (changes < 5) continue;
            int bestLag = 0;
            double best = .26;
            var scores = new double[SearchBins * 2 + 1];
            for (int lag = -SearchBins; lag <= SearchBins; lag++)
            {
                if ((lag & 31) == 0) token.ThrowIfCancellationRequested();
                var score = Correlation(cues, speech, start, end, lag);
                scores[lag + SearchBins] = score;
                if (score <= best) continue;
                best = score;
                bestLag = lag;
            }
            if (best <= .26 || Math.Abs(bestLag) >= SearchBins - 1) continue;
            if (Enumerable.Range(-SearchBins, scores.Length).Any(other =>
                Math.Abs(other - bestLag) >= 10 && scores[other + SearchBins] >= best - .055))
                continue;
            results.Add(new((start + end) / 2, start, end, bestLag));
        }
        return results;
    }

    private static double Correlation(bool[] cues, byte[] speech, int start, int end, int lag,
        double offset = 0, double drift = 0)
    {
        int count = 0, on = 0, sum = 0, square = 0, both = 0;
        bool scale = offset != 0 || drift != 0;
        for (int i = start; i < end; i++)
        {
            int j = scale ? (int)Math.Round(i * (1 + drift) + offset) : i + lag;
            if ((uint)j >= (uint)speech.Length) continue;
            int value = speech[j];
            ++count; sum += value; square += value * value;
            if (cues[i]) { ++on; both += value; }
        }
        if (count < (end - start) * .85 || on < count * .12 || on > count * .88 ||
            sum < count * .24 || sum > count * 3.55)
            return -1;
        var normalization = Math.Sqrt(on * (1.0 - on / (double)count) * (square - sum * (double)sum / count));
        return normalization <= 0 ? -1 : (both - on * (double)sum / count) / normalization;
    }

    private static bool[] CueActivity(List<Cue> cues)
    {
        var activity = new bool[(int)(cues.Max(cue => cue.End) / BinMs) + 1];
        foreach (var cue in cues)
        {
            // Skip common sound-effect-only tags in the confidence signal; keep their text in output.
            var body = cue.Text.Trim();
            if ((body.StartsWith('[') && body.EndsWith(']')) || body.StartsWith('♪')) continue;
            int start = (int)(cue.Start / BinMs);
            int end = (int)((cue.End + BinMs - 1) / BinMs);
            Array.Fill(activity, true, start, Math.Min(activity.Length, end) - start);
        }
        return activity;
    }

    private static List<Cue> ReadCues(string input)
    {
        var result = new List<Cue>();
        foreach (var block in CueSeparator.Split(input.TrimStart('\uFEFF').ReplaceLineEndings("\n")))
        {
            var lines = block.Trim('\n').Split('\n');
            int header = int.TryParse(lines[0].Trim(), out _) ? 1 : 0;
            if (lines.Length <= header + 1) continue;
            var timing = Timing.Match(lines[header].Trim());
            if (!timing.Success || !TryTime(timing.Groups["start"].Value, out var start) ||
                !TryTime(timing.Groups["end"].Value, out var end) || end <= start)
                throw new InvalidDataException("Invalid SubRip cue.");
            result.Add(new(start, end, string.Join('\n', lines.Skip(header + 1)), timing.Groups["position"].Value));
        }
        return result.OrderBy(cue => cue.Start).ToList();
    }

    private static bool TryTime(string text, out long milliseconds)
    {
        milliseconds = 0;
        if (!TimeSpan.TryParseExact(text.Replace(',', '.'), @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture, out var time) ||
            time.TotalMilliseconds > MaximumDurationMs + 60_000)
            return false;
        milliseconds = (long)time.TotalMilliseconds;
        return true;
    }

    private static string FormatTime(long time)
    {
        var span = TimeSpan.FromMilliseconds(time);
        return FormattableString.Invariant($"{span.Hours:00}:{span.Minutes:00}:{span.Seconds:00},{span.Milliseconds:000}");
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static async Task<string> ReadExternalAsync(string source, CancellationToken token)
    {
        await using var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await ReadTextAsync(file, token).ConfigureAwait(false);
    }

    private static async Task<string> ReadTextAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + count > MaxSubtitleBytes) throw new InvalidDataException("SubRip track is too large.");
            buffer.Write(bytes, 0, count);
        }
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadSpeechAsync(Stream stream, CancellationToken token)
    {
        using var detector = new WebRtcVad();
        var output = new List<byte>();
        var frame = new byte[480]; // 8 kHz, 30 ms, 16-bit mono.
        byte active = 0;
        int frames = 0;
        while (await stream.ReadAtLeastAsync(frame.AsMemory(), frame.Length, false, token).ConfigureAwait(false) == frame.Length)
        {
            if (detector.HasSpeech(frame, SampleRate.Is8kHz, FrameLength.Is30ms)) ++active;
            if (++frames != 4) continue;
            output.Add(active);
            if (output.Count > MaximumDurationMs / BinMs + 300) throw new InvalidDataException("Audio is too long.");
            active = 0; frames = 0;
        }
        return output.ToArray();
    }

    private static async Task<T> DecodeAsync<T>(string executable, string source, string[] outputs,
        Func<Stream, CancellationToken, Task<T>> read, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        var info = WindowsMediaRuntime.CreateFfmpegStartInfo(executable);
        string[] input = ["-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,mxf,rm,vc1",
            "-threads", "1", "-i", source];
        foreach (var arg in input.Concat(outputs)) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start FFmpeg.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var value = await read(process.StandardOutput.BaseStream, token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("Cannot decode selected track.");
            return value;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("Subtitle synchronization analysis timed out.");
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }
}
