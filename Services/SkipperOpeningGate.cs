namespace FusePlayer.Services;

internal sealed class SkipperOpeningGate
{
    private const long AudioGraceMs = 5_000;
    private bool _interrupted;

    internal void Reset() => _interrupted = false;
    internal void Interrupt() => _interrupted = true;

    internal void Observe(long position)
    {
        if (position > AudioGraceMs) Interrupt();
    }

    internal bool AllowsAudioIntro(long start, long position) =>
        !_interrupted && start == 0 && position is >= 0 and <= AudioGraceMs;
}
