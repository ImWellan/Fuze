using System.IO;
using System.Text;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record AudioAlignmentPreview(MpvMedia Media, long OriginalDelay);
    private bool _audioAutoAlignmentEnabled;
    private CancellationTokenSource? _audioAlignmentCancellation;
    private AudioAlignmentPreview? _audioAlignmentPreview;

    private void StartAudioAlignment(TrackSyncDialog dialog)
    {
        if (_audioAlignmentCancellation is { } running)
        {
            running.Cancel();
            return;
        }
        if (_subtitleAlignmentCancellation is not null || _subtitleAlignmentPreview is not null)
        {
            dialog.SetAudioAlignmentState(false, false, LocalizationService.GetKey("Playback.AudioAlignment.FinishSubtitles"));
            return;
        }
        if (!_audioAutoAlignmentEnabled || _audioAlignmentPreview is not null ||
            _currentMedia is not { } media || !TryGetTrackAlignmentSource(media, out var input, out var audioId, out var subtitleId))
        {
            dialog.SetAudioAlignmentState(false, false, LocalizationService.GetKey("Playback.AudioAlignment.Unsupported"));
            return;
        }
        _ = AnalyzeAudioAlignmentAsync(dialog, media, input, audioId, subtitleId);
    }

    private async Task AnalyzeAudioAlignmentAsync(TrackSyncDialog dialog, MpvMedia media, SubtitleAlignmentInput input,
        int audioId, int subtitleId)
    {
        using var cancellation = new CancellationTokenSource();
        _audioAlignmentCancellation = cancellation;
        var originalDelay = _audioSyncMilliseconds;
        var referenceDelay = _subtitleSyncMilliseconds;
        var currentRelativeOffset = referenceDelay - originalDelay;
        dialog.SetAudioAlignmentState(true, false, LocalizationService.GetKey("Playback.AudioAlignment.Analyzing"));
        var message = LocalizationService.GetKey("Playback.AudioAlignment.NoMatch");
        try
        {
            var estimate = await _backgroundTaskScheduler.ScheduleAsync("player.audio-alignment", BackgroundWorkPriority.PlaybackCritical,
                BackgroundResource.Cpu, token => SubtitleAutoAlignment.EstimateAudioAsync(input, currentRelativeOffset, token),
                cancellationToken: cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (estimate is null || !StillCurrent()) return;
            if (Math.Abs(estimate.Drift) * input.Duration > 480)
            {
                message = LocalizationService.GetKey("Playback.AudioAlignment.Drift");
                return;
            }
            if (estimate.AlreadyAligned)
            {
                message = LocalizationService.GetKey("Playback.AudioAlignment.Already");
                return;
            }

            // The model maps subtitle timestamps onto raw audio timestamps. Correcting audio uses the inverse sign.
            var midpointOffset = estimate.OffsetMilliseconds + estimate.Drift * input.Duration / 2;
            var desired = (long)Math.Round(referenceDelay - midpointOffset);
            if (Math.Abs(desired) > 30_000)
            {
                message = LocalizationService.GetKey("Playback.AudioAlignment.OutOfRange");
                return;
            }
            if (!_mediaPlayer.SetTrackSynchronization(_videoSyncMilliseconds, desired, _subtitleSyncMilliseconds))
            {
                _mediaPlayer.SetTrackSynchronization(_videoSyncMilliseconds, originalDelay, _subtitleSyncMilliseconds);
                message = LocalizationService.GetKey("Playback.AudioAlignment.Failed");
                return;
            }
            _audioAlignmentPreview = new(media, originalDelay);
            _audioSyncMilliseconds = desired;
            dialog.SetSynchronization(new(_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds));
            message = LocalizationService.FormatKey("Playback.AudioAlignment.Preview", desired);
        }
        catch (OperationCanceledException) { message = LocalizationService.GetKey("Playback.AudioAlignment.Cancelled"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException
            or System.ComponentModel.Win32Exception or DllNotFoundException or BadImageFormatException
            or TypeInitializationException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            UiPerformanceTrace.Event("AUDIO_AUTO_ALIGN_FAILED", $"kind={error.GetType().Name}");
            message = error is FileNotFoundException { Message: "FFmpeg" }
                ? LocalizationService.GetKey("Playback.SubtitleAlignment.FfmpegMissing")
                : LocalizationService.GetKey("Playback.AudioAlignment.Failed");
        }
        finally
        {
            if (ReferenceEquals(_audioAlignmentCancellation, cancellation))
                _audioAlignmentCancellation = null;
            if (dialog.IsVisible && ReferenceEquals(_trackSyncDialog, dialog))
                dialog.SetAudioAlignmentState(false, _audioAlignmentPreview is not null, message);
        }

        bool StillCurrent() => !_isClosing && _audioAutoAlignmentEnabled &&
            dialog.IsVisible && ReferenceEquals(_trackSyncDialog, dialog) && ReferenceEquals(_currentMedia, media) &&
            MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation) &&
            _audioSyncMilliseconds == originalDelay && _subtitleSyncMilliseconds == referenceDelay &&
            _subtitleAlignmentPreview is null && _subtitleAlignmentCancellation is null &&
            _mediaPlayer.SelectedTrackSource(subtitle: false).Id == audioId &&
            _mediaPlayer.SelectedTrackSource(subtitle: true).Id == subtitleId;
    }

    private void KeepAudioAlignment(TrackSyncDialog dialog)
    {
        if (_audioAlignmentPreview is not { } preview || !ReferenceEquals(preview.Media, _currentMedia))
            return;
        _audioAlignmentPreview = null;
        SaveCurrentMediaPlaybackPreferences();
        dialog.SetAudioAlignmentState(false, false, LocalizationService.GetKey("Playback.AudioAlignment.Kept"));
    }

    private void RestoreAudioAlignment(TrackSyncDialog dialog)
    {
        ClearAudioAlignment(restore: true);
        dialog.SetAudioAlignmentState(false, false, LocalizationService.GetKey("Playback.AudioAlignment.Restored"));
    }

    private void ClearAudioAlignment(bool restore)
    {
        _audioAlignmentCancellation?.Cancel();
        if (_audioAlignmentPreview is not { } preview) return;
        _audioAlignmentPreview = null;
        if (restore && ReferenceEquals(preview.Media, _currentMedia) &&
            MediaLocationsMatch(preview.Media.Location, _mediaPlayer.LoadedLocation))
        {
            _audioSyncMilliseconds = preview.OriginalDelay;
            _mediaPlayer.SetTrackSynchronization(_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds);
        }
        if (_trackSyncDialog is { IsVisible: true } dialog)
        {
            dialog.SetSynchronization(new(_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds));
            dialog.SetAudioAlignmentState(false, false, LocalizationService.GetKey("Playback.AudioAlignment.Ready"));
        }
    }
}
