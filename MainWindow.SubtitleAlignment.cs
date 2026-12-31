using System.IO;
using System.Text;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record SubtitleAlignmentPreview(MpvMedia Media, string Path, int Track, int OriginalTrack, long OriginalDelay);
    private bool _subtitleAutoAlignmentEnabled;
    private CancellationTokenSource? _subtitleAlignmentCancellation;
    private SubtitleAlignmentPreview? _subtitleAlignmentPreview;

    private void ConfigureAutomaticTrackAlignment(TrackSyncDialog dialog)
    {
        if (_subtitleAutoAlignmentEnabled)
            dialog.ConfigureSubtitleAlignment(StartSubtitleAlignment, RestoreSubtitleAlignment, SaveSubtitleAlignmentCopy,
                _subtitleAlignmentPreview is not null);
        if (_audioAutoAlignmentEnabled)
            dialog.ConfigureAudioAlignment(StartAudioAlignment, KeepAudioAlignment, RestoreAudioAlignment);
    }

    private void StartSubtitleAlignment(TrackSyncDialog dialog)
    {
        if (_subtitleAlignmentCancellation is { } running)
        {
            running.Cancel();
            return;
        }
        if (_audioAlignmentCancellation is not null || _audioAlignmentPreview is not null)
        {
            dialog.SetSubtitleAlignmentState(false, false, LocalizationService.GetKey("Playback.AudioAlignment.FinishFirst"));
            return;
        }
        if (!_subtitleAutoAlignmentEnabled || _subtitleAlignmentPreview is not null || _currentMedia is not { } media ||
            !TryGetTrackAlignmentSource(media, out var input, out var audioId, out var subtitleId))
        {
            dialog.SetSubtitleAlignmentState(false, false, LocalizationService.GetKey("Playback.SubtitleAlignment.Unsupported"));
            return;
        }
        _ = AnalyzeSubtitleAsync(dialog, media, input, audioId, subtitleId);
    }

    private bool TryGetTrackAlignmentSource(MpvMedia media, out SubtitleAlignmentInput input, out int audioId, out int subtitleId)
    {
        input = null!;
        audioId = subtitleId = -1;
        if (_safeMode.IsSafeMode || GetPlayingFileLocation() is not { } path ||
            !MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation))
            return false;
        var audio = _mediaPlayer.SelectedTrackSource(subtitle: false);
        var subtitle = _mediaPlayer.SelectedTrackSource(subtitle: true);
        string? external = null;
        if (subtitle.External && !string.IsNullOrWhiteSpace(subtitle.Path) &&
            MpvPlayer.TryGetLocalFilePath(subtitle.Path, out var subtitlePath) &&
            string.Equals(Path.GetExtension(subtitlePath), ".srt", StringComparison.OrdinalIgnoreCase))
            external = subtitlePath;
        if (audio is not { Id: >= 0, Stream: >= 0, External: false } || subtitle.Id < 0 ||
            (subtitle.External ? external is null : subtitle.Stream < 0 || subtitle.Codec is not ("subrip" or "srt")))
            return false;
        input = new(path, audio.Stream, subtitle.Stream, external, _mediaPlayer.Length);
        audioId = audio.Id;
        subtitleId = subtitle.Id;
        return true;
    }

    private async Task AnalyzeSubtitleAsync(TrackSyncDialog dialog, MpvMedia media, SubtitleAlignmentInput input,
        int audioId, int subtitleId)
    {
        using var cancellation = new CancellationTokenSource();
        _subtitleAlignmentCancellation = cancellation;
        dialog.SetSubtitleAlignmentState(true, false, LocalizationService.GetKey("Playback.SubtitleAlignment.Analyzing"));
        string message = LocalizationService.GetKey("Playback.SubtitleAlignment.NoMatch");
        string? temporary = null;
        try
        {
            var result = await _backgroundTaskScheduler.ScheduleAsync("player.subtitle-alignment", BackgroundWorkPriority.PlaybackCritical,
                BackgroundResource.Cpu, token => SubtitleAutoAlignment.AnalyzeAsync(input, token), cancellationToken: cancellation.Token);
            if (result is null || !CanApply()) return;
            temporary = Path.Combine(Path.GetTempPath(), $"Fuze-SubtitleSync-{Guid.NewGuid():N}.srt");
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            await using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                await writer.WriteAsync(result.Text.AsMemory(), cancellation.Token);
            if (!CanApply()) return;

            var previousDelay = _subtitleSyncMilliseconds;
            bool added = _mediaPlayer.AddSubtitle(temporary, select: true);
            int track = added ? _mediaPlayer.GetExternalSubtitleId(temporary) : -1;
            if (track < 0 || !_mediaPlayer.SetSpu(track) ||
                !_mediaPlayer.SetTrackSynchronization(_videoSyncMilliseconds, _audioSyncMilliseconds, _audioSyncMilliseconds))
            {
                _mediaPlayer.SetSpu(subtitleId);
                _mediaPlayer.RemoveExternalSubtitle(track);
                _mediaPlayer.SetTrackSynchronization(_videoSyncMilliseconds, _audioSyncMilliseconds, previousDelay);
                message = LocalizationService.GetKey("Playback.SubtitleAlignment.Failed");
                return;
            }

            _subtitleAlignmentPreview = new(media, temporary, track, subtitleId, previousDelay);
            temporary = null; // The player now owns the temporary file.
            _subtitleSyncMilliseconds = _audioSyncMilliseconds;
            dialog.SetSynchronization(new(_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds));
            message = LocalizationService.GetKey("Playback.SubtitleAlignment.Preview");
        }
        catch (OperationCanceledException) { message = LocalizationService.GetKey("Playback.SubtitleAlignment.Cancelled"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException
            or System.ComponentModel.Win32Exception or DllNotFoundException or BadImageFormatException
            or TypeInitializationException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            UiPerformanceTrace.Event("SUBTITLE_AUTO_ALIGN_FAILED", $"kind={error.GetType().Name}");
            message = error is FileNotFoundException { Message: "FFmpeg" }
                ? LocalizationService.GetKey("Playback.SubtitleAlignment.FfmpegMissing")
                : LocalizationService.GetKey("Playback.SubtitleAlignment.Failed");
        }
        finally
        {
            if (temporary is not null) DeleteSubtitlePreviewFile(temporary);
            if (ReferenceEquals(_subtitleAlignmentCancellation, cancellation))
                _subtitleAlignmentCancellation = null;
            if (dialog.IsVisible && ReferenceEquals(_trackSyncDialog, dialog))
                dialog.SetSubtitleAlignmentState(false, _subtitleAlignmentPreview is not null, message);
        }

        bool CanApply() => !cancellation.IsCancellationRequested && !_isClosing && _subtitleAutoAlignmentEnabled &&
            dialog.IsVisible && ReferenceEquals(_trackSyncDialog, dialog) && ReferenceEquals(_currentMedia, media) &&
            MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation) &&
            _mediaPlayer.SelectedTrackSource(subtitle: false).Id == audioId &&
            _mediaPlayer.SelectedTrackSource(subtitle: true).Id == subtitleId;
    }

    private void RestoreSubtitleAlignment(TrackSyncDialog dialog)
    {
        ClearSubtitleAlignment(restoreTrack: true);
        dialog.SetSynchronization(new(_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds));
        dialog.SetSubtitleAlignmentState(false, false, LocalizationService.GetKey("Playback.SubtitleAlignment.Restored"));
    }

    private void SaveSubtitleAlignmentCopy(TrackSyncDialog dialog)
    {
        if (_subtitleAlignmentPreview is not { } preview || GetPlayingFileLocation() is not { } source)
            return;
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationService.GetKey("Playback.SubtitleAlignment.SaveCopy"),
            DefaultExt = ".srt",
            Filter = "SubRip (*.srt)|*.srt",
            FileName = Path.GetFileNameWithoutExtension(source) + ".aligned.srt",
            OverwritePrompt = false
        };
        if (picker.ShowDialog(dialog) != true || !ReferenceEquals(_subtitleAlignmentPreview, preview))
            return;
        try
        {
            File.Copy(preview.Path, picker.FileName, overwrite: false);
            dialog.SetSubtitleAlignmentState(false, true, LocalizationService.GetKey("Playback.SubtitleAlignment.CopySaved"));
        }
        catch (IOException)
        {
            dialog.SetSubtitleAlignmentState(false, true, LocalizationService.GetKey("Playback.SubtitleAlignment.CopyFailed"));
        }
        catch (UnauthorizedAccessException)
        {
            dialog.SetSubtitleAlignmentState(false, true, LocalizationService.GetKey("Playback.SubtitleAlignment.CopyFailed"));
        }
    }

    private void ClearSubtitleAlignment(bool restoreTrack)
    {
        _subtitleAlignmentCancellation?.Cancel();
        if (_subtitleAlignmentPreview is not { } preview) return;
        _subtitleAlignmentPreview = null;
        if (ReferenceEquals(_currentMedia, preview.Media) &&
            MediaLocationsMatch(preview.Media.Location, _mediaPlayer.LoadedLocation))
        {
            if (restoreTrack && _mediaPlayer.SelectedTrackSource(subtitle: true).Id == preview.Track)
                _mediaPlayer.SetSpu(preview.OriginalTrack);
            _mediaPlayer.RemoveExternalSubtitle(preview.Track);
            if (restoreTrack)
            {
                _subtitleSyncMilliseconds = preview.OriginalDelay;
                _mediaPlayer.SetTrackSynchronization(_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds);
            }
        }
        DeleteSubtitlePreviewFile(preview.Path);
        if (_trackSyncDialog?.IsVisible == true)
            _trackSyncDialog.SetSubtitleAlignmentState(false, false, LocalizationService.GetKey("Playback.SubtitleAlignment.Ready"));
    }

    private static void DeleteSubtitlePreviewFile(string temporary)
    {
        try { File.Delete(temporary); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
