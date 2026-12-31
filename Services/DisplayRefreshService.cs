using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using static FusePlayer.Services.WindowsDisplayRefresh;

namespace FusePlayer.Services;

/// <summary>
/// Owns one continuous playback display session. All native writes and recovery
/// writes are serialized off the UI/MPV threads. A new file cancels the pending
/// delay but keeps the original desktop mode across automatic episode advance.
/// The monitor is locked for this session; dragging the player never retunes it.
/// </summary>
internal sealed class DisplayRefreshService
{
    internal static DisplayRefreshService Shared { get; } = new();
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private CancellationTokenSource _request = new();
    private DisplayRefreshSettings _settings = new();
    private bool _active, _fullscreen, _closing;
    private string? _media, _displayId;
    private IntPtr _window;
    private double _fps;
    private string _sessionId = Guid.NewGuid().ToString("N");
    // Accessed only by the serialized work queue.
    private RecoveryState? _recovery;
    private bool _recoveryBlocked;
    private volatile string? _recoveryNotice;
    internal string? RecoveryNotice => _recoveryNotice;
    private static string RecoveryPath => Path.Combine(StorageRootService.ConfigRoot, "display-refresh-recovery.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true, WriteIndented = true };

    private sealed class RecoveryState
    {
        public RecoveryState() { }
        public int Version { get; set; } = 1;
        public string SessionId { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public DateTime SavedUtc { get; set; }
        public bool Active { get; set; } = true;
        public Display? Original { get; set; }
        public Display? Expected { get; set; }
        public Display? LastApplied { get; set; }
    }

    internal Task RecoverAsync() => Enqueue(() =>
    {
        if (!File.Exists(RecoveryPath)) return;
        RecoveryState? state;
        try { state = JsonSerializer.Deserialize<RecoveryState>(File.ReadAllText(RecoveryPath), JsonOptions); }
        catch (Exception error)
        {
            _recoveryBlocked = true;
            _recoveryNotice = "L’état de récupération de l’écran est illisible. Il est conservé; les changements automatiques sont suspendus.";
            Log("DISPLAY_REFRESH_CRASH_RECOVERY", "Unreadable record retained; no display change: " + error.Message);
            return;
        }
        if (state is not { Version: 1, Active: true, Original: not null, Expected: not null } ||
            string.IsNullOrWhiteSpace(state.SessionId) || state.Original.Refresh.Hz <= 0 ||
            state.Original.Refresh.Hz > 1000 || string.IsNullOrWhiteSpace(state.Original.Id))
        {
            _recoveryBlocked = true;
            _recoveryNotice = "L’état de récupération de l’écran est invalide. Il est conservé sans modifier Windows.";
            Log("DISPLAY_REFRESH_CRASH_RECOVERY", "Invalid recovery record retained; no display change.");
            return;
        }
        _recovery = state;
        _recoveryBlocked = false;
        Log("DISPLAY_REFRESH_CRASH_RECOVERY", $"session={state.SessionId} saved={state.SavedUtc:O}");
        RestoreCore("interrupted_session", true);
    });

    internal void Configure(DisplayRefreshSettings settings)
    {
        lock (_gate)
        {
            var previous = _settings;
            _settings = settings.ValidatedCopy();
            var changedTarget = previous.Target != _settings.Target || previous.DisplayId != _settings.DisplayId;
            CancelRequest();
            if (_settings.Mode == DisplayRefreshMode.Disabled || changedTarget ||
                (_settings.Mode == DisplayRefreshMode.FullscreenOnly && !_fullscreen))
            {
                // A following BeginMedia must not cancel restoration of a
                // previous target/mode requested by this explicit setting change.
                Enqueue(() => RestoreCore("settings_changed", true));
                _displayId = null;
            }
            ScheduleCore();
        }
    }

    internal Task RetryRecoveryAsync() => Enqueue(() =>
    {
        lock (_gate)
        {
            if (_active)
            {
                _recoveryNotice = "Fermez le média avant de réessayer la récupération de l’écran.";
                return;
            }
        }
        RestoreCore("user_recovery_retry", true);
    });

    internal void BeginMedia(string media, IntPtr window, bool fullscreen)
    {
        lock (_gate)
        {
            if (_closing) return;
            CancelRequest();
            _media = media;
            _window = window;
            _fullscreen = fullscreen;
            _active = true;
            _fps = 0;
        }
    }

    internal void ReportCadence(string media, double fps, string source)
    {
        lock (_gate)
        {
            if (_closing || !_active || !string.Equals(_media, media, StringComparison.OrdinalIgnoreCase) ||
                !double.IsFinite(fps) || fps < 10 || fps > 240 || (_fps > 0 && Math.Abs(_fps - fps) < .005)) return;
            _fps = fps;
            Log("DISPLAY_REFRESH_DETECTED_FPS", $"session={_sessionId} fps={fps:0.######} source={source}");
            CancelRequest();
            ScheduleCore();
        }
    }

    internal void SetFullscreen(bool fullscreen, IntPtr window)
    {
        lock (_gate)
        {
            if (_closing) return;
            _window = window;
            _fullscreen = fullscreen;
            CancelRequest();
            if (_settings.Mode == DisplayRefreshMode.FullscreenOnly && !fullscreen)
            {
                var token = _request.Token;
                Enqueue(() => { if (!token.IsCancellationRequested) RestoreCore("fullscreen_exit", true); });
            }
            else ScheduleCore();
        }
    }

    internal void CadenceUnavailable(string media, string reason)
    {
        lock (_gate)
        {
            if (_closing || !_active || !string.Equals(_media, media, StringComparison.OrdinalIgnoreCase)) return;
            CancelRequest();
            _fps = 0;
            var token = _request.Token;
            Enqueue(() => { if (!token.IsCancellationRequested) RestoreCore("cadence_unavailable: " + reason, true); });
        }
    }

    internal void EndSession(string reason, bool abnormal = false)
    {
        lock (_gate)
        {
            CancelRequest();
            _active = false;
            _fps = 0;
            _media = null;
            var token = _request.Token;
            var restore = abnormal || _settings.RestoreAfterPlayback || _settings.Mode == DisplayRefreshMode.FullscreenOnly;
            Enqueue(() =>
            {
                if (token.IsCancellationRequested) return;
                if (restore) RestoreCore(reason, true);
                else if (_recovery is not null) ClearRecovery("restore_disabled_normal_end", restored: false);
                lock (_gate)
                {
                    _displayId = null;
                    _sessionId = Guid.NewGuid().ToString("N");
                }
            });
        }
    }

    internal Task ShutdownAsync()
    {
        lock (_gate)
        {
            if (_closing) return _tail;
            _closing = true;
            EndSession("application_close");
            return _tail;
        }
    }

    private void CancelRequest()
    {
        _request.Cancel();
        _request.Dispose();
        _request = new CancellationTokenSource();
    }

    private void ScheduleCore()
    {
        if (_closing || !_active || _fps <= 0 || _settings.Mode == DisplayRefreshMode.Disabled ||
            (_settings.Mode == DisplayRefreshMode.FullscreenOnly && !_fullscreen)) return;
        var settings = _settings.ValidatedCopy();
        var fps = _fps;
        var window = _window;
        var token = _request.Token;
        // The delay is outside the serial queue: exit-fullscreen/stop recovery
        // must never wait behind a 30-second delayed request.
        _ = DelayAndQueueAsync(settings, fps, window, token);
    }

    private async Task DelayAndQueueAsync(DisplayRefreshSettings settings, double fps, IntPtr window, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(settings.DelaySeconds), token).ConfigureAwait(false);
            await Enqueue(() =>
            {
                if (!token.IsCancellationRequested) ApplyCore(settings, fps, window, token);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private Task Enqueue(Action operation)
    {
        lock (_gate)
        {
            var previous = _tail;
            return _tail = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try { operation(); }
                catch (Exception error)
                {
                    Log("DISPLAY_REFRESH_CHANGE_FAILED", $"{error.GetType().Name}: {error.Message}; playback continues");
                }
            });
        }
    }

    private void ApplyCore(DisplayRefreshSettings settings, double fps, IntPtr window, CancellationToken token)
    {
        if (_recoveryBlocked)
        {
            Log("DISPLAY_REFRESH_CHANGE_FAILED", "Unresolved invalid recovery record; automatic changes suspended.");
            return;
        }
        var configuration = Read();
        Display? display;
        string? lockedId;
        lock (_gate) lockedId = _displayId;
        if (lockedId is not null)
            display = configuration.Displays.FirstOrDefault(d => d.Id.Equals(lockedId, StringComparison.OrdinalIgnoreCase));
        else
        {
            var playerName = settings.Target == DisplayRefreshTarget.PlayerScreen ? PlayerDisplayName(window) : null;
            display = configuration.Displays.FirstOrDefault(d => settings.Target switch
            {
                DisplayRefreshTarget.PrimaryScreen => d.Primary,
                DisplayRefreshTarget.SpecificScreen => d.Id.Equals(settings.DisplayId, StringComparison.OrdinalIgnoreCase),
                _ => playerName is not null && d.GdiName.Equals(playerName, StringComparison.OrdinalIgnoreCase)
            });
        }
        if (display is null)
        {
            Log("DISPLAY_REFRESH_CHANGE_FAILED", "Selected monitor unavailable; no other monitor substituted.");
            return;
        }
        Log("DISPLAY_REFRESH_TARGET_SELECTED", $"screen={display.Name} id={display.Id} current={display.Refresh}");
        if (_recovery is not null && (_recovery.Original?.Id != display.Id ||
                !display.SameMode(_recovery.Expected!) &&
                !(_recovery.LastApplied is { } last && display.SameMode(last))))
        {
            Log("DISPLAY_REFRESH_CHANGE_FAILED", "Unresolved recovery or externally changed screen; no new change.");
            return;
        }
        var target = SelectRate(fps, SupportedRates(display));
        if (target is null)
        {
            // A new media may be audio-only/unsupported at the previously
            // selected cadence: return to the original desktop rather than
            // keep an unrelated video's unsuitable rate.
            RestoreCore("no_supported_regular_rate", true);
            Log("DISPLAY_REFRESH_CHANGE_FAILED", $"No same-resolution compatible mode for fps={fps:0.######}.");
            return;
        }
        lock (_gate) _displayId ??= display.Id;
        if (display.Refresh.Same(target.Value))
        {
            Log("DISPLAY_REFRESH_ALREADY_OPTIMAL", $"screen={display.Name} rate={display.Refresh}");
            return;
        }
        if (token.IsCancellationRequested) return;
        var previousRecovery = _recovery;
        var signal = display.Signal;
        signal.VSync = target.Value;
        _recovery = new RecoveryState
        {
            SessionId = _sessionId, ProcessId = Environment.ProcessId, SavedUtc = DateTime.UtcNow,
            Original = previousRecovery?.Original ?? display,
            LastApplied = previousRecovery?.LastApplied,
            Expected = display with { Signal = signal }
        };
        try { SaveRecovery(); } // Mandatory, flushed before any native mode change.
        catch { _recovery = previousRecovery; throw; }
        if (token.IsCancellationRequested)
        {
            RestoreRecoveryRecord(previousRecovery);
            return;
        }
        Log("DISPLAY_REFRESH_CHANGE_REQUESTED", $"session={_sessionId} screen={display.Name} target={target}");
        try
        {
            var applied = Change(configuration, display, target.Value);
            _recovery.LastApplied = applied;
            _recovery.Expected = applied;
            SaveRecovery();
            Log("DISPLAY_REFRESH_CHANGE_COMPLETE", $"screen={display.Name} rate={applied.Refresh}");
        }
        catch (Exception error)
        {
            Log("DISPLAY_REFRESH_CHANGE_FAILED", error.Message);
            // A refused new cadence must leave the PREVIOUS CURRENT mode,
            // not bounce to the original desktop between successive episodes.
            // A failure may also occur after a successful native apply, so
            // first check the real mode, then roll back just this attempt.
            try
            {
                var now = Read();
                var actual = now.Displays.FirstOrDefault(d => d.Id.Equals(display.Id, StringComparison.OrdinalIgnoreCase));
                if (actual is null) throw new InvalidOperationException("Écran indisponible après l’échec.");
                if (!actual.SameMode(display))
                {
                    if (_recovery?.Expected is not { } expected || !actual.SameMode(expected))
                        throw new InvalidOperationException("État d’écran différent : aucune restauration aveugle.");
                    Log("DISPLAY_REFRESH_RESTORE_REQUESTED", "failed_attempt: " + display.Refresh);
                    var rolledBack = Change(now, actual, display.Refresh, display.Signal);
                    if (!rolledBack.SameMode(display)) throw new InvalidOperationException("Rollback non confirmé.");
                    Log("DISPLAY_REFRESH_RESTORE_COMPLETE", "failed_attempt: previous current mode restored");
                }
                RestoreRecoveryRecord(previousRecovery);
            }
            catch (Exception rollbackError)
            {
                _recoveryNotice = LocalizationService.Format("Le changement d’écran a échoué; récupération conservée : {0}", rollbackError.Message);
                Log("DISPLAY_REFRESH_RESTORE_FAILED", rollbackError.Message);
            }
        }
    }

    private void RestoreRecoveryRecord(RecoveryState? previous)
    {
        if (previous is null) ClearRecovery("no_effective_mode_change", restored: false);
        else { _recovery = previous; SaveRecovery(); }
    }

    private void RestoreCore(string reason, bool checkCurrent)
    {
        if (_recovery?.Original is not { } original) return;
        Log("DISPLAY_REFRESH_RESTORE_REQUESTED", $"session={_recovery.SessionId} reason={reason} target={original.Refresh}");
        try
        {
            var config = Read();
            var current = config.Displays.FirstOrDefault(d => d.Id.Equals(original.Id, StringComparison.OrdinalIgnoreCase));
            if (current is null) throw new InvalidOperationException("Écran absent; récupération conservée.");
            if (original.SameMode(current)) { ClearRecovery("original_already_active"); return; }
            if (checkCurrent && !(_recovery.Expected is { } expected && expected.SameMode(current)) &&
                !(_recovery.LastApplied is { } last && last.SameMode(current)))
            {
                _recoveryNotice = "La configuration de l’écran a changé depuis l’incident. Fuze la conserve et n’applique pas aveuglément l’ancien mode.";
                Log("DISPLAY_REFRESH_CRASH_RECOVERY", "Screen changed externally; saved state retained, no blind restoration.");
                return;
            }
            // Reconnect/hot-plug can change capabilities. Validate even the
            // saved original against today's same-resolution supported modes.
            if (!SupportedRates(current).Any(rate => rate.Same(original.Refresh)))
                throw new InvalidOperationException("Le mode précédent n’est plus proposé par l’écran.");
            var restored = Change(config, current, original.Refresh, original.Signal);
            if (!original.SameMode(restored)) throw new InvalidOperationException("La restauration n’a pas été confirmée.");
            ClearRecovery(reason);
        }
        catch (Exception error)
        {
            _recoveryNotice = LocalizationService.Format("La fréquence précédente n’a pas pu être restaurée : {0}", error.Message);
            Log("DISPLAY_REFRESH_RESTORE_FAILED", $"reason={reason} error={error.Message}; recovery retained");
        }
    }

    private void SaveRecovery()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RecoveryPath)!);
        var temporary = RecoveryPath + ".pending";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(_recovery, JsonOptions);
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                   4096, FileOptions.WriteThrough))
        { file.Write(bytes); file.Flush(true); }
        File.Move(temporary, RecoveryPath, true);
        Log("DISPLAY_REFRESH_RECOVERY_STATE_SAVED", $"session={_recovery!.SessionId}");
    }

    private void ClearRecovery(string reason, bool restored = true)
    {
        // Confirmed restoration or explicit normal-session restore opt-out.
        File.Delete(RecoveryPath);
        _recovery = null;
        _recoveryBlocked = false;
        _recoveryNotice = null;
        Log(restored ? "DISPLAY_REFRESH_RESTORE_COMPLETE" : "DISPLAY_REFRESH_RECOVERY_STATE_CLEARED", reason);
    }

    private static void Log(string name, string details) => UiPerformanceTrace.Event(name, details);
}
