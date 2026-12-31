using System.IO;
using System.Windows;
using System.Windows.Controls;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record OnlineTrial(int FileId, int TrackId, int PreviousTrack, string Language);
    private sealed class OnlineMediaSubtitles(MpvMedia media, string source)
    {
        internal MpvMedia Media { get; } = media;
        internal string Source { get; } = source;
        internal Dictionary<int, string> Files { get; } = [];
        internal OnlineTrial? Trial { get; set; }
        internal string? KeptPath { get; set; }
    }

    private OnlineSubtitleDialog? _onlineSubtitleDialog;
    private OnlineMediaSubtitles? _onlineSubtitles;
    private SubtitleProviderSession? _onlineSubtitleAccount;

    private bool CanSearchOnlineSubtitles() =>
#if !FUZE_LITE_PLAYER
        !_safeMode.IsSafeMode &&
#endif
        !_isClosing && _currentMedia is { } media && OnlineMediaIsLoaded(media) &&
        MpvPlayer.TryGetLocalFilePath(media.Location, out _) && _mediaPlayer.VideoTrackCount > 0;

    private bool OnlineMediaIsLoaded(MpvMedia media) =>
        ReferenceEquals(_currentMedia, media) &&
        string.Equals(media.Location, _mediaPlayer.LoadedLocation, StringComparison.OrdinalIgnoreCase);

    private MenuItem CreateOnlineSubtitlesMenuItem()
    {
        var item = new MenuItem { Header = OnlineSubtitleDialog.Text("Title"), IsEnabled = CanSearchOnlineSubtitles() };
        item.Click += OpenOnlineSubtitles_OnClick;
        return item;
    }

    private MenuItem CreateKeptSubtitlesMenuItem()
    {
        var menu = new MenuItem { Header = OnlineSubtitleDialog.Text("Kept") };
        menu.Items.Add(new MenuItem { IsEnabled = false });
        menu.SubmenuOpened += (_, _) =>
        {
            menu.Items.Clear();
            if (_currentMedia is { } media && OnlineMediaIsLoaded(media) &&
                MpvPlayer.TryGetLocalFilePath(media.Location, out var video))
            {
                var directory = Path.GetDirectoryName(video);
                var stem = Path.GetFileNameWithoutExtension(video);
                if (!string.IsNullOrEmpty(directory))
                try
                {
                    foreach (var path in Directory.EnumerateFiles(directory, stem + ".opensubtitles*.srt")
                        .Take(100).Order(StringComparer.CurrentCultureIgnoreCase))
                    {
                        var item = new MenuItem { Header = Path.GetFileName(path) };
                        item.Click += (_, _) =>
                        {
                            if (!OnlineMediaIsLoaded(media)) return;
                            var track = _mediaPlayer.GetExternalSubtitleId(path);
                            if (track < 0 && _mediaPlayer.AddSubtitle(path, select: true))
                                track = _mediaPlayer.GetExternalSubtitleId(path);
                            if (track >= 0) PickSubtitleTrack(track);
                            else ShowToast(OnlineSubtitleDialog.Text("LoadFailed"));
                        };
                        menu.Items.Add(item);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = OnlineSubtitleDialog.Text("NoneKept"), IsEnabled = false });
        };
        return menu;
    }

    private void OpenOnlineSubtitles_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!CanSearchOnlineSubtitles() || _currentMedia is not { } media ||
            !MpvPlayer.TryGetLocalFilePath(media.Location, out var path)) return;
        if (_onlineSubtitleDialog is { IsVisible: true } open)
        {
            open.Activate();
            BringAuxiliaryDialogAboveVideo(open);
            return;
        }

        if (_onlineSubtitles is not { } state || !ReferenceEquals(state.Media, media))
        {
            ClearOnlineSubtitleMedia();
            state = _onlineSubtitles = new(media, path);
        }
        var lookup = SubtitleLookup.FromFile(path);
#if FUZE_LITE_PLAYER
        var profile = SessionStore.ProfileDirectory;
#else
        var profile = StorageRootService.Root;
        if (_currentPlaybackContext is { } context && MediaLocationsMatch(context.FilePath, path))
        {
            if (context.IsEpisode && context.SeasonNumber is int season && context.EpisodeNumber is int episode)
                lookup = new(string.IsNullOrWhiteSpace(context.SeriesTitle) ? lookup.Title : context.SeriesTitle,
                    Season: season, Episode: episode, TmdbId: context.SeriesId);
            else if (context.HasCatalogMovieTitle)
            {
                TryGetKnownPlaybackMetadata(context.MovieMetadataPath ?? path, out var metadata);
                lookup = new(context.DisplayTitle,
                    int.TryParse(metadata?.ReleaseYear, out var year) ? year : lookup.Year, TmdbId: metadata?.TmdbId);
            }
        }
