using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private long _adaptiveAudioNextEndpointRefreshTick;

    private bool ReconcileAdaptiveAudioEndpoints(bool force)
    {
        if (_adaptiveAudioDisplayMappings.Count == 0) return false;
        var now = Environment.TickCount64;
        // Window moves also call the router. Avoid querying mpv for each
        // movement; device-list notifications invalidate the short cache.
        if (!force && now < _adaptiveAudioNextEndpointRefreshTick) return false;
        _adaptiveAudioNextEndpointRefreshTick = now + 2_000;
        var next = AdaptiveAudioDisplays.ReconcileAudioEndpoints(_adaptiveAudioDisplayMappings,
            _mediaPlayer.AudioDeviceDescriptions, out var changed);
        if (!changed) return false;
        for (var i = 0; i < next.Count; i++)
        {
            if (!string.Equals(next[i].AudioDevice, _adaptiveAudioDisplayMappings[i].AudioDevice,
                    StringComparison.OrdinalIgnoreCase))
                WriteDiagnosticLog($"AUDIO_ADAPTIVE_ENDPOINT_REBOUND display={next[i].DisplayName} audio={next[i].AudioDeviceLabel} " +
                    $"previous={_adaptiveAudioDisplayMappings[i].AudioDevice} current={next[i].AudioDevice}");
        }
        _adaptiveAudioDisplayMappings = next;
        return true;
    }

    private void SaveAdaptiveAudioEndpointChanges()
    {
#if FUZE_LITE_PLAYER
        PersistSession();
#else
        PersistSession(saveAsynchronously: true);
#endif
    }
}
