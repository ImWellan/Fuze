using System.Numerics;

namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    // No lone theme fragment, logo or credits segment is enough to learn a season.
    internal const long MaximumLearnedIntroMs = 180_000;
    internal const int LearnedDetectorRevision = 2;
    internal const int MinLearnedMs = 25_000;
    private const int ProbeFrames = 64;
    private const int ProbeStep = 47;
    private const int EdgeFrames = 16;

    internal sealed record LearnedIntro(SkipperRange Range, uint[] Fingerprint, bool Chromaprint = false,
        bool CreditsAtCurrentEof = false, CreditsPeerOffsets? CreditsOffsets = null);
    internal readonly record struct CreditsPeerOffsets(long FirstMs, long SecondMs);
    private sealed record AlignedRun(int Start, int LastAnchor, int FirstDelta, int SecondDelta);

    internal static LearnedIntro? Discover(uint[] episode, uint[] first, uint[] second, long openingLimit,
        long episodeLength, CancellationToken cancellation) =>
        DiscoverSpectral(episode, first, second, openingLimit, episodeLength, cancellation, endCredits: false).FirstOrDefault();

    private static LearnedIntro[] DiscoverSpectral(uint[] episode, uint[] first, uint[] second, long openingLimit,
        long episodeLength, CancellationToken cancellation, bool endCredits,
        Action<string, string>? reject = null, bool collectMultiple = false)
    {
        var firstKeys = CreateProbeIndex(first, cancellation);
        var secondKeys = CreateProbeIndex(second, cancellation);
        var found = new List<AlignedRun>();
        AlignedRun? run = null;
        int firstHits = 0, sharedHits = 0, longest = 0;
        void FinishRun(AlignedRun complete)
        {
            var ms = (complete.LastAnchor + ProbeFrames - complete.Start) * FrameMs;
            if (reject is not null) longest = Math.Max(longest, ms);
            if (ms >= MinLearnedMs) found.Add(complete);
        }
        LearnedIntro? Rejected(string reason, string metrics = "")
        {
            reject?.Invoke(reason, $"first_hits={firstHits} triple_hits={sharedHits} longest_ms={longest} {metrics}");
            return null;
        }
        var limit = Math.Min(episode.Length, (int)((openingLimit + MaximumLearnedIntroMs) / FrameMs));
        var lastStart = (int)((openingLimit + ProbeStep * FrameMs) / FrameMs);
        for (int anchor = 0; anchor + ProbeFrames <= limit; anchor += ProbeStep)
        {
            cancellation.ThrowIfCancellationRequested();
            if (run is null && anchor > lastStart) break;
            var key = ProbeKey(episode, anchor);
            var a = FindProbe(episode, anchor, key, first, firstKeys, cancellation);
            var b = a >= 0 ? FindProbe(episode, anchor, key, second, secondKeys, cancellation) : -1;
            if (reject is not null)
            {
                if (a >= 0) firstHits++;
                if (b >= 0) sharedHits++;
            }
            if (run is not null && (a < 0 || b < 0 ||
                Math.Abs(a - anchor - run.FirstDelta) > 2 || Math.Abs(b - anchor - run.SecondDelta) > 2))
            {
                FinishRun(run);
                run = null;
            }
            if (a < 0 || b < 0) continue;
            run = run is null ? new(anchor, anchor, a - anchor, b - anchor) : run with { LastAnchor = anchor };
        }
        if (run is not null) FinishRun(run);
        // The older single-pass modes still reject a non-unique match. The
        // optional double pass keeps independent evidence for the planner.
        var possible = found.Where(item => (item.LastAnchor - item.Start) * FrameMs <= MaximumLearnedIntroMs &&
            item.Start <= lastStart).ToArray();
        if (found.Count == 0)
        {
            _ = Rejected(sharedHits == 0 ? "no_shared_probes" : "shared_passage_too_short", $"minimum_ms={MinLearnedMs}");
            return [];
        }
        if (possible.Length == 0 || !collectMultiple && found.Count != 1 || collectMultiple && found.Count > 12)
        {
            _ = Rejected(found.Count > 1 ? "several_shared_passages" : "candidate_out_of_bounds",
                $"candidates={found.Count} eligible={possible.Length}");
            return [];
        }
        return possible.Select(Refine).OfType<LearnedIntro>().ToArray();

        LearnedIntro? Refine(AlignedRun match)
        {
            var begin = match.Start;
            var end = match.LastAnchor + ProbeFrames;
            bool InBoth(int position)
            {
                var a = position + match.FirstDelta;
                var b = position + match.SecondDelta;
                if (position < 0 || position + EdgeFrames > episode.Length ||
                    a < 0 || a + EdgeFrames > first.Length || b < 0 || b + EdgeFrames > second.Length)
                    return false;
                var part = episode.AsSpan(position, EdgeFrames);
                return Score(part, first, a, 1) >= .87 && Score(part, second, b, 1) >= .87;
            }
            while (begin > 0 && InBoth(begin - 1) && match.Start - begin < ProbeStep + EdgeFrames)
                --begin;
            while (InBoth(end) && (end - begin) * FrameMs < MaximumLearnedIntroMs)
            {
                cancellation.ThrowIfCancellationRequested();
                ++end;
            }
            int currentLeft = limit - end;
            int firstLeft = first.Length - end - match.FirstDelta;
            int secondLeft = second.Length - end - match.SecondDelta;
            bool boundary = currentLeft < EdgeFrames || firstLeft < EdgeFrames || secondLeft < EdgeFrames;
            bool nearSharedEof = endCredits && currentLeft is >= 0 and <= EdgeFrames &&
                firstLeft is >= 0 and <= EdgeFrames && secondLeft is >= 0 and <= EdgeFrames;
            // A shorter edition can end in the credits while both references keep playing.
            // Accept only a complete current-file tail, never a short reference or an
            // arbitrary search boundary. Confirm the interior before using this exception.
            bool currentEof = endCredits && boundary && !nearSharedEof && limit == episode.Length &&
                currentLeft is >= 0 and < EdgeFrames && firstLeft >= EdgeFrames && secondLeft >= EdgeFrames &&
                (long)limit * FrameMs >= episodeLength - CreditsDecodedEofToleranceMs;
            if (boundary && !nearSharedEof && !currentEof)
                return Rejected("unconfirmed_end_at_tail_boundary",
                    $"tail_left_ms={currentLeft * FrameMs} peer1_left_ms={firstLeft * FrameMs} peer2_left_ms={secondLeft * FrameMs}");
            if (InBoth(end)) return Rejected("no_clear_end_within_length_limit");
            if (endCredits && (begin < EdgeFrames || begin + match.FirstDelta < EdgeFrames || begin + match.SecondDelta < EdgeFrames))
                return Rejected("unconfirmed_start_at_tail_boundary");
            var startMs = (long)begin * FrameMs;
            var endMs = (long)end * FrameMs - 960; // Leave a margin at the transition.
            if (currentEof) endMs = Math.Min(endMs, episodeLength - CreditsTruncatedEofMarginMs);
            if (endMs - startMs < MinLearnedMs)
                return Rejected("passage_too_short_after_boundary_margin", $"usable_ms={endMs - startMs} minimum_ms={MinLearnedMs}");
            if (endMs > episodeLength - (endCredits ? CreditsEofMarginMs : 90_000))
                return Rejected("end_too_close_to_eof", $"remaining_ms={episodeLength - endMs}");
            if (startMs > openingLimit ||
                (begin + match.FirstDelta) * (long)FrameMs > openingLimit ||
                (begin + match.SecondDelta) * (long)FrameMs > openingLimit)
                return Rejected("start_outside_search_window");
            var pattern = episode.AsSpan(begin, (int)((endMs - startMs) / FrameMs)).ToArray();
            if (!CanUseReference(pattern)) return Rejected("fingerprint_too_sparse_or_repetitive");
            if (currentEof)
            {
                int last = begin + pattern.Length - EdgeFrames;
                for (int i = begin; i < last; i += EdgeFrames / 2)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!InBoth(i)) return Rejected("current_eof_passage_not_continuous");
                }
                if (!InBoth(last)) return Rejected("current_eof_passage_not_continuous");
            }
            if (collectMultiple || currentEof)
            {
                // A shared theme fragment is not enough for an extra skip.
                // Require sustained agreement up to the conservative cut point.
                for (int part = 0; part < 4; part++)
                {
                    var from = part * pattern.Length / 4;
                    var to = (part + 1) * pattern.Length / 4;
                    var slice = pattern.AsSpan(from, to - from);
                    if (Score(slice, first, begin + from + match.FirstDelta, 1) < .90 ||
                        Score(slice, second, begin + from + match.SecondDelta, 1) < .90)
                        return Rejected(currentEof ? "current_eof_passage_not_continuous" : "double_credits_not_consistent");
                }
            }
            return new(new(startMs, endMs), pattern, CreditsAtCurrentEof: currentEof,
                CreditsOffsets: endCredits ? new CreditsPeerOffsets((long)match.FirstDelta * FrameMs,
                    (long)match.SecondDelta * FrameMs) : null);
        }
    }

    private static ulong[] CreateProbeIndex(uint[] frames, CancellationToken token)
    {
        var keys = new ulong[Math.Max(0, frames.Length - ProbeFrames + 1)];
        for (int offset = 0; offset < keys.Length; offset++)
        {
            if ((offset & 255) == 0) token.ThrowIfCancellationRequested();
            keys[offset] = ProbeKey(frames, offset);
        }
        return keys;
    }

    private static ulong ProbeKey(uint[] frames, int offset)
    {
        ulong key = 0;
        for (int i = 0; i < 4; i++)
        {
            var frame = frames[offset + i * 16];
            if (frame == 0) return 0;
            // 11 broad-band comparisons, plus five adjacent-band comparisons.
            var bits = (frame >> 20 & 0x7ff) | (frame & 0x1f) << 11;
            key |= (ulong)bits << (i * 16);
        }
        return key;
    }

    private static int FindProbe(uint[] episode, int anchor, ulong key, uint[] peer, ulong[] keys, CancellationToken token)
    {
        if (key == 0) return -1;
        var part = episode.AsSpan(anchor, ProbeFrames);
        int bestIndex = -1;
        double best = .885;
        var plausible = new List<(int Index, double Score)>();
        for (int i = 0; i < keys.Length; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            if (keys[i] == 0 || BitOperations.PopCount(key ^ keys[i]) > 11) continue;
            if (Score(part, peer, i, 8) < .86) continue;
            var score = Score(part, peer, i, 1);
            if (score >= .86) plausible.Add((i, score));
            if (score >= best) { best = score; bestIndex = i; }
        }
        return plausible.Any(hit => Math.Abs(hit.Index - bestIndex) * FrameMs > 960 && hit.Score >= best - .025) ? -1 : bestIndex;
    }
}
