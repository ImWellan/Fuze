using System.IO;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record MobilePlaybackSnapshot(string PlaybackId, string Path, string? Previous, string? Next, MobileLibrary[] Libraries, bool IsEpisode,
        string? OriginLibraryId, string[] PreviousTargets, string[] NextTargets, string Accent, MobileSagaNavigation? Saga);
    internal sealed record MobilePlayerState(bool Available)
    {
        public LocalAccounts.MobilePlaybackLocation? Location { get; init; }
        public string? PowerInstance { get; init; }
        public object? Relay { get; init; }
        public string? PlaybackId { get; init; }
        public string? Title { get; init; }
        public string? Episode { get; init; }
        public string? Accent { get; init; }
        public bool Paused { get; init; }
        public bool Stopped { get; init; }
        public bool Muted { get; init; }
        public bool Fullscreen { get; init; }
        public bool CanPrevious { get; init; }
        public bool CanNext { get; init; }
        public bool MovieSaga { get; init; }
        public long PositionMilliseconds { get; init; }
        public long DurationMilliseconds { get; init; }
        public int Volume { get; init; }
        public int RewindSeconds { get; init; }
        public int ForwardSeconds { get; init; }
        public int AudioId { get; init; }
        public int SubtitleId { get; init; }
        public MobileTrack[] AudioTracks { get; init; } = [];
        public MobileTrack[] SubtitleTracks { get; init; } = [];
    }

    internal sealed record MobileTrack(int Id, string Name, string? Language,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool Forced);

    private object? _mobilePlaybackMedia;
    private string _mobilePlaybackId = "";
    private bool _mobileCloseQueued, _mobileCloseConfirmed;

    private bool CanCloseFromMobile() => _applicationStartupReady && !_isClosing &&
        !_displayRefreshCloseInProgress && IsEnabled && _modalDialogDepth == 0 &&
        !_settingsDialogOpening && !_tmdbSynchronizationInProgress && !_playbackStartupBusy &&
        !_fullscreenTransitionInProgress && !FuzeBackupService.IsBusy && FuzeMobileApi.GetCloseActivities().Length == 0;

    internal bool TryQueueMobileClose()
    {
        if (_mobileCloseQueued || !CanCloseFromMobile()) return false;
        _mobileCloseQueued = true;
        // Allow the acknowledgement to leave before normal shutdown stops the API.
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _mobileCloseQueued = false;
            if (!FuzeMobileApi.AccessEnabled || !CanCloseFromMobile()) return;
            try
            {
                _mobileCloseConfirmed = true;
                Close();
            }
            finally { _mobileCloseConfirmed = false; }
        };
        timer.Start();
        return true;
    }

    internal MobileLibrary[] GetMobileLibraries() => _mediaLibraries
        .Select(library => new MobileLibrary(LibraryIndexStore.GetLibraryKey(library),
            library.Name, library.Type, GetLibraryCoverIcon(library)))
        .DistinctBy(library => library.Id).ToArray();

    private void RefreshMobileLibraryConfiguration() =>
        LocalAccounts.SetConfiguredMobileLibraries(_mediaLibraries.Select(library =>
            (LibraryIndexStore.GetLibraryKey(library), NavigationService.EnsureLibraryIdentity(library))));

    internal MediaLibraryData? CaptureMobileLibrary(string libraryId)
    {
        var library = _mediaLibraries.FirstOrDefault(candidate =>
            LibraryIndexStore.GetLibraryKey(candidate) == libraryId);
        return library is null ? null : SnapshotMobileLibrary(library);
    }

    internal LocalAccounts.MobileSearchLibrary[] CaptureMobileSearchLibraries(bool includeRecent = false) => _mediaLibraries
        .Select(library => new LocalAccounts.MobileSearchLibrary(LibraryIndexStore.GetLibraryKey(library),
            SnapshotMobileLibrary(library, includeRecent), GetLibraryCoverIcon(library)))
        .DistinctBy(library => library.Id).ToArray();

    private LibraryHomeSnapshotSection[]? _mobileHomeSections;
    private bool _mobileHomePhoneProgressDirty;

    internal LocalAccounts.MobileHomeSource CaptureMobileHome()
    {
        var libraries = _mediaLibraries.Where(IsLibraryIncludedOnHome)
            .GroupBy(GetLibraryHomeKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group =>
            {
                var library = group.First();
                return new LocalAccounts.MobileHomeLibrary(LibraryIndexStore.GetLibraryKey(library),
                    SnapshotMobileLibrary(library, includeRecent: true));
            }, StringComparer.OrdinalIgnoreCase);
        var enabled = _homeSections.Where(section => section.Enabled)
            .Select(section => section.Clone()).ToArray();
        if (_mobileHomePhoneProgressDirty)
        {
            // The phone can watch a video while the Windows Home view is hidden.
            // Refresh its data projection without opening or rebuilding WPF cards.
            if (TryRefreshLibraryHomeWatchState(mobileOnly: true))
                _mobileHomePhoneProgressDirty = false;
            else if (!_startupHomeDegraded && TryBuildLibraryHomeSections(
                         requireAuthoritativeSnapshots: true, out var refreshed, out var authoritative) &&
                     authoritative && (refreshed.Count != 0 || !ShouldVerifyLibraryHomeEmptyState()))
            {
                _mobileHomeSections = CloneLibraryHomeSnapshotSections(refreshed);
                _mobileHomePhoneProgressDirty = false;
            }
        }
        var sections = _mobileHomeSections;
        if (sections is null && enabled.Length != 0 && !_homeViewModel.HasPendingWatchChanges)
            QueueLibraryHomeSnapshotPersistence();
        return new(libraries, enabled, sections, _libraryHomeSnapshotStore,
            sections is null && enabled.Length != 0 ? GetLibraryHomeConfigurationFingerprint() : null);
    }

    private static MediaLibraryData SnapshotMobileLibrary(MediaLibraryData library, bool includeRecent = false) => new()
        {
            NavigationId = NavigationService.EnsureLibraryIdentity(library),
            Name = library.Name, Type = library.Type, UseOriginalTitles = library.UseOriginalTitles,
            Folders = [.. library.Folders],
            RecentlyAdded = includeRecent ? (library.RecentlyAdded ?? [])
                .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Path))
                .Select(item => new LibraryRecentMediaData { Path = item.Path, AddedUtc = item.AddedUtc }).ToList() : []
        };

    // Pure presentation owners shared with the Windows catalogue. Called on
    // the request worker with a detached library snapshot, never on the UI thread.
    internal static (string Title, string Type, string? SeriesKey, bool CountsAsEpisode) DescribeMobileCatalogueEntry(
        string path, TmdbMediaMetadata? metadata, MediaLibraryData library)
    {
        var series = IsSeriesMedia(metadata, library);
        var kind = LibraryMediaTypePolicy.Resolve(library.Type, metadata).Kind;
        return (GetHomeMediaTitle(library, path, metadata), series ? "series" : kind == LibraryMediaKind.Movie ? "movie" : "video",
            series ? GetLibrarySeriesDisplayGroupKey(path, metadata, true, library) : null,
            series && (IsSeriesLibrary(library.Type) || metadata?.EpisodeNumber is >= 0) &&
                MediaExtensions.Contains(Path.GetExtension(path)));
    }

    internal sealed record MobileDetailPresentation(string Title, string Rating, string Type);

    internal MobileDetailPresentation? DescribeMobileMedia(string libraryId, LocalAccounts.MobileDetailAccess item)
    {
        var library = _mediaLibraries.FirstOrDefault(candidate =>
            LibraryIndexStore.GetLibraryKey(candidate) == libraryId);
        if (library is null) return null;
        return new(GetLibraryCardTitle(item.Path, item.Metadata, library),
            ResolvePreferredContentRating(item.Metadata), IsSeriesMedia(item.Metadata, library) ? "series" : "movie");
    }

    internal MobilePlaybackSnapshot CaptureMobilePlayback()
    {
        var active = CanOperateMobilePlayer();
        var available = active || CanResumeStoppedMobilePlayer();
        var item = available ? Playlist[_currentIndex] : null;
        if (!ReferenceEquals(_mobilePlaybackMedia, _currentMedia))
        {
            _mobilePlaybackMedia = _currentMedia;
            _mobilePlaybackId = Guid.NewGuid().ToString("N");
        }
        bool episode = item?.PlaybackContext?.IsEpisode == true || item?.EpisodeNumber is not null;
        var saga = active && !episode && item is not null ? GetMobilePlaybackSaga(item.Location) : null;
        var previous = active ? MobileNavigationTargets(true, saga) : [];
        var next = active ? MobileNavigationTargets(false, saga) : [];
        return new(_mobilePlaybackId, item?.Location ?? "",
            previous.FirstOrDefault(), next.FirstOrDefault(),
            available ? GetMobileLibraries() : [], episode,
            available && _playbackLaunchOrigin == PlaybackLaunchOrigin.FuseLibrary && _playbackReturnLibrary is { } library
                ? LibraryIndexStore.GetLibraryKey(library) : null, previous, next, MobileAccentColor(), saga);
    }

    private string[] MobileNavigationTargets(bool previous, MobileSagaNavigation? saga)
    {
        if (saga is not null) return (previous ? saga.Previous : saga.Next) is { } film ? [film] : [];
        if (_currentIndex < 0 || _currentIndex >= Playlist.Count) return [];
        var current = Playlist[_currentIndex].Location;
        var time = SeekAwarePlaybackPosition;
        // Read only: polling must not queue media, shuffle the playlist or seek.
        var skipperAction = previous ? CurrentChapterSkipPreviousAction() : null;
        if (skipperAction is { Returned: false } && time > skipperAction.Start)
            return [current];
        var chapter = previous
            ? skipperAction is null && time > PreviousMediaChapterThresholdMilliseconds &&
                (_chapterMarkers.Count(marker => marker.TimeOffset <= time + 250) > 1 ||
                 _chapterMarkers.Count == 0 && _mediaPlayer.ChapterCount > 1 && _mediaPlayer.Chapter > 0)
            : _prioritizeChapters &&
                (_chapterMarkers.Any(marker => marker.TimeOffset > time + 250) ||
                 _chapterMarkers.Count == 0 && _mediaPlayer.ChapterCount > 1 &&
                 _mediaPlayer.Chapter >= 0 && _mediaPlayer.Chapter + 1 < _mediaPlayer.ChapterCount);
        if (chapter) return [current];
        if (previous && Playlist.Count == 1) return [current];
        if (!previous && _shufflePlayback && !_librarySeriesContinuousPlayback && Playlist.Count > 1)
            return Playlist.Where((_, index) => index != _currentIndex)
                .Select(item => item.Location).Where(CanAutomaticallyAdvanceTo).ToArray();
        var index = HasSeriesAutomaticPlaybackPolicy ? NextAllowedSeriesQueueIndex(previous)
            : previous ? (_currentIndex > 0 ? _currentIndex - 1 : Playlist.Count - 1)
            : _currentIndex + 1 < Playlist.Count ? _currentIndex + 1 : _repeatPlaylist ? 0 : -1;
        return index >= 0 ? [Playlist[index].Location]
            : !previous && !string.IsNullOrWhiteSpace(_enhancedNextLocation) ? [_enhancedNextLocation] : [];
    }

    private bool HasMobilePlaybackContext() => !_isClosing && IsEnabled && _modalDialogDepth == 0 && !_settingsDialogOpening &&
        _currentMedia is not null && _currentIndex >= 0 && _currentIndex < Playlist.Count &&
        MediaLocationsMatch(Playlist[_currentIndex].Location, _currentMedia.Location);

    private bool CanOperateMobilePlayer() => HasMobilePlaybackContext() &&
        _mediaPlayer.State is PlaybackState.Playing or PlaybackState.Buffering or PlaybackState.Paused;

    internal bool ShouldPrioritizeHostPlayback() => _mediaPlayer?.State is
        PlaybackState.Opening or PlaybackState.Playing or PlaybackState.Buffering;

    private bool CanResumeStoppedMobilePlayer() => HasMobilePlaybackContext() && CurrentStoppedPlaybackPoint is not null;

    internal MobilePlayerState? ApplyMobilePlayback(MobilePlaybackSnapshot expected, LocalAccounts.MobilePlaybackGrant grant, string? action, long? value)
    {
        if (!(CanOperateMobilePlayer() || CanResumeStoppedMobilePlayer()) || !ReferenceEquals(_mobilePlaybackMedia, _currentMedia) ||
            _mobilePlaybackId != expected.PlaybackId ||
            !string.Equals(Playlist[_currentIndex].Location, expected.Path, StringComparison.OrdinalIgnoreCase) ||
            !GetMobileLibraries().Select(library => library.Id).SequenceEqual(expected.Libraries.Select(library => library.Id)))
            return null;

        if (CanResumeStoppedMobilePlayer() && action is not (null or "play")) return null;

        switch (action)
        {
            case "play" when _mediaPlayer.IsPaused || CanResumeStoppedMobilePlayer():
                var restarting = CanResumeStoppedMobilePlayer();
                TogglePlayback();
                if (restarting) return new(false); // mpv is reopening; the next poll confirms playback.
                break;
            case "pause" when !_mediaPlayer.IsPaused:
                TogglePlayback();
                break;
            case "back": SeekRelative(-_rewindSeconds * 1000L); break;
            case "forward": SeekRelative(_forwardSeconds * 1000L); break;
            case "quieter": ChangeVolume(-5); break;
            case "louder": ChangeVolume(5); break;
            // Keep legacy toggle for 0.3; new callers send an explicit state.
            case "mute": MuteButton_OnClick(this, new System.Windows.RoutedEventArgs()); break;
            case "muted" when !_isMuted: MuteButton_OnClick(this, new System.Windows.RoutedEventArgs()); break;
            case "unmute" when _isMuted: MuteButton_OnClick(this, new System.Windows.RoutedEventArgs()); break;
            case "volume" when value is >= 0 and <= 125: VolumeSlider.Value = value.Value; break;
            case "seek":
                if (value is null || _mediaPlayer.Length <= 0) return null;
                QueueSeek(Math.Clamp(value.Value, 0, _mediaPlayer.Length), true);
                NotifyPlaybackJumpInteraction("mobile-seek");
                break;
            case "fullscreen" when !_isFullscreen:
            case "windowed" when _isFullscreen:
                if (_fullscreenTransitionInProgress) return null;
                ToggleFullscreen();
                break;
            case "audio":
                if (value is null || !_mediaPlayer.AudioTrackDescription.Any(track => track.Id == value && track.Id >= 0) ||
                    !RequestAudioTrack((int)value.Value)) return null;
                break;
            case "subtitles":
                if (value is null || (value != -1 && !_mediaPlayer.SpuDescription.Any(track => track.Id == value && track.Id >= 0)) ||
                    !RequestSubtitleTrack((int)value.Value)) return null;
                break;
            case "previous":
            case "next":
                var previous = action == "previous";
                if (!grant.IsOwner || !(previous ? grant.Previous : grant.Next)) return null;
                bool Shared(string path) => grant.NavigationPaths?.Contains(path) == true;
                if (expected.Saga is { } originalSaga)
                {
                    var target = previous ? originalSaga.Previous : originalSaga.Next;
                    if (target is null || !Shared(target) || _playbackStartupBusy || _fullscreenTransitionInProgress ||
                        FuzeBackupService.IsBusy || GetMobilePlaybackSaga(expected.Path, refresh: true) is not { } now ||
                        !ReferenceEquals(originalSaga.Library, now.Library) ||
                        !MediaLocationsMatch(target, previous ? now.Previous : now.Next) || !File.Exists(target)) return null;
                    OpenOrResumeLibraryMedia(target, now.Library, playbackOriginOverride: _playbackLaunchOrigin,
                        versionSelectedExplicitly: true, resumeFromMobile: true);
                    return new(false);
                }
                if (!(previous ? NavigatePrevious(Shared) : NavigateNext(Shared))) return null;
                // Chapter navigation keeps the current playback; only media
                // changes need an unavailable frame while mpv opens the target.
                var mediaChanged = !ReferenceEquals(_mobilePlaybackMedia, _currentMedia);
                UiPerformanceTrace.Event("MOBILE_NAVIGATION",
                    $"action={action} source=desktop_player media_changed={mediaChanged}");
                if (mediaChanged) return new(false);
                break;
            case "stop":
                StopMenuItem_OnClick(this, new System.Windows.RoutedEventArgs());
                break;
        }

        var item = Playlist[_currentIndex];
        var context = item.PlaybackContext;
        var title = context is { IsEpisode: true } && !string.IsNullOrWhiteSpace(context.SeriesTitle) ? context.SeriesTitle : item.Title;
        var stopped = CurrentStoppedPlaybackPoint;
        var tracks = _mediaPlayer.Media?.Tracks ?? [];
        return new(true)
        {
            PlaybackId = _mobilePlaybackId, Title = title,
            Episode = context?.IsEpisode == true && !string.Equals(title, item.Title, StringComparison.Ordinal) ? item.Title : null,
            Accent = MobileAccentColor(), Paused = stopped is not null || _mediaPlayer.IsPaused, Stopped = stopped is not null,
            Muted = _isMuted, Fullscreen = _isFullscreen, CanPrevious = stopped is null && grant.Previous, CanNext = stopped is null && grant.Next,
            MovieSaga = expected.Saga is not null,
            PositionMilliseconds = stopped?.Position ?? SeekAwarePlaybackPosition,
            DurationMilliseconds = stopped?.Duration ?? Math.Max(0, _mediaPlayer.Length),
            Volume = (int)Math.Round(VolumeSlider.Value), RewindSeconds = _rewindSeconds, ForwardSeconds = _forwardSeconds,
            AudioId = _mediaPlayer.AudioTrack, SubtitleId = _mediaPlayer.Spu,
            AudioTracks = MobileTracks(tracks, MpvTrackType.Audio),
            SubtitleTracks = MobileTracks(tracks, MpvTrackType.Text)
        };
    }

    private static string MobileAccentColor()
    {
        var accent = ThemeService.Brush("IconAccentBrush").Color;
        return $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
    }

    private static MobileTrack[] MobileTracks(MpvMediaTrack[] tracks, MpvTrackType type) =>
        tracks.Where(track => track.Id >= 0 && track.TrackType == type).Take(60).Select(track =>
        {
            var language = track.Language?.Trim();
            if (language is not { Length: >= 2 and <= 32 } || language.Equals("und", StringComparison.OrdinalIgnoreCase) ||
                language.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')))
                language = null;
            var title = track.Description?.Trim();
            if (!string.IsNullOrEmpty(title) && (Path.IsPathRooted(title) || title.Contains("://", StringComparison.Ordinal)))
                title = null;
            // Leave room for the language even when a custom track title is long.
            if (title is { Length: > 120 }) title = title[..120];
            var name = string.IsNullOrEmpty(title) ? language ?? LocalizationService.Format("Piste {0}", track.Id)
                : language is null ? title : $"{title} · {language}";
            return new MobileTrack(track.Id, name, language, track.IsForced);
        }).ToArray();

    internal sealed record MobileMediaLaunch(MediaLibraryData Library, string Path)
    {
        internal string? OrderAnchor { get; init; }
    }

    internal MobileMediaLaunch? ResolveMobileMediaLaunch(string libraryId, string path, bool exactEpisode = false)
    {
        var library = _mediaLibraries.FirstOrDefault(candidate => LibraryIndexStore.GetLibraryKey(candidate) == libraryId);
        if (library is null) return null;
        if (exactEpisode)
            return IsSeriesMedia(GetLibraryCardMetadata(path, library), library) ? new(library, path) : null;
        var anchor = _mediaRepository.ResolvePreferredMovieVersion(path);
        var target = ResolveSeriesPlaybackPath(anchor, libraryOverride: library);
        if (target is null) return null;
        if (EpisodeLinkStore.Snapshot.Length > 0 && IsSeriesMedia(GetLibraryCardMetadata(anchor, library), library))
        {
            var plan = new EpisodeOrderPlan();
            var entries = ApplyEpisodeOrder(GetRegularSeriesPlaybackEntries(
                GetSeriesTmdbId(GetLibraryCardMetadata(anchor, library)), anchor, library), library, plan, sameLibraryOnly: true);
            if (plan.Active && OrderedStart(entries, plan, ask: false) is { } first)
                return new(library, first.Path) { OrderAnchor = plan.Inserted.GetValueOrDefault(first.Path)?.After.Path };
        }
        return new(library, target);
    }

    internal string LaunchMobileMedia(string libraryId, MobileMediaLaunch launch, long? explicitStartPosition = null)
    {
        var sameOpenMedia = (CanOperateMobilePlayer() || CanResumeStoppedMobilePlayer()) &&
            MediaLocationsMatch(_currentMedia!.Location, launch.Path);
        if (_isClosing || _displayRefreshCloseInProgress || !_applicationStartupReady || !IsEnabled || _modalDialogDepth > 0 ||
            _settingsDialogOpening || (_playbackStartupBusy && !sameOpenMedia) || _fullscreenTransitionInProgress ||
            _mediaPlayer.State == PlaybackState.Opening || FuzeBackupService.IsBusy ||
            _activeRenamePaths.Any(move => IsPathAffectedByPhysicalRename(launch.Path, move))) return "busy";
        if (!_mediaLibraries.Any(library => ReferenceEquals(launch.Library, library) &&
                LibraryIndexStore.GetLibraryKey(library) == libraryId) || !File.Exists(launch.Path)) return "missing";
        if (CanOperateMobilePlayer() && !MediaLocationsMatch(_currentMedia!.Location, launch.Path)) return "busy";
        OpenOrResumeLibraryMedia(launch.Path, launch.Library, playbackOriginOverride: PlaybackLaunchOrigin.FuseLibrary,
            versionSelectedExplicitly: true, resumeFromMobile: true, explicitStartPosition: explicitStartPosition,
            orderAnchor: launch.OrderAnchor);
        return "accepted";
    }
}
