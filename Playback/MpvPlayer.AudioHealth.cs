using FusePlayer.Services;

namespace FusePlayer.Playback;

public sealed record AudioOutputHealth(string? Driver, string Device, string IntendedTrack,
    int SelectedTrack, int SampleRate, string? Channels, bool Ready,
    string PreferredDevice, bool UsingDefaultFallback, long ChoiceRevision);

public sealed partial class MpvPlayer
{
    private const ulong ObserveAudioDevices = 15;
    private const ulong ObserveAudioOutputParameters = 16;
    private string _requestedAudioSelection = "auto";
    private int _lastWorkingAudioTrack = -1;
    private int _audioOutputParametersValid;
    private int _audioErrorLogCount;
    private long _audioChoiceRevision;
    private long _audioPlaybackGeneration;
    public long AudioChoiceRevision => Interlocked.Read(ref _audioChoiceRevision);
    public long AudioPlaybackGeneration => Interlocked.Read(ref _audioPlaybackGeneration);
    public event EventHandler? AudioDevicesChanged;

    // A failed decoder/AO may have aid=no even though the user wants audio.
    public bool AudioExpectedForCurrentMedia => _requestedAudioSelection != "no" && AudioTrackCount > 0;
    public int? IntendedAudioTrackId => _requestedAudioSelection == "no" ? -1
        : int.TryParse(_requestedAudioSelection, out var id) ? id
        : _lastWorkingAudioTrack >= 0 ? _lastWorkingAudioTrack : null;

    /// <summary>Fresh stream state, worker only. Never equate mpv_initialize or a setter with AudioReady.</summary>
    public AudioOutputHealth ReadAudioOutputHealth()
    {
        lock (_lifetimeLock)
        {
            var driver = GetProperty("current-ao");
            var track = GetTrackId("aid");
            var rate = GetInt32("audio-out-params/samplerate");
            var channels = GetProperty("audio-out-params/channels");
            UpdateAudioOutputStatus(driver);
            if (track >= 0 && HasActiveAudioOutput)
                NoteDiagnosticAudioFormat(driver, EffectiveAudioDevice, rate, channels);
            return new(driver, EffectiveAudioDevice, _requestedAudioSelection, track, rate, channels,
                track >= 0 && rate > 0 && !string.IsNullOrWhiteSpace(channels) && HasActiveAudioOutput,
                _audioDevice, _audioFallbackActive, AudioChoiceRevision);
        }
    }

    private void LogNativeAudioFailure(string? prefix, string? level, string text)
    {
        if (level is not ("fatal" or "error" or "warn") ||
            !(prefix?.Contains("audio", StringComparison.OrdinalIgnoreCase) == true ||
              prefix?.StartsWith("ao", StringComparison.OrdinalIgnoreCase) == true ||
              text.Contains("audio", StringComparison.OrdinalIgnoreCase)) ||
            Interlocked.Increment(ref _audioErrorLogCount) > 20) return;
        UiPerformanceTrace.Event("AUDIO_NATIVE_ERROR",
            $"source={prefix} level={level} device={EffectiveAudioDevice} preferred={_audioDevice} message={text[..Math.Min(text.Length, 1000)]}");
    }
}
