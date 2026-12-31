using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Dialogs;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record SkipperBinding(MpvMedia Media, SkipperFile File, long Length);
    private const int SkipperSearchMinutes = (int)(SkipperAudio.OpeningLimitMs / 60_000L);
    private readonly SkipperCatalog _skipperCatalog = new();
    private SkipperBinding? _skipperBinding;
    private SkipperData? _skipperData;
    private SkipperRange[] _skipperAudioCredits = [];
    private SkipperRange? _skipperOriginalCreditsLead;
    private SkipperRange[] _skipperSilentCredits = [];
    private long? _skipperDraftStart;
    private CancellationTokenSource? _skipperScanCancellation;
    private int _skipperRevision;
    private bool _skipperBusy;
    private int _skipperChapterCount = -1;
    private long _skipperNextLoadCheck;
    private readonly HashSet<string> _skipperTriedSamples = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Stage, string Reason)> _skipperCreditsNotes = [];

    private void TraceSkipperCredits(string stage, string reason, string detail = "")
    {
        if (!_skipperCreditsNotes.Add((stage, reason))) return;
        var context = _currentPlaybackContext;
        PlayerDiagnosticLog.Enqueue(startup: false,
            $"SKIPPER_CREDITS_DECISION pid={Environment.ProcessId} playback={_chapterMediaGeneration} season={context?.SeasonNumber} episode={context?.EpisodeNumber} stage={stage} reason={reason} {detail}");
    }

    private static SkipperFile CreateSkipperFile(string path, PlaybackMediaContext? context, string? series)
    {
        // Stable identity keeps manual marks through a rename; the stamp guards file replacements.
        string key = !string.IsNullOrWhiteSpace(context?.MediaId) ? "media:" + context.MediaId : "path:" + path;
        string? season = series is not null && context is { IsEpisode: true, SeasonNumber: >= 0 }
            ? series + FormattableString.Invariant($"\nseason:{context.SeasonNumber}") : null;
        return new(key, path, season);
    }

    private SkipperBinding? CurrentSkipperBinding()
    {
        if (_isClosing || _safeMode.IsSafeMode || _currentMedia is not { } media || GetPlayingFileLocation() is not { } path ||
            !MediaLocationsMatch(media.Location, _mediaPlayer.LoadedLocation) ||
            _mediaPlayer.Length < 500 || _mediaPlayer.VideoTrackCount <= 0)
            return null;
        var context = _currentPlaybackContext is { } current && MediaLocationsMatch(current.FilePath, path) ? current : null;
        return new(media, CreateSkipperFile(path, context, context is not null ? _playbackChapterSkipSeries : null), _mediaPlayer.Length);
    }

    private bool IsCurrentSkipperBinding(SkipperBinding binding) =>
        !_isClosing && ReferenceEquals(binding.Media, _currentMedia) &&
        MediaLocationsMatch(binding.Media.Location, _mediaPlayer.LoadedLocation);

    private void ResetSkipperPlayback()
    {
        ResetTypedSkipper();
        ++_skipperRevision;
        CancelSkipperScan();
        _skipperBinding = null;
        _skipperData = null;
        _skipperAudioCredits = [];
        _skipperOriginalCreditsLead = null;
        _skipperSilentCredits = [];
        _skipperCreditsNotes.Clear();
        _skipperDraftStart = null;
        _skipperBusy = false;
        _skipperChapterCount = -1;
        _skipperNextLoadCheck = 0;
    }

    private void CancelSkipperScan()
    {
        if (_skipperScanCancellation is not { } scan) return;
        _skipperScanCancellation = null;
        scan.Cancel();
        scan.Dispose();
    }

    private void EnsureSkipperPlayback(bool force = false)
    {
        if (force && CurrentSkipperBinding() is { } current && _typedSkipperFile is { } typed &&
            (typed.Key != current.File.Key || typed.Season != current.File.Season))
            ResetTypedSkipper();
        if (force) EnsureTypedSkipperForCurrent();
        if (_skipperBinding is not null || _currentMedia is not { } media)
            return;
        var now = Environment.TickCount64;
        if (!force && now < _skipperNextLoadCheck) return;
        _skipperNextLoadCheck = now + 350;
        if (CurrentSkipperBinding() is { } binding)
            _ = LoadSkipperAsync(binding);
        else if (_mediaPlayer.State == PlaybackState.Playing)
        {
            if (_safeMode.IsSafeMode) TraceSkipperCredits("scan", "safe_mode");
            else if (!MpvPlayer.TryGetLocalFilePath(media.Location, out _)) TraceSkipperCredits("scan", "episode_file_missing_or_not_local");
        }
    }

    private async Task LoadSkipperAsync(SkipperBinding binding)
    {
        _skipperBinding = binding;
        var revision = ++_skipperRevision;
        CancelSkipperScan();
        _skipperScanCancellation = new CancellationTokenSource();
        var cancellation = _skipperScanCancellation.Token;
        SkipperReference? nextIntroReference = null;
        try
        {
            var data = await _backgroundTaskScheduler.Schedule("player.skipper.load", BackgroundWorkPriority.PlaybackCritical,
                BackgroundResource.Disk, _ => binding.File.ReadStamp() is { } stamp ? _skipperCatalog.Read(binding.File, stamp) : null,
                cancellationToken: cancellation);
            if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding))
                return;
            ApplySkipperData(data);
            if (!AllowsSkipperAudioIntro(_chapterSkip) || data is null)
                return;
            const int minutes = SkipperSearchMinutes;
            if (data.Reference is null && data.Manual is null)
            {
                var learned = await LearnSkipperSeasonAsync(binding, minutes, cancellation);
                if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding)) return;
                if (learned is not null) { data = learned; ApplySkipperData(data); }
            }
            if (data.Reference is not { } reference) return;
            if (data.Manual is null && !HasUsableSkipperMatch(data.Match, minutes))
            {
                var match = await ScheduleSkipperMatch(binding.File, reference, binding.Length, minutes,
                    BackgroundWorkPriority.PlaybackCritical, cancellation);
                if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding)) return;
                ApplySkipperData(data with { Match = match });
            }
            nextIntroReference = reference;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsSkipperIoError(error)) { TraceSkipperFailure("load", error); }
        finally
        {
            if (!cancellation.IsCancellationRequested && revision == _skipperRevision && IsCurrentSkipperBinding(binding))
            {
                if (AllowsSkipperAudioCredits(_chapterSkip))
                {
                    TraceSkipperCredits("scan", "opening_analysis_done", $"position_ms={_mediaPlayer.Time}");
                    await ScanSkipperCreditsAsync(binding, revision, cancellation);
                }
                else TraceSkipperCredits("scan", _chapterSkip.DetectByAudio != true && _chapterSkip.DoubleCredits != true
                    ? "audio_detection_off" : "credits_skip_off");
                // The next episode's opening must not compete with work for the current episode.
                if (nextIntroReference is not null && !cancellation.IsCancellationRequested &&
                    revision == _skipperRevision && IsCurrentSkipperBinding(binding))
                    PrefetchNextSkipperEpisode(binding, nextIntroReference, SkipperSearchMinutes, cancellation);
            }
        }
    }

    private bool AllowsSkipperAudioIntro(ChapterSkipSettings settings) =>
        settings.DetectByAudio == true &&
        (settings.ForMedia(_playbackChapterSkipMedia).SkipIntro ?? settings.Global?.SkipIntro ?? false);

    private bool AllowsSkipperAudioCredits(ChapterSkipSettings settings) =>
        (settings.DetectByAudio == true || settings.DoubleCredits == true) &&
        (settings.ForMedia(_playbackChapterSkipMedia).SkipCredits ?? settings.Global?.SkipCredits ?? false);

    private async Task ScanSkipperCreditsAsync(SkipperBinding binding, int revision, CancellationToken cancellation)
    {
        try
        {
            var regular = _chapterSkip.DetectByAudio == true && _skipperAudioCredits.Length == 0;
            var silentEnabled = _chapterSkip.DoubleCredits == true && _skipperSilentCredits.Length == 0;
            if (!regular && !silentEnabled) return;
            var peers = FindSkipperSeasonPeers(binding, regular ? SkipperAudio.CreditsPeerLimit(false) : 4);
            if (peers.Length < 2)
            {
                var reason = binding.Length < 2 * 60_000 ? "episode_too_short" :
                    binding.File.Season is null || _currentPlaybackContext is not { SeasonNumber: > 0, EpisodeNumber: > 0 }
                        ? "no_numbered_season_or_episode" : "not_enough_other_episodes";
                TraceSkipperCredits("scan", reason, $"length_ms={binding.Length} usable_peers={peers.Length} required_peers=2");
                return;
            }
            if (regular)
            {
                TraceSkipperCredits("scan", "scheduled", $"position_ms={_mediaPlayer.Time} candidate_peers={peers.Length}");
                var scan = await _backgroundTaskScheduler.ScheduleAsync<SkipperAudio.CreditsScan>("player.skipper.credits",
                    BackgroundWorkPriority.PlaybackPrefetch, BackgroundResource.Cpu,
                    token => SkipperAudio.DetectCreditsAsync(binding.File.Path, peers, binding.Length, token),
                    cancellationToken: cancellation);
                if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding)) return;
                if (_chapterSkip.DetectByAudio == true)
                {
                    _skipperAudioCredits = scan.Ranges;
                    _skipperOriginalCreditsLead = scan.OriginalLeadRange;
                    InvalidateChapterSkipPlan();
                    var spans = string.Join(",", scan.Ranges.Select(range => $"{range.Start}-{range.End}"));
                    TraceSkipperCredits("scan", scan.Reason, $"position_ms={_mediaPlayer.Time} ranges_ms={spans} {scan.Details}");
                }
            }
            if (!silentEnabled || _chapterSkip.DoubleCredits != true || !AllowsSkipperAudioCredits(_chapterSkip)) return;
            var silent = await _backgroundTaskScheduler.ScheduleAsync<SkipperAudio.SilentCreditsScan>(
                "player.skipper.silent-credits", BackgroundWorkPriority.PlaybackPrefetch, BackgroundResource.Cpu,
                token => SkipperAudio.DetectSilentCreditsAsync(binding.File.Path, peers, binding.Length, token),
                cancellationToken: cancellation);
            if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding) ||
                _chapterSkip.DoubleCredits != true) return;
            _skipperSilentCredits = silent.Ranges;
            InvalidateChapterSkipPlan();
            TraceSkipperCredits("silent_scan", silent.Reason,
                $"position_ms={_mediaPlayer.Time} ranges_ms={string.Join(",", silent.Ranges.Select(range => $"{range.Start}-{range.End}"))}");
        }
        catch (OperationCanceledException)
        {
            if (revision == _skipperRevision && IsCurrentSkipperBinding(binding)) TraceSkipperCredits("scan", "scan_cancelled");
        }
        catch (Exception error) when (error is InvalidDataException || IsSkipperIoError(error))
        {
            TraceSkipperFailure("credits", error);
            if (revision == _skipperRevision && IsCurrentSkipperBinding(binding))
                TraceSkipperCredits("scan", "scan_failed", $"error={error.GetType().Name}");
        }
    }

    private void ApplySkipperData(SkipperData? data)
    {
        _skipperData = data;
        InvalidateChapterSkipPlan();
    }

    private static bool HasUsableSkipperMatch(SkipperMatch? match, int minutes) => match is not null &&
        (match.Ignored || match.SearchMinutes == minutes || match.Range is { } range && range.Start <= minutes * 60_000L);

    private Task<SkipperMatch?> ScheduleSkipperMatch(SkipperFile file, SkipperReference reference, long length, int minutes,
        BackgroundWorkPriority priority, CancellationToken cancellation)
        => _backgroundTaskScheduler.ScheduleAsync<SkipperMatch?>("player.skipper.match", priority, BackgroundResource.Cpu, async token =>
        {
            if (file.ReadStamp() is not { } stamp) return null;
            var stored = _skipperCatalog.Read(file, stamp);
            if (stored.Reference?.Id != reference.Id || stored.Manual is not null) return null;
            if (HasUsableSkipperMatch(stored.Match, minutes)) return stored.Match;
            var openingLimit = minutes * 60_000L;
            var duration = Math.Min(length, openingLimit + reference.Range.End - reference.Range.Start + 4000);
            SkipperRange? range;
            if (reference.Chromaprint)
            {
                var audio = await SkipperAudio.TryReadChromaprintAsync(file.Path, duration, token).ConfigureAwait(false);
                if (audio is null) return null;
                range = SkipperAudio.MatchChromaprint(reference, audio, length, token, openingLimit);
            }
            else
            {
                var audio = await SkipperAudio.DecodeAsync(file.Path, 0, duration, token).ConfigureAwait(false);
                range = SkipperAudio.Match(reference, audio, length, token, openingLimit);
            }
            if (file.ReadStamp() != stamp) return null;
            var match = new SkipperMatch(reference.Id, stamp, range, minutes);
            _skipperCatalog.SaveMatch(file, match);
            UiPerformanceTrace.Event("SKIPPER_AUDIO_MATCH", $"method={(reference.Chromaprint ? "chromaprint" : "spectral")} found={range is not null} start_ms={range?.Start} end_ms={range?.End}");
            return _skipperCatalog.Read(file, stamp).Match;
        }, key: file.Key + "\n" + reference.Id + "\n" + minutes, cancellationToken: cancellation);

    private void PrefetchNextSkipperEpisode(SkipperBinding binding, SkipperReference reference, int minutes, CancellationToken cancellation)
    {
        if (_currentIndex < 0 || binding.File.Season is null || StopAfterCurrentEpisode || RepeatCurrentMediaActive ||
            (_shufflePlayback && CanShuffleCurrentQueue))
            return;
        // Do not consume the shuffle RNG; use the same deterministic policy as auto-advance.
        var nextIndex = HasSeriesAutomaticPlaybackPolicy ? NextAllowedSeriesQueueIndex() : _currentIndex + 1;
        if (nextIndex < 0 || nextIndex >= Playlist.Count) return;
        var next = Playlist[nextIndex];
        if (next.IsNetwork || !CanAutomaticallyAdvanceTo(next.Location) ||
            !MpvPlayer.TryGetLocalFilePath(next.Location, out var path))
            return;
        // Use the same path/identity that playback will use. Do not guess a season from its title.
        var context = next.PlaybackContext;
        if (context is not { IsEpisode: true })
            return;
        var file = CreateSkipperFile(path, context, ResolvePlaybackChapterSkipSeries(context));
        if (!string.Equals(file.Season, binding.File.Season, StringComparison.OrdinalIgnoreCase) ||
            MediaLocationsMatch(file.Path, binding.File.Path))
            return;
        // A duration hint may be absent. The scanner is already bounded and never skips at EOF.
        var length = next.DurationMilliseconds > 0 ? next.DurationMilliseconds : long.MaxValue;
        _ = PrefetchAsync(file, length);

        async Task PrefetchAsync(SkipperFile upcoming, long duration)
        {
            try { await ScheduleSkipperMatch(upcoming, reference, duration, minutes, BackgroundWorkPriority.PlaybackPrefetch, cancellation); }
            catch (OperationCanceledException) { }
            catch (Exception error) when (IsSkipperIoError(error)) { TraceSkipperFailure("prefetch", error); }
        }
    }

    private string[] FindSkipperSeasonPeers(SkipperBinding binding, int limit = 2)
    {
        if (binding.File.Season is null || _currentPlaybackContext is not { SeasonNumber: > 0, EpisodeNumber: > 0 } current ||
            binding.Length < 2 * 60_000)
            return [];
        int currentSeason = current.SeasonNumber.Value;
        int currentEpisode = current.EpisodeNumber.Value;
        if (LocalEpisodeStructure.TryNumbers(binding.File.Path, out var localSeason, out var localEpisode))
            (currentSeason, currentEpisode) = (localSeason, localEpisode);
        if (currentSeason <= 0 || currentEpisode <= 0) return [];

        var peers = new Dictionary<int, string>();
        TryGetKnownPlaybackMetadata(binding.File.Path, out var currentMetadata);
        var library = FindOwningMediaLibrary(binding.File.Path, currentMetadata);
        // The official display season can join two broadcasts with different
        // openings and endings. Use the approved local members without
        // comparing their display numbering to the current file's numbering.
        if (FindApprovedPlaybackOrganization(current, library, currentMetadata) is { } approved)
            foreach (var member in approved.Tracking.Members)
            {
                if (!member.Present || member.Source.LocalSpecial || member.Assignment.Season <= 0 ||
                    member.Source.TmdbSeries != current.SeriesId ||
                    !MpvPlayer.TryGetLocalFilePath(member.Source.Path, out var path)) continue;
                AddLocalPeer(path, member.Source.TmdbSeason, member.Source.TmdbEpisode, verifyCachedSeries: true);
            }

        foreach (var item in Playlist.Skip(Math.Max(0, _currentIndex - 12)).Take(25))
        {
            if (!item.IsNetwork && item.PlaybackContext is { IsEpisode: true } context &&
                MpvPlayer.TryGetLocalFilePath(item.Location, out var path) &&
                string.Equals(ResolvePlaybackChapterSkipSeries(context), _playbackChapterSkipSeries, StringComparison.OrdinalIgnoreCase))
                AddLocalPeer(path, context.SeasonNumber, context.EpisodeNumber);
        }
        if (peers.Count < limit && library is not null)
            foreach (var item in GetLocalSeriesEntries(current.SeriesId ?? 0, binding.File.Path, library))
            {
                if (MpvPlayer.TryGetLocalFilePath(item.Path, out var path) &&
                    string.Equals(ChapterSkipSeriesKey(item.Path, item.Metadata, library), _playbackChapterSkipSeries, StringComparison.OrdinalIgnoreCase))
                    AddLocalPeer(path, item.Metadata.SeasonNumber ?? (item.Adapted ? null : item.SeasonNumber),
                        item.Metadata.EpisodeNumber ?? (item.Adapted ? null : item.EpisodeNumber));
            }
        return peers.OrderBy(pair => Math.Abs((long)pair.Key - currentEpisode)).ThenBy(pair => pair.Key)
            .Select(pair => pair.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();

        void AddLocalPeer(string path, int? declaredSeason, int? declaredEpisode, bool verifyCachedSeries = false)
        {
            if (declaredSeason == 0 || MediaLocationsMatch(path, binding.File.Path)) return;
            if (LocalEpisodeStructure.TryNumbers(path, out var parsedSeason, out var parsedEpisode))
                (declaredSeason, declaredEpisode) = (parsedSeason, parsedEpisode);
            if (declaredSeason != currentSeason || declaredEpisode is not > 0 || declaredEpisode == currentEpisode ||
                peers.ContainsKey(declaredEpisode.Value)) return;
            if (verifyCachedSeries && TryGetKnownPlaybackMetadata(path, out var cached) &&
                GetSeriesTmdbId(cached) is var id && id > 0 && id != current.SeriesId) return;
            peers.TryAdd(declaredEpisode.Value, path);
        }
    }

    private async Task<SkipperData?> LearnSkipperSeasonAsync(SkipperBinding binding, int minutes, CancellationToken cancellation)
    {
        var paths = FindSkipperSeasonPeers(binding);
        if (paths.Length < 2) return null;
        var sampleKey = minutes + "\n" + string.Join("\n", paths.Append(binding.File.Path).Order(StringComparer.OrdinalIgnoreCase));
        if (_skipperTriedSamples.Contains(sampleKey)) return null;
        var data = await _backgroundTaskScheduler.ScheduleAsync<SkipperData?>("player.skipper.learn",
            BackgroundWorkPriority.PlaybackCritical, BackgroundResource.Cpu, async token =>
            {
                var first = new SkipperFile("", paths[0], null);
                var second = new SkipperFile("", paths[1], null);
                if (binding.File.ReadStamp() is not { } mark || first.ReadStamp() is not { } firstMark ||
                    second.ReadStamp() is not { } secondMark || mark == firstMark || mark == secondMark || firstMark == secondMark)
                    return null;
                var stored = _skipperCatalog.Read(binding.File, mark);
                if (stored.Reference is not null || stored.Manual is not null) return stored;
                var window = minutes * 60_000L;
                var decodeLength = window + SkipperAudio.MaximumLearnedIntroMs + 4_000;
                var currentLength = Math.Min(binding.Length, decodeLength);
                SkipperAudio.LearnedIntro? intro;
                if (await SkipperAudio.TryReadChromaprintAsync(binding.File.Path, currentLength, token).ConfigureAwait(false) is { } music &&
                    await SkipperAudio.TryReadChromaprintAsync(first.Path, decodeLength, token).ConfigureAwait(false) is { } firstMusic &&
                    await SkipperAudio.TryReadChromaprintAsync(second.Path, decodeLength, token).ConfigureAwait(false) is { } secondMusic)
                {
                    intro = SkipperAudio.DiscoverChromaprint(music, firstMusic, secondMusic, window, binding.Length, token);
                    UiPerformanceTrace.Event("SKIPPER_AUDIO_LEARN", $"method=chromaprint found={intro is not null} start_ms={intro?.Range.Start} end_ms={intro?.Range.End}");
                }
                else
                {
                    var audio = await SkipperAudio.DecodeAsync(binding.File.Path, 0, currentLength, token).ConfigureAwait(false);
                    var a = await SkipperAudio.DecodeAsync(first.Path, 0, decodeLength, token).ConfigureAwait(false);
                    var b = await SkipperAudio.DecodeAsync(second.Path, 0, decodeLength, token).ConfigureAwait(false);
                    intro = SkipperAudio.Discover(audio, a, b, window, binding.Length, token);
                    UiPerformanceTrace.Event("SKIPPER_AUDIO_LEARN", $"method=spectral found={intro is not null} start_ms={intro?.Range.Start} end_ms={intro?.Range.End}");
                }
                if (intro is null || binding.File.ReadStamp() != mark || first.ReadStamp() != firstMark ||
                    second.ReadStamp() != secondMark)
                    return null;
                token.ThrowIfCancellationRequested();
                if (_skipperCatalog.TryLearnReference(binding.File, mark, intro) is { } reference)
                    _skipperCatalog.SaveMatch(binding.File, new SkipperMatch(reference.Id, mark, intro.Range, minutes));
                return _skipperCatalog.Read(binding.File, mark);
            }, cancellationToken: cancellation);
        if (_skipperTriedSamples.Count >= 128) _skipperTriedSamples.Clear();
        _skipperTriedSamples.Add(sampleKey);
        return data;
    }

    private SkipperRange? GetSkipperIntro(long length)
    {
        if (_skipperDraftStart is not null || _skipperBinding is null || !ReferenceEquals(_skipperBinding.Media, _currentMedia))
            return null;
        var range = _skipperData?.Manual?.Range;
        if (range is null && _chapterSkip.DetectByAudio == true && _skipperData?.Match?.Range is { } match &&
            match.Start <= SkipperAudio.OpeningLimitMs)
            range = match;
        return range?.IsValid(length) == true ? range : null;
    }

    private void AddSkipperMenu(ContextMenu menu)
    {
        if (CurrentSkipperBinding() is not null) AddTypedSkipperGroup(menu);
    }

    private void AddLegacyIntroMarking(MenuItem parent, SkipperBinding binding)
    {
        var mark = _skipperBinding is { } loaded && ReferenceEquals(loaded.Media, binding.Media)
            ? _skipperData?.Manual?.Range : null;
        var detected = GetSkipperIntro(binding.Length);
        var range = _skipperDraftStart is null ? mark ?? detected : null;
        var isReference = _skipperData?.Reference is { } reference &&
            string.Equals(binding.File.Key, reference.MediaKey, StringComparison.OrdinalIgnoreCase) &&
            mark == reference.Range;
        var submenu = new MenuItem { Header = MarkLabel(SkipperMarkKind.Intro) };
        submenu.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FuzeContextMenuItemStyle");
        parent.Items.Add(submenu);
        if (_skipperDraftStart is long draftStart)
            Add(LocalizationService.FormatKey("Playback.Skipper.Draft", SkipperMarkDialog.Format(draftStart)), false);
        else if (range is not null)
            Add(LocalizationService.FormatKey(mark is not null ? ManualRangeKey : DetectedRangeKey,
                SkipperMarkDialog.Format(range.Start), SkipperMarkDialog.Format(range.End)), false);
        Add(LocalizationService.GetKey("Playback.Skipper.MarkStart"), !_skipperBusy, () =>
        {
            if (!TryGetSkipperPosition(binding, out var position)) return;
            _skipperDraftStart = position;
            InvalidateChapterSkipPlan();
            ShowToast(LocalizationService.GetKey("Playback.Skipper.StartSet"));
        });
        Add(LocalizationService.GetKey("Playback.Skipper.MarkEnd"), !_skipperBusy && _skipperDraftStart is not null, () =>
        {
            if (_skipperDraftStart is not long first || !TryGetSkipperPosition(binding, out var last)) return;
            var proposed = new SkipperRange(first, last);
            if (!proposed.IsValid(_mediaPlayer.Length))
            { ShowToast(LocalizationService.GetKey("Playback.Skipper.InvalidRange")); return; }
            _ = SaveSkipperMarkAsync(binding, proposed);
        });
        if (_skipperDraftStart is not null)
            Add(LocalizationService.GetKey("Playback.Skipper.CancelDraft"), !_skipperBusy, () =>
            {
                _skipperDraftStart = null;
                InvalidateChapterSkipPlan();
            });
        Add(LocalizationService.GetKey("Playback.Skipper.Edit"), !_skipperBusy && range is not null, () =>
        {
            if (range is null || !IsCurrentSkipperBinding(binding)) return;
            var dialog = new SkipperMarkDialog(range, _mediaPlayer.Length);
            if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this)) == true && IsCurrentSkipperBinding(binding))
                _ = SaveSkipperMarkAsync(binding, dialog.Range);
        });
        Add(LocalizationService.GetKey("Playback.Skipper.Clear"), !_skipperBusy && mark is not null, () => _ = SaveSkipperMarkAsync(binding, null));
        if (mark is null && detected is not null && _skipperData?.Reference is { } detectedFrom)
            Add(LocalizationService.GetKey("Playback.Skipper.Ignore"), !_skipperBusy,
                () => _ = IgnoreSkipperDetectionAsync(binding, detectedFrom.Id));
        if (binding.File.Season is not null)
            Add(isReference ? LocalizationService.GetKey("Playback.Skipper.ActiveReference")
                    : _skipperData?.Reference is not null ? LocalizationService.GetKey("Playback.Skipper.ReplaceReference")
                    : LocalizationService.GetKey("Playback.Skipper.UseReference"),
                !_skipperBusy && !isReference && range is not null && mark is not null,
                () => { if (mark is not null) _ = SetSkipperReferenceAsync(binding, mark); });
        if (range is not null)
            Add(LocalizationService.GetKey("Playback.Skipper.Skip"),
                _mediaPlayer.Time >= range.Start && _mediaPlayer.Time < range.End, () =>
                {
                    if (TryGetSkipperPosition(binding, out var current) && current >= range.Start && current < range.End)
                        QueueSeek(range.End, immediate: true);
                });

        void Add(string label, bool enabled, Action? action = null)
        {
            var entry = new MenuItem { Header = label, IsEnabled = enabled };
            if (action is not null)
                entry.Click += (_, e) =>
                {
                    e.Handled = true;
                    Dispatcher.BeginInvoke(new Action(() => { if (IsCurrentSkipperBinding(binding)) action(); }),
                        DispatcherPriority.Background);
                };
            submenu.Items.Add(entry);
        }
    }

    private const string ManualRangeKey = "Playback.Skipper.ManualRange";
    private const string DetectedRangeKey = "Playback.Skipper.DetectedRange";

    private bool TryGetSkipperPosition(SkipperBinding binding, out long position)
    {
        position = _mediaPlayer.Time;
        return IsCurrentSkipperBinding(binding) && position >= 0 && position < _mediaPlayer.Length &&
            !_isSeeking && _pendingSeekTarget is null && _inFlightSeek is null;
    }

    private async Task SaveSkipperMarkAsync(SkipperBinding binding, SkipperRange? range)
    {
        if (_skipperBusy || !IsCurrentSkipperBinding(binding)) return;
        _skipperBusy = true;
        CancelSkipperScan();
        var revision = ++_skipperRevision;
        try
        {
            var data = await _backgroundTaskScheduler.Schedule("player.skipper.save", BackgroundWorkPriority.PlaybackCritical,
                BackgroundResource.Disk, token =>
                {
                    token.ThrowIfCancellationRequested();
                    var stamp = binding.File.ReadStamp() ?? throw new FileNotFoundException();
                    _skipperCatalog.SetMark(binding.File, stamp, range);
                    return _skipperCatalog.Read(binding.File, stamp);
                });
            if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding)) return;
            ApplySkipperData(data);
            _skipperDraftStart = null;
            ShowToast(range is null ? LocalizationService.GetKey("Playback.Skipper.Cleared")
                : LocalizationService.GetKey("Playback.Skipper.Saved"));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsSkipperIoError(error))
        {
            TraceSkipperFailure("save", error);
            if (revision == _skipperRevision && IsCurrentSkipperBinding(binding))
                ShowToast(LocalizationService.GetKey("Playback.Skipper.SaveFailed"));
        }
        finally { if (revision == _skipperRevision) _skipperBusy = false; }
    }

    private async Task SetSkipperReferenceAsync(SkipperBinding binding, SkipperRange range)
    {
        if (_skipperBusy || !IsCurrentSkipperBinding(binding)) return;
        var duration = range.End - range.Start;
        if (duration is < 13_000 or > MaximumChapterSkipMs)
        { ShowToast(LocalizationService.GetKey("Playback.Skipper.ReferenceDuration")); return; }
        _skipperBusy = true;
        var revision = _skipperRevision;
        ShowToast(LocalizationService.GetKey("Playback.Skipper.Analyzing"));
        try
        {
            var data = await _backgroundTaskScheduler.ScheduleAsync<SkipperData?>("player.skipper.reference",
                BackgroundWorkPriority.PlaybackCritical, BackgroundResource.Cpu, async token =>
                {
                    var stamp = binding.File.ReadStamp() ?? throw new FileNotFoundException();
                    var audio = await SkipperAudio.DecodeAsync(binding.File.Path, range.Start, duration, token).ConfigureAwait(false);
                    if (!SkipperAudio.CanUseReference(audio) || binding.File.ReadStamp() != stamp ||
                        !_skipperCatalog.SetReference(binding.File, stamp, range, audio))
                        return null;
                    return _skipperCatalog.Read(binding.File, stamp);
                });
            if (revision != _skipperRevision || !IsCurrentSkipperBinding(binding)) return;
            if (data?.Reference is not null)
            {
                ShowToast(LocalizationService.GetKey("Playback.Skipper.ReferenceSaved"));
                _skipperBusy = false;
                _ = LoadSkipperAsync(binding);
            }
            else ShowToast(LocalizationService.GetKey("Playback.Skipper.ReferenceFailed"));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsSkipperIoError(error))
        {
            TraceSkipperFailure("reference", error);
            if (revision == _skipperRevision && IsCurrentSkipperBinding(binding))
                ShowToast(error is FileNotFoundException { Message: "FFmpeg" }
                    ? LocalizationService.GetKey("Playback.Skipper.FfmpegMissing")
                    : LocalizationService.GetKey("Playback.Skipper.ReferenceFailed"));
        }
        finally { if (revision == _skipperRevision) _skipperBusy = false; }
    }

    private async Task IgnoreSkipperDetectionAsync(SkipperBinding binding, Guid referenceId)
    {
        if (_skipperBusy || !IsCurrentSkipperBinding(binding)) return;
        _skipperBusy = true;
        var revision = _skipperRevision;
        try
        {
            var data = await _backgroundTaskScheduler.Schedule("player.skipper.save", BackgroundWorkPriority.PlaybackCritical,
                BackgroundResource.Disk, token =>
                {
                    token.ThrowIfCancellationRequested();
                    var stamp = binding.File.ReadStamp() ?? throw new FileNotFoundException();
                    _skipperCatalog.SaveMatch(binding.File, new SkipperMatch(referenceId, stamp, null, Ignored: true));
                    return _skipperCatalog.Read(binding.File, stamp);
                });
            if (revision == _skipperRevision && IsCurrentSkipperBinding(binding))
            {
                ApplySkipperData(data);
                ShowToast(LocalizationService.GetKey("Playback.Skipper.Ignored"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsSkipperIoError(error))
        {
            TraceSkipperFailure("ignore", error);
            if (revision == _skipperRevision && IsCurrentSkipperBinding(binding))
                ShowToast(LocalizationService.GetKey("Playback.Skipper.SaveFailed"));
        }
        finally { if (revision == _skipperRevision) _skipperBusy = false; }
    }

    private static bool IsSkipperIoError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException;

    private static void TraceSkipperFailure(string phase, Exception error) =>
        UiPerformanceTrace.Event("SKIPPER_FAILED", $"phase={phase} reason={error.GetType().Name}");
}
