using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private const string AllLibraryGenresLabel = "Tous les genres";
    private LibraryGenreViewState? _libraryGenreView;
    private int _libraryGenreRequestGeneration;

    // Compatibility adapter for existing navigation snapshots. The value has
    // one owner and cannot leak from one library to another after a selection.
    private string? _navigationLocalGenre
    {
        get => _selectedMediaLibrary is { } library
            ? _libraryGenreView?.ForLibrary(NavigationService.EnsureLibraryIdentity(library)) : null;
        set => SetLibraryGenreState(_selectedMediaLibrary, value);
    }

    private static string? NormalizeLibraryGenreChoice(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(value, AllLibraryGenresLabel, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "All genres", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, LocalizationService.Get(AllLibraryGenresLabel), StringComparison.CurrentCultureIgnoreCase)
            ? null : value.Trim();

    private void SetLibraryGenreState(MediaLibraryData? library, string? genre)
    {
        _libraryGenreRequestGeneration++;
        var normalized = NormalizeLibraryGenreChoice(genre);
        _libraryGenreView = library is null || normalized is null ? null :
            new LibraryGenreViewState(NavigationService.EnsureLibraryIdentity(library), normalized);
    }

    private static string? NavigationGenre(LibraryNavigationState state) =>
        LibraryGenreViewState.FromNavigation(state);

    private bool IsLibraryGenreListVisible => _selectedMediaLibrary is not null && !_isLibraryPlaylistsVisible &&
        LibraryMediaDetailsPanel?.Visibility != Visibility.Visible && LibraryPersonDetailsPanel?.Visibility != Visibility.Visible;

    private void UpdateLibraryGenrePresentation()
    {
        if (LibraryGenreBreadcrumbPanel is null) return;
        var genre = _navigationLocalGenre;
        var showGenre = IsLibraryGenreListVisible && genre is not null;
        LibraryGenreBreadcrumbPanel.Visibility = showGenre ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLibraryGenreListVisible || _selectedMediaLibrary is not { } library) return;
        LibraryContentTitleText.Text = genre ?? library.Name;
        if (showGenre)
        {
            LibraryGenreLibraryButton.Tag = NavigationService.EnsureLibraryIdentity(library);
            LibraryGenreLibraryName.Text = library.Name;
            var returnLabel = LocalizationService.Format("Afficher la médiathèque complète : {0}", library.Name);
            LibraryGenreLibraryButton.ToolTip = returnLabel;
            AutomationProperties.SetName(LibraryGenreLibraryButton, returnLabel);
            LibraryGenreCurrentText.Text = genre;
            LibraryContentSubtitleText.Visibility = Visibility.Collapsed;
        }
    }

    private async void LibraryGenreClearButton_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (LibraryGenreLibraryButton.Tag is not string originId || NavigationLibrary(originId) is not { } origin ||
            !ReferenceEquals(origin, _selectedMediaLibrary)) return;
        await SelectLibraryGenreAsync(null);
        if (!_isClosing && ReferenceEquals(origin, _selectedMediaLibrary) && IsLibraryGenreListVisible &&
            _navigationLocalGenre is null) LibraryContentTitleText.Focus();
    }

    private async Task SelectLibraryGenreAsync(string? genre)
    {
        if (_isClosing || _navigationService.IsRestoring || _selectedMediaLibrary is not { } library) return;
        genre = NormalizeLibraryGenreChoice(genre);
        if (IsLibraryGenreListVisible && string.Equals(_navigationLocalGenre, genre, StringComparison.CurrentCultureIgnoreCase)) return;
        PushCurrentLibraryNavigationState();
        var generation = ++_libraryGenreRequestGeneration;
        var sourceDetail = _libraryDetailMediaPath;
        var previousGenre = _navigationLocalGenre;
        var applied = false;
        try
        {
            // Normally the current library is already materialized. The rare
            // fallback reads only the persisted index/summaries, never a scan.
            if (!_libraryFileCache.TryGetValue(library, out var cached) || _libraryAllFiles.Length == 0 && cached.Length > 0)
            {
                var current = await RunScheduled(() => ReadLibraryNavigationSnapshot(library),
                    BackgroundResource.Sql, BackgroundWorkPriority.Interaction);
                if (_isClosing || generation != _libraryGenreRequestGeneration ||
                    !ReferenceEquals(library, _selectedMediaLibrary) || sourceDetail != _libraryDetailMediaPath) return;
                _libraryAllFiles = current.Files;
                _libraryMetadataByFile = current.Metadata;
                _libraryFileCache[library] = current.Files;
            }
            SetLibraryGenreState(library, genre);
            applied = true;
            _isLibraryPlaylistsVisible = false;
            HideLibraryMediaDetails();
            ResetLibraryMediaSelection();
            SetLibraryPlaylistsHeaderControlsVisible(false);
            SetLibraryViewModeButtonsVisible(true);
            UpdateLibraryViewModeControls();
            LibraryPlaylistsPanel.Visibility = Visibility.Collapsed;
            LibraryFilterBar.Visibility = Visibility.Visible;
            UpdateLibraryFilterValueChoices();
            RenderFilteredLibraryItems();
            QueueDisplayedNavigationCapture();
        }
        catch (Exception error)
        {
            if (_isClosing || !ReferenceEquals(library, _selectedMediaLibrary) ||
                !applied && generation != _libraryGenreRequestGeneration) return;
            if (applied)
            {
                // Keep the previous title/predicate if a projection fails.
                SetLibraryGenreState(library, previousGenre);
                try { UpdateLibraryFilterValueChoices(); RenderFilteredLibraryItems(); }
                catch (Exception recoveryError)
                {
                    UpdateLibraryGenrePresentation();
                    UiPerformanceTrace.Event("LIBRARY_GENRE_NAVIGATION_FAILED", $"phase=recovery error={recoveryError}");
                }
                QueueDisplayedNavigationCapture();
            }
            UiPerformanceTrace.Event("LIBRARY_GENRE_NAVIGATION_FAILED", $"library={library.NavigationId} genre={genre} error={error}");
            ShowToast(LocalizationService.Get("Impossible d’afficher ce genre. Réessayez."));
        }
    }

    private (string[] Files, IReadOnlyDictionary<string, TmdbMediaMetadata> Metadata) ReadLibraryNavigationSnapshot(MediaLibraryData library)
    {
        var files = _mediaRepository.ReadNavigationLibraryFiles(library);
        var summaries = _mediaRepository.LoadSummariesForFiles(files);
        var allowed = (library.SynchronizedFiles ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scoped = summaries.Where(pair => allowed.Count > 0 ? allowed.Contains(pair.Key) : library.IsSynchronized == true)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return (files, scoped);
    }
}
