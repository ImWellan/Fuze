namespace FusePlayer.Playback;

// Shared precision and bounds for persistence, runtime and the Fuse number field.
internal static class PlaybackControlsTiming
{
    internal const int DefaultSeekDelayMilliseconds = 2500;
    internal const int MinimumSeekDelayMilliseconds = 100;
    internal const int MaximumSeekDelayMilliseconds = 10000;
    internal const int SeekDelayStepMilliseconds = 100;

    internal static int NormalizeSeekDelay(int milliseconds) =>
        (int)Math.Round(Math.Clamp(milliseconds, MinimumSeekDelayMilliseconds,
            MaximumSeekDelayMilliseconds) / (double)SeekDelayStepMilliseconds) * SeekDelayStepMilliseconds;
}
