using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private void ShowLibraryHomeContent(bool prepareInitialLayout = false)
    {
        ShowLibraryHomeContentCore(prepareInitialLayout);
        _navigationLocalGenre = null;
        UpdateLibraryGenrePresentation();
        QueueDisplayedNavigationCapture();
    }

    private void ShowLibraryPlaylistsContent()
    {
        if (_selectedMediaLibrary is not null && !_libraryItemBatchRenderInProgress)
            CaptureLibraryRenderedSnapshot(_selectedMediaLibrary);
        ShowLibraryPlaylistsContentCore();
        _navigationLocalGenre = null;
        UpdateLibraryGenrePresentation();
        QueueDisplayedNavigationCapture();
    }

    private void ShowLibraryMediaDetails(string path, TmdbMediaMetadata? metadata)
    {
        ShowLibraryMediaDetailsCore(path, metadata);
        _libraryGenreRequestGeneration++; // invalidate a pending genre request from another fiche
        UpdateLibraryGenrePresentation();
        QueueDisplayedNavigationCapture();
    }

    private bool _navigationCaptureQueued;
    private ScrollViewer? _navigationPendingScrollViewer;
    private LibraryNavigationState? _navigationPendingScroll;
    private readonly Dictionary<string, string?> _navigationMediaIds =
        new(StringComparer.OrdinalIgnoreCase);

    private string? NavigationMediaId(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return _navigationMediaIds.GetValueOrDefault(path);
    }

    private LibraryNavigationState CaptureCurrentLibraryNavigationState()
    {
        var person = LibraryPersonDetailsPanel?.Visibility == Visibility.Visible;
        var detail = LibraryMediaDetailsPanel?.Visibility == Visibility.Visible &&
            !string.IsNullOrWhiteSpace(_libraryDetailMediaPath);
        var page = person ? NavigationPage.Person : detail
            ? _librarySeriesEpisodesPageVisible ? NavigationPage.Season : NavigationPage.Media
            : _isLibraryPlaylistsVisible
                ? _selectedCustomPlaylist is null ? NavigationPage.Playlists : NavigationPage.Playlist
                : _selectedMediaLibrary is null ? NavigationPage.Home : NavigationPage.Library;
        var path = person ? _libraryPersonSourceMediaPath : detail ? _libraryDetailMediaPath : null;
        var library = person ? _libraryPersonSourceLibrary : _selectedMediaLibrary;
        var seriesId = detail || person ? GetSeriesTmdbId(_libraryDetailMetadata) : 0;
        // An episode detail is distinguished from the series presentation even
        // though both are backed by the same persisted episode metadata.
        if (page == NavigationPage.Media && _libraryDetailMetadata?.EpisodeNumber is >= 0 &&
            !IsSeriesMedia(_libraryDetailMetadata, library)) page = NavigationPage.Episode;
        var title = page switch
        {
            NavigationPage.Home => LocalizationService.Get("Accueil"),
            NavigationPage.Library => (library?.Name ?? LocalizationService.Get("Accueil")) +
                (string.IsNullOrEmpty(_navigationLocalGenre) ? "" : " — " + _navigationLocalGenre),
            NavigationPage.Playlists => LocalizationService.Get("Playlists"),
            NavigationPage.Playlist => (_selectedCustomPlaylist?.Name ?? "Playlist") + " — Playlist",
            NavigationPage.Person => LibraryPersonNameText.Text + " — Acteur",
            NavigationPage.Season => $"Saison {_librarySelectedSeasonNumber} — {LibraryDetailTitleText.Text}",
            NavigationPage.Episode => $"Épisode {_libraryDetailMetadata?.EpisodeNumber} — {LibraryDetailTitleText.Text}",
            _ => LibraryDetailTitleText.Text
        };
        var scroll = NavigationScrollViewer(page);
        string? focusPath = null;
        for (DependencyObject? current = Keyboard.FocusedElement as DependencyObject;
             current is not null; current = current is Visual ? VisualTreeHelper.GetParent(current) : null)
        {
            if (current is Button button && TryResolveLibraryCardAction(button.Tag,
                    out var focused, out _, out _))
            { focusPath = focused; break; }
        }
        var requestedIds = _librarySelectedMedia.Keys.Concat(new[] { path, focusPath }
                .OfType<string>()).Where(candidate => !_navigationMediaIds.ContainsKey(candidate))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (requestedIds.Length > 0)
            foreach (var pair in _mediaRepository.ReadNavigationMediaIds(requestedIds))
                if (!string.IsNullOrEmpty(pair.Value)) _navigationMediaIds[pair.Key] = pair.Value;
        return new LibraryNavigationState
        {
            Page = page,
            LibraryKey = library is null ? null : _navigationService.GetLibraryIdentity(library),
            DetailPath = path,
            MediaId = NavigationMediaId(path),
            SeriesId = seriesId,
            SeasonNumber = page == NavigationPage.Season ? _librarySelectedSeasonNumber :
                page == NavigationPage.Episode ? _libraryDetailMetadata?.SeasonNumber : null,
            EpisodeNumber = page == NavigationPage.Episode ? _libraryDetailMetadata?.EpisodeNumber : null,
            PersonId = person ? _libraryPersonTmdbId : 0,
            PlaylistId = page == NavigationPage.Playlist ? _selectedCustomPlaylist?.Id : null,
            Title = title,
            VerticalOffset = scroll?.VerticalOffset ?? 0,
            HorizontalOffset = scroll?.HorizontalOffset ?? 0,
            Filter = page == NavigationPage.Playlist ? _customPlaylistMediaStatusKey : CurrentLibraryStatusFilterKey(),
            Sort = page == NavigationPage.Playlists ? _customPlaylistOverviewSortKey :
                page == NavigationPage.Playlist ? _customPlaylistSortKey : CurrentLibrarySortKey(),
            Descending = page == NavigationPage.Playlists ? _customPlaylistOverviewSortDescending :
                page == NavigationPage.Playlist ? _customPlaylistSortDescending : _librarySortDescending,
            FilterValue = page == NavigationPage.Playlist ? _customPlaylistMediaFilterValue :
                page == NavigationPage.Library && CurrentLibrarySortKey() == "Genre" ? null : LibraryFilterValueCombo?.SelectedItem as string,
            LocalGenre = page is NavigationPage.Library or NavigationPage.Media or NavigationPage.Season or NavigationPage.Episode or NavigationPage.Person
                ? _libraryGenreView?.ForLibrary(library is null ? null : NavigationService.EnsureLibraryIdentity(library)) : null,
            GridView = _libraryUsesGridView,
            Columns = _libraryGridColumns,
            PlaylistView = page == NavigationPage.Playlist ? _customPlaylistMediaDisplayMode : _playlistDisplayMode,
            PersonFilter = (LibraryPersonKnownForFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all",
            BiographyExpanded = person && _biographyDisclosure.Expanded,
            SynopsisExpanded = !person && _synopsisDisclosure.Expanded,
            SelectionScope = _librarySelectionScope,
            Selection = _librarySelectedMedia.Values.Select(entry => new NavigationSelection(
                NavigationMediaId(entry.Path), entry.Path, _navigationService.GetLibraryIdentity(entry.Library),
                (int)entry.Kind, entry.SeriesTmdbId, entry.SeasonNumber)).ToArray(),
            SelectedPlaylists = _librarySelectedPlaylists.ToArray(),
            FocusedMediaPath = focusPath,
            FocusedMediaId = NavigationMediaId(focusPath)
        };
    }

    private ScrollViewer? NavigationScrollViewer(NavigationPage page) => page switch
    {
        NavigationPage.Home => LibraryHomeSectionsScrollViewer,
        NavigationPage.Person => LibraryPersonDetailsScrollViewer,
        NavigationPage.Media or NavigationPage.Season or NavigationPage.Episode => LibraryMediaDetailsScrollViewer,
        NavigationPage.Playlist => _customPlaylistMediaDisplayMode == "list"
            ? LibraryPlaylistMediaListScrollViewer : LibraryPlaylistMediaGridScrollViewer,
        NavigationPage.Playlists => _playlistDisplayMode == "list" ? LibraryPlaylistsListScrollViewer :
            _playlistDisplayMode == "row" ? LibraryPlaylistsRowScrollViewer : LibraryPlaylistsCardsScrollViewer,
        _ => FindScrollViewer(LibraryFolderItemsPanel)
    };

    // Called before leaving and after displaying a destination. Coalesce the
    // synchronous intermediary layouts (e.g. playlist overview -> playlist).
    private void PushCurrentLibraryNavigationState()
    {
        CancelNavigationScrollRestoration();
        if (_navigationService.IsRestoring || !_isLibraryHomeVisible) return;
        CaptureDisplayedNavigation();
    }

    private void QueueDisplayedNavigationCapture()
    {
        if (_navigationService.IsRestoring || _navigationCaptureQueued || _isClosing) return;
        _navigationCaptureQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _navigationCaptureQueued = false;
            if (!_isClosing && _isLibraryHomeVisible && !_navigationService.IsRestoring)
                CaptureDisplayedNavigation();
        }));
    }

    private void CaptureDisplayedNavigation()
    {
        try
        {
            var state = CaptureCurrentLibraryNavigationState();
            _navigationService.CaptureDisplayed(state);
            UiPerformanceTrace.Event("NAV_STATE_CAPTURED",
                $"entry={_navigationService.Current?.Id} page={state.Page} media_id={state.MediaId} scroll={state.VerticalOffset:0.0}");
        }
        catch (Exception error)
        { UiPerformanceTrace.Event("NAV_RESTORE_FAILED", $"phase=capture error={error}"); }
        UpdateLibraryNavigationBackButton();
    }

    private void UpdateLibraryNavigationBackButton()
    {
        if (LibraryDetailBackButton is null || LibraryDetailForwardButton is null ||
            LibraryNavigationHistoryButton is null) return;
        LibraryDetailBackButton.Visibility = Visibility.Visible;
        LibraryDetailBackButton.IsEnabled = !_navigationService.IsRestoring && _navigationService.CanGoBack;
        LibraryDetailForwardButton.IsEnabled = !_navigationService.IsRestoring && _navigationService.CanGoForward;
        UpdateNavigationHistoryAvailability();
        SynchronizeNavigationHistoryMenu();
        UpdateLibraryNavigationActiveItem();
    }

    private async void LibraryDetailBackButton_OnClick(object sender, RoutedEventArgs e)
    { e.Handled = true; await NavigateHistoryAsync(-1); }
    private async void LibraryDetailForwardButton_OnClick(object sender, RoutedEventArgs e)
    { e.Handled = true; await NavigateHistoryAsync(1); }

    private void LibraryNavigationHistoryButton_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenNavigationHistoryMenu();
    }

    private async Task NavigateHistoryAsync(int direction, Guid? id = null, NavigationDestinationKey? recentIdentity = null)
    {
        if (_isClosing || _navigationService.IsRestoring) return;
        PushCurrentLibraryNavigationState();
        var target = recentIdentity is not null ? _navigationService.BeginRestoreRecent(recentIdentity)
            : _navigationService.BeginRestore(direction, id);
        if (target is null) return;
        var interaction = UiPerformanceTrace.BeginInteraction("navigation.history",
            GetNavigationPerformanceScreen() ?? "unknown", $"entry={target.Id}");
        UpdateLibraryNavigationBackButton();
        try
        {
            var valid = await RestoreLibraryNavigationStateAsync(target.State);
            var displayed = CaptureCurrentLibraryNavigationState();
            if (!valid || !_navigationService.CommitRestore(displayed))
                _navigationService.RejectRestore(displayed);
            UiPerformanceTrace.Event("NAV_STATE_RESTORED",
                $"entry={_navigationService.Current?.Id} page={displayed.Page} valid={valid}");
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("NAV_RESTORE_FAILED", $"entry={target.Id} error={error}");
            CancelNavigationScrollRestoration();
            // Never keep a cursor pointing at an unrendered or half-built page.
            try { ShowLibraryHomeContent(); }
            catch (Exception fallbackError)
            {
                UiPerformanceTrace.Event("NAV_RESTORE_FAILED", $"phase=home_fallback error={fallbackError}");
                // Last-resort presentation only: leave business data intact.
                _selectedMediaLibrary = null;
                _isLibraryPlaylistsVisible = false;
                LibraryMediaDetailsPanel.Visibility = Visibility.Collapsed;
                LibraryPersonDetailsPanel.Visibility = Visibility.Collapsed;
                LibraryPlaylistsPanel.Visibility = Visibility.Collapsed;
                LibraryFolderItemsPanel.Visibility = Visibility.Collapsed;
                LibraryHomeSectionsScrollViewer.Visibility = Visibility.Visible;
                LibraryContentEmptyState.Visibility = Visibility.Visible;
                LibraryContentTitleText.Text = LocalizationService.Get("Accueil");
                LibraryNoMediaText.Text = LocalizationService.Get("Cette page n’a pas pu être restaurée.");
                LibraryNoMediaDescription.Text = LocalizationService.Get("Vous pouvez ouvrir une autre page depuis la Bibliothèque.");
            }
            _navigationService.RejectRestore(new LibraryNavigationState { Page = NavigationPage.Home });
            ShowToast("Cette page n’est plus disponible. Retour à l’Accueil.");
        }
        finally
        {
            UpdateLibraryNavigationBackButton();
            UiPerformanceTrace.Reaction(interaction);
            UiPerformanceTrace.RenderAndInteractive(interaction, Dispatcher);
        }
    }

    private MediaLibraryData? NavigationLibrary(string? key) =>
        _navigationService.ResolveLibrary(key, _mediaLibraries);

    private async Task<bool> RestoreLibraryNavigationStateAsync(LibraryNavigationState state)
    {
        if (!_isLibraryHomeVisible) EnterLibraryHome();
        var library = NavigationLibrary(state.LibraryKey);
        if (state.LibraryKey is not null && library is null)
        { ShowLibraryHomeContent(); return false; }

        _libraryUsesGridView = state.GridView;
        _libraryGridColumns = Math.Clamp(state.Columns, LibraryGridColumnsMinimum, LibraryGridColumnsMaximum);
        _playlistGridColumns = _libraryGridColumns;
        if (state.Page is NavigationPage.Playlists or NavigationPage.Playlist)
        {
            ShowLibraryPlaylistsContent();
            if (state.Page == NavigationPage.Playlist)
            {
                var playlist = _customPlaylists.FirstOrDefault(item => item.Id == state.PlaylistId);
                if (playlist is null) return false; // overview is the safe fallback
                OpenCustomPlaylistDetails(playlist);
                _customPlaylistSortKey = state.Sort;
                _customPlaylistSortDescending = state.Descending;
                _customPlaylistMediaStatusKey = state.Filter;
                _customPlaylistMediaFilterValue = state.FilterValue;
                _customPlaylistMediaDisplayMode = state.PlaylistView == "list" ? "list" : "grid";
                UpdateCustomPlaylistMediaFilterControls();
                UpdateCustomPlaylistMediaViewControls();
                RefreshCustomPlaylistMediaCards();
            }
            else
            {
                _customPlaylistOverviewSortKey = state.Sort;
                _customPlaylistOverviewSortDescending = state.Descending;
                _playlistDisplayMode = state.PlaylistView is "list" or "row" ? state.PlaylistView : "grid";
                UpdatePlaylistOverviewSortControls();
                UpdatePlaylistDisplayControls(refresh: true);
            }
        }
        else if (state.Page == NavigationPage.Home)
            ShowLibraryHomeContent();
        else
        {
            // Resolve stable identity and current metadata from the repository,
            // never from a saved ViewModel or a navigation snapshot payload.
            var resolved = await RunScheduled(() =>
            {
                var path = !string.IsNullOrEmpty(state.MediaId)
                    ? _mediaRepository.FindPath(state.MediaId) : state.DetailPath;
                var metadata = string.IsNullOrEmpty(path) ? null :
                    _mediaRepository.LoadForFiles([path]).GetValueOrDefault(path);
                var person = state.Page == NavigationPage.Person
                    ? _mediaRepository.LoadPerson(state.PersonId, _interfaceLanguage)?.Person : null;
                return (Path: path, Metadata: metadata, Person: person,
                    Exists: !string.IsNullOrEmpty(path) && File.Exists(path));
            }, BackgroundResource.Sql, BackgroundWorkPriority.Interaction);
            if (_isClosing) return false;
            if (library is not null)
            {
                // Only local data is needed: never await network enrichment,
                // rescan or reconciliation just to restore a fiche or season.
                if (state.Page == NavigationPage.Library)
                    await RestoreNavigationLibraryAsync(library, state);
                else
                {
                    if (!ReferenceEquals(_selectedMediaLibrary, library) || _libraryAllFiles.Length == 0)
                        await RestoreNavigationLibraryAsync(library, state);
                }
            }
            else ShowLibraryHomeContent();
            if (_isClosing || library is not null && !_mediaLibraries.Contains(library)) return false;

            if (state.Page != NavigationPage.Library)
            {
                SetLibraryGenreState(library, NavigationGenre(state));
                if (!resolved.Exists && state.Page != NavigationPage.Person)
                {
                    if (library is not null) await RestoreNavigationLibraryAsync(library, state);
                    return false;
                }
                // A refreshed copy of the same series must not leave its season
                // overlay visible when the target is the series detail.
                CloseLibraryPersonDetails(restoreMediaDetail: false);
                ResetLibraryMediaSelection();
                SetLibrarySeriesEpisodesPage(false);
                if (resolved.Exists && resolved.Path is not null)
                {
                    ShowLibraryMediaDetails(resolved.Path, resolved.Metadata);
                    _synopsisDisclosure.RestoreExpanded(state.SynopsisExpanded);
                }
                if (state.Page == NavigationPage.Season)
                {
                    var seriesId = GetSeriesTmdbId(_libraryDetailMetadata);
                    if (seriesId <= 0 || state.SeasonNumber is null || state.SeasonNumber < 0) return false;
                    OpenLibrarySeriesEpisodesPage(seriesId, state.SeasonNumber.Value);
                }
                else if (state.Page == NavigationPage.Person)
                {
                    var cast = resolved.Metadata?.Cast?.FirstOrDefault(member => member.TmdbId == state.PersonId);
                    if (resolved.Person is null && cast is null)
                    {
                        if (library is not null) await RestoreNavigationLibraryAsync(library, state);
                        else ShowLibraryHomeContent();
                        return false;
                    }
                    if (!resolved.Exists)
                    {
                        HideLibraryMediaDetails();
                        _libraryDetailMediaPath = null;
                        _libraryDetailMetadata = null;
                    }
                    LibraryCastButton_OnClick(new Button
                    {
                        Tag = cast ?? new TmdbCastMemberMetadata
                        {
                            TmdbId = state.PersonId,
                            Name = resolved.Person!.Name,
                            ProfileLocalPath = resolved.Person.ProfileLocalPath
                        }
                    }, new RoutedEventArgs());
                    if (resolved.Person is not null)
                        UpdateLibraryPersonDetails(resolved.Person, _libraryPersonViewGeneration);
                    RestoreNavigationPersonPresentation(state);
                }
            }
        }
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (_isClosing) return false;
        if (state.Selection.Any(item => !string.IsNullOrEmpty(item.MediaId)) ||
            !string.IsNullOrEmpty(state.FocusedMediaId))
        {
            // Resolve only selected identities, never issue one SQL lookup for
            // every card merely to find a few selected items.
            state = await RunScheduled(() => state with
            {
                Selection = state.Selection.Select(item => item with
                {
                    Path = !string.IsNullOrEmpty(item.MediaId)
                        ? _mediaRepository.FindPath(item.MediaId) ?? "" : item.Path
                }).ToArray(),
                FocusedMediaPath = !string.IsNullOrEmpty(state.FocusedMediaId)
                    ? _mediaRepository.FindPath(state.FocusedMediaId) : state.FocusedMediaPath
            }, BackgroundResource.Sql, BackgroundWorkPriority.Interaction);
        }
        RestoreNavigationSelection(state);
        RestoreNavigationScroll(state);
        return true;
    }

    private async Task RestoreNavigationLibraryAsync(MediaLibraryData library, LibraryNavigationState state)
    {
        // A history restoration is read-only: do not run the normal rescan's
        // repairs/migrations or write library preferences just to revisit it.
        var current = ReferenceEquals(_selectedMediaLibrary, library) && _libraryFileCache.ContainsKey(library)
            ? (Files: _libraryAllFiles, Metadata: _libraryMetadataByFile)
            : await RunScheduled(() => ReadLibraryNavigationSnapshot(library), BackgroundResource.Sql, BackgroundWorkPriority.Interaction);
        if (_isClosing) return;
        if (!_mediaLibraries.Contains(library)) { ShowLibraryHomeContent(); return; }
        if (_selectedMediaLibrary is not null && !_libraryItemBatchRenderInProgress)
            CaptureLibraryRenderedSnapshot(_selectedMediaLibrary);
        ResetLibraryMediaSelection();
        HideLibraryMediaDetails();
        _selectedMediaLibrary = library;
        SetLibraryGenreState(library, NavigationGenre(state));
        _isLibraryPlaylistsVisible = false;
        _libraryRefreshGeneration++;
        _libraryRenderGeneration++;
        _libraryItemBatchRenderInProgress = false;
        _libraryAllFiles = current.Files;
        _libraryFileCache[library] = current.Files;
        _libraryMetadataByFile = current.Metadata;
        _libraryPreloadSnapshots[library] = new LibraryPreloadSnapshot(current.Files, current.Metadata);
        UpdateLibraryGenrePresentation();
        LibraryContentSubtitleText.Visibility = Visibility.Collapsed;
        LibraryPlaylistsPanel.Visibility = Visibility.Collapsed;
        LibraryHomeSectionsScrollViewer.Visibility = Visibility.Collapsed;
        LibraryFilterBar.Visibility = Visibility.Visible;
        LibraryFolderItemsPanel.Visibility = Visibility.Visible;
        SetLibraryPlaylistsHeaderControlsVisible(false);
        UpdateLibraryViewModeControls();
        UpdateLibraryNavigationActiveItem();
        RefreshAssociatedLibraryPlaylists();
        RestoreNavigationLibraryFilters(state);
        QueueLibraryAvailabilitySummary(library, current.Files);
    }

    private void RestoreNavigationLibraryFilters(LibraryNavigationState state)
    {
        // History restores destination/scroll/value context, never a private
        // display/sort preference for the library being revisited.
        ApplyGlobalLibraryFilterControls(state);
        RenderFilteredLibraryItems();
    }

    private void RestoreNavigationPersonPresentation(LibraryNavigationState state)
    {
        LibraryPersonKnownForFilter.SelectedItem = LibraryPersonKnownForFilter.Items
            .OfType<ComboBoxItem>().FirstOrDefault(item => (item.Tag as string) == state.PersonFilter)
            ?? LibraryPersonKnownForFilter.Items.OfType<ComboBoxItem>().FirstOrDefault();
        _biographyDisclosure.RestoreExpanded(state.BiographyExpanded);
    }

    private void RestoreNavigationSelection(LibraryNavigationState state)
    {
        ResetLibraryMediaSelection();
        foreach (var id in state.SelectedPlaylists.Where(id => _customPlaylists.Any(item => item.Id == id)))
            _librarySelectedPlaylists.Add(id);
        var ordered = state.Page == NavigationPage.Playlist ? BuildCustomPlaylistMediaSelectionEntries() :
            state.Page == NavigationPage.Season && state.SeasonNumber is int season
                ? BuildLibraryEpisodeSelectionEntries(state.SeriesId, season) :
            state.Selection.Any(item => item.Kind == (int)LibrarySelectionKind.Season)
                ? BuildLibrarySeasonSelectionEntries(state.SeriesId) :
            state.Page == NavigationPage.Home ? _libraryHomeSelectableMediaInDisplayOrder :
                _librarySelectableMediaInDisplayOrder;
        foreach (var selected in state.Selection)
        {
            // Selection only reconnects to currently rendered/selectable entities.
            var entry = ordered.FirstOrDefault(item =>
                string.Equals(item.Path, selected.Path, StringComparison.OrdinalIgnoreCase));
            if (entry is not null && _navigationService.GetLibraryIdentity(entry.Library) == selected.LibraryKey)
                _librarySelectedMedia[entry.Path] = entry;
        }
        _librarySelectionModeActive = _librarySelectedMedia.Count > 0 || _librarySelectedPlaylists.Count > 0;
        _librarySelectionScope = _librarySelectionModeActive ? state.SelectionScope : "";
        _librarySelectionContextLibrary = _librarySelectedMedia.Values.FirstOrDefault()?.Library;
        _librarySelectableMediaInDisplayOrder = ordered;
        UpdateLibrarySelectionPresentation();
        if (!string.IsNullOrEmpty(state.FocusedMediaPath))
        {
            var button = _loadedLibrarySelectionButtons.FirstOrDefault(button => button.IsVisible &&
                TryResolveLibraryCardAction(button.Tag, out var path, out _, out _) &&
                string.Equals(path, state.FocusedMediaPath, StringComparison.OrdinalIgnoreCase));
            button?.Focus();
        }
    }

    private void RestoreNavigationScroll(LibraryNavigationState state)
    {
        CancelNavigationScrollRestoration();
        var scroll = NavigationScrollViewer(state.Page);
        if (scroll is null) return;
        _navigationPendingScrollViewer = scroll;
        _navigationPendingScroll = state;
        scroll.ScrollChanged += NavigationRestoreScroll_OnChanged;
        scroll.PreviewMouseWheel += NavigationRestoreScroll_OnUserWheel;
        scroll.PreviewMouseDown += NavigationRestoreScroll_OnUserInput;
        ApplyPendingNavigationScroll();
    }

    private void NavigationRestoreScroll_OnChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || e.ExtentWidthChange != 0 ||
            e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0)
            ApplyPendingNavigationScroll();
    }
    private void NavigationRestoreScroll_OnUserWheel(object sender, MouseWheelEventArgs e) =>
        CancelNavigationScrollRestoration();
    private void NavigationRestoreScroll_OnUserInput(object sender, MouseButtonEventArgs e) =>
        CancelNavigationScrollRestoration();

    private void ApplyPendingNavigationScroll()
    {
        if (_navigationPendingScroll is not { } state || _navigationPendingScrollViewer is not { } scroll) return;
        var vertical = double.IsFinite(state.VerticalOffset) ? Math.Max(0, state.VerticalOffset) : 0;
        var horizontal = double.IsFinite(state.HorizontalOffset) ? Math.Max(0, state.HorizontalOffset) : 0;
        scroll.ScrollToVerticalOffset(Math.Min(vertical, scroll.ScrollableHeight));
        scroll.ScrollToHorizontalOffset(Math.Min(horizontal, scroll.ScrollableWidth));
        UiPerformanceTrace.Event("NAV_SCROLL_RESTORED",
            $"page={state.Page} requested={vertical:0.0} available={scroll.ScrollableHeight:0.0}");
        if (scroll.ScrollableHeight >= vertical && scroll.ScrollableWidth >= horizontal)
            CancelNavigationScrollRestoration();
    }

    private void CancelNavigationScrollRestoration()
    {
        if (_navigationPendingScrollViewer is { } scroll)
        {
            scroll.ScrollChanged -= NavigationRestoreScroll_OnChanged;
            scroll.PreviewMouseWheel -= NavigationRestoreScroll_OnUserWheel;
            scroll.PreviewMouseDown -= NavigationRestoreScroll_OnUserInput;
        }
        _navigationPendingScrollViewer = null;
        _navigationPendingScroll = null;
    }
}
