using System.Windows.Threading;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly WindowsAudioEndpointMonitor _audioEndpointMonitor = new();
    private readonly CancellationTokenSource _audioRecoveryCancellation = new();
    private long _audioHealthRevision = 1;
    private long _audioValidatedRevision;
    private long _audioRecoveryNextAttemptTick;
    private string? _audioRecoveryBudgetKey;
    private string? _audioPreferredRestoreAttemptedKey;
    private string? _lastAudioTopology;
    private int _audioRecoveryAttempts;
    private bool _audioRecoveryWarningShown;
    private bool _audioWindowsOutputReady;
    private long _lastAudioOutputValidationTick;
    private const int MaximumAudioRecoveryAttempts = 6;

    private Task StartAudioEndpointMonitoring()
    {
        _audioEndpointMonitor.Changed += AudioEndpoints_OnChanged;
        _mediaPlayer.AudioDevicesChanged += AudioDevices_OnChanged;
        return _audioEndpointMonitor.Start(_selectedAudioDevice);
    }

    private void AudioDevices_OnChanged(object? sender, EventArgs args) => AudioEndpoints_OnChanged("mpv-device-list");

    private void AudioEndpoints_OnChanged(string reason)
    {
        // Native callback: only queue dispatcher work. No COM/IO/mpv call here.
        if (_isClosing || Dispatcher.HasShutdownStarted) return;
        Interlocked.Increment(ref _audioHealthRevision);
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing) return;
            UiPerformanceTrace.Event("AUDIO_ENDPOINT_CHANGED", reason);
            QueueAdaptiveAudioDeviceUpdate(endpointsChanged: true);
            CheckAudioRecovery();
        }, DispatcherPriority.Background);
    }

    private void QueueAudioOutputValidation()
    {
        if (_isClosing || _currentMedia is null || _audioRecoveryInProgress ||
            !_mediaPlayer.IsInitialized || !_mediaPlayer.AudioExpectedForCurrentMedia ||
            _mediaPlayer.State is not (PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Buffering) ||
            !MediaLocationsMatch(_currentMedia.Location, _mediaPlayer.LoadedLocation)) return;

        var revision = Interlocked.Read(ref _audioHealthRevision);
        var location = _currentMedia.Location;
        var newMedia = _audioRecoveryMediaLocation != location;
        if (!newMedia && revision == _audioValidatedRevision)
        {
            var sinceValidation = Environment.TickCount64 - _lastAudioOutputValidationTick;
            if ((_mediaPlayer.HasActiveAudioOutput && _audioWindowsOutputReady && sinceValidation < 30_000) ||
                (_audioRecoveryAttempts >= MaximumAudioRecoveryAttempts && sinceValidation < 60_000) ||
                (_audioRecoveryAttempts < MaximumAudioRecoveryAttempts && Environment.TickCount64 < _audioRecoveryNextAttemptTick)) return;
        }

        _audioRecoveryMediaLocation = location;
        _audioRecoveryInProgress = true;
        _ = ValidateAndRecoverAudioAsync(location, _mediaPlayer.AudioPlaybackGeneration, revision);
    }

    private async Task ValidateAndRecoverAudioAsync(string location, long generation, long revision)
    {
        try
        {
            var recovered = await _backgroundTaskScheduler.ScheduleAsync("player.audio-recovery",
                BackgroundWorkPriority.PlaybackCritical, BackgroundResource.Playback, async token =>
            {
                token.ThrowIfCancellationRequested();
                if (!MediaLocationsMatch(location, _mediaPlayer.LoadedLocation) ||
                    generation != _mediaPlayer.AudioPlaybackGeneration) return false;
                var health = _mediaPlayer.ReadAudioOutputHealth();
                var windows = _audioEndpointMonitor.Capture();
                var key = $"{location}|{generation}|{health.PreferredDevice}|{health.IntendedTrack}|{health.ChoiceRevision}|" +
                    $"{_mediaPlayer.AudioMode}|{_mediaPlayer.AudioTreatment}|{_mediaPlayer.AudioPassthrough}|{_mediaPlayer.AudioExclusive}|{windows.Topology}";
                if (_audioRecoveryBudgetKey != key)
                {
                    _audioRecoveryBudgetKey = key;
                    _audioPreferredRestoreAttemptedKey = null;
                    _audioRecoveryAttempts = 0;
                    _audioRecoveryNextAttemptTick = 0;
                    _audioOutputMissingSinceTick = 0;
                    _audioRecoveryWarningShown = false;
                    UiPerformanceTrace.Event("AUDIO_PLAYBACK_VALIDATION",
                        $"{health} {windows.Describe(health.Device)} " +
                        $"mpv_devices=[{string.Join(';', _mediaPlayer.AudioDeviceDescriptions.Select(d => $"{d.Name} ({d.Description})"))}]");
                }
                if (_lastAudioTopology != windows.Topology)
                {
                    _lastAudioTopology = windows.Topology;
                    UiPerformanceTrace.Event("AUDIO_ENDPOINTS_REENUMERATED", windows.Describe(health.Device));
                }
                var readyOnCurrentRoute = AudioOutputIsReady(health, windows, out var reason);
                bool? useDefaultDevice = null;
                if (windows.Error is null && health.PreferredDevice.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase))
                {
                    var preferredIsActive = windows.Selected(health.PreferredDevice)?.State == 1;
                    if (!preferredIsActive && !health.UsingDefaultFallback && windows.Selected("auto")?.State == 1)
                    {
                        useDefaultDevice = true;
                        reason = "preferred endpoint unavailable; use Windows default";
                    }
                    else if (preferredIsActive && health.UsingDefaultFallback && _audioPreferredRestoreAttemptedKey != key)
                    {
                        useDefaultDevice = false;
                        reason = "preferred endpoint available again";
                    }
                }

                if (useDefaultDevice is null && readyOnCurrentRoute)
                {
                    _audioOutputMissingSinceTick = 0;
                    _audioRecoveryNextAttemptTick = 0;
                    if (_audioRecoveryAttempts > 0)
                        UiPerformanceTrace.Event("AUDIO_OUTPUT_READY", $"attempts={_audioRecoveryAttempts} {health} {windows.Describe(health.Device)}");
                    // Keep the budget within one topology/media. Repeated
                    // broken drivers must not cause an unbounded reset loop.
                    return true;
                }

                var now = Environment.TickCount64;
                if (_audioOutputMissingSinceTick == 0)
                {
                    _audioOutputMissingSinceTick = now;
                    UiPerformanceTrace.Event("AUDIO_OUTPUT_NOT_READY", $"reason={reason} {health} {windows.Describe(health.Device)}");
                    return false; // Allow a normal AO transition to settle.
                }
                if (now - _audioOutputMissingSinceTick < 2_500 || now < _audioRecoveryNextAttemptTick ||
                    _audioRecoveryAttempts >= MaximumAudioRecoveryAttempts) return false;

                _audioRecoveryAttempts++;
                _lastAudioRecoveryAttemptTick = now;
                _audioRecoveryNextAttemptTick = now + Math.Min(30_000, 2_000L << (_audioRecoveryAttempts - 1));
                UiPerformanceTrace.Event("AUDIO_OUTPUT_RECOVERY_START",
                    $"attempt={_audioRecoveryAttempts}/{MaximumAudioRecoveryAttempts} reason={reason} {windows.Describe(health.Device)}");
                _backgroundTaskScheduler.ReportCurrentWork("Récupération de la sortie audio", _audioRecoveryAttempts - 1,
                    MaximumAudioRecoveryAttempts, "tentatives");

                // Only the actual playback route changes; the saved device and
                // adaptive display mapping remain the user's preference.
                if (!_mediaPlayer.AudioExpectedForCurrentMedia) return false;
                if (useDefaultDevice == false) _audioPreferredRestoreAttemptedKey = key;
                var choice = health.ChoiceRevision;
                var accepted = _mediaPlayer.RefreshAudioOutput(location, health.Device, confirmedOutputFailure: true,
                    expectedPlaybackGeneration: generation, expectedChoiceRevision: choice,
                    useDefaultDevice: useDefaultDevice);

                async Task<bool> WaitForRouteAsync(bool? expectFallback)
                {
                    // Opening an AO is asynchronous. Verify the real stream
                    // AND existing Windows session, not just setter success.
                    for (var sample = 0; sample < 5; sample++)
                    {
                        await Task.Delay(400, token).ConfigureAwait(false);
                        if (!MediaLocationsMatch(location, _mediaPlayer.LoadedLocation) ||
                            generation != _mediaPlayer.AudioPlaybackGeneration ||
                            choice != _mediaPlayer.AudioChoiceRevision ||
                            !_mediaPlayer.AudioExpectedForCurrentMedia) return false;
                        health = _mediaPlayer.ReadAudioOutputHealth();
                        if (!health.Ready || (expectFallback.HasValue &&
                            health.UsingDefaultFallback != expectFallback.Value)) continue;
                        windows = _audioEndpointMonitor.Capture();
                        if (AudioOutputIsReady(health, windows, out reason)) return true;
                    }
                    return false;
                }

                var ready = accepted && await WaitForRouteAsync(useDefaultDevice).ConfigureAwait(false);
                if (generation != _mediaPlayer.AudioPlaybackGeneration ||
                    choice != _mediaPlayer.AudioChoiceRevision || !_mediaPlayer.AudioExpectedForCurrentMedia)
                    return false;

                if (useDefaultDevice == false && !ready)
                {
                    // A reappearing endpoint may still refuse to open. Return
                    // to the fallback, and only retry after topology, media or
                    // user preference changes, avoiding an audible loop.
                    health = _mediaPlayer.ReadAudioOutputHealth();
                    accepted = health.UsingDefaultFallback ||
                        _mediaPlayer.RefreshAudioOutput(location, health.Device, confirmedOutputFailure: true,
                            expectedPlaybackGeneration: generation, expectedChoiceRevision: choice, useDefaultDevice: true);
                    ready = accepted && await WaitForRouteAsync(true).ConfigureAwait(false);
                }
                if (generation != _mediaPlayer.AudioPlaybackGeneration ||
                    choice != _mediaPlayer.AudioChoiceRevision || !_mediaPlayer.AudioExpectedForCurrentMedia)
                    return false;
                if (ready && useDefaultDevice.HasValue)
                    UiPerformanceTrace.Event(health.UsingDefaultFallback ? "AUDIO_DEFAULT_FALLBACK" : "AUDIO_PREFERRED_RESTORED",
                        $"preferred={health.PreferredDevice} effective={health.Device}");
                UiPerformanceTrace.Event(ready ? "AUDIO_OUTPUT_RECOVERY_SUCCEEDED" : "AUDIO_OUTPUT_RECOVERY_FAILED",
                    $"attempt={_audioRecoveryAttempts} commands_accepted={accepted} ready={ready} reason={reason} {health} {windows.Describe(health.Device)}");
                _backgroundTaskScheduler.ReportCurrentWork(ready ? "Sortie audio et session Windows validées" : "Sortie audio indisponible",
                    _audioRecoveryAttempts, MaximumAudioRecoveryAttempts, "tentatives");
                if (!ready) _backgroundTaskScheduler.WarnCurrentWork("Sortie audio non créée : " + reason);
                if (ready) _audioOutputMissingSinceTick = 0;
                if (!ready && _audioRecoveryAttempts == MaximumAudioRecoveryAttempts)
                {
                    _audioRecoveryNextAttemptTick = long.MaxValue;
                    UiPerformanceTrace.Event("AUDIO_OUTPUT_RECOVERY_EXHAUSTED",
                        "bounded retries exhausted; a media, preference or endpoint change permits a fresh recovery budget");
                }
                return ready;
            }, key: "player.audio-recovery", cancellationToken: _audioRecoveryCancellation.Token);

            if (!_isClosing && MediaLocationsMatch(location, _currentMedia?.Location) &&
                generation == _mediaPlayer.AudioPlaybackGeneration)
            {
                _audioValidatedRevision = revision;
                _audioWindowsOutputReady = recovered;
                _lastAudioOutputValidationTick = Environment.TickCount64;
                if (recovered) UpdateTrackIndicators();
                else if (_audioRecoveryAttempts >= MaximumAudioRecoveryAttempts && !_audioRecoveryWarningShown &&
                         _mediaPlayer.AudioExpectedForCurrentMedia)
                {
                    _audioRecoveryWarningShown = true;
                    ShowToast("Sortie audio indisponible — vérifiez le périphérique audio. Fuze réessaiera lorsqu’il sera disponible.");
                }
            }
        }
        catch (OperationCanceledException) when (_audioRecoveryCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("AUDIO_OUTPUT_VALIDATION_FAILED",
                $"HRESULT=0x{error.HResult:X8} {error.GetType().Name}: {error.Message}");
            _audioRecoveryNextAttemptTick = Environment.TickCount64 + 10_000;
            _audioRecoveryAttempts = Math.Min(MaximumAudioRecoveryAttempts, _audioRecoveryAttempts + 1);
            _audioValidatedRevision = revision;
            _audioWindowsOutputReady = false;
            _lastAudioOutputValidationTick = Environment.TickCount64;
        }
        finally { _audioRecoveryInProgress = false; }
    }

    private bool AudioOutputIsReady(AudioOutputHealth health, WindowsAudioSnapshot windows, out string reason)
    {
        reason = "ready";
        if (!health.Ready) { reason = "no selected audio/real AO/output format"; return false; }
        if (windows.Error is not null) { reason = "Windows endpoint enumeration failed: " + windows.Error; return false; }
        var selected = windows.Selected(health.Device);
        if (selected is not null && selected.State != 1)
        { reason = "configured endpoint not active"; return false; }
        if ((health.Device == "auto" || health.Device.StartsWith("wasapi/{", StringComparison.OrdinalIgnoreCase)) && selected is null)
        { reason = "configured/default endpoint not published"; return false; }
        if (!windows.Endpoints.Any(endpoint => endpoint.State == 1))
        { reason = "no active Windows render endpoint"; return false; }

        // An exclusive stream is deliberately outside the shared Mixer.
        // Preserve that preference; do not require a shared session or force PCM.
        if (!_mediaPlayer.AudioExclusive && health.Driver == "wasapi")
        {
            var candidates = selected is not null ? new[] { selected } : windows.Endpoints;
            // Inactive is valid during pause, buffering or an audio EOF before
            // the final video frame. Require a non-expired real stream/session,
            // not continuous audible samples (mute is a legitimate preference).
            if (!candidates.Any(endpoint => endpoint.SessionsChecked && endpoint.Sessions > 0))
            { reason = "no live Windows audio session for this Fuze process"; return false; }
        }
        return true;
    }

    private void StopAudioEndpointMonitoring(bool background = false)
    {
        _audioRecoveryCancellation.Cancel();
        _mediaPlayer.AudioDevicesChanged -= AudioDevices_OnChanged;
        _audioEndpointMonitor.Changed -= AudioEndpoints_OnChanged;
        // Enumeration can still hold the COM gate during an early close.
        // Detach callbacks now; release that native object off the UI thread.
        if (background) _ = Task.Run(_audioEndpointMonitor.Dispose);
        else _audioEndpointMonitor.Dispose();
    }
}
