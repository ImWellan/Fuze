using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private CardQuickActionSettings _cardQuickActions = new();
    // Only realized cards are retained. A cached/unloaded card reapplies the
    // current policy when loaded; there is no per-card polling or second state.
    private readonly HashSet<CardQuickActionBinding> _loadedCardQuickActions = [];
    private readonly HashSet<string> _pendingQuickActionPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _quickActionRefreshQueued, _quickActionRefreshAll;

    private List<Button> RegisterCardQuickActions(FrameworkElement host, Button[] buttons)
    {
        var observed = buttons.ToList();
        var selection = buttons.FirstOrDefault(button => button.Uid is
            "LibrarySelectionToggle" or "LibraryPlaylistSelectionToggle");
        var menu = buttons.FirstOrDefault(button => button.Uid == "LibraryThreeDotsOverlay");
        // Remote person/non-owned cards keep their existing applicable controls.
        if (selection is not null && menu is not null)
            _ = new CardQuickActionBinding(this, host, selection, menu, buttons, observed);
        return observed;
    }

    private void ApplyCardQuickActionSettings()
    {
        foreach (var binding in _loadedCardQuickActions.ToArray()) binding.Apply();
        UiPerformanceTrace.Event("CARD_QUICK_ACTION_SETTINGS_APPLIED",
            $"actions={string.Join(',', _cardQuickActions.Actions)} realized={_loadedCardQuickActions.Count}");
    }

    private void QueueCardQuickActionRefresh(string? path = null)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => QueueCardQuickActionRefresh(path)));
            return;
        }
        if (string.IsNullOrWhiteSpace(path)) _quickActionRefreshAll = true;
        else _pendingQuickActionPaths.Add(path);
        if (!_isLibraryHomeVisible) return;
        if (_quickActionRefreshQueued) return;
        _quickActionRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _quickActionRefreshQueued = false;
            if (!_isLibraryHomeVisible) return; // Keep pending paths until the view is shown again.
            var paths = _pendingQuickActionPaths.ToArray();
            _pendingQuickActionPaths.Clear();
            var all = _quickActionRefreshAll;
            _quickActionRefreshAll = false;
            if (_isClosing) return;
            foreach (var binding in _loadedCardQuickActions.ToArray())
                if (all || paths.Any(binding.DependsOn)) binding.Refresh();
        }));
    }

    private sealed class CardQuickActionBinding
    {
        private sealed record Placement(Button Button, Panel Parent, int Index,
            Thickness Margin, HorizontalAlignment Horizontal, VerticalAlignment Vertical,
            int Row, int Column, int RowSpan, int ColumnSpan, Transform Transform, double Width, double Height);
        private readonly MainWindow _owner;
        private readonly FrameworkElement _host;
        private readonly Button _selection, _menu;
        private readonly Button[] _original;
        private readonly List<Button> _observed;
        private readonly Dictionary<string, Button> _extra = [];
        private readonly List<Placement> _placements = [];
        private readonly Dictionary<FrameworkElement, Transform> _centerTransforms = [];
        private readonly Dictionary<CardQuickActionCorner, Button> _ordered = [];
        private readonly Dictionary<FrameworkElement, int> _listOriginalColumns = [];
        private Grid? _surface, _toolbar;
        private ColumnDefinition? _listLeadingColumn, _listTrailingColumn;
        private bool _list, _custom;
        private string _plan = "";
        private readonly string? _path;
        private readonly string? _representedPath;
        private readonly MediaLibraryData? _library;
        private readonly TmdbMediaMetadata? _metadata;
        private readonly LibrarySelectionKind _kind;
        private readonly ContextMenuContext _context;

        public CardQuickActionBinding(MainWindow owner, FrameworkElement host,
            Button selection, Button menu, Button[] original, List<Button> observed)
        {
            _owner = owner; _host = host; _selection = selection; _menu = menu;
            _original = original; _observed = observed;
            if (selection.Tag is CustomPlaylistData) _context = ContextMenuContext.Playlist;
            else
            {
                var tag = menu.Tag is LibrarySelectionEntry or LibraryHomeMediaEntry ? menu.Tag : selection.Tag;
                if (TryResolveLibraryCardAction(tag, out var path, out var library, out var metadata))
                {
                    _path = path; _library = library ?? owner._selectedMediaLibrary;
                    _metadata = metadata ?? owner._libraryMetadataByFile.GetValueOrDefault(path);
                    _representedPath = tag is LibraryHomeMediaEntry entry ? entry.SourcePath ?? path : path;
                }
                _kind = tag switch
                {
                    LibrarySelectionEntry entry => entry.Kind,
                    LibraryHomeMediaEntry entry => entry.SelectionKind,
                    _ => LibrarySelectionKind.Media
                };
                _context = _kind switch
                {
                    LibrarySelectionKind.Season => ContextMenuContext.Season,
                    LibrarySelectionKind.Episode => ContextMenuContext.Episode,
                    _ => IsSeriesMedia(_metadata, _library) ? ContextMenuContext.Series : ContextMenuContext.Film
                };
            }
            host.Loaded += (_, _) => { owner._loadedCardQuickActions.Add(this); Apply(); };
            host.Unloaded += (_, _) => owner._loadedCardQuickActions.Remove(this);
            host.MouseEnter += (_, _) => Refresh();
            host.SizeChanged += (_, _) => { if (_custom) Layout(); };
        }

        public bool DependsOn(string path) => _path is not null &&
            (SameOrChild(_path, path) || SameOrChild(path, _path) ||
             (_context is ContextMenuContext.Series or ContextMenuContext.Season &&
              GetSeriesFolderGroupKey(path, _library) is { } group &&
              string.Equals(group, GetSeriesFolderGroupKey(_path, _library), StringComparison.OrdinalIgnoreCase)) ||
             (_context == ContextMenuContext.Film && _owner._mediaRepository.GetMovieWork(_path)?.WorkId is { } work &&
              work == _owner._mediaRepository.GetMovieWork(path)?.WorkId));

        public static bool SameOrChild(string path, string root) =>
            string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

        private bool Available(string id) => CardQuickActionCatalog.IsMandatory(id) ||
            (_context == ContextMenuContext.Playlist && id == ContextActionIds.Play) ||
            (_path is not null && CardQuickActionCatalog.Supports(id, _context) &&
             (id != CardQuickActionCatalog.AddToPlaylist || _owner._customPlaylists.Any(p => p.Kind != "SmartPlaylist")));

        public void Apply()
        {
            var settings = _owner._cardQuickActions;
            // Keep all four stable corners: empty/inapplicable actions do NOT
            // move another action into that corner. Defaults use this same layout.
            var ids = CardQuickActionCatalog.Corners.Select(corner => settings.ActionAt(corner))
                .Select(id => id.Length > 0 && Available(id) ? id : "").ToArray();
            var plan = string.Join('|', ids);
            if (_custom && _plan == plan) { Refresh(); return; }
            Restore();
            _surface = _host is Button { Content: Grid grid } ? grid : _host as Grid;
            if (_surface is null || _selection.Parent is not Panel || _menu.Parent is not Panel) return;
            _list = _host is Button && _surface.ColumnDefinitions.Count >= 2;
            _placements.Clear();
            foreach (var button in new[] { _selection, _menu })
            {
                var parent = (Panel)button.Parent;
                _placements.Add(new(button, parent, parent.Children.IndexOf(button), button.Margin,
                    button.HorizontalAlignment, button.VerticalAlignment, Grid.GetRow(button),
                    Grid.GetColumn(button), Grid.GetRowSpan(button), Grid.GetColumnSpan(button), button.LayoutTransform,
                    button.Width, button.Height));
            }
            foreach (var place in _placements) place.Parent.Children.Remove(place.Button);
            _toolbar = new Grid { Uid = "CardQuickActionToolbar", VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            if (_list)
            {
                // Reserve two edge lanes, so the four anchored buttons cannot
                // cover thumbnail Play or the list's text. No screen coordinates.
                foreach (var child in _surface.Children.OfType<FrameworkElement>())
                {
                    _listOriginalColumns[child] = Grid.GetColumn(child);
                    Grid.SetColumn(child, Grid.GetColumn(child) + 1);
                }
                _listLeadingColumn = new ColumnDefinition();
                _listTrailingColumn = new ColumnDefinition();
                _surface.ColumnDefinitions.Insert(0, _listLeadingColumn);
                _surface.ColumnDefinitions.Add(_listTrailingColumn);
                CardQuickActionLayout.SetHasLeadingActionColumn(_surface, true);
                Grid.SetColumnSpan(_toolbar, _surface.ColumnDefinitions.Count);
                Grid.SetRowSpan(_toolbar, Math.Max(1, _surface.RowDefinitions.Count));
            }
            else
            {
                // Seasons/episodes include title rows. Anchor to the actual
                // artwork row, not the metadata/title area underneath it.
                Grid.SetRow(_toolbar, _placements[0].Row);
                Grid.SetColumnSpan(_toolbar, Math.Max(1, _surface.ColumnDefinitions.Count));
            }
            _ordered.Clear();
            foreach (var corner in CardQuickActionCatalog.Corners)
            {
                var id = ids[(int)corner];
                if (id.Length == 0) continue;
                Button button;
                if (id == CardQuickActionCatalog.Selection) button = _selection;
                else if (id == CardQuickActionCatalog.Menu) button = _menu;
                else
                {
                    button = _owner.CreateLibraryOverlayButton("", id, OnClick, 28, 0, 0,
                        HorizontalAlignment.Center, VerticalAlignment.Top);
                    button.Uid = "CardQuickAction:" + id;
                    _extra.Add(id, button);
                }
                button.Width = button.Height = CardQuickActionLayout.ButtonSize;
                if (id == CardQuickActionCatalog.Selection)
                    button.Content = FuseActionIcon.CreateSelectionGlyph(button.Content is System.Windows.Shapes.Path, button.Width);
                else if (id == CardQuickActionCatalog.Menu)
                    button.Content = new FuseActionIcon { Icon = CardActionIconCatalog.Resolve(id) };
                button.LayoutTransform = Transform.Identity;
                CardQuickActionLayout.Anchor(button, corner);
                Grid.SetRow(button, 0);
                Grid.SetColumn(button, 0);
                Grid.SetRowSpan(button, 1); Grid.SetColumnSpan(button, 1);
                _toolbar.Children.Add(button); _ordered.Add(corner, button);
            }
            Panel.SetZIndex(_toolbar, 20);
            _surface.Children.Add(_toolbar);
            _observed.AddRange(_extra.Values);
            _custom = true; _plan = plan;
            _toolbar.SizeChanged += (_, _) => Layout();
            Layout(); Refresh();
        }

        private void Restore()
        {
            if (!_custom) return;
            foreach (var button in _ordered.Values) _toolbar!.Children.Remove(button);
            _surface!.Children.Remove(_toolbar!);
            if (_listLeadingColumn is not null) _surface.ColumnDefinitions.Remove(_listLeadingColumn);
            if (_listTrailingColumn is not null) _surface.ColumnDefinitions.Remove(_listTrailingColumn);
            foreach (var pair in _listOriginalColumns) Grid.SetColumn(pair.Key, pair.Value);
            _listOriginalColumns.Clear();
            CardQuickActionLayout.SetHasLeadingActionColumn(_surface, false);
            foreach (var place in _placements.OrderBy(p => p.Index))
            {
                var button = place.Button;
                button.Margin = place.Margin; button.HorizontalAlignment = place.Horizontal;
                button.VerticalAlignment = place.Vertical; button.LayoutTransform = place.Transform;
                button.Width = place.Width; button.Height = place.Height;
                Grid.SetRow(button, place.Row); Grid.SetColumn(button, place.Column);
                Grid.SetRowSpan(button, place.RowSpan); Grid.SetColumnSpan(button, place.ColumnSpan);
                place.Parent.Children.Insert(Math.Min(place.Index, place.Parent.Children.Count), button);
            }
            foreach (var pair in _centerTransforms) pair.Key.LayoutTransform = pair.Value;
            _centerTransforms.Clear();
            _observed.Clear(); _observed.AddRange(_original);
            _extra.Clear(); _ordered.Clear(); _toolbar = null; _listLeadingColumn = null; _listTrailingColumn = null; _custom = false;
        }

        private void Layout()
        {
            if (_toolbar is null || _surface is null) return;
            var width = _surface.ActualWidth;
            if (width <= 0) return;
            // Four corner slots leave a central corridor for Play and the Vu
            // badge. Extremely narrow cards scale controls, not the card hitbox.
            var centerWidth = Math.Min(width * .48, 80d);
            var imageHeight = !_list && _surface.RowDefinitions.Count > 0
                ? _surface.RowDefinitions[Grid.GetRow(_toolbar)].ActualHeight : _surface.ActualHeight;
            if (imageHeight <= 0) return;
            var progressHeight = _list ? 0 : _surface.Children.OfType<FrameworkElement>().Where(element =>
                    !element.IsHitTestVisible && element.VerticalAlignment == VerticalAlignment.Bottom && double.IsFinite(element.Height))
                .Select(element => element.Height).DefaultIfEmpty(0).Max();
            var availableHeight = Math.Max(.2, imageHeight - progressHeight);
            var inset = Math.Min(CardQuickActionLayout.EdgeInset, Math.Min(width, availableHeight) * .08);
            var gap = Math.Min(4d, availableHeight * .08);
            var size = Math.Max(.1, Math.Min(CardQuickActionLayout.ButtonSize,
                Math.Min((width - centerWidth) / 2 - inset - gap, (availableHeight - 2 * inset - gap) / 2)));
            // The progress overlay keeps its existing reserved strip. Bottom
            // anchors follow that real strip, not a manually computed Y coordinate.
            _toolbar.Margin = new Thickness(0, 0, 0, progressHeight);
            foreach (var button in _ordered.Values)
            {
                var scale = size / button.Width;
                if (button.LayoutTransform is not ScaleTransform transform || transform.ScaleX != scale)
                    button.LayoutTransform = new ScaleTransform(scale, scale);
                button.Margin = new Thickness(inset);
            }
            if (_listLeadingColumn is not null)
                _listLeadingColumn.Width = new GridLength(_ordered.Keys.Any(corner => corner is CardQuickActionCorner.TopLeft or CardQuickActionCorner.BottomLeft) ? size + 2 * inset : 0);
            if (_listTrailingColumn is not null)
                _listTrailingColumn.Width = new GridLength(_ordered.Keys.Any(corner => corner is CardQuickActionCorner.TopRight or CardQuickActionCorner.BottomRight) ? size + 2 * inset : 0);
            if (!_list)
            {
                foreach (var expired in _centerTransforms.Keys.Where(element => !_surface.Children.Contains(element)).ToArray())
                    _centerTransforms.Remove(expired);
                foreach (var center in _surface.Children.OfType<FrameworkElement>().Where(element =>
                             Equals(element.Tag, "LibraryViewedBadge") ||
                             element is Button button && _original.Contains(button) &&
                             button != _selection && button != _menu))
                {
                    if (!_centerTransforms.ContainsKey(center)) _centerTransforms.Add(center, center.LayoutTransform);
                    if (double.IsFinite(center.Width))
                        center.LayoutTransform = center.Width > centerWidth
                            ? new ScaleTransform(centerWidth / center.Width, centerWidth / center.Width)
                            : _centerTransforms[center];
                }
            }
        }

        public void Refresh()
        {
            if (!_host.IsLoaded) return;
            // A playlist added/removed can make AddToPlaylist applicable again.
            var next = string.Join('|', CardQuickActionCatalog.Corners.Select(_owner._cardQuickActions.ActionAt)
                .Select(id => id.Length > 0 && Available(id) ? id : ""));
            if (_custom && next != _plan) { Apply(); return; }
            if (_menu.Tag is TmdbSeriesEpisodeMetadata && _host is Grid episodeSurface && _path is not null)
            {
                var badges = episodeSurface.Children.OfType<Grid>().Where(grid => Equals(grid.Tag, "LibraryViewedBadge")).ToArray();
                var watched = _owner.IsLibraryMediaWatched(_path);
                if (!watched) foreach (var badge in badges) episodeSurface.Children.Remove(badge);
                else if (badges.Length == 0) AddLibraryViewedBadge(episodeSurface, LocalizationService.Get("Vu"));
            }
            foreach (var pair in _extra)
            {
                var id = pair.Key; var button = pair.Value;
                var label = CardQuickActionCatalog.Label(id);
                var active = false;
                if (_path is not null)
                {
                    if (id == ContextActionIds.WatchStateToggle)
                    {
                        var watched = Watched();
                        active = watched == true;
                        label = watched is true ? "Marquer comme non vu" : watched is false ? "Marquer comme vu" : "Modifier l’état Vu";
                    }
                    else if (id is ContextActionIds.WatchlistToggle or ContextActionIds.HiddenToggle)
                    {
                        var state = _owner.GetMediaUserState(_path, _library, _metadata, _kind);
                        active = id switch
                        {
                            ContextActionIds.WatchlistToggle => state.Watchlist,
                            _ => _owner.IsMediaHidden(_path, _library, _metadata, _kind)
                        };
                        label = id switch
                        {
                            ContextActionIds.WatchlistToggle => active ? "Retirer de À regarder" : "Ajouter à À regarder",
                            _ => active ? "Afficher de nouveau" : "Masquer"
                        };
                    }
                }
                if (button.Content is not FuseActionIcon) button.Content = new FuseActionIcon();
                ((FuseActionIcon)button.Content).Icon = CardActionIconCatalog.Resolve(id, active);
                button.Foreground = ThemeService.Brush(active ? "IconAccentBrush" : "TextPrimary");
                button.ToolTip = LocalizationService.Get(label);
                AutomationProperties.SetName(button, LocalizationService.Get(label));
                button.Opacity = _host.IsMouseOver ? 1 : 0;
            }
            if (_custom) Layout();
        }

        private (int SeriesId, int Season)? SeasonIdentity() => _menu.Tag switch
        {
            TmdbSeriesSeasonMetadata season => (season.SeriesTmdbId, season.SeasonNumber),
            LibrarySelectionEntry { SeasonNumber: int number } entry => (entry.SeriesTmdbId, number),
            LibraryHomeMediaEntry { SeasonNumber: int number } entry => (entry.SeriesTmdbId, number),
            _ when _selection.Tag is LibrarySelectionEntry { SeasonNumber: int number } entry => (entry.SeriesTmdbId, number),
            _ when _metadata?.SeasonNumber is int number => (GetSeriesTmdbId(_metadata), number),
            _ => null
        };

        private bool? Watched()
        {
            if (_path is null) return null;
            if (_context == ContextMenuContext.Episode) return _owner.IsLibraryMediaWatched(_path);
            if (_context == ContextMenuContext.Season && SeasonIdentity() is { } season)
            {
                var paths = _owner.ResolveLibrarySeriesSeasonWatchedPaths(season.SeriesId, season.Season, _path, _library);
                return paths.Length > 0 ? paths.All(_owner.IsLibraryMediaWatched) : null;
            }
            return _owner.TryGetReadyLibraryMediaCardWatched(_path, _library, _metadata);
        }

        private void OnClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true; // Never bubble into the card's navigation click.
            if (sender is not Button { Tag: string id } || !Available(id)) return;
            try
            {
                if (id == ContextActionIds.Play)
                {
                    if (_selection.Tag is CustomPlaylistData playlist) _owner.PlayCustomPlaylist(playlist);
                    else if (_owner.TryPlayCustomPlaylistMember(_menu.Tag)) return;
                    else if (_original.FirstOrDefault(button => button != _selection && button != _menu) is { } play)
                        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, play));
                    else if (_path is not null)
                    {
                        if (_context == ContextMenuContext.Series) _owner.OpenPrimaryLibraryMedia(_path, _library, _metadata);
                        else _owner.OpenOrResumeLibraryMedia(_path, _library);
                    }
                }
                else if (_path is not null)
                {
                    if (id == CardQuickActionCatalog.AddToPlaylist)
                    {
                        var location = _kind == LibrarySelectionKind.Media && IsSeriesMedia(_metadata, _library)
                            ? _owner.ResolveSeriesRepresentedLocation(_representedPath ?? _path, _library) : _representedPath ?? _path;
                        _owner.AddMediaLocationsToExistingPlaylists([location], clearSelection: false);
                    }
                    else if (id == ContextActionIds.OpenLocation)
                    {
                        var location = _menu.Tag is TmdbSeriesSeasonMetadata season
                            ? _owner.ResolveSeasonRepresentedLocation(season.SeriesTmdbId, season.SeasonNumber)
                            : _kind == LibrarySelectionKind.Season ? _representedPath ?? _path
                            : _kind == LibrarySelectionKind.Episode ? _path
                            : _owner.ResolveLibraryMediaRepresentedLocation(_path, _library, _metadata);
                        _owner.OpenLibraryMediaLocation(location);
                    }
                    else if (id == ContextActionIds.WatchStateToggle)
                    {
                        Action changed = () => _owner.RefreshQuickActionWatchPresentation(_path, _library);
                        if (_context == ContextMenuContext.Season && SeasonIdentity() is { } season)
                            _owner.SetLibrarySeriesSeasonWatched(season.SeriesId, season.Season, refreshOverride: changed,
                                referencePath: _path, libraryOverride: _library);
                        else if (_context == ContextMenuContext.Episode)
                            _owner.SetLibrarySeriesEpisodeWatched(_path, !_owner.IsLibraryMediaWatched(_path), refreshOverride: changed);
                        else _owner.SetLibraryMediaWatchedState(_path, !_owner.IsLibraryMediaCardWatched(_path, _library),
                            libraryOverride: _library, refreshOverride: changed);
                    }
                    else
                    {
                        // Use the existing command bindings, including inherited
                        // Hidden semantics, CAS persistence and operation journal.
                        var commands = _owner.CreateFuzeContextMenu(_context);
                        _owner.AddMediaUserStateActions(commands, _path, _library, _metadata, _kind);
                        ContextMenuConfigurationService.FindAction(commands, id)?.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    }
                }
                Refresh();
            }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("CARD_QUICK_ACTION_FAILED", $"action={id} error={error.GetType().Name}");
                _owner.ShowToast(LocalizationService.Format("Impossible d’exécuter le raccourci : {0}", error.Message));
            }
        }
    }

    private void RefreshQuickActionWatchPresentation(string path, MediaLibraryData? library)
    {
        var work = _mediaRepository.GetMovieWork(path);
        var targets = work is null ? ResolveLibraryWatchedTargetPaths(path, library) :
            work.Versions.Select(version => version.Path).ToArray();
        foreach (var target in targets)
        {
            _smartPlaylistService.InvalidateMedia(target, "WatchState", _mediaLibraries, _customPlaylists);
            QueueCardQuickActionRefresh(target);
        }
        if (_selectedMediaLibrary is not null)
        {
            var series = IsSeriesLibrary(library?.Type) || IsSeriesMedia(_libraryMetadataByFile.GetValueOrDefault(path), library);
            var group = series ? GetSeriesFolderGroupKey(path, library) : null;
            var affected = _libraryAllFiles.Where(candidate => targets.Contains(candidate, StringComparer.OrdinalIgnoreCase) ||
                group is not null && string.Equals(GetSeriesFolderGroupKey(candidate, _selectedMediaLibrary),
                    group, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (affected.Length > 0) RenderFilteredLibraryItems(affected, preserveScrollPosition: true);
        }
        if (LibraryMediaDetailsPanel?.Visibility == Visibility.Visible) BuildLibrarySeriesSeasonCards();
        if (_selectedCustomPlaylist is not null) RefreshCustomPlaylistMediaCards(targets);
        QueueLibraryHomeSectionsRefresh(source: "quick_action_watch");
    }

    private static IEnumerable<Button> GetCardOverlayButtons(Grid surface) =>
        surface.Children.OfType<Button>().Concat(surface.Children.OfType<Grid>()
            .Where(grid => grid.Uid == "CardQuickActionToolbar").SelectMany(grid => grid.Children.OfType<Button>()));

    // Reconcile the already-filtered, centrally sorted playlist view. Retain
    // every unaffected card and its images; only changed/new items are built.
    private void ReconcileQuickActionPlaylistMedia(Panel target,
        IReadOnlyList<CustomPlaylistMediaData> items, IReadOnlyCollection<string> changedPaths, bool isList)
    {
        var existing = target.Children.OfType<FrameworkElement>()
            .Where(element => element.Tag is LibraryHomeMediaEntry)
            .GroupBy(element => ((LibraryHomeMediaEntry)element.Tag).SourcePath ?? ((LibraryHomeMediaEntry)element.Tag).Path,
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var wanted = new List<FrameworkElement>();
        foreach (var item in items)
        {
            var affected = changedPaths.Any(path => CardQuickActionBinding.SameOrChild(item.Path, path) ||
                CardQuickActionBinding.SameOrChild(path, item.Path));
            wanted.Add(!affected && existing.TryGetValue(item.Path, out var card) ? card :
                CreateCustomPlaylistMediaCard(item.Path, isList, items.Count));
        }
        var wantedSet = wanted.ToHashSet();
        foreach (var old in target.Children.OfType<FrameworkElement>().Where(element => !wantedSet.Contains(element)).ToArray())
            target.Children.Remove(old);
        for (var index = 0; index < wanted.Count; index++)
        {
            var card = wanted[index];
            if (index < target.Children.Count && ReferenceEquals(target.Children[index], card)) continue;
            target.Children.Remove(card);
            target.Children.Insert(index, card);
        }
        UpdateLibrarySelectionPresentation();
    }

    private void RefreshQuickActionPlaylistCards(IReadOnlyList<CustomPlaylistData> playlists)
    {
        var changed = playlists.Select(playlist => playlist.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var panel in new Panel?[] { LibraryPlaylistsCardsPanel, LibraryPlaylistsRowCardsPanel, LibraryPlaylistsListCardsPanel })
        {
            if (panel is null) continue;
            for (var index = 0; index < panel.Children.Count; index++)
            {
                if (panel.Children[index] is not FrameworkElement { Tag: CustomPlaylistData playlist } || !changed.Contains(playlist.Id)) continue;
                panel.Children.RemoveAt(index);
                panel.Children.Insert(index, ReferenceEquals(panel, LibraryPlaylistsListCardsPanel)
                    ? CreateCustomPlaylistListCard(playlist) : CreateCustomPlaylistCard(playlist));
            }
        }
        RefreshAssociatedLibraryPlaylists();
        if (_selectedMediaLibrary is not null && !_isLibraryPlaylistsVisible && LibraryMediaDetailsPanel?.Visibility != Visibility.Visible)
            RenderFilteredLibraryItems(playlists.Select(GetEmbeddedPlaylistKey).ToArray(), preserveScrollPosition: true);
        QueueLibraryHomeSectionsRefresh(source: "quick_action_playlist");
    }
}
