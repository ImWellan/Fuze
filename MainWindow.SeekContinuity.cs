using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private const long SeekConfirmationTimeoutMs = 5_000;
    private const long SeekTargetToleranceMs = 750;

    private sealed record InFlightSeek(MpvMedia Media, long Target, long NativeSequence, long SentAt);
    private InFlightSeek? _inFlightSeek;
    private bool _seekCommitRequested;

    // The next input, local clocks and mobile state use the same target until
    // the decoder has caught up. The native clock still owns watch statistics.
    private long SeekAwarePlaybackPosition =>
        _pendingSeekTarget ?? _inFlightSeek?.Target ?? Math.Max(0, _mediaPlayer.Time);

    private void TrySendPendingSeek()
    {
        if (!_seekCommitRequested || _pendingSeekTarget is not long target || _inFlightSeek is not null)
            return;
        if (_isClosing || _currentIndex < 0 || _currentMedia is not { } media ||
            !MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation))
        {
            ClearSeekContinuity();
            return;
        }

        _pendingSeekTarget = null;
        _seekCommitRequested = false;
        // A rewind clamped to 0 (or a request at the current frame) may not
        // produce a native seek event. Do not hold up the next input.
        if (target == _mediaPlayer.Time)
            return;

        var request = new InFlightSeek(media, target, _mediaPlayer.NativeSeekSequence, Environment.TickCount64);
        _inFlightSeek = request;
        AttachVideoOutput();
        if (!_mediaPlayer.TrySeekTo(TimeSpan.FromMilliseconds(target)))
        {
            _inFlightSeek = null;
            ReportUnconfirmedSeek("command_rejected", request);
        }
    }

    private void AdvanceSeekConfirmation()
    {
        if (_inFlightSeek is not { } request)
            return;
        if (!ReferenceEquals(request.Media, _currentMedia) ||
            !MediaLocationsMatch(request.Media.Location, _mediaPlayer.LoadedLocation))
        {
            ClearSeekContinuity();
            return;
        }

        long nativeTime = _mediaPlayer.Time;
        bool atTarget = Math.Abs(nativeTime - request.Target) <= SeekTargetToleranceMs;
        var restart = _mediaPlayer.LatestSeekRestart;
        bool confirmed = restart is not null &&
            restart.Sequence > request.NativeSequence &&
            MediaLocationsMatch(request.Media.Location, restart.Location) &&
            (atTarget || restart.Position is long position &&
                Math.Abs(position - request.Target) <= SeekTargetToleranceMs);
        bool expired = Environment.TickCount64 - request.SentAt >= SeekConfirmationTimeoutMs;
        if (!confirmed && !expired)
            return;

        _inFlightSeek = null;
        if (_chapterSkipPreviousAction is { Returned: false, Credits: true } credits && ReferenceEquals(credits.Seek, request))
            TraceSkipperCredits("seek", confirmed || atTarget ? "target_reached" :
                _pendingSeekTarget is not null ? "superseded" : "confirmation_timeout",
                $"target_ms={request.Target} actual_ms={nativeTime}");
        if (!confirmed && !atTarget && _pendingSeekTarget is null)
            ReportUnconfirmedSeek("confirmation_timeout", request);
        TrySendPendingSeek();
    }

    private void ClearSeekContinuity()
    {
        _seekCommitTimer?.Stop();
        _pendingSeekTarget = null;
        _inFlightSeek = null;
        _seekCommitRequested = false;
    }

    private void ReportUnconfirmedSeek(string reason, InFlightSeek request)
    {
        if (_chapterSkipPreviousAction is { Returned: false } previous && ReferenceEquals(previous.Seek, request))
            _chapterSkipPreviousAction = null;
        PlayerDiagnosticLog.Enqueue(startup: false,
            $"PLAYER_SEEK_UNCONFIRMED reason={reason} target_ms={request.Target} actual_ms={_mediaPlayer.Time} " +
            $"elapsed_ms={Environment.TickCount64 - request.SentAt}");
        ShowToast(LocalizationService.Get("Le saut de lecture n’a pas pu être confirmé."));
    }
}
