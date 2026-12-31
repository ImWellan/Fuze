using System.IO;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

namespace FusePlayer;

public partial class MainWindow
{
    private PlaybackMediaContext? _currentPlaybackContext;

    private void TracePlayerMediaIdentity(string reason, string? nativePath)
    {
        var detail = $"reason={reason} native={nativePath ?? "?"} " +
            $"model={_currentMedia?.Location ?? "?"} context={_currentPlaybackContext?.FilePath ?? "?"} " +
            $"title={NowPlayingTitle.Text} pending_index={_enhancedPendingAutoAdvanceIndex} " +
            $"queued={_enhancedQueuedInMpvLocation ?? "?"} " +
            $"season={_currentPlaybackContext?.SeasonNumber} episode={_currentPlaybackContext?.EpisodeNumber}";
        UiPerformanceTrace.Event("MPV_PLAYER_IDENTITY", detail);
        // Keep the evidence even when optional performance tracing is disabled.
        PlayerDiagnosticLog.Enqueue(startup: false, "MPV_PLAYER_IDENTITY " + detail);
    }

    private void HandlePlayerFileLoaded(string? loadedLocation)
    {
        if (_isClosing || _currentMedia is null) return;
        if (!MediaLocationsMatch(loadedLocation, _mediaPlayer.LoadedLocation))
        {
            TracePlayerMediaIdentity("stale_file_loaded_ignored", loadedLocation);
            return;
        }

        TracePlayerMediaIdentity("file_loaded_received", loadedLocation);
        TryCompletePreparedAutoAdvance(loadedLocation);
        if (!MediaLocationsMatch(_currentMedia.Location, loadedLocation) ||
            !MediaLocationsMatch(_currentPlaybackContext?.FilePath, loadedLocation))
        {
            // An unrecognised native source must not silently retain a stale
            // episode title or apply another file's remembered preferences.
            TracePlayerMediaIdentity("file_loaded_identity_mismatch", loadedLocation);
            return;
        }
        EnsureSkipperPlayback(force: true);
        QueueAudioRecoveryCheck(force: true);
        BeginDisplayRefreshMedia(_currentMedia.Location);
        _displayRefreshTransitionPending = false;
        if (_mediaPlayer.VideoTrackCount == 0)
            StopDisplayRefreshSession("audio_only_media");
        TraceStartupPlayback("fichier chargé par mpv");
        if (_startupPlaybackGatePending)
        {
            _startupPlaybackGatePending = false;
            _resumePlaybackAfterSurfaceReveal = true;
        }

        // Audio-only files may not have a VIDEO_RECONFIG notification.
        var loadedMedia = _currentMedia;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(250);
            if (_isClosing || !ReferenceEquals(_currentMedia, loadedMedia) ||
                _videoSurfaceReady || _mediaPlayer.VideoTrackCount > 0)
                return;
            ScheduleVideoSurfaceReveal(force: true);
        }, DispatcherPriority.Background);
        TracePlayerMediaIdentity("file_loaded_identity_confirmed", loadedLocation);
    }

    private static string EpisodeDisplayFormat => LocalizationService.Get("Épisode {0}");

    private PlaybackMediaContext ResolvePlaylistPlaybackContext(PlaylistItem item,
        string launchPath = "direct")
    {
        var launch = $"{_playbackLaunchOrigin}/{launchPath}";
        UiPerformanceTrace.Event("PLAY_REQUEST", $"launch={launch} local_id={item.Location}");
        UiPerformanceTrace.Event("EPISODE_TITLE_RESOLVE_START",
            $"launch={launch} path={item.Location}");
        PlaybackMediaContext? context = null;
        var lookupSucceeded = true;
        var lookupPath = item.Location;
        if (!item.IsNetwork)
        {
            try
            {
                lookupPath = Path.GetFullPath(item.Location);
                _mediaRepository.LoadPlaybackContexts([lookupPath], EpisodeDisplayFormat)
                    .TryGetValue(lookupPath, out context);
            }
            catch (Exception error) when (error is SqliteException or IOException or
                UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                lookupSucceeded = false;
                // An unavailable catalogue is not proof that the title is
                // absent. Retain a previously validated context for this file.
                context = item.PlaybackContext;
                UiPerformanceTrace.Event("EPISODE_TITLE_RESOLVE_FAILED",
                    $"launch={launch} path={item.Location} error={error.Message}");
            }
        }

        // Do not retain an old catalogue title after a successful read confirms
        // that the association/title was removed. Other queue hints stay valid.
        var fallbackTitle = lookupSucceeded && item.PlaybackContext?.HasCatalogMovieTitle == true
            ? Path.GetFileNameWithoutExtension(lookupPath) : item.Title;
        if (context?.MovieMetadataPath is not null)
        {
            if (string.IsNullOrWhiteSpace(context.DisplayTitle))
                context = context with { DisplayTitle = fallbackTitle };
        }
        else if (context is null || !context.IsEpisode)
        {
            // Uncatalogued local files keep the old numerical fallback. The
            // filename may identify S/E, but can never supply an episode name.
            int? season = context?.SeasonNumber;
            int? episode = context?.EpisodeNumber;
            if (!item.IsNetwork && (context is null || context.TitleSource == "sql.no_metadata") &&
                TryGetKnownPlaybackMetadata(item.Location, out var metadata))
            {
                season ??= metadata?.SeasonNumber;
                episode ??= metadata?.EpisodeNumber;
                if (IsSeriesMedia(metadata, _selectedMediaLibrary) &&
                    TryGetSeriesSeasonEpisode(item.Location, out var parsedSeason, out var parsedEpisode))
                {
                    season ??= parsedSeason;
                    episode ??= parsedEpisode;
                }
            }
            context = new PlaybackMediaContext(context?.MediaId ?? string.Empty,
                context?.SeriesId, context?.SeriesTitle ?? string.Empty, season, episode,
                string.Empty, lookupSucceeded && episode is >= 0
                    ? EpisodeTitleResolver.Format(episode.Value, null, EpisodeDisplayFormat)
                    : fallbackTitle, lookupPath,
                context?.TitleSource ?? (lookupSucceeded ? "sql.no_episode_title" : "sql.read_failed"),
                lookupSucceeded);
        }
        if (!lookupSucceeded)
            context = context with { LocalLookupSucceeded = false };

        if (context.IsEpisode && TryGetKnownPlaybackMetadata(item.Location, out var cached))
        {
            var cachedTitle = EpisodeTitleResolver.ResolveName(cached, context.EpisodeNumber!.Value);
            if (!string.Equals(cachedTitle ?? string.Empty, context.EpisodeTitle, StringComparison.Ordinal))
                UiPerformanceTrace.Event("EPISODE_TITLE_CACHE_MISMATCH",
                    PlaybackContextLog(context, launch) + $" cached_title={cachedTitle}");
        }
        if (context.MovieMetadataPath is null)
            context = ApplyOrganizationPlaybackTitle(context);
        item.ApplyPlaybackContext(context);
        UiPerformanceTrace.Event("PLAYBACK_CONTEXT_CREATED", PlaybackContextLog(context, launch));
        if (context.IsEpisode)
        {
            UiPerformanceTrace.Event("EPISODE_LOCAL_ID", $"id={context.MediaId} path={context.FilePath}");
            UiPerformanceTrace.Event("SEASON_NUMBER", $"value={context.SeasonNumber}");
            UiPerformanceTrace.Event("EPISODE_NUMBER", $"value={context.EpisodeNumber}");
            UiPerformanceTrace.Event("EPISODE_TITLE_RESOLVED", PlaybackContextLog(context, launch));
            if (string.IsNullOrWhiteSpace(context.EpisodeTitle))
                UiPerformanceTrace.Event("PLAYER_EPISODE_TITLE_FALLBACK_USED",
                    PlaybackContextLog(context, launch) +
                    $" reason={(context.LocalLookupSucceeded ? "local_title_absent" : "catalogue_unavailable")}");
        }
        return context;
    }

    private static string PlaybackContextLog(PlaybackMediaContext context, string launch) =>
        $"media_id={context.MediaId} series_id={context.SeriesId} season={context.SeasonNumber} " +
        $"episode={context.EpisodeNumber} episode_title={context.EpisodeTitle} " +
        $"title={context.DisplayTitle} source={context.TitleSource} lookup_succeeded={context.LocalLookupSucceeded} " +
        $"launch={launch} path={context.FilePath}";

    private IReadOnlyDictionary<string, PlaybackMediaContext> LoadLocalEpisodePageContexts(
        IEnumerable<string> paths)
    {
        try { return _mediaRepository.LoadPlaybackContexts(paths, EpisodeDisplayFormat); }
        catch (Exception error) when (error is SqliteException or IOException or
            UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            UiPerformanceTrace.Event("EPISODE_TITLE_RESOLVE_FAILED",
                $"launch=episode_page error={error.Message}");
            return new Dictionary<string, PlaybackMediaContext>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void ApplyPlayerPlaybackContext(PlaylistItem item, string launch)
    {
        var context = item.PlaybackContext ?? ResolvePlaylistPlaybackContext(item, launch);
        // One synchronous UI turn publishes the complete identity and the final
        // text. No generic title is painted between the number and the name.
        _currentPlaybackContext = context;
        _playbackChapterSkipSeries = ResolvePlaybackChapterSkipSeries(context);
        _playbackChapterSkipMedia = _playbackChapterSkipSeries ??
            (!item.IsNetwork && MpvPlayer.TryGetLocalFilePath(context.FilePath, out var localPath)
                ? ChapterSkipFilmKey(localPath, context) : null);
        NowPlayingTitle.Text = context.DisplayTitle;
        NowPlayingDetail.Text = item.IsNetwork ? LocalizationService.Get("• FLUX RÉSEAU") : string.Empty;
        Title = $"Fuze — {context.DisplayTitle}";
        WindowTitleText.Text = Title;
        _pendingStartupTitle = context.DisplayTitle;
        if (context.IsEpisode)
        {
            UiPerformanceTrace.Event("PLAYER_EPISODE_TITLE_RECEIVED", PlaybackContextLog(context, launch));
            UiPerformanceTrace.Event("PLAYER_EPISODE_TITLE_RENDERED",
                PlaybackContextLog(context, launch) + " surface=now_playing");
        }
    }

    private void RefreshCurrentPlaybackContext(MediaRepositoryChange change)
    {
        if (_currentMedia is null || _currentIndex < 0 || _currentIndex >= Playlist.Count)
            return;
        var item = Playlist[_currentIndex];
        if (item.IsNetwork || _currentPlaybackContext is not { } context ||
            !MediaLocationsMatch(item.Location, _currentMedia.Location) ||
            !MediaLocationsMatch(item.Location, context.FilePath)) return;
        bool IsRelevantPath(string? path) => !string.IsNullOrWhiteSpace(path) &&
            (MediaLocationsMatch(item.Location, path) ||
             context.MovieMetadataPath is { } moviePath && MediaLocationsMatch(moviePath, path));
        if ((!string.IsNullOrWhiteSpace(change.FilePath) || change.Paths is { Count: > 0 }) &&
            !IsRelevantPath(change.FilePath) &&
            change.Paths?.Any(IsRelevantPath) != true) return;
        ResolvePlaylistPlaybackContext(item, "local_update");
        ApplyPlayerPlaybackContext(item, "local_update");
    }
}
