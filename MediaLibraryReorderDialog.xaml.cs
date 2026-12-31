using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MediaLibraryReorderDialog : Window
{
    private const double ReorderItemHeight = 38;
    private const double ListBoxVerticalChrome = 10;
    private const double DialogHeightWithoutList = 151;
    private readonly ObservableCollection<MediaLibraryReorderItem> _items;
    private readonly ReorderListDragController<MediaLibraryReorderItem> _dragController;

    public MediaLibraryReorderDialog(
        IReadOnlyList<MediaLibraryData> libraries,
        IReadOnlyDictionary<MediaLibraryData, int>? elementCounts = null)
    {
        InitializeComponent();
        _items = new ObservableCollection<MediaLibraryReorderItem>(
            libraries.Select(library => new MediaLibraryReorderItem(
                library,
                GetCoverIcon(library),
                elementCounts is not null && elementCounts.TryGetValue(library, out var count)
                    ? LocalizationService.Format("{0} éléments", count)
                    : LocalizationService.Get("Nombre d’éléments indisponible"))));
        LibrariesListBox.ItemsSource = _items;
        ConfigureListHeight();
        // The central service supplies the current monitor's DIP height cap.
        Loaded += (_, _) => ConfigureListHeight();
        SizeChanged += (_, _) => ConfigureListHeight();
        if (_items.Count > 0)
            LibrariesListBox.SelectedIndex = 0;
        _dragController = new ReorderListDragController<MediaLibraryReorderItem>(
            this, LibrariesListBox, _items);
        Closed += (_, _) => _dragController.Dispose();
        LocalizationService.ApplyToWindow(this);
    }

    private void ConfigureListHeight()
    {
        var maximumListHeight = Math.Max(ListBoxVerticalChrome,
            MaxHeight - DialogHeightWithoutList);
        var desiredListHeight = ListBoxVerticalChrome + _items.Count * ReorderItemHeight;
        LibrariesListBox.Height = Math.Min(desiredListHeight, maximumListHeight);
        ScrollViewer.SetVerticalScrollBarVisibility(
            LibrariesListBox,
            desiredListHeight > maximumListHeight
                ? ScrollBarVisibility.Auto
                : ScrollBarVisibility.Disabled);
    }

    public IReadOnlyList<MediaLibraryData> OrderedLibraries =>
        _items.Select(item => item.Library).ToArray();

    private void Save_OnClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private static string GetCoverIcon(MediaLibraryData library)
    {
        var selectedCover = library.Cover?.Trim();
        var normalizedType = library.Type?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedType == "other-video" &&
            selectedCover is "🎞" or "🎞️")
            selectedCover = "📹";
        if (!string.IsNullOrWhiteSpace(selectedCover) &&
            !string.Equals(selectedCover, library.Type, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "movie", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "tv", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "music", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "other-video", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "animated-movie", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "documentary", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "anime", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "series", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedCover, "other-series", StringComparison.OrdinalIgnoreCase))
            return selectedCover;

        return normalizedType switch
        {
            "movie" or "film" or "films" => "▣",
            "animated-movie" => "✹",
            "documentary" => "▥",
            "tv" or "television" => "▤",
            "series" or "other-series" => "◫",
            "music" => "♫",
            "anime" => "✦",
            "other-video" => "▶",
            _ => "▶"
        };
    }

    private sealed class MediaLibraryReorderItem(
        MediaLibraryData library,
        string coverIcon,
        string elementCountLabel)
    {
        public MediaLibraryData Library { get; } = library;
        public string Name => Library.Name;
        public string CoverIcon { get; } = coverIcon;
        public string ElementCountLabel { get; } = elementCountLabel;
    }
}
