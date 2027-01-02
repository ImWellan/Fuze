using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private static string OrderText(string key, params object[] args) =>
        LocalizationService.FormatKey("Library.EpisodeOrder." + key, args);

    private static string OrderNumber(LocalSeriesEntry item) => item.CustomSeason
        ? item.SeasonName + " · " + item.EpisodeNumber
        : $"S{item.SeasonNumber:00}E{item.EpisodeNumber:00}";

    private static string OrderName(LocalSeriesEntry item) =>
        EpisodeTitleResolver.ResolveName(item.DisplayMetadata, item.EpisodeNumber) ??
        Path.GetFileNameWithoutExtension(item.Path);

    private sealed record OrderSeries(MediaLibraryData Library, string Title, string Anchor, int SeriesId)
    {
        public override string ToString() => $"{Title}  ·  {Library.Name}";
        internal EpisodeAddress Address(LocalSeriesEntry item) =>
            new(NavigationService.EnsureLibraryIdentity(Library), item.Path, Title, OrderNumber(item));
    }

    private static readonly StringComparer LinkPaths = StringComparer.OrdinalIgnoreCase;
    private bool _editingOrder;

    private void RemapEpisodeLinks(IReadOnlyList<PhysicalRenameOperation> operations)
    {
        var before = EpisodeLinkStore.Snapshot;
        if (before.Length == 0 || operations.Count == 0) return;
        try
        {
            bool changed = false;
            EpisodeAddress Map(EpisodeAddress address)
            {
                var path = MapRenamedPath(address.Path, operations);
                if (path == address.Path) return address;
                changed = true;
                return address with { Path = path };
            }
            var after = before.Select(l => l with
            {
                After = Map(l.After), Sources = l.Sources.Select(Map).ToArray()
            }).ToArray();
            if (changed) EpisodeLinkStore.Save(before, after);
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog($"Episode link rename: {ex}");
            ShowToast(OrderText("Failed"));
        }
    }

    private IEnumerable<OrderSeries> OrderCatalogue()
    {
        foreach (var library in _mediaLibraries)
        {
            if (!TryGetLibraryHomeSnapshot(library, out _, out _)) continue;
            GetLibraryCardSnapshot(library, out var paths, out var metadata);
            var groups = new HashSet<string>(LinkPaths);
            foreach (var path in paths)
            {
                var item = metadata.GetValueOrDefault(path);
                if (!IsSeriesMedia(item, library) || !MediaExtensions.Contains(Path.GetExtension(path))) continue;
                var key = GetLibrarySeriesDisplayGroupKey(path, item, true, library);
                if (key is null || !groups.Add(key)) continue;
                yield return new(library, GetLibraryCardTitle(path, item, library), path, GetSeriesTmdbId(item));
            }
        }
    }

    // Only resolve references against the current catalogue. An orphan in the
    // preferences must never become a playable file or hide an original.
    private MediaLibraryData? OrderLibrary(EpisodeAddress address) =>
        _mediaLibraries.FirstOrDefault(library => NavigationService.EnsureLibraryIdentity(library) == address.Library);

    private LocalSeriesEntry? ResolveOrderEntry(EpisodeAddress address)
    {
        var library = OrderLibrary(address);
        if (library is null || !TryGetLibraryHomeSnapshot(library, out _, out _)) return null;
        GetLibraryCardSnapshot(library, out var files, out var metadata);
        if (!files.Contains(address.Path, LinkPaths) || !File.Exists(address.Path) ||
            _mediaRepository.GetUserState(address.Path).Hidden) return null;
        var item = metadata.GetValueOrDefault(address.Path);
        if (!IsSeriesMedia(item, library)) return null;
        return GetLocalSeriesEntries(GetSeriesTmdbId(item), address.Path, library)
            .FirstOrDefault(entry => LinkPaths.Equals(entry.Path, address.Path));
    }

    private static System.Windows.Shapes.Path ChainMark()
    {
        var glyph = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M10,13 A5,5 0 0 0 17.5,13.5 L20.5,10.5 A5,5 0 0 0 13.5,3.5 L12,5 M14,11 A5,5 0 0 0 6.5,10.5 L3.5,13.5 A5,5 0 0 0 10.5,20.5 L12,19"),
            Width = 16, Height = 16, Stretch = Stretch.Uniform, StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "IconAccentBrush");
        return glyph;
    }

    private (TmdbSeriesEpisodeMetadata Episode, string? Path)[] InsertLinkedCards(
        (TmdbSeriesEpisodeMetadata Episode, string? Path)[] cards)
    {
        if (EpisodeLinkStore.Snapshot.Length == 0 || _selectedMediaLibrary is null) return cards;
        var links = EpisodeLinkStore.Snapshot.Where(l => l.Enabled && OrderLibrary(l.After) == _selectedMediaLibrary)
            .ToLookup(l => l.After.Path, LinkPaths);
        var result = new List<(TmdbSeriesEpisodeMetadata, string?)>();
        var seen = cards.Select(c => c.Path!).ToHashSet(LinkPaths);
        foreach (var card in cards)
        {
            result.Add(card);
            foreach (var link in links[card.Path!])
            foreach (var source in link.Sources)
            {
                if (!seen.Add(source.Path) || ResolveOrderEntry(source) is not { } entry) continue;
                var match = _otherMatches.GetValueOrDefault(source.Path);
                result.Add((new TmdbSeriesEpisodeMetadata
                {
                    InsertedAfter = card.Path, LinkedLabel = source.Series + " · " + OrderNumber(entry),
                    IsLocalOnly = true, SeriesTmdbId = GetSeriesTmdbId(entry.Metadata),
                    SeasonNumber = entry.SeasonNumber, EpisodeNumber = entry.EpisodeNumber,
                    Name = match is null ? OrderName(entry) : match.Type == "episode" ? match.Subtitle : match.Title,
                    StillLocalPath = match?.Artwork ?? entry.DisplayMetadata.EpisodeStillLocalPath,
                    LocalFilePath = source.Path, OtherMatch = match
                }, source.Path));
            }
        }
        return result.ToArray();
    }

    private void AddEpisodeChain(Grid grid, TmdbSeriesEpisodeMetadata episode, string? path)
    {
        if (path is null) return;
        var link = EpisodeLinkStore.Snapshot.FirstOrDefault(l => l.Enabled &&
            l.Sources.Any(s => LinkPaths.Equals(s.Path, path)));
        if (link is null) return;
        bool inserted = episode.InsertedAfter is not null;
        var target = inserted ? link.Sources.First(s => LinkPaths.Equals(s.Path, path)) : link.After;
        // The centered 36-DIP play button ends at 65 in the 94-DIP image.
        // Leave 4 DIPs below it and 3 above the bottom edge.
        var badge = new Button
        {
            Content = ChainMark(), Width = 28, Height = 22, Padding = new Thickness(4, 2, 4, 2),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 3), ToolTip = OrderText(inserted ? "Original" : "Also", target.Series, target.Number)
        };
        badge.SetResourceReference(StyleProperty, "FuseButton");
        badge.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        badge.Loaded += (_, _) =>
        {
            _loadedLibraryCardActions.Add(badge);
            ApplyLibraryCardActionMode(badge);
        };
        badge.Unloaded += (_, _) => _loadedLibraryCardActions.Remove(badge);
        badge.Click += (_, e) =>
        {
            e.Handled = true;
            if (_librarySelectionModeActive) return;
            if (OrderLibrary(target) is not { } library || ResolveOrderEntry(target) is not { } entry)
            {
                ShowToast(OrderText("Unavailable"));
                return;
            }
            _ = RestoreLibraryPlaybackPageAsync(library, entry.Path, true, entry.SeasonNumber);
        };
        grid.Children.Add(badge);
        if (!inserted) return;
        var frame = new Border { BorderThickness = new Thickness(1.5), IsHitTestVisible = false };
        frame.SetResourceReference(Border.BorderBrushProperty, "IconAccentBrush");
        grid.Children.Add(frame);
    }

    private async Task EditEpisodeOrderAsync(string path, MediaLibraryData library, bool single)
    {
        if (_editingOrder || _isClosing || _librarySelectionModeActive) return;
        _editingOrder = true;
        try
        {
            var links = EpisodeLinkStore.Snapshot;
            var catalog = OrderCatalogue().OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            var files = GetLocalSeriesEntries(GetSeriesTmdbId(GetLibraryCardMetadata(path, library)), path, library);
            var current = catalog.FirstOrDefault(show => show.Library == library &&
                files.Any(file => LinkPaths.Equals(file.Path, show.Anchor)));
            if (current is null) { ShowToast(OrderText("Unavailable")); return; }
            var dialog = new EpisodeOrderDialog(this, catalog, current, single ? path : null, links);
            if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this)) != true ||
                dialog.Result is not { } updated) return;
            await Task.Run(() => EpisodeLinkStore.Save(links, updated));
            if (_isClosing) return;
            if (_libraryDetailMediaPath is { } shown && IsSeriesMedia(_libraryDetailMetadata, _selectedMediaLibrary))
            {
                LibraryDetailPlayButton.Content = GetSeriesPlayButtonLabel(shown, _libraryDetailMetadata);
                if (_librarySelectedSeasonNumber is int season)
                {
                    var panel = _librarySeriesEpisodesPageVisible ? LibrarySeriesEpisodesItemsPanel : LibraryDetailEpisodeItemsPanel;
                    panel.Children.Clear();
                    BuildLibrarySeriesEpisodeCards(GetSeriesTmdbId(_libraryDetailMetadata), season);
                }
            }
            ShowToast(OrderText("Saved"));
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog($"Episode order: {ex}");
            if (!_isClosing) ShowToast(OrderText("Failed"));
        }
        finally { _editingOrder = false; }
    }
}
