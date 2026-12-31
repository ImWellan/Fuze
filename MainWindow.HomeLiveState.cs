using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    // Catalog structure only. Progress/watched values are never copied here:
    // every projection reads WatchStateService / MediaRepository.LiveProgress.
    private (MediaLibraryData Library, string Path, TmdbMediaMetadata? Metadata,
        DateTime ActivityUtc, string GroupKey, bool IsSeries)[] _homeLiveSources = [];
    private (MediaLibraryData Library, string Path, TmdbMediaMetadata? Metadata,
        DateTime ActivityUtc, string GroupKey, bool IsSeries)[] _homePreparedLiveSources = [];
    private readonly Dictionary<string, List<int>> _homeLiveSourceIndices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<int>> _homeLiveSourceGroupIndices =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _homeLiveSourcesUsable;
    private string _homeLiveSourceConfiguration = string.Empty;
    private bool _homeWatchRefreshQueued;

    private bool IsLibraryHomePageVisible() => _isLibraryHomeVisible &&
        LibraryHome?.Visibility == Visibility.Visible &&
        !_isLibraryPlaylistsVisible && _selectedMediaLibrary is null &&
        LibraryMediaDetailsPanel?.Visibility != Visibility.Visible &&
        LibraryPersonDetailsPanel?.Visibility != Visibility.Visible &&
        LibraryFolderItemsPanel?.Visibility != Visibility.Visible &&
        LibraryHomeSectionsPanel is not null;

    private void WatchStateService_OnChanged(object? sender, WatchStateChange change)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
            return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => WatchStateService_OnChanged(sender, change)));
            return;
        }
        _homeViewModel.InvalidateWatchState(change.Path);
        // Invalidate even a small checkpoint while hidden: returning to Home
        // must use its latest saved position, not the last displayed milestone.
        Interlocked.Increment(ref _libraryHomeSnapshotSaveGeneration);
        if (!HomeViewModel.IsRelevantProgressChange(change,
                HasReachedStartedThreshold(change.PreviousPosition, change.PreviousDuration),
                HasReachedStartedThreshold(change.Position, change.Duration),
                HasReachedNextEpisodeWatchedThreshold(change.PreviousPosition, change.PreviousDuration),
                HasReachedNextEpisodeWatchedThreshold(change.Position, change.Duration)))
            return;

        QueueLibraryHomeWatchStateRefresh();
    }

    private void QueueLibraryHomeWatchStateRefresh()
    {
        // Hidden Home needs no card construction, source enumeration or disk
        // snapshot. The normal session checkpoint still persists the truth.
        if (_isClosing || !IsLibraryHomePageVisible() || _homeWatchRefreshQueued ||
            !_homeViewModel.HasPendingWatchChanges)
            return;
        _homeWatchRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _homeWatchRefreshQueued = false;
            if (!_isClosing && IsLibraryHomePageVisible())
                RefreshLibraryHomeSections("watch_state");
        }));
    }

    private void CaptureLibraryHomeLiveSources(
        IReadOnlyList<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> sources)
    {
        // Commit only a catalog whose matching projection was accepted.
        // A rejected partial preload / disk snapshot never replaces this
        // baseline. Local-only libraries do not need TMDB metadata to receive
        // valid progress changes over their already displayed structure.
        _homeLiveSources = sources.ToArray();
        _homeLiveSourcesUsable = true;
        _homeLiveSourceConfiguration = GetLibraryHomeConfigurationFingerprint();
        _homeLiveSourceIndices.Clear();
        _homeLiveSourceGroupIndices.Clear();
        for (var index = 0; index < _homeLiveSources.Length; index++)
        {
            var path = _homeLiveSources[index].Path;
            if (!_homeLiveSourceIndices.TryGetValue(path, out var indices))
                _homeLiveSourceIndices[path] = indices = [];
            indices.Add(index);
            var source = _homeLiveSources[index];
            var groupKey = GetLibraryHomeKey(source.Library) + "|" + source.GroupKey;
            if (!_homeLiveSourceGroupIndices.TryGetValue(groupKey, out var groupIndices))
                _homeLiveSourceGroupIndices[groupKey] = groupIndices = [];
            groupIndices.Add(index);
        }
    }

    private bool TryRefreshLibraryHomeWatchState(bool mobileOnly = false)
    {
        using var operation = UiPerformanceTrace.EnterUiOperation("home.watch-state-projection");
        if (!_homeViewModel.HasPendingWatchChanges ||
            !_homeLiveSourcesUsable ||
            (mobileOnly ? _mobileHomeSections ?? _libraryHomeLastRenderedSections
                        : _libraryHomeLastRenderedSections) is not { } previous ||
            !string.Equals(_homeLiveSourceConfiguration,
                GetLibraryHomeConfigurationFingerprint(), StringComparison.Ordinal))
            return false;

        var paths = _homeViewModel.PendingWatchPaths;
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (!_homeLiveSourceIndices.TryGetValue(path, out var indices))
                continue; // Not a member of an included Home library.
            foreach (var index in indices)
            {
                var source = _homeLiveSources[index];
                source.ActivityUtc = _libraryMediaProgress.TryGetValue(path, out var progress)
                    ? progress.UpdatedUtc : DateTime.MinValue;
                _homeLiveSources[index] = source;
                var libraryKey = GetLibraryHomeKey(source.Library);
                libraries.Add(libraryKey);
                groups.Add(libraryKey + "|" + source.GroupKey);
            }
        }
        if (groups.Count == 0)
        {
            if (!mobileOnly) _homeViewModel.AcceptWatchState(paths);
            return true;
        }

        UpdateLibraryHomeProgressFingerprints(groups
            .SelectMany(group => _homeLiveSourceGroupIndices[group])
            .Select(index => _homeLiveSources[index]), replaceAll: false);
        var next = new List<LibraryHomeSnapshotSection>();
        foreach (var configuration in _homeSections.Where(item => item.Enabled))
        {
            var oldSection = previous.FirstOrDefault(item => item.Id == configuration.Id);
            var libraryAffected = configuration.LibraryKeys.Count == 0 ||
                configuration.LibraryKeys.Any(libraries.Contains);
            var stateDeterminesMembership = configuration.HideWatched ||
                configuration.SortCriterion == "Dernière lecture" ||
                configuration.Id is "Continue" or "RecentlyWatched" or
                    "SeriesStarted" or "NextEpisodes" or "Unwatched" or "Playlist";
            if (libraryAffected && stateDeterminesMembership)
            {
                // Reuse existing section policy, including top-N, next episode,
                // smart playlists and user sorting. No SQL/directory rescan.
                AddSnapshotSection(configuration.Id,
                    HomeSectionSettingsCatalog.Title(configuration.Id),
                    BuildConfiguredHomeSection(configuration, _homeLiveSources), next);
                continue;
            }
            if (oldSection is null)
                continue;
            var section = CloneLibraryHomeSnapshotSections([oldSection])[0];
            foreach (var entry in section.Entries)
            {
                if (!_homeLiveSourceIndices.TryGetValue(entry.Path, out var indices))
                    continue;
                var index = indices.FirstOrDefault(candidate => string.Equals(
                    GetLibraryHomeKey(_homeLiveSources[candidate].Library),
                    entry.LibraryKey, StringComparison.OrdinalIgnoreCase), -1);
                if (index < 0)
                    continue;
                var source = _homeLiveSources[index];
                if (!groups.Contains(entry.LibraryKey + "|" + source.GroupKey))
                    continue;
                entry.CardState = GetLibraryHomeCardState(entry.Path, source.Library);
                entry.RenderFingerprint = GetLibraryHomeEntryFingerprint(new(
                    source.Library, entry.Path, entry.Metadata, entry.ActivityUtc,
                    entry.SourcePath,
                    Enum.TryParse<LibrarySelectionKind>(entry.SelectionKind, out var kind)
                        ? kind : LibrarySelectionKind.Media,
                    entry.SeriesTmdbId, entry.SeasonNumber));
            }
            next.Add(section);
        }

        if (mobileOnly)
        {
            _mobileHomeSections = CloneLibraryHomeSnapshotSections(next);
            return true;
        }

        // The renderer reconciles existing panels/cards and retains images and
        // horizontal offsets. Unaffected cards retain their exact instances.
        var verticalOffset = LibraryHomeSectionsScrollViewer?.VerticalOffset ?? 0;
        _homeConfiguredEmptyAllowed = next.Count == 0;
        RenderLibraryHomeSections(next, watchStateOnly: true);
        LibraryHomeSectionsScrollViewer?.ScrollToVerticalOffset(verticalOffset);
        _homeViewModel.AcceptWatchState(paths);
        // Only the session state needs immediate persistence. Re-statting all
        // Home artwork/media files here would compete with active playback.
        // The existing close/structural snapshot path saves the derived view.
        UiPerformanceTrace.Event("HOME_WATCH_STATE_APPLIED",
            $"paths={paths.Length} groups={groups.Count} sections={next.Count}");
        return true;
    }

    private bool TryUpdateLibraryHomeWatchCard(Button card, LibraryHomeMediaEntry entry)
    {
        // Keep the button, hover/focus/selection and decoded poster. A change
        // of destination still goes through the normal shared card renderer.
        if (card.Tag is not LibraryHomeMediaEntry previous ||
            !string.Equals(previous.SourcePath, entry.SourcePath,
                StringComparison.OrdinalIgnoreCase) ||
            previous.SelectionKind != entry.SelectionKind ||
            previous.SeriesTmdbId != entry.SeriesTmdbId ||
            previous.SeasonNumber != entry.SeasonNumber ||
            card.Content is not StackPanel content)
            return false;
        var surface = content.Children.OfType<Border>()
            .Select(border => border.Child).OfType<Grid>()
            .FirstOrDefault(grid => grid.Children.OfType<Border>()
                .Any(border => border.Uid == "LibraryPosterImageHost"));
        if (surface is null)
            return false;
        foreach (var overlay in surface.Children.OfType<FrameworkElement>()
                     .Where(child => child.Tag is "LibraryViewedBadge" or
                         "LibraryProgressOverlay").ToArray())
            surface.Children.Remove(overlay);
        AddLibraryProgressOverlay(surface, entry.Path, card.Width,
            entry.Library, entry.CardState);
        card.Tag = entry;
        return true;
    }
}
