// Original Fuze contributions: Copyright © 2026 ImWeLLaN.
// GPL-3.0-or-later. See LICENSE.txt and ATTRIBUTION.txt for section 7 terms.
using System.Windows;
using System.IO;
using FusePlayer.Dialogs;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record ChapterSkipRange(long Start, long End, string Notice, bool AudioIntro = false)
    {
        internal bool IsCredits => Notice is "SkippedCredits" or "SkippedSilentCredits" or "SkippedEnding";
        internal bool IsEnding => IsCredits || Notice == "SkippedProtectedScene";
    }
    private sealed record ChapterSkipPreviousAction(InFlightSeek Seek, long Generation, long Start,
        long Deadline, bool Returned = false, bool Credits = false);
    private const long MaximumChapterSkipMs = 5 * 60 * 1000;
    private const long MaximumCreditsSkipMs = 15 * 60 * 1000;
    private const long FinalChapterTailMs = 1000;
    private const long ChapterSkipReturnWindowMs = 30_000;
    private ChapterSkipSettings _chapterSkip = new();
    private bool _chapterSkipEnabledAnywhere;
    private ChapterSkipRange[]? _chapterSkipPlan;
    private (SkipperRange Planned, SkipperRange Original)? _secondCreditsConsumption;
    private long _chapterSkipPlannedLength;
    private string? _chapterSkipPlannedMedia;
    private string? _playbackChapterSkipSeries;
    private string? _playbackChapterSkipMedia;
    private bool _chapterSkipMarkersReliable;
    private readonly HashSet<long> _skippedChapterStarts = [];
    private long _chapterSkipPreviousPosition = -1;
    private long _chapterSkipPreviousTick;
    private long? _chapterSkipNativeSequence;
    private bool _chapterSkipAtOpening = true;
    private readonly SkipperOpeningGate _skipperOpeningGate = new();
    private bool _introSkippedThisPlayback;
    private ChapterSkipPreviousAction? _chapterSkipPreviousAction;

    private static string? ChapterSkipSeriesKey(string path, TmdbMediaMetadata? metadata, MediaLibraryData? library, int? catalogId = null)
    {
        var tmdbId = catalogId is > 0 ? catalogId.Value : GetSeriesTmdbId(metadata);
        if (tmdbId > 0)
            return FormattableString.Invariant($"tmdb:{tmdbId}");
        if (library is null || !IsSeriesMedia(metadata, library) ||
            GetLibrarySeriesDisplayGroupKey(path, metadata, true, library) is not { } group)
            return null;
        var libraryId = string.IsNullOrWhiteSpace(library.NavigationId) ? LibraryIndexStore.GetLibraryKey(library) : library.NavigationId;
        return "local:" + libraryId + "\n" + group;
    }

    private string? ResolvePlaybackChapterSkipSeries(PlaybackMediaContext context)
    {
        if (context.SeriesId is > 0)
            return ChapterSkipSeriesKey(context.FilePath, null, null, context.SeriesId);
        if (!context.IsEpisode)
            return null;
        TryGetKnownPlaybackMetadata(context.FilePath, out var metadata);
        return ChapterSkipSeriesKey(context.FilePath, metadata, FindOwningMediaLibrary(context.FilePath, metadata));
    }

    private static string ChapterSkipFilmKey(string fullPath, PlaybackMediaContext? context)
    {
        const string prefix = ChapterSkipSettings.FilmKeyPrefix;
        if (!string.IsNullOrWhiteSpace(context?.MovieWorkId))
            return prefix + "work:" + context.MovieWorkId;
        if (!string.IsNullOrWhiteSpace(context?.MediaId))
            return prefix + "media:" + context.MediaId;
        return prefix + "path:" + fullPath;
    }

    private async Task OpenFilmChapterSkipAsync(string path, string title)
    {
        if (_isClosing || !MpvPlayer.TryGetLocalFilePath(path, out var localPath))
            return;
        try
        {
            var fullPath = Path.GetFullPath(localPath);
            var context = await Task.Run(() => _mediaRepository.LoadPlaybackContexts([fullPath])
                .GetValueOrDefault(fullPath));
            OpenMediaChapterSkip(ChapterSkipFilmKey(fullPath, context), title);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            UiPerformanceTrace.Event("CHAPTER_SKIP_FILM_LOOKUP_FAILED", error.Message);
            ShowToast(LocalizationService.GetKey("Settings.ChapterSkip.FilmLookupFailed"));
        }
    }

    private void OpenMediaChapterSkip(string mediaKey, string title)
    {
        if (_isClosing)
            return;
        var dialog = new ChapterSkipDialog(_chapterSkip, mediaKey, title);
        if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this)) != true)
            return;
        var previous = _chapterSkip;
        ApplyChapterSkipSettings(_chapterSkip.WithMedia(mediaKey, dialog.Result));
        if (!PersistSession())
        {
            ApplyChapterSkipSettings(previous);
            ShowToast(LocalizationService.GetKey("Settings.ChapterSkip.SaveFailed"));
        }
    }

    private void ApplyChapterSkipSettings(ChapterSkipSettings settings)
    {
        bool reloadAudio = settings.DetectByAudio != _chapterSkip.DetectByAudio ||
            settings.DoubleCredits != _chapterSkip.DoubleCredits ||
            AllowsSkipperAudioIntro(settings) != AllowsSkipperAudioIntro(_chapterSkip) ||
            AllowsSkipperAudioCredits(settings) != AllowsSkipperAudioCredits(_chapterSkip);
        _chapterSkip = settings;
        _chapterSkipEnabledAnywhere = settings.Global?.HasEnabledSkips() == true ||
            settings.Series?.Values.Any(profile => profile.HasEnabledSkips()) == true ||
            settings.Films?.Values.Any(profile => profile.HasEnabledSkips()) == true;
        InvalidateChapterSkipPlan();
        _chapterSkipPreviousPosition = -1;
        if (_currentMedia is not null)
        {
            _chapterSkipAtOpening = false;
            _skipperOpeningGate.Interrupt();
        }
        if (reloadAudio)
        {
            if (!_typedSkipperBusy && _typedSkipperDrafts.Count == 0)
            {
                ResetTypedSkipper();
                EnsureTypedSkipperForCurrent();
            }
            _skipperAudioCredits = [];
            _skipperOriginalCreditsLead = null;
            _skipperSilentCredits = [];
            if (!_skipperBusy && CurrentSkipperBinding() is { } binding)
                _ = LoadSkipperAsync(binding);
        }
    }

    private void InvalidateChapterSkipPlan() => _chapterSkipPlan = null;

    private void ResetAutomaticChapterSkip()
    {
        ResetSkipperPlayback();
        InvalidateChapterSkipPlan();
        _chapterSkipMarkersReliable = false;
        _skippedChapterStarts.Clear();
        _chapterSkipPreviousPosition = -1;
        _chapterSkipNativeSequence = null;
        _chapterSkipAtOpening = true;
        _skipperOpeningGate.Reset();
        _introSkippedThisPlayback = false;
        _chapterSkipPreviousAction = null;
    }

    private void ObserveExplicitChapterSeek()
    {
        _chapterSkipPreviousPosition = -1;
        _chapterSkipAtOpening = false;
        _skipperOpeningGate.Interrupt();
    }

    private ChapterSkipRange[] BuildChapterSkipPlan(long length, string? mediaKey)
    {
        _secondCreditsConsumption = null;
        var local = _chapterSkip.ForMedia(mediaKey);
        var global = _chapterSkip.Global;
        bool skipIntro = local.SkipIntro ?? global?.SkipIntro ?? false;
        bool skipRecap = local.SkipRecap ?? global?.SkipRecap ?? false;
        bool skipCredits = local.SkipCredits ?? global?.SkipCredits ?? false;
        bool silentCredits = skipCredits && _chapterSkip.DoubleCredits == true;
        bool skipProtectedScenes = !silentCredits && (local.SkipProtectedScenes ?? global?.SkipProtectedScenes ?? false);
        if (!skipIntro && !skipRecap && !skipCredits && !skipProtectedScenes)
            return [];

        var aliases = _chapterSkip.EffectiveNames(mediaKey);
        var ranges = new List<ChapterSkipRange>();
        var (markedRecap, markedCredits) = PlanTypedSkipperMarks(length, skipRecap, skipCredits,
            _chapterSkipMarkersReliable || _skipperChapterCount == 0 && _chapterMarkerLoadAttempts >= 2, aliases);
        var reconcileCredits = markedCredits.Length == 2;
        var remainingNamedCredits = markedCredits.Length == 0 ? int.MaxValue : 2 - markedCredits.Length;
        var custom = skipIntro ? GetSkipperIntro(length) : null;
        var audioOrManual = custom is not null && !TypedSkipperProtects(custom.Start, custom.End, length) &&
            CanAutoSkipMarkedIntro(custom, aliases, length) ? custom : null;
        for (var i = 0; _chapterSkip.DetectByChapters != false && _chapterSkipMarkersReliable && i < _chapterMarkers.Count; i++)
        {
            var chapter = _chapterMarkers[i];
            var name = ChapterSkipProfile.NormalizeName(chapter.Name);
            if (!aliases.TryGetValue(name, out var rule) || !rule.Enabled)
                continue;

            var start = chapter.TimeOffset;
            bool hasNext = i + 1 < _chapterMarkers.Count;
            var end = hasNext ? _chapterMarkers[i + 1].TimeOffset : length;
            var maximum = rule.Kind == ChapterSkipKind.Credits ? MaximumCreditsSkipMs : MaximumChapterSkipMs;
            if (end > length || end - start <= 0 || end - start > maximum)
                continue;

            // Explicit start/end markers are used by some MKVs. An unpaired
            // start marker must not make the next scene part of the intro.
            var explicitOpening = name.Equals("Open Credit Start", StringComparison.OrdinalIgnoreCase);
            if (explicitOpening && (!hasNext || !ChapterSkipProfile.NormalizeName(_chapterMarkers[i + 1].Name)
                    .Equals("Open Credit End", StringComparison.OrdinalIgnoreCase)))
                continue;
            bool opening = hasNext && end < length && start < Math.Min(length / 2, SkipperAudio.OpeningLimitMs);
            var notice = rule.Kind switch
            {
                ChapterSkipKind.Intro when opening && skipIntro && (audioOrManual is null ||
                    explicitOpening && _skipperData?.Manual is null &&
                    audioOrManual.Start < end && audioOrManual.End > start) => "SkippedIntro",
                ChapterSkipKind.Recap when opening && skipRecap && markedRecap is null => "SkippedRecap",
                // Generic names such as "Credits" are only treated as
                // end credits near the end, not during the opening.
                ChapterSkipKind.Credits when skipCredits &&
                    start >= Math.Max(length / 2, length - MaximumCreditsSkipMs) => "SkippedCredits",
                ChapterSkipKind.ProtectedScene when skipProtectedScenes &&
                    (hasNext || start >= length / 2) => "SkippedProtectedScene",
                _ => null
            };
            if (notice is null)
                continue;
            // Don't seek past the last decodable frame. Natural EOF still
            // owns watch completion, stop-after-episode and queue advance.
            if (!hasNext) end -= FinalChapterTailMs;
            if (end <= start || TypedSkipperProtects(start, end, length))
                continue;
            if (notice == "SkippedCredits")
            {
                if (remainingNamedCredits == 0 ||
                    markedCredits.Any(mark => mark.Start < end && start < mark.End)) continue;
                --remainingNamedCredits;
            }
            var range = new ChapterSkipRange(start, end, notice);
            if ((!reconcileCredits || !range.IsEnding) && ranges.Count > 0 && ranges[^1] is var prior && prior.End == start && prior.IsEnding == range.IsEnding &&
                end - prior.Start <= (range.IsEnding ? MaximumCreditsSkipMs : MaximumChapterSkipMs))
                ranges[^1] = prior with
                {
                    End = end,
                    Notice = prior.Notice == notice ? notice : range.IsEnding ? "SkippedEnding" : "SkippedBoth"
                };
            else
                ranges.Add(range);
        }
        if (markedRecap is not null && !ranges.Any(range => range.Start < markedRecap.End && range.End > markedRecap.Start))
            ranges.Add(new(markedRecap.Start, markedRecap.End, "SkippedRecap"));
        if (audioOrManual is not null && !ranges.Any(range => range.Start < audioOrManual.End && range.End > audioOrManual.Start))
            ranges.Add(new(audioOrManual.Start, audioOrManual.End, "SkippedIntro",
                AudioIntro: _skipperData?.Manual is null && _skipperData?.Match?.Range == audioOrManual));
        ranges.AddRange(markedCredits
            .Where(mark => !ranges.Any(range => !range.IsEnding && range.Start < mark.End && mark.Start < range.End))
            .Select(mark => new ChapterSkipRange(mark.Start, mark.End, "SkippedCredits")).ToArray());
        if (skipCredits && markedCredits.Length == 0 && _chapterSkip.DetectByAudio == true &&
            _skipperBinding is { } binding && IsCurrentSkipperBinding(binding) &&
            _skipperAudioCredits.Length > 0)
        {
            var named = ranges.Where(range => range.Notice == "SkippedCredits")
                .Select(range => new SkipperRange(range.Start, range.End)).ToArray();
            var candidates = new List<SkipperRange>();
            foreach (var credits in _skipperAudioCredits)
            {
                var block = Block(credits);
                if (block is null) { candidates.Add(credits); continue; }
                if (_skipperOriginalCreditsLead is { } original && original.End == credits.End &&
                    original.Start > credits.Start && Block(original) is null)
                {
                    candidates.Add(original);
                    TraceSkipperCredits("plan", "refined_lead_vetoed",
                        $"cause={block} refined_ms={credits.Start} original_ms={original.Start}");
                }
                else TraceSkipperCredits("plan", block, $"start_ms={credits.Start} end_ms={credits.End} chapters={_chapterMarkers.Count}");
            }
            if (SkipperAudio.ChooseAudioCredits(candidates, named, false, length, out var reason) is { } selected)
            {
                ranges.Add(new(selected.Start, selected.End, "SkippedCredits"));
                TraceSkipperCredits("plan", "armed", $"start_ms={selected.Start} end_ms={selected.End} chapters={_chapterMarkers.Count}");
            }
            else if (reason is not null) TraceSkipperCredits("plan", reason, $"candidates={candidates.Count} named={named.Length}");

            string? Block(SkipperRange range)
            {
                var blocked = AudioCreditsBlock(range, aliases, length);
                if (blocked is not null) return blocked;
                if (TypedSkipperProtects(range.Start, range.End, length)) return "protected_manual_marker";
                return ranges.Any(existing => existing.Start < range.End && existing.End > range.Start)
                    ? "overlapping_existing_skip" : null;
            }
        }
        if (silentCredits && _skipperBinding is { } silentBinding &&
            IsCurrentSkipperBinding(silentBinding) && _skipperSilentCredits.Length > 0)
        {
            var plannedCredits = ranges.Where(range => range.Notice == "SkippedCredits")
                .Select(range => new SkipperRange(range.Start, range.End)).ToArray();
            var candidates = _skipperSilentCredits.Where(range =>
                AudioCreditsBlock(range, aliases, length, silent: true) is null &&
                !TypedSkipperProtects(range.Start, range.End, length) &&
                !ranges.Any(existing => existing.Notice != "SkippedCredits" &&
                    existing.Start < range.End && existing.End > range.Start));
            if (SkipperAudio.ChooseSilentCredits(candidates, plannedCredits, length) is { } selected)
            {
                ranges.Add(new(selected.Start, selected.End, "SkippedSilentCredits"));
                TraceSkipperCredits("plan", "silent_armed", $"start_ms={selected.Start} end_ms={selected.End}");
            }
        }
        if (markedCredits.Length > 0)
        {
            var confirmed = ranges.Where(range => range.Notice == "SkippedCredits")
                .Select(range => new SkipperRange(range.Start, range.End)).OrderBy(range => range.Start).ToArray();
            var planned = SkipperAudio.PlanDoubleCredits(confirmed, range => _skippedChapterStarts.Contains(range.Start));
            if (!planned.SequenceEqual(confirmed))
            {
                if (planned[^1].End == confirmed[^1].End && planned[^1] != confirmed[^1])
                    _secondCreditsConsumption = (planned[^1], confirmed[^1]);
                ranges.RemoveAll(range => range.Notice == "SkippedCredits");
                ranges.AddRange(planned.Select(range => new ChapterSkipRange(range.Start, range.End, "SkippedCredits")));
                TraceSkipperCredits("plan", "credits_reconciled",
                    $"before={confirmed.Length} after={planned.Length} ranges_ms={string.Join(",", planned.Select(range => $"{range.Start}-{range.End}"))}");
            }
        }
        return ranges.OrderBy(range => range.Start).ToArray();
    }

    private string? AudioCreditsBlock(SkipperRange range, IReadOnlyDictionary<string, ChapterSkipName> aliases,
        long length, bool silent = false)
    {
        if (silent ? !SkipperAudio.ValidSilentCreditsRange(range, length) :
            range.Start < SkipperAudio.CreditsStart(length, doubleCredits: false) ||
            range.End - range.Start < SkipperAudio.MinLearnedMs ||
            range.End > length - SkipperAudio.CreditsEofMarginMs)
            return "range_invalid_for_current_duration";
        if (!_chapterSkipMarkersReliable && !(_skipperChapterCount == 0 && _chapterMarkerLoadAttempts >= 2))
            return "chapter_map_unconfirmed";
        for (var i = 0; i < _chapterMarkers.Count; i++)
        {
            var chapter = _chapterMarkers[i];
            if (chapter.TimeOffset >= range.End) break;
            var end = i + 1 < _chapterMarkers.Count ? _chapterMarkers[i + 1].TimeOffset : length;
            if (end > range.Start && ChapterSkipVocabulary.AudioCreditsBlockReason(
                    ChapterSkipProfile.NormalizeName(chapter.Name), aliases) is { } block)
                return block;
        }
        return null;
    }

    private bool CanAutoSkipMarkedIntro(SkipperRange range, IReadOnlyDictionary<string, ChapterSkipName> aliases, long length)
    {
        if (range.End - range.Start > MaximumChapterSkipMs || length - range.End < 1000)
            return false;
        if (!_chapterSkipMarkersReliable && !(_skipperChapterCount == 0 && _chapterMarkerLoadAttempts >= 2))
            return false;
        for (int i = 0; i < _chapterMarkers.Count; i++)
        {
            var chapter = _chapterMarkers[i];
            if (chapter.TimeOffset >= range.End)
                break;
            var end = i + 1 < _chapterMarkers.Count ? _chapterMarkers[i + 1].TimeOffset : length;
            var name = ChapterSkipProfile.NormalizeName(chapter.Name);
            // Removing a built-in word from the editable list must not let
            // audio matching skip through a known credits or bonus chapter.
            if (end > range.Start && (ChapterSkipVocabulary.IsDefaultProtectedName(name) ||
                aliases.TryGetValue(name, out var rule) &&
                (!rule.Enabled || rule.Kind is ChapterSkipKind.Credits or ChapterSkipKind.ProtectedScene)))
                return false;
        }
        return true;
    }

    private void RefreshAutomaticChapterSkip(long length)
    {
        if (!_chapterSkipEnabledAnywhere)
            return;
        if (_currentMedia is not { } media || _currentIndex < 0 || length <= 0 ||
            !MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation))
        {
            _chapterSkipPreviousPosition = -1;
            return;
        }
        EnsureTypedSkipperForCurrent();

        var nativeSequence = _mediaPlayer.NativeSeekSequence;
        if ((_chapterSkipNativeSequence is long previousSequence && previousSequence != nativeSequence) ||
            _isSeeking || _isLibraryMiniPlayerSeeking || _pendingSeekTarget is not null || _inFlightSeek is not null)
        {
            TraceCreditsInRange(_pendingSeekTarget ?? _inFlightSeek?.Target ?? _mediaPlayer.Time, "seek_in_progress");
            ObserveExplicitChapterSeek();
            _chapterSkipNativeSequence = nativeSequence;
            return;
        }
        _chapterSkipNativeSequence = nativeSequence;
        var position = _mediaPlayer.Time;
        _skipperOpeningGate.Observe(position);
        if (position > 1200)
            _chapterSkipAtOpening = false;

        if (!_videoSurfaceReady || _mediaPlayer.State != PlaybackState.Playing || position < 0 || _skipperDraftStart is not null ||
            _typedSkipperLoading || _typedSkipperDrafts.Count > 0 ||
            _fullscreenTransitionInProgress || _modalDialogDepth > 0 || _settingsDialogOpening ||
            (_playbackOpenContextMenus.Count != 0 && _playbackOpenContextMenus.Any(menu => menu.IsOpen)) ||
            _pendingPlaybackStartPositionMilliseconds > 0)
        {
            if (_mediaPlayer.State == PlaybackState.Playing && position >= 0)
                TraceCreditsInRange(position, _skipperDraftStart is not null || _typedSkipperDrafts.Count > 0 ? "marking_in_progress" :
                    !_videoSurfaceReady ? "video_surface_not_ready" : _fullscreenTransitionInProgress ? "fullscreen_transition" :
                    _pendingPlaybackStartPositionMilliseconds > 0 ? "playback_start_seek_pending" : "menu_or_dialog_open");
            _chapterSkipPreviousPosition = -1;
            return;
        }

        var now = Environment.TickCount64;
        var previous = _chapterSkipPreviousPosition;
        var elapsed = now - _chapterSkipPreviousTick;
        _chapterSkipPreviousPosition = position;
        _chapterSkipPreviousTick = now;
        var mediaKey = MediaLocationsMatch(_currentPlaybackContext?.FilePath, media.Location)
            ? _playbackChapterSkipMedia : null;
        if (_chapterSkipPlan is null || !string.Equals(_chapterSkipPlannedMedia, mediaKey, StringComparison.OrdinalIgnoreCase) ||
            _chapterSkipPlannedLength != length)
        {
            _chapterSkipPlan = BuildChapterSkipPlan(length, mediaKey);
            _chapterSkipPlannedMedia = mediaKey;
            _chapterSkipPlannedLength = length;
        }

        foreach (var range in _chapterSkipPlan)
        {
            if (position < range.Start || position >= range.End)
                continue;
            bool includesIntro = range.Notice is "SkippedIntro" or "SkippedBoth";
            if (includesIntro && _introSkippedThisPlayback)
                continue;
            bool crossedNaturally = previous >= 0 && previous < range.Start && elapsed <= 1500 &&
                position - previous <= Math.Max(800, 3 * elapsed + 250);
            bool opening = range.AudioIntro ? _skipperOpeningGate.AllowsAudioIntro(range.Start, position) :
                range.Start == 0 && _chapterSkipAtOpening;
            if (!crossedNaturally && !opening)
            {
                if (range.IsCredits)
                    TraceCreditsInRange(position, "start_not_crossed_naturally");
                return;
            }
            if (!_skippedChapterStarts.Add(range.Start))
                return;
            QueueSeek(range.End, immediate: true);
            if (_inFlightSeek is not { } seek || !ReferenceEquals(seek.Media, media) || seek.Target != range.End)
            {
                if (range.IsCredits)
                    TraceSkipperCredits("trigger", "seek_not_queued", $"position_ms={position} end_ms={range.End}");
                return;
            }
            if (range.IsCredits)
            {
                if (_secondCreditsConsumption is { } credits &&
                    credits.Planned.Start == range.Start && credits.Planned.End == range.End)
                    _skippedChapterStarts.Add(credits.Original.Start);
                _mediaPlayer.NoteDiagnosticCreditsSkip(range.End, length);
                TraceSkipperCredits("trigger", "seek_queued", $"from_ms={position} end_ms={range.End}");
            }
            if (includesIntro) _introSkippedThisPlayback = true;
            _chapterSkipPreviousAction = new(seek, _chapterMediaGeneration, range.Start,
                Environment.TickCount64 + ChapterSkipReturnWindowMs,
                Credits: range.IsCredits);
            UiPerformanceTrace.Event("AUTO_CHAPTER_SKIP", $"kind={range.Notice} start_ms={range.Start} target_ms={range.End}");
            ShowToast(LocalizationService.GetKey("Settings.ChapterSkip." + range.Notice));
            return;
        }
    }

    private void TraceCreditsInRange(long position, string reason)
    {
        if (_chapterSkipPlan?.FirstOrDefault(candidate => candidate.IsCredits &&
                position >= candidate.Start && position < candidate.End &&
                !_skippedChapterStarts.Contains(candidate.Start)) is { } credits && !_skipperCreditsNotes.Contains(("trigger", reason)))
            TraceSkipperCredits("trigger", reason, $"position_ms={position} start_ms={credits.Start} end_ms={credits.End}");
    }

    private ChapterSkipPreviousAction? CurrentChapterSkipPreviousAction() =>
        _chapterSkipPreviousAction is { } previous && Environment.TickCount64 < previous.Deadline &&
        previous.Generation == _chapterMediaGeneration && ReferenceEquals(previous.Seek.Media, _currentMedia) &&
        MediaLocationsMatch(previous.Seek.Media.Location, _mediaPlayer.LoadedLocation)
            ? previous : null;

    private bool TryNavigatePreviousAfterSkip(Func<string, bool>? authorize, out bool navigated)
    {
        navigated = false;
        if (CurrentChapterSkipPreviousAction() is not { } previous)
            return false;
        if (previous.Returned || SeekAwarePlaybackPosition <= previous.Start)
        {
            navigated = NavigatePreviousMedia(authorize);
            if (navigated && ReferenceEquals(_chapterSkipPreviousAction, previous))
                _chapterSkipPreviousAction = null;
            return true;
        }
        if (authorize is not null && !authorize(previous.Seek.Media.Location))
            return true;
        _chapterSkipPreviousAction = previous with { Returned = true };
        QueueSeek(previous.Start, immediate: true);
        NotifyPlaybackJumpInteraction("auto-chapter-return");
        UiPerformanceTrace.Event("AUTO_CHAPTER_RETURN", $"target_ms={previous.Start}");
        navigated = true;
        return true;
    }
}
