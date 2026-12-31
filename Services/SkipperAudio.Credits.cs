using System.IO;

namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    internal const long CreditsWindowMs = 240_000;
    internal const long CreditsEofMarginMs = 1_000;
    private const long CreditsTruncatedEofMarginMs = 2_000;
    private const long CreditsDecodedEofToleranceMs = 500;

    private const long SecondCreditsAfterSeekLeadMs = 1000;
    internal sealed record CreditsScan(SkipperRange[] Ranges, string Reason, string Details = "",
        SkipperRange? OriginalLeadRange = null);

    internal static long CreditsStart(long length, bool doubleCredits) =>
        doubleCredits ? length - length / 4 : Math.Max(length / 2, length - CreditsWindowMs);

    internal static SkipperRange? ChooseAudioCredits(IReadOnlyList<SkipperRange> candidates,
        IReadOnlyList<SkipperRange> namedCredits, bool doubleCredits, long length, out string? reason)
    {
        reason = null;
        if (candidates.Count == 0) return null;
        if (!doubleCredits) return candidates[0];
        // Repetition on its own does not make a passage credits. Only add a
        // second audio jump alongside an independently identified chapter.
        if (namedCredits.Count > 1) { reason = "two_named_credits_already_present"; return null; }
        if (candidates.Count != 1) { reason = "several_unlabelled_passages"; return null; }
        var candidate = candidates[0];
        if (namedCredits.Count == 0)
        {
            // Keep the usual single-credit behavior, but do not guess a
            // new unlabelled credit earlier in the expanded search window.
            if (candidate.Start >= CreditsStart(length, doubleCredits: false)) return candidate;
            reason = "no_named_credits_anchor";
            return null;
        }

        return candidate;
    }

    internal static SkipperRange[] PlanDoubleCredits(IReadOnlyList<SkipperRange> confirmed,
        Func<SkipperRange, bool> alreadySkipped)
    {
        var spans = confirmed.OrderBy(range => range.Start).ToArray();
        if (spans.Length != 2) return spans;
        var first = spans[0];
        var second = spans[1];
        if (second.End <= first.End) return [first];
        if (alreadySkipped(second)) return spans;
        // Merge only the union of verified spans. Even a short
        // unconfirmed gap can contain a shot; never jump across it.
        if (!alreadySkipped(first) && second.Start <= first.End)
            return [new(first.Start, second.End)];

        // A separate second skip must have a natural crossing after the
        // first seek lands (including plans received after that seek).
        var start = Math.Max(second.Start, first.End + SecondCreditsAfterSeekLeadMs);
        return start == second.Start ? spans :
            second.End - start >= SecondCreditsAfterSeekLeadMs ? [first, new(start, second.End)] : [first];
    }

    private sealed record CreditsTail(uint[]? Frames, string Reason = "", string Details = "");
    private readonly record struct CreditsTailKey(string Path, long Size, long Modified, long Seek, long Window, bool Chromaprint);
    private static readonly object CreditsCacheGate = new();
    private static readonly Dictionary<CreditsTailKey, (CreditsTail Tail, long Use)> CreditsCache = [];
    private static long _creditsCacheUse;

    internal static int CreditsPeerLimit(bool doubleCredits) => doubleCredits ? 4 : 12;

    internal static async Task<CreditsScan> DetectCreditsAsync(string path, IReadOnlyList<string> candidates,
        long length, CancellationToken cancellation, bool doubleCredits = false)
    {
        if (length < 120_000) return new([], "episode_too_short", $"length_ms={length}");
        var offset = CreditsStart(length, doubleCredits);
        var window = length - offset;
        if (window > 30 * 60_000) return new([], "tail_window_too_long", $"window_ms={window}");

        // Candidates are already ordered by season-episode proximity. The current
        // episode, alternate versions and duplicate paths cannot count as peers.
        var peers = candidates.Where(file => !string.Equals(file, path, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(CreditsPeerLimit(doubleCredits)).ToArray();
        if (peers.Length < 2) return new([], "not_enough_other_episodes", $"candidate_peers={peers.Length}");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var spectra = new Dictionary<string, CreditsTail>(StringComparer.OrdinalIgnoreCase);
        var chroma = new Dictionary<string, CreditsTail>(StringComparer.OrdinalIgnoreCase);
        var stamps = new Dictionary<string, (long Size, long Modified)?>(StringComparer.OrdinalIgnoreCase);
        string? decoder = null;
        var attempts = 0;
        string? firstFailure = null;
        var lastFailure = new CreditsScan([], "no_match");

        try
        {
            foreach (var file in peers.Prepend(path))
                stamps[file] = ReadStamp(file);
            if (stamps[path] is null)
                return new([], "episode_file_missing_or_not_local", "sample=current");

            // Try the nearest pair first. Expand one episode at a time and
            // only use the slower fingerprint if the spectral search fails.
            foreach (var useChromaprint in new[] { false, true })
            {
                if (useChromaprint && (decoder = FindCreditsChromaprintDecoder()) is null) break;
                // A spectral match must leave time to publish a plan and the
                // complete search is bounded by the same deadline for both passes.
                for (var right = 1; right < peers.Length; right++)
                for (var left = 0; left < right; left++)
                {
                    token.ThrowIfCancellationRequested();
                    var first = peers[left];
                    var second = peers[right];
                    // The fallback uses independent PCM evidence to avoid
                    // extending a musical match into silence or a bonus scene.
                    if (useChromaprint && (spectra.GetValueOrDefault(path)?.Frames is null ||
                        spectra.GetValueOrDefault(first)?.Frames is null || spectra.GetValueOrDefault(second)?.Frames is null))
                        continue;
                    attempts++;
                    var result = await ScanPairAsync(first, second, useChromaprint).ConfigureAwait(false);
                    var method = useChromaprint ? "chromaprint" : "spectral";

                    if (result.Ranges.Length != 0)
                    {
                        // Audio from a file that changed during the scan cannot establish a jump.
                        if (ReadStamp(path) != stamps[path] || ReadStamp(first) != stamps[first] || ReadStamp(second) != stamps[second])
                            return new([], "file_changed_during_scan");
                        var ranges = result.Ranges.Select(range => new SkipperRange(offset + range.Start, offset + range.End))
                            .Distinct().OrderBy(range => range.Start).ToArray();
                        return new(ranges, "matched",
                            $"window_ms={window} double_credits={doubleCredits} audio_stream=first method={method} candidate_peers={peers.Length} pair_attempts={attempts} peer_slots={left + 1},{right + 1} {result.Details}",
                            result.OriginalLeadRange is { } original ? new SkipperRange(offset + original.Start, offset + original.End) : null);
                    }

                    firstFailure ??= result.Reason;
                    lastFailure = result;
                    // Do not shop for a different pair to hide an already ambiguous result.
                    if (result.Reason == "several_shared_passages")
                        return result with { Details = $"window_ms={window} candidate_peers={peers.Length} pair_attempts={attempts} method={method} {result.Details}" };
                }
            }
            return lastFailure with
            {
                Details = $"window_ms={window} candidate_peers={peers.Length} pair_attempts={attempts} first_reason={firstFailure} {lastFailure.Details}"
            };
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new([], "credits_peer_search_timeout", $"candidate_peers={peers.Length} pair_attempts={attempts}");
        }

        async Task<CreditsScan> ScanPairAsync(string first, string second, bool useChromaprint)
        {
            if (useChromaprint && decoder is null) return new([], "chromaprint_decoder_not_found");
            var current = await LoadAsync(path, offset, useChromaprint).ConfigureAwait(false);
            if (current.Frames is not { } audio) return Failed(current, "current");
            var a = await LoadAsync(first, -window, useChromaprint).ConfigureAwait(false);
            if (a.Frames is not { } firstAudio) return Failed(a, "peer1");
            var b = await LoadAsync(second, -window, useChromaprint).ConfigureAwait(false);
            if (b.Frames is not { } secondAudio) return Failed(b, "peer2");

            if (useChromaprint)
            {
                var ranges = FindChromaprintCredits(audio, firstAudio, secondAudio, window, token,
                    spectra.GetValueOrDefault(path)?.Frames, spectra.GetValueOrDefault(first)?.Frames,
                    spectra.GetValueOrDefault(second)?.Frames, out var trimmedAtSilence, out var confirmedAtEof);
                if (!doubleCredits && ranges.Length > 1)
                    return new([], "several_shared_passages", $"chromaprint_ranges={ranges.Length}");
                return new(ranges, ranges.Length == 0 ? "chromaprint_no_confirmed_match" : "matched",
                    $"chromaprint_silence_caps={trimmedAtSilence} confirmed_current_eof={confirmedAtEof}");
            }

            var scan = new CreditsScan([], "no_match");
            var matches = DiscoverSpectral(audio, firstAudio, secondAudio, window, window, token, endCredits: true,
                reject: (reason, details) => scan = new([], reason, details), collectMultiple: doubleCredits);
            if (!doubleCredits && matches.Length == 1)
            {
                var match = matches[0];
                var start = await RefineCreditsLeadAsync(match, path, first, second, offset, window,
                    audio, firstAudio, secondAudio, token).ConfigureAwait(false);
                if (start < match.Range.Start)
                    return new([new SkipperRange(start, match.Range.End)], "matched",
                        $"confirmed_current_eof={(match.CreditsAtCurrentEof ? 1 : 0)} lead_refined_ms={match.Range.Start - start}",
                        match.Range);
            }
            return matches.Length == 0 ? scan : new(matches.Select(match => match.Range).ToArray(), "matched",
                $"confirmed_current_eof={matches.Count(match => match.CreditsAtCurrentEof)}");
        }

        async Task<CreditsTail> LoadAsync(string file, long seek, bool useChromaprint)
        {
            var cache = useChromaprint ? chroma : spectra;
            if (cache.TryGetValue(file, out var cached)) return cached;
            if (stamps[file] is not { } stamp) return new(null, "episode_file_missing_or_not_local");
            var key = new CreditsTailKey(file, stamp.Size, stamp.Modified, seek, window, useChromaprint);
            lock (CreditsCacheGate)
            {
                if (CreditsCache.TryGetValue(key, out var saved))
                {
                    CreditsCache[key] = (saved.Tail, ++_creditsCacheUse);
                    return cache[file] = saved.Tail;
                }
            }
            CreditsTail result;
            try
            {
                if (useChromaprint)
                    result = await ReadChromaprintCreditsTailAsync(decoder!, file, seek, window, token).ConfigureAwait(false);
                else
                {
                    var audio = await DecodeAsync(file, seek, window, token).ConfigureAwait(false);
                    var decoded = audio.LongLength * FrameMs;
                    result = decoded >= window - 1_500 ? new(audio) :
                        new(null, "decoded_tail_too_short", $"expected_ms={window} decoded_ms={decoded}");
                }
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                result = new(null, error switch
                {
                    FileNotFoundException => "decoder_not_found",
                    InvalidDataException => "decoder_rejected_audio",
                    IOException when error.Message == "The audio scan timed out." => "decode_timeout",
                    _ => "audio_read_failed"
                }, $"error={error.GetType().Name}");
            }
            cache.Add(file, result);
            if (result.Frames is not null && ReadStamp(file) == stamp)
            {
                lock (CreditsCacheGate)
                {
                    if (CreditsCache.Count >= 48 && !CreditsCache.ContainsKey(key))
                        CreditsCache.Remove(CreditsCache.MinBy(entry => entry.Value.Use).Key);
                    CreditsCache[key] = (result, ++_creditsCacheUse);
                }
            }
            return result;
        }

        static CreditsScan Failed(CreditsTail tail, string sample) =>
            new([], tail.Reason, $"sample={sample} {tail.Details}");

        static (long Size, long Modified)? ReadStamp(string file)
        {
            if (!Path.IsPathFullyQualified(file)) return null;
            try
            {
                var info = new FileInfo(file);
                return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }
}