#endif
        var dialog = new OnlineSubtitleDialog(lookup, path, profile,
            () => IsOnlineSubtitleMediaCurrent(state), () => _onlineSubtitleAccount, session => _onlineSubtitleAccount = session,
            id => state.Files.TryGetValue(id, out var file) && File.Exists(file),
            (result, data, ct) => PreviewOnlineSubtitleAsync(state, result, data, ct),
            () => RevertOnlineSubtitle(state), () => KeepOnlineSubtitle(state),
            () => state.Trial is not null && IsOnlineSubtitleMediaCurrent(state))
        {
            Owner = DialogOwnerWindow
        };
        _onlineSubtitleDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(dialog, _onlineSubtitleDialog)) _onlineSubtitleDialog = null; };
        ShowAuxiliaryDialog(dialog);
    }

    private bool IsOnlineSubtitleMediaCurrent(OnlineMediaSubtitles state) =>
        !_isClosing && ReferenceEquals(state, _onlineSubtitles) && OnlineMediaIsLoaded(state.Media);

    private async Task<bool> PreviewOnlineSubtitleAsync(OnlineMediaSubtitles state, OnlineSubtitle result,
        byte[]? data, CancellationToken ct)
    {
        string? temp = null;
        try
        {
            if (data is not null)
            {
                temp = Path.Combine(Path.GetTempPath(), $"Fuze-OpenSubtitle-{Guid.NewGuid():N}.srt");
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                    await stream.WriteAsync(data.AsMemory(), ct);
                if (!IsOnlineSubtitleMediaCurrent(state) || ct.IsCancellationRequested) return false;
                if (state.Files.Remove(result.Id, out var old)) DeleteOnlineSubtitleFile(old);
                state.Files[result.Id] = temp;
                temp = null;
            }
            if (!IsOnlineSubtitleMediaCurrent(state) || ct.IsCancellationRequested ||
                !state.Files.TryGetValue(result.Id, out var path) || !File.Exists(path)) return false;

            ClearSubtitleAlignment(restoreTrack: true);
            var active = _mediaPlayer.Spu;
            var previous = state.Trial is { } trial && active == trial.TrackId ? trial.PreviousTrack : active;
            var existing = _mediaPlayer.GetExternalSubtitleId(path);
            if (existing < 0 && !_mediaPlayer.AddSubtitle(path, select: true)) return false;
            var trackId = existing >= 0 ? existing : _mediaPlayer.GetExternalSubtitleId(path);
            if (trackId < 0 || !_mediaPlayer.SetSpu(trackId))
            {
                _mediaPlayer.SetSpu(active);
                if (existing < 0) _mediaPlayer.RemoveExternalSubtitle(trackId);
                return false;
            }
            if (state.Trial is { } last && last.TrackId != trackId)
                _mediaPlayer.RemoveExternalSubtitle(last.TrackId);
            if (state.Trial?.FileId != result.Id) state.KeptPath = null;
            state.Trial = new(result.Id, trackId, previous, result.Language);
            // Don't persist a temporary native track index as a per-media preference.
            _requestedSubtitleTrackId = null;
            _preferredSubtitleAppliedForCurrentMedia = true;
            _scopedSubtitleApplied = true;
            UpdateTrackIndicators();
            return true;
        }
        finally { if (temp is not null) DeleteOnlineSubtitleFile(temp); }
    }

    private int? OnlineSubtitleTrackForPersistence() =>
        _onlineSubtitles is { Trial: { } trial } state && OnlineMediaIsLoaded(state.Media) &&
        _mediaPlayer.Spu == trial.TrackId ? trial.PreviousTrack : null;

    private bool RevertOnlineSubtitle(OnlineMediaSubtitles state)
    {
        if (!IsOnlineSubtitleMediaCurrent(state) || state.Trial is not { } trial) return false;
        ClearSubtitleAlignment(restoreTrack: true);
        if (_mediaPlayer.Spu == trial.TrackId && !_mediaPlayer.SetSpu(trial.PreviousTrack)) return false;
        _mediaPlayer.RemoveExternalSubtitle(trial.TrackId);
        state.Trial = null;
        state.KeptPath = null;
        _requestedSubtitleTrackId = null;
        UpdateTrackIndicators();
        return true;
    }

    private string? KeepOnlineSubtitle(OnlineMediaSubtitles state)
    {
        if (!IsOnlineSubtitleMediaCurrent(state) || state.Trial is not { } trial ||
            !state.Files.TryGetValue(trial.FileId, out var preview) || !File.Exists(state.Source)) return null;
        if (state.KeptPath is { } kept && File.Exists(kept)) return Path.GetFileName(kept);
        var directory = Path.GetDirectoryName(state.Source);
        if (string.IsNullOrEmpty(directory)) return null;
        var stem = Path.GetFileNameWithoutExtension(state.Source);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var suffix = attempt == 0 ? $".opensubtitles.{trial.Language}" : $".opensubtitles-{attempt + 1}.{trial.Language}";
            var destination = Path.Combine(directory, stem + suffix + ".srt");
            if (File.Exists(destination)) continue;
            try
            {
                File.Copy(preview, destination, overwrite: false);
                state.KeptPath = destination;
                return Path.GetFileName(destination);
            }
            catch (IOException) when (File.Exists(destination)) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
        return null;
    }

    private void ClearOnlineSubtitleMedia()
    {
        var dialog = _onlineSubtitleDialog;
        _onlineSubtitleDialog = null;
        dialog?.Close();
        var state = _onlineSubtitles;
        _onlineSubtitles = null;
        if (state is null) return;
        if (state.Trial is { } trial && OnlineMediaIsLoaded(state.Media))
        {
            if (_mediaPlayer.Spu == trial.TrackId) _mediaPlayer.SetSpu(trial.PreviousTrack);
            _mediaPlayer.RemoveExternalSubtitle(trial.TrackId);
        }
        foreach (var path in state.Files.Values) DeleteOnlineSubtitleFile(path);
    }

    private static void DeleteOnlineSubtitleFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
