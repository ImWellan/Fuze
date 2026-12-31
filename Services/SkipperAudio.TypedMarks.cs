namespace FusePlayer.Services;

internal static partial class SkipperAudio
{
    internal static async Task<SkipperRange?> MatchTypedMarkAsync(string path, long length, SkipperMarkKind kind,
        TypedSkipperReference reference, CancellationToken token)
    {
        var pattern = reference.Audio;
        if (!CanUseReference(pattern)) return null;
        var clipLength = reference.Range.End - reference.Range.Start;
        var ending = SkipperTypedMarks.IsEnding(kind);
        // Protecting a scene may search anywhere that was explicitly marked.
        // Search around the reference rather than guessing across a whole film.
        var protect = kind == SkipperMarkKind.ProtectedScene;
        var start = ending ? Math.Max(length / 2, length - 600_000) :
            protect ? Math.Min(length, Math.Max(0, reference.Range.Start - 120_000)) : 0;
        var end = ending ? length : protect ? Math.Min(length, reference.Range.End + 120_000) :
            Math.Min(length, OpeningLimitMs + clipLength);
        if (end - start < clipLength || clipLength is < 13_000 or > 300_000) return null;
        var audio = await DecodeAsync(path, start, end - start, token).ConfigureAwait(false);
        return MatchTypedMark(pattern, audio, start, clipLength, length, protect, token);
    }

    private static SkipperRange? MatchTypedMark(uint[] pattern, uint[] audio, long start, long duration, long length,
        bool protect, CancellationToken token)
    {
        var hits = new List<(int Offset, double Score)>();
        for (var offset = 0; offset <= audio.Length - pattern.Length; ++offset)
        {
            if ((offset & 63) == 0) token.ThrowIfCancellationRequested();
            if (Score(pattern, audio, offset, Math.Max(1, pattern.Length / 50)) < .84) continue;
            var score = Score(pattern, audio, offset, 1);
            if (score >= .88) hits.Add((offset, score));
        }
        if (hits.Count == 0) return null;
        var best = hits.MaxBy(hit => hit.Score);
        if (hits.Any(hit => Math.Abs(hit.Offset - best.Offset) * FrameMs > 1000 && hit.Score >= best.Score - .035))
            return null;
        for (var part = 0; part < 4; ++part)
        {
            var from = part * pattern.Length / 4;
            var end = (part + 1) * pattern.Length / 4;
            if (Score(pattern.AsSpan(from, end - from), audio, best.Offset + from, 1) < .80) return null;
        }
        var position = start + best.Offset * (long)FrameMs;
        // A learned jump is conservative. A learned protection errs in the opposite direction.
        return protect ? new(Math.Max(0, position - 384), Math.Min(length, position + duration + 384))
            : new(position + 128, Math.Min(length - CreditsEofMarginMs, position + duration - 384));
    }
}
