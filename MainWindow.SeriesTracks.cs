using System.IO;
using System.Windows;
using System.Windows.Controls;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record SeriesTrackIdentity(string Series, string Episode, string Label);
    private readonly Dictionary<string, SeriesTrackPreference> _seriesTrackPreferences = new(StringComparer.OrdinalIgnoreCase);
    private SeriesTrackIdentity? _seriesTrackIdentity;
    private SeriesTrackPreference _effectiveTrackChoice = new();
    private bool _scopedAudioApplied;
    private bool _scopedSubtitleApplied;
    private SeriesTrackPreferencesDialog? _seriesTracksDialog;

    private void RestoreSeriesTrackPreferences(PlayerSession session)
    {
        _seriesTrackPreferences.Clear();
        foreach (var (key, preference) in session.SeriesTrackPreferences ?? [])
        {
            if (string.IsNullOrWhiteSpace(key) || preference is null) continue;
            var audio = SeriesTrackLanguages.Normalize(preference.Audio);
            var subtitles = preference.Subtitles is SeriesTrackLanguages.Disabled or SeriesTrackLanguages.Forced
                ? preference.Subtitles : SeriesTrackLanguages.Normalize(preference.Subtitles);
            if (audio is not null || subtitles is not null)
                _seriesTrackPreferences[key] = new(audio, subtitles);
        }
    }

    private void ResetScopedTrackState()
    {
        _seriesTrackIdentity = null;
        _effectiveTrackChoice = new();
        _scopedAudioApplied = false;
        _scopedSubtitleApplied = false;
        var dialog = _seriesTracksDialog;
        _seriesTracksDialog = null;
        dialog?.Close();
    }

    private void PrepareScopedTrackPreferences(string location)
    {
        ResetScopedTrackState();
        if (!MpvPlayer.TryGetLocalFilePath(location, out var path)) return;
        var local = SeriesTrackLanguages.IdentifyLocalSeries(path);
        string? series = local;
        string? title = null;
        string? stableEpisode = null;
#if !FUZE_LITE_PLAYER
        if (_safeMode.IsSafeMode) return;
        if (_currentPlaybackContext is { } context && MediaLocationsMatch(context.FilePath, path))
        {
            series = _playbackChapterSkipSeries ?? local;
            title = context.SeriesTitle;
            if (!string.IsNullOrWhiteSpace(context.MediaId)) stableEpisode = "id:" + context.MediaId;
        }
#endif
        if (series is null) return;
        if (string.IsNullOrWhiteSpace(title))
        {
            var dir = series.StartsWith("folder:", StringComparison.Ordinal) ? series[7..].Split('\n', 2)[0] : "";
            title = dir.Length > 0 ? Path.GetFileName(dir) : Path.GetFileNameWithoutExtension(path);
        }
        _seriesTrackIdentity = new("series:" + series, "episode:" + (stableEpisode ?? "path:" + path), title);
        ReadEffectiveTrackChoice();
    }

    private void ReadEffectiveTrackChoice()
    {
        if (_seriesTrackIdentity is not { } identity)
        {
            _effectiveTrackChoice = new();
            return;
        }
        var episode = _seriesTrackPreferences.GetValueOrDefault(identity.Episode);
        var series = _seriesTrackPreferences.GetValueOrDefault(identity.Series);
        _effectiveTrackChoice = new(episode?.Audio ?? series?.Audio, episode?.Subtitles ?? series?.Subtitles);
    }

    private bool IsScopedTrackMediaLoaded() =>
        _currentMedia is { } media && MpvPlayer.TryGetLocalFilePath(media.Location, out var current) &&
        _mediaPlayer.LoadedLocation is { } loaded && MpvPlayer.TryGetLocalFilePath(loaded, out var actual) &&
        string.Equals(current, actual, StringComparison.OrdinalIgnoreCase);

    private void ApplyRememberedAndAutomaticTracks()
    {
        var remembered = TryApplyRememberedMediaTrackSelections();
        if (_effectiveTrackChoice is { Audio: null, Subtitles: null })
        {
            if (!remembered)
            {
                TryApplyPreferredAudioTrack();
                TryApplyPreferredSubtitleTrack();
            }
            return;
        }
        if (_effectiveTrackChoice.Audio is not null || !_rememberedMediaTracksAppliedForCurrentMedia ||
            _rememberedMediaPreferencesForCurrentMedia?.AudioTrackId is null)
            TryApplyPreferredAudioTrack();
        if (_effectiveTrackChoice.Subtitles is not null || !_rememberedMediaTracksAppliedForCurrentMedia ||
            _rememberedMediaPreferencesForCurrentMedia?.SubtitleTrackId is null)
            TryApplyPreferredSubtitleTrack();
    }

    // Return true when this choice has taken ownership; an unavailable language
    // returns false so the existing default/forced rules may take over.
    private bool TryApplyScopedTrackChoice(bool subtitle)
    {
        if ((subtitle ? _effectiveTrackChoice.Subtitles : _effectiveTrackChoice.Audio) is not { } choice)
            return false;
        if ((subtitle ? _scopedSubtitleApplied : _scopedAudioApplied) || !IsScopedTrackMediaLoaded())
            return true;
        if (_currentMedia is not { } media) return false;
        var tracks = media.Tracks;
        if (tracks.Length == 0) return true;
        if (SeriesTrackLanguages.Select(tracks, choice, subtitle, _preferSdhSubtitles) is not int target)
            return false;

        if (subtitle)
        {
            // "None" is explicit and suppresses the global forced-title rule.
            if (target < 0 && choice == SeriesTrackLanguages.Forced && !_playbackRestartedForCurrentMedia)
            {
                // Turn off a full track now, but retry when mpv finishes loading
                // forced sidecars or updates its initial inventory.
                if (_mediaPlayer.Spu >= 0) RequestSubtitleTrack(-1);
                return true;
            }
            _scopedSubtitleApplied = _mediaPlayer.Spu == target || RequestSubtitleTrack(target);
        }
        else
            _scopedAudioApplied = _mediaPlayer.AudioTrack == target || RequestAudioTrack(target);
        return true;
    }

    private bool PickAudioTrack(int id)
    {
        if (!RequestAudioTrack(id)) return false;
        _scopedAudioApplied = true;
        return true;
    }

    private bool PickSubtitleTrack(int id)
    {
        if (!RequestSubtitleTrack(id)) return false;
        _scopedSubtitleApplied = true;
        return true;
    }

    private void AppendSeriesTrackMenu(ContextMenu menu)
    {
        if (_seriesTrackIdentity is null || !IsScopedTrackMediaLoaded()) return;
        menu.Items.Add(CreateFuzeContextMenuSeparator());
        var item = new MenuItem { Header = SeriesTrackPreferencesDialog.Text("Title") };
        item.Click += (_, _) => OpenSeriesTrackPreferences();
        menu.Items.Add(item);
    }

    private void OpenSeriesTrackPreferences()
    {
        if (_seriesTrackIdentity is not { } identity || _currentMedia is not { } media ||
            !IsScopedTrackMediaLoaded()) return;
        if (_seriesTracksDialog is { IsVisible: true } existing)
        {
            existing.Activate();
            BringAuxiliaryDialogAboveVideo(existing);
            return;
        }

        var series = _seriesTrackPreferences.GetValueOrDefault(identity.Series) ?? new();
        var episode = _seriesTrackPreferences.GetValueOrDefault(identity.Episode) ?? new();
        var dialog = new SeriesTrackPreferencesDialog(identity.Label, media.Tracks, series, episode,
            (wholeSeries, preference) =>
            {
                if (_isClosing || !ReferenceEquals(media, _currentMedia) || !IsScopedTrackMediaLoaded()) return false;
                return SaveScopedTrackPreference(identity, wholeSeries, preference);
            })
        {
            Owner = DialogOwnerWindow
        };
        _seriesTracksDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(dialog, _seriesTracksDialog)) _seriesTracksDialog = null; };
        ShowAuxiliaryDialog(dialog);
    }

    private bool SaveScopedTrackPreference(SeriesTrackIdentity identity, bool wholeSeries, SeriesTrackPreference choice)
    {
        var before = _effectiveTrackChoice;
        var key = wholeSeries ? identity.Series : identity.Episode;
        if (choice.Audio is null && choice.Subtitles is null) _seriesTrackPreferences.Remove(key);
        else _seriesTrackPreferences[key] = choice;
        ReadEffectiveTrackChoice();

        // Editing an episode, or editing a series without an episode override,
        // applies immediately even when the same choice had been picked manually.
        if (!wholeSeries || _seriesTrackPreferences.GetValueOrDefault(identity.Episode)?.Audio is null)
        {
            _scopedAudioApplied = false;
            _preferredAudioAppliedForCurrentMedia = false;
            if (before.Audio != _effectiveTrackChoice.Audio && !HasScopedTrackMatch(subtitle: false) &&
                !_disableAudioByDefault && !_autoSelectPreferredAudio)
                SelectNativeSeriesDefault(subtitle: false);
            else TryApplyPreferredAudioTrack();
        }
        if (!wholeSeries || _seriesTrackPreferences.GetValueOrDefault(identity.Episode)?.Subtitles is null)
        {
            _scopedSubtitleApplied = false;
            _preferredSubtitleAppliedForCurrentMedia = false;
            if (before.Subtitles != _effectiveTrackChoice.Subtitles && !HasScopedTrackMatch(subtitle: true))
                SelectNativeSeriesDefault(subtitle: true);
            TryApplyPreferredSubtitleTrack();
        }
#if FUZE_LITE_PLAYER
        PersistSession();
#else
        PersistSession(saveAsynchronously: true);
#endif
        return true;
    }

    private bool HasScopedTrackMatch(bool subtitle) =>
        _currentMedia is { } media &&
        (subtitle ? _effectiveTrackChoice.Subtitles : _effectiveTrackChoice.Audio) is { } choice &&
        SeriesTrackLanguages.Select(media.Tracks, choice, subtitle, _preferSdhSubtitles) is not null;

    private void SelectNativeSeriesDefault(bool subtitle)
    {
        if (_currentMedia is not { } media) return;
        var tracks = media.Tracks.Where(track => track.TrackType == (subtitle ? MpvTrackType.Text : MpvTrackType.Audio));
        int? initial = tracks.Where(track => track.IsDefault).Select(track => (int?)track.Id).FirstOrDefault();
        if (subtitle) RequestSubtitleTrack(initial ?? -1);
        else if ((initial ?? tracks.Select(track => (int?)track.Id).FirstOrDefault()) is int audio) RequestAudioTrack(audio);
    }

    private void RemapScopedTrackPreferences(Func<string, string> map)
    {
        var changes = _seriesTrackPreferences.Select(item => (item.Key, NewKey: MapKey(item.Key), item.Value))
            .Where(item => !string.Equals(item.Key, item.NewKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var entry in changes) _seriesTrackPreferences.Remove(entry.Key);
        foreach (var entry in changes) _seriesTrackPreferences.TryAdd(entry.NewKey, entry.Value);
        if (_seriesTrackIdentity is { } identity)
        {
            var remapped = identity with { Series = MapKey(identity.Series), Episode = MapKey(identity.Episode) };
            if (remapped != identity)
            {
                _seriesTrackIdentity = remapped;
                _seriesTracksDialog?.Close();
                ReadEffectiveTrackChoice();
            }
        }

        string MapKey(string key)
        {
            const string episodePrefix = "episode:path:";
            const string folderPrefix = "series:folder:";
            if (key.StartsWith(episodePrefix, StringComparison.OrdinalIgnoreCase))
                return episodePrefix + map(key[episodePrefix.Length..]);
            if (key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = key[folderPrefix.Length..].Split('\n', 2);
                return folderPrefix + map(rest[0]) + (rest.Length == 2 ? "\n" + rest[1] : "");
            }
            return key;
        }
    }
}
