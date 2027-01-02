using System.IO;
using System.Windows;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private const string IncompleteCollectionFilter = LibraryDisplayFilterCatalog.IncompleteCollection;
    private readonly HashSet<int> _excludedIncompleteCollectionSeriesIds = [];
    private sealed record CollectionLocalFile(string Path, string Group, int SeriesId, int? Season, int? Episode,
        int EpisodeId, int AssociationVersion, string MediaType);
    private sealed record CollectionGroupCache(CollectionLocalFile[] Files, DateOnly Day,
        SeriesOrganizationOptions? Organization, SeriesCollectionResult Result);
    private readonly Dictionary<MediaLibraryData, Dictionary<string, CollectionGroupCache>> _collectionGroups = [];
    private HashSet<string> _incompleteCollectionGroups = new(StringComparer.OrdinalIgnoreCase);
    private object? _collectionFilesInput, _collectionMetadataInput;
    private MediaLibraryData? _collectionLibraryInput;
    private string? _collectionLibraryTypeInput;
    private DateOnly _collectionDay;
    private long _collectionRevision, _collectionInputRevision, _collectionOrganizationRevisionInput;
    private int _collectionGeneration;
    private CancellationTokenSource? _collectionCancellation;
    private FileSystemWatcher? _collectionWatcher;
    private bool _collectionRenderDeferredForPlayback;

    private void AddIncompleteCollectionAction(System.Windows.Controls.ContextMenu menu,
        TmdbMediaMetadata? metadata, MediaLibraryData library)
    {
        var seriesId = GetSeriesTmdbId(metadata);
        if (seriesId <= 0 || !LibraryDisplayFilterCatalog.AppliesToLibrary(IncompleteCollectionFilter, library.Type))
            return;
        var excluded = _excludedIncompleteCollectionSeriesIds.Contains(seriesId);
        AddConfiguredContextAction(menu, ContextActionIds.IncompleteCollectionToggle,
            LocalizationService.GetKey(excluded ? "Library.IncompleteCollection.Reinclude" : "Library.IncompleteCollection.Exclude"),
            () => Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => SetIncompleteCollectionExclusion(seriesId, !excluded))), iconActive: excluded);
    }

    private void SetIncompleteCollectionExclusion(int seriesId, bool excluded)
    {
        if (_isClosing) return;
        if (!(excluded ? _excludedIncompleteCollectionSeriesIds.Add(seriesId) :
            _excludedIncompleteCollectionSeriesIds.Remove(seriesId))) return;
        if (!PersistSession(preserveLocalState: true))
        {
            if (excluded) _excludedIncompleteCollectionSeriesIds.Remove(seriesId);
            else _excludedIncompleteCollectionSeriesIds.Add(seriesId);
            ShowToast(LocalizationService.GetKey("Library.IncompleteCollection.ExclusionSaveFailed"));
            return;
        }

        foreach (var library in _libraryRenderedSnapshots.Where(pair => pair.Value.FilterKey == IncompleteCollectionFilter)
                     .Select(pair => pair.Key).ToArray()) _libraryRenderedSnapshots.Remove(library);
        if (CurrentLibraryStatusFilterKey() == IncompleteCollectionFilter)
        {
            if (HasActiveVideoPlayback) _collectionRenderDeferredForPlayback = true;
            else if (_isLibraryHomeVisible && LibraryMediaDetailsPanel?.Visibility != Visibility.Visible)
                RenderFilteredLibraryItems(preserveScrollPosition: true);
        }
        ShowToast(LocalizationService.GetKey(excluded ? "Library.IncompleteCollection.Excluded" : "Library.IncompleteCollection.Reincluded"));
    }

    private HashSet<string> ApplyIncompleteCollectionExclusions(HashSet<string> incompleteGroups,
        IReadOnlyDictionary<string, string?> groups)
    {
        if (_excludedIncompleteCollectionSeriesIds.Count == 0 || incompleteGroups.Count == 0) return incompleteGroups;
        // This is a visibility preference, never evidence of ownership.
        // Keep cached completeness and the Missing-episodes view untouched.
        var visible = new HashSet<string>(incompleteGroups, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, group) in groups)
            if (group is not null && visible.Contains(group) &&
                _excludedIncompleteCollectionSeriesIds.Contains(GetSeriesTmdbId(_libraryMetadataByFile.GetValueOrDefault(path))))
                visible.Remove(group);
        return visible;
    }

    private void InitializeSeriesCollectionFilter()
    {
        try
        {
            // Watch the existing metadata root: the new derived subdirectory
            // need not exist yet, and startup does not create/read its files.
            _collectionWatcher = new FileSystemWatcher(StorageRootService.MetadataRoot, "*.json")
            { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            void Changed(string path)
            {
                if (string.Equals(Path.GetFileName(path), "tmdb-series-seasons.json", StringComparison.OrdinalIgnoreCase))
                    QueueKnownCollectionDefinitionsChanged();
                if (string.Equals(Path.GetDirectoryName(path), SeriesCollectionStore.DirectoryPath,
                        StringComparison.OrdinalIgnoreCase) && int.TryParse(Path.GetFileNameWithoutExtension(path), out var id))
                    QueueCollectionFactsChanged(id);
            }
            _collectionWatcher.Changed += (_, e) => Changed(e.FullPath);
            _collectionWatcher.Created += (_, e) => Changed(e.FullPath);
            _collectionWatcher.Deleted += (_, e) => Changed(e.FullPath);
            _collectionWatcher.Renamed += (_, e) => { Changed(e.OldFullPath); Changed(e.FullPath); };
            _collectionWatcher.Error += (_, _) => QueueCollectionFactsChanged(0);
            _collectionWatcher.EnableRaisingEvents = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { UiPerformanceTrace.Event("COLLECTION_WATCH_FAILED", error.ToString()); }
        Closed += (_, _) => { _collectionWatcher?.Dispose(); _collectionCancellation?.Cancel(); };
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _collectionDirtyIds = new();
    private int _collectionRefreshQueued;
    private void QueueCollectionFactsChanged(int seriesId)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted) return;
        _collectionDirtyIds[seriesId] = 0;
        if (Interlocked.Exchange(ref _collectionRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _collectionRefreshQueued, 0);
            var ids = _collectionDirtyIds.Keys.ToHashSet();
            foreach (var id in ids) _collectionDirtyIds.TryRemove(id, out _);
            foreach (var id in ids.Contains(0)
                         ? new[] { GetSeriesTmdbId(_libraryDetailMetadata) }.Where(id => id > 0) : ids.AsEnumerable())
                _ = RefreshOfficialSeriesCountsAsync(id);
            foreach (var cache in _collectionGroups.Values)
                foreach (var group in cache.Where(pair => ids.Contains(0) || pair.Value.Files.Any(file => ids.Contains(file.SeriesId)))
                             .Select(pair => pair.Key).ToArray()) cache.Remove(group);
            _collectionRevision++;
            foreach (var library in _libraryRenderedSnapshots.Where(pair => pair.Value.FilterKey == IncompleteCollectionFilter)
                         .Select(pair => pair.Key).ToArray()) _libraryRenderedSnapshots.Remove(library);
            // No offscreen grid rebuild while video is playing. Its next
            // normal render reads the invalidation, without touching playback.
            if (HasActiveVideoPlayback) _collectionRenderDeferredForPlayback = true;
            if (!_isClosing && !HasActiveVideoPlayback && _isLibraryHomeVisible &&
                CurrentLibraryStatusFilterKey() == IncompleteCollectionFilter)
                RenderFilteredLibraryItems(preserveScrollPosition: true);
        }));
    }

    private void InvalidateSeriesCollectionPaths(IReadOnlyCollection<string>? paths)
    {
        if (paths is not { Count: > 0 }) return;
        if (_selectedMediaLibrary is not null && _collectionGroups.TryGetValue(_selectedMediaLibrary, out var cache))
        {
            var changed = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var group in cache.Where(pair => pair.Value.Files.Any(file => changed.Contains(file.Path)))
                         .Select(pair => pair.Key).ToArray()) cache.Remove(group);
        }
        _collectionFilesInput = null;
    }

    private void InvalidateSeriesCollectionOrganization(MediaLibraryData library)
    {
        if (_libraryRenderedSnapshots.GetValueOrDefault(library)?.FilterKey == IncompleteCollectionFilter)
            _libraryRenderedSnapshots.Remove(library);
        if (CurrentLibraryStatusFilterKey() != IncompleteCollectionFilter) return;
        if (HasActiveVideoPlayback) _collectionRenderDeferredForPlayback = true;
        else if (_isLibraryHomeVisible) RenderFilteredLibraryItems(preserveScrollPosition: true);
    }

    private static Dictionary<string, RegularEpisode>? ResolveApprovedCollectionEpisodes(
        CollectionLocalFile[] members, SeriesOrganizationOptions? organization)
    {
        if (organization?.Reference is not { } reference) return null;
        var sources = members.Select(file => new SeriesOrganizationSource(file.Path, file.SeriesId, file.Season, file.Episode,
            SeriesPlaybackPolicy.Season(file.Path, file.Season) == 0,
            file.MediaType == "episode" ? file.EpisodeId : 0));
        // Reuse the verified organization, not the cosmetic folder rules. For a
        // legacy profile without saved file assignments, only exact IDs count.
        var pinned = organization.Tracking is not null ? organization : organization with
        { Tracking = new(string.Empty, string.Empty, reference.SeriesId, [], []) };
        var plan = SeriesOrganization.Build(sources, pinned);
        if (plan.Error is not null) return null;
        var official = reference.Episodes.ToDictionary(item => (item.Season, item.Episode));
        return plan.Entries.Where(item => official.ContainsKey((item.Season, item.Episode)))
            .ToDictionary(item => item.Path, item => official[(item.Season, item.Episode)], StringComparer.OrdinalIgnoreCase);
    }

    private HashSet<string> GetIncompleteCollectionGroups(Dictionary<string, string?> groups)
    {
        var library = _selectedMediaLibrary;
        var day = DateOnly.FromDateTime(DateTime.Today);
        if (library is null || !LibraryDisplayFilterCatalog.AppliesToLibrary(IncompleteCollectionFilter, library.Type))
            return [];
        var libraryType = library.Type;
        var organizationRevision = SeriesOrganizationStore.Revision;
        if (ReferenceEquals(_collectionFilesInput, _libraryAllFiles) &&
            ReferenceEquals(_collectionMetadataInput, _libraryMetadataByFile) &&
            ReferenceEquals(_collectionLibraryInput, library) && _collectionLibraryTypeInput == libraryType && _collectionDay == day &&
            _collectionInputRevision == _collectionRevision && _collectionOrganizationRevisionInput == organizationRevision)
            return _incompleteCollectionGroups;

        _collectionCancellation?.Cancel();
        _collectionCancellation?.Dispose();
        _collectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(ApplicationStartup.Cancellation);
        var token = _collectionCancellation.Token;
        var generation = ++_collectionGeneration;
        var sameLibrary = ReferenceEquals(_collectionLibraryInput, library);
        _collectionFilesInput = _libraryAllFiles;
        _collectionMetadataInput = _libraryMetadataByFile;
        _collectionLibraryInput = library;
        _collectionLibraryTypeInput = libraryType;
        _collectionDay = day;
        _collectionInputRevision = _collectionRevision;
        _collectionOrganizationRevisionInput = organizationRevision;
        var revision = _collectionRevision;
        var filesInput = _libraryAllFiles;
        var metadataInput = _libraryMetadataByFile;
        var files = groups.Where(pair => pair.Value is not null && !IsOtherSeasonFile(pair.Key) &&
            LibraryDisplayFilterCatalog.MatchesMedia(IncompleteCollectionFilter, libraryType,
                _libraryMetadataByFile.GetValueOrDefault(pair.Key))).Select(pair =>
        {
            var metadata = _libraryMetadataByFile.GetValueOrDefault(pair.Key);
            return new CollectionLocalFile(pair.Key, pair.Value!, GetSeriesTmdbId(metadata),
                metadata?.SeasonNumber, metadata?.EpisodeNumber, metadata?.TmdbId ?? 0,
                metadata?.EpisodeAssociationVersion ?? 0, metadata?.MediaType ?? "");
        }).ToArray();
        var localLibrary = new MediaLibraryData { Type = library.Type, Folders = [.. library.Folders] };
        var navigationId = library.NavigationId;
        var libraryKey = LibraryIndexStore.GetLibraryKey(library);
        var hasVerifiedOrganizations = SeriesOrganizationStore.Snapshot().Any(pair => pair.Value.Reference is not null);
        var previous = _collectionGroups.GetValueOrDefault(library) ?? new(StringComparer.OrdinalIgnoreCase);
        // Snapshot cache ownership before background evaluation; never mutate
        // a dictionary shared with a file watcher/UI continuation.
        var reusable = new Dictionary<string, CollectionGroupCache>(previous, StringComparer.OrdinalIgnoreCase);
        // Keep the last valid projection while rechecking this library; do
        // not flash an empty grid on each source-cache notification.
        var presentGroups = groups.Values.Where(group => group is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _incompleteCollectionGroups = sameLibrary
            ? _incompleteCollectionGroups.Where(presentGroups.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                var evaluated = await _backgroundTaskScheduler.ScheduleAsync("collection.filter",
                    BackgroundWorkPriority.Visible, BackgroundResource.Disk, async scheduledToken =>
                    {
                        var result = new Dictionary<string, CollectionGroupCache>(StringComparer.OrdinalIgnoreCase);
                        var source = new Dictionary<int, SeriesCollectionFacts?>();
                        Dictionary<int, CollectionSeasonDefinition[]>? knownDefinitions = null;
                        foreach (var group in files.GroupBy(file => file.Group, StringComparer.OrdinalIgnoreCase))
                        {
                            await _backgroundTaskScheduler.WaitForPlaybackBudgetAsync(scheduledToken).ConfigureAwait(false);
                            scheduledToken.ThrowIfCancellationRequested();
                            var members = group.ToArray();
                            var organization = hasVerifiedOrganizations ? members.Select(file =>
                                SeriesOrganizationStore.Get(SeriesOrganizationStore.ResolveKey(navigationId,
                                    libraryKey, group.Key, file.Path, file.SeriesId)))
                                .FirstOrDefault(candidate => candidate?.Reference is not null) : null;
                            if (reusable.TryGetValue(group.Key, out var cached) && cached.Day == day &&
                                ReferenceEquals(cached.Organization, organization) && cached.Files.SequenceEqual(members))
                            { result[group.Key] = cached; continue; }
                            var adapted = ResolveApprovedCollectionEpisodes(members, organization);
                            var owned = new List<RegularEpisode>();
                            var regularMembers = new List<CollectionLocalFile>();
                            var uncertainSeasons = new HashSet<int>();
                            var unknownLocalSeason = false;
                            foreach (var file in members)
                            {
                                // Local folders and S/E numbering are canonical;
                                // custom/bonus folders are not regular seasons.
                                var hasFolder = LocalEpisodeStructure.TrySeason(file.Path, out var folderSeason);
                                if (file.Season == 0 || hasFolder && folderSeason == 0 ||
                                    hasFolder && CollectionHasSpecialFolder(file.Path)) continue;
                                var approved = adapted?.GetValueOrDefault(file.Path);
                                if (approved is null && !hasFolder && GetCustomLocalSeasonFolder(file.Path, localLibrary, group.Key) is not null) continue;
                                var parsed = LocalEpisodeStructure.TryNumbers(file.Path, out var season, out var episode);
                                // Validated repository identities are authoritative.
                                // File names may corroborate them, never silently
                                // renumber an association to fill a missing slot.
                                var number = file.Season ?? (hasFolder ? folderSeason : parsed ? season : (int?)null);
                                var ep = file.Episode;
                                if (number is 0) continue;
                                regularMembers.Add(approved is null ? file : file with { SeriesId = organization!.Reference!.SeriesId });
                                try
                                {
                                    var physical = new FileInfo(file.Path);
                                    if (!physical.Exists || physical.Length <= 0) continue;
                                }
                                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                                { continue; } // Not a locally available/playable episode.
                                if (approved is not null)
                                {
                                    owned.Add(approved);
                                    continue;
                                }
                                var valid = number is > 0 && ep is >= 0 && file.AssociationVersion > 0 &&
                                    file.EpisodeId > 0 && file.EpisodeId != file.SeriesId &&
                                    file.MediaType.Equals("episode", StringComparison.OrdinalIgnoreCase) &&
                                    (!hasFolder || folderSeason == number) && (!parsed || season == number && episode == ep);
                                if (valid) owned.Add(new(number!.Value, ep!.Value, file.EpisodeId));
                                else if (number is > 0) uncertainSeasons.Add(number.Value);
                                else unknownLocalSeason = true;
                            }
                            // Prefer the regular association. A stale special
                            // association cannot change it. A series holding
                            // only specials may still have a known TV identity,
                            // but owns zero regular episodes, never N specials.
                            var ids = (regularMembers.Count > 0 ? regularMembers : members.AsEnumerable())
                                .Select(file => file.SeriesId).Where(id => id > 0).Distinct().ToArray();
                            SeriesCollectionFacts? facts = null;
                            if (ids.Length == 1 && !source.TryGetValue(ids[0], out facts))
                            {
                                facts = SeriesCollectionStore.Load(ids[0]);
                                if (facts?.DefinitionsComplete != true)
                                {
                                    Volatile.Write(ref _collectionUsesKnownDefinitions, 1);
                                    knownDefinitions ??= SeriesCollectionStore.ReadKnownDefinitions();
                                    facts = SeriesCollectionStore.WithKnownDefinitions(ids[0], facts, knownDefinitions.GetValueOrDefault(ids[0]));
                                }
                                source[ids[0]] = facts;
                            }
                            var state = SeriesCollectionCompleteness.Evaluate(facts, owned, ids.Length != 1, day,
                                uncertainSeasons, unknownLocalSeason);
                            result[group.Key] = new(members, day, organization, state);
                            UiPerformanceTrace.Event("COLLECTION_COMPLETENESS", $"group={group.Key} series={string.Join(',', ids)} state={state.State} owned={state.Owned} expected={state.Expected} exactExpected={state.ExpectedEpisodeSetComplete} missing={state.Missing} " +
                                $"known_seasons={string.Join(',', state.KnownRegularSeasons ?? [])} owned_seasons={string.Join(',', state.OwnedRegularSeasons ?? [])} missing_seasons={string.Join(',', state.MissingSeasons ?? [])} " +
                                $"missing_episodes={string.Join(',', (state.MissingEpisodes ?? []).Select(item => $"S{item.Season:D2}E{item.Episode:D2}"))} source={facts?.DefinitionSource} reason={state.Reason}");
                        }
                        return (Groups: result, Known: knownDefinitions);
                    }, cancellationToken: token);
                if (_isClosing || token.IsCancellationRequested || generation != _collectionGeneration ||
                    !string.Equals(library.Type, libraryType, StringComparison.Ordinal) ||
                    revision != _collectionRevision || organizationRevision != SeriesOrganizationStore.Revision ||
                    !ReferenceEquals(filesInput, _collectionFilesInput) ||
                    !ReferenceEquals(metadataInput, _collectionMetadataInput)) return;
                if (evaluated.Known is not null)
                    _knownCollectionFingerprints = evaluated.Known.ToDictionary(pair => pair.Key,
                        pair => SeriesCollectionStore.DefinitionFingerprint(pair.Value));
                _collectionGroups[library] = evaluated.Groups;
                _incompleteCollectionGroups = evaluated.Groups.Where(pair => pair.Value.Result.State == SeriesCollectionState.Incomplete)
                    .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (HasActiveVideoPlayback) _collectionRenderDeferredForPlayback = true;
                if (ReferenceEquals(library, _selectedMediaLibrary) && _isLibraryHomeVisible &&
                    !HasActiveVideoPlayback && CurrentLibraryStatusFilterKey() == IncompleteCollectionFilter)
                    RenderFilteredLibraryItems(preserveScrollPosition: true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { UiPerformanceTrace.Event("COLLECTION_FILTER_FAILED", error.ToString()); }
        }));
        return _incompleteCollectionGroups;
    }

    private static bool CollectionHasSpecialFolder(string path)
    {
        var directory = Directory.GetParent(path);
        for (var depth = 0; directory is not null && depth < 5; depth++, directory = directory.Parent)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(directory.Name,
                    @"^(?:OVAs?|OAVs?|Bonus|Extras?|Specials?|Spécial|Spéciaux|Speciaux|Spéciales?)(?=$|[\s._\-\[(])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return true;
            if (LocalEpisodeStructure.TrySeasonName(directory.Name, out var number)) return number == 0;
        }
        return false;
    }

    private void ResumeDeferredCollectionFilter()
    {
        if (!_collectionRenderDeferredForPlayback || HasActiveVideoPlayback || _isClosing) return;
        _collectionRenderDeferredForPlayback = false;
        if (_isLibraryHomeVisible && CurrentLibraryStatusFilterKey() == IncompleteCollectionFilter)
            Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => RenderFilteredLibraryItems(preserveScrollPosition: true)));
    }
}
