using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public sealed record LibraryMediaEditResult(
    string DisplayTitle,
    string SortTitle,
    string Overview,
    string ReleaseYear,
    string ContentRating,
    string? PosterPath,
    string? BackdropPath);

public partial class LibraryMediaEditDialog : Window
{
    private static readonly string[] ImageExtensions =
        [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"];
    private static string? _lastArtworkDirectory;
    private static readonly string ArtworkDirectoryStatePath = Path.Combine(
        StorageRootService.Root, "library-artwork-folder.txt");

    private string? _posterPath;
    public bool PosterSelectionChanged { get; private set; }
    private string? _backdropPath;
    private readonly TmdbMetadataService? _tmdbMetadataService;
    private readonly int _tmdbId;
    private readonly string _tmdbMediaType;
    private readonly string _initialContentRating;
    private readonly string _initialReleaseYear;
    private readonly string _mediaFolderPath;
    private readonly string _informationHeader;
    private readonly bool _isFolderMedia;
    private readonly int? _seasonNumber;
    private readonly bool _showBackdrop;
    private readonly string? _defaultPosterPath;
    private readonly string? _defaultBackdropPath;
    private Task? _artworkOptionsLoadingTask;
    private bool _artworkOptionsLoaded;
    private readonly CancellationTokenSource _artworkLifetime = new();
    private CancellationTokenSource? _posterSelectionCancellation;
    private CancellationTokenSource? _backdropSelectionCancellation;
    private int _pendingArtworkSelections;
    private readonly long _artworkOpened = Stopwatch.GetTimestamp();

    public LibraryMediaEditDialog(TmdbMediaMetadata metadata, string filePath,
        string? libraryName, TmdbMetadataService? tmdbMetadataService = null,
        string? representedLocation = null, int? seasonNumber = null,
        bool showBackdrop = true)
    {
        InitializeComponent();
        _tmdbMetadataService = tmdbMetadataService;
        _tmdbId = string.Equals(metadata.MediaType, "episode",
                StringComparison.OrdinalIgnoreCase)
            ? metadata.SeriesTmdbId ?? 0
            : string.Equals(metadata.MediaType, "tv",
                StringComparison.OrdinalIgnoreCase)
                ? metadata.SeriesTmdbId ?? metadata.TmdbId
                : metadata.TmdbId;
        _tmdbMediaType = string.Equals(metadata.MediaType, "tv",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(metadata.MediaType, "episode",
                StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
        _initialContentRating = metadata.ContentRating?.Trim() ?? string.Empty;
        _initialReleaseYear = metadata.ReleaseYear?.Trim() ?? string.Empty;
        _seasonNumber = seasonNumber;
        _showBackdrop = showBackdrop;
        if (_tmdbMetadataService is not null)
        {
            PosterGallery.Configure(_tmdbMetadataService, _tmdbId, _tmdbMediaType, _seasonNumber, _artworkLifetime.Token, _artworkOpened);
            BackdropGallery.Configure(_tmdbMetadataService, _tmdbId, _tmdbMediaType, _seasonNumber, _artworkLifetime.Token, _artworkOpened);
        }
        PosterGallery.StatusChanged += text => PosterTmdbStatusText.Text = text;
        BackdropGallery.StatusChanged += text => BackdropTmdbStatusText.Text = text;
        PosterGallery.ChoiceRequested += option => _ = SelectTmdbArtworkAsync(option);
        BackdropGallery.ChoiceRequested += option => _ = SelectTmdbArtworkAsync(option);
        Closed += (_, _) => { _artworkLifetime.Cancel(); PosterGallery.PauseLoading(true); BackdropGallery.PauseLoading(true); };

        MainTitleTextBox.Text = metadata.DisplayTitle?.Trim() ?? string.Empty;
        SortTitleTextBox.Text = string.IsNullOrWhiteSpace(metadata.SortTitle)
            ? MainTitleTextBox.Text
            : metadata.SortTitle.Trim();
        OverviewTextBox.Text = metadata.Overview?.Trim() ?? string.Empty;

        _posterPath = IsUsableImage(metadata.PosterLocalPath)
            ? metadata.PosterLocalPath : null;
        _backdropPath = IsUsableImage(metadata.BackdropLocalPath)
            ? metadata.BackdropLocalPath : null;
        _defaultPosterPath = _posterPath;
        _defaultBackdropPath = _backdropPath;
        SetArtworkPreview(_posterPath, PosterPreview, PosterPlaceholder, PosterPathText);
        SetArtworkPreview(_backdropPath, BackdropPreview, BackdropPlaceholder, BackdropPathText);
        BackdropSection.Visibility = showBackdrop
            ? Visibility.Visible : Visibility.Collapsed;

        var fileSize = 0L;
        try
        {
            if (File.Exists(filePath))
                fileSize = new FileInfo(filePath).Length;
        }
        catch (IOException)
        {
            // L'information de taille est facultative; le chemin reste affiché.
        }

        var representedPath = string.IsNullOrWhiteSpace(representedLocation)
            ? filePath : representedLocation;
        _mediaFolderPath = GetRepresentedLocationPath(representedPath);
        _isFolderMedia = Directory.Exists(_mediaFolderPath);
        var folderName = string.IsNullOrWhiteSpace(_mediaFolderPath)
            ? "—"
            : Path.GetFileName(_mediaFolderPath.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar));
        var location = _isFolderMedia ? _mediaFolderPath : filePath;
        _informationHeader = string.Join(Environment.NewLine,
            _isFolderMedia
                ? LocalizationService.FormatKey("MediaDetail.Edit.FolderLine", folderName)
                : LocalizationService.FormatKey("MediaDetail.Edit.FileLine", Path.GetFileName(filePath)),
            LocalizationService.FormatKey("MediaDetail.Edit.LocationLine", location),
            LocalizationService.FormatKey("MediaDetail.Edit.LibraryLine",
                string.IsNullOrWhiteSpace(libraryName) ? "—" : libraryName));
        MediaInformationText.Text = _informationHeader + Environment.NewLine +
            (_isFolderMedia
                ? LocalizationService.FormatKey("MediaDetail.Edit.FolderSizeLine",
                    LocalizationService.GetKey("MediaDetail.Edit.CalculatingSize"))
                : LocalizationService.FormatKey("MediaDetail.Edit.FileSizeLine", FormatFileSize(fileSize)));
        Loaded += (_, _) =>
        {
            if (_isFolderMedia)
                _ = LoadFolderSizeAsync();
            _ = EnsureArtworkOptionsLoadedAsync();
        };
        LocalizationService.ApplyToWindow(this);
    }



    public LibraryMediaEditResult? Result { get; private set; }

    private static bool IsUsableImage(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) &&
        ImageExtensions.Contains(Path.GetExtension(path),
            StringComparer.OrdinalIgnoreCase);

    private static string FormatFileSize(long bytes)
    {
        if (bytes <= 0)
            return LocalizationService.GetKey("Common.Unknown");
        if (bytes < 1024 * 1024)
            return LocalizationService.FormatKey("Common.Kilobytes", bytes / 1024d);
        if (bytes < 1024L * 1024 * 1024)
            return LocalizationService.FormatKey("Common.Megabytes", bytes / (1024d * 1024d));
        return LocalizationService.FormatKey("Common.Gigabytes", bytes / (1024d * 1024d * 1024d));
    }

    private void ChoosePoster_OnClick(object sender, RoutedEventArgs e) =>
        ChooseArtwork(isPoster: true);

    private void ChooseBackdrop_OnClick(object sender, RoutedEventArgs e) =>
        ChooseArtwork(isPoster: false);

    private void RestorePoster_OnClick(object sender, RoutedEventArgs e)
    {
        if (_defaultPosterPath is not null)
            SetArtwork(true, _defaultPosterPath);
    }

    private void RestoreBackdrop_OnClick(object sender, RoutedEventArgs e)
    {
        if (_defaultBackdropPath is not null)
            SetArtwork(false, _defaultBackdropPath);
    }

    private async void LoadPosterTmdb_OnClick(object sender, RoutedEventArgs e)
    {
        await EnsureArtworkOptionsLoadedAsync();
        if (_artworkLifetime.IsCancellationRequested) return;
        PosterGallery.RetryVisible();
        PosterGallery.BringIntoView();
    }

    private async void LoadBackdropTmdb_OnClick(object sender, RoutedEventArgs e)
    {
        await EnsureArtworkOptionsLoadedAsync();
        if (_artworkLifetime.IsCancellationRequested) return;
        BackdropGallery.RetryVisible();
        BackdropGallery.BringIntoView();
    }

    private async Task EnsureArtworkOptionsLoadedAsync()
    {
        if (_artworkOptionsLoaded || _artworkLifetime.IsCancellationRequested) return;
        if (_artworkOptionsLoadingTask is { } pending) { await pending; return; }
        // Own reset after assignment, including synchronously completed caches.
        _artworkOptionsLoadingTask = LoadArtworkOptionsCoreAsync();
        try { await _artworkOptionsLoadingTask; }
        finally { _artworkOptionsLoadingTask = null; }
    }

    private async Task LoadArtworkOptionsCoreAsync()
    {
        if (_tmdbMetadataService is null || _tmdbId <= 0)
        {
            PosterTmdbStatusText.Text = LocalizationService.Get("Aucune fiche TMDB disponible pour ce média.");
            BackdropTmdbStatusText.Text = PosterTmdbStatusText.Text;
            return;
        }
        PosterTmdbStatusText.Text = LocalizationService.Get("Chargement des affiches TMDB…");
        BackdropTmdbStatusText.Text = LocalizationService.Get("Chargement des fonds TMDB…");
        var started = Stopwatch.GetTimestamp();
        try
        {
            var options = _seasonNumber is >= 0
                ? await _tmdbMetadataService.LoadSeasonArtworkOptionsAsync(_tmdbId, _seasonNumber.Value, _artworkLifetime.Token)
                : await _tmdbMetadataService.LoadArtworkOptionsAsync(_tmdbId, _tmdbMediaType, cancellationToken: _artworkLifetime.Token);
            if (_artworkLifetime.IsCancellationRequested) return;
            PosterGallery.SetOptions(options.Where(option => !option.IsBackdrop));
            if (_showBackdrop) BackdropGallery.SetOptions(options.Where(option => option.IsBackdrop));
            _artworkOptionsLoaded = true;
            UiPerformanceTrace.Event("ARTWORK_GALLERY_DESCRIPTORS_READY",
                $"tmdb={_tmdbId} type={_tmdbMediaType} season={_seasonNumber} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} count={options.Count}");
        }
        catch (OperationCanceledException) when (_artworkLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_artworkLifetime.IsCancellationRequested) return;
            PosterTmdbStatusText.Text = LocalizationService.Get("Impossible de charger les affiches TMDB pour le moment.");
            BackdropTmdbStatusText.Text = LocalizationService.Get("Impossible de charger les fonds TMDB pour le moment.");
            UiPerformanceTrace.Event("ARTWORK_GALLERY_LIST_FAILED", $"tmdb={_tmdbId} cause={error.GetType().Name}");
        }
    }

    private async Task SelectTmdbArtworkAsync(TmdbArtworkOption option)
    {
        if (_artworkLifetime.IsCancellationRequested || _tmdbMetadataService is null) return;
        var isPoster = !option.IsBackdrop;
        var source = CancellationTokenSource.CreateLinkedTokenSource(_artworkLifetime.Token);
        if (isPoster) { _posterSelectionCancellation?.Cancel(); _posterSelectionCancellation = source; }
        else { _backdropSelectionCancellation?.Cancel(); _backdropSelectionCancellation = source; }
        _pendingArtworkSelections++;
        SaveButton.IsEnabled = false;
        PosterGallery.PauseLoading(true); BackdropGallery.PauseLoading(true);
        var status = isPoster ? PosterTmdbStatusText : BackdropTmdbStatusText;
        status.Text = LocalizationService.Get("Chargement de l’image sélectionnée…");
        try
        {
            var file = await _tmdbMetadataService.LoadArtworkChoiceFileAsync(option, _tmdbId, _tmdbMediaType,
                _seasonNumber, 900, true, BackgroundWorkPriority.Interaction, source.Token);
            // Validate the chosen file off UI before changing the editable path.
            var image = await ArtworkCacheService.Shared.LoadThumbnailAsync(file.Path, 900,
                BackgroundWorkPriority.Visible, source.Token);
            if (source.IsCancellationRequested || _artworkLifetime.IsCancellationRequested) return;
            if (image is null) throw new IOException("Selected artwork cannot be decoded.");
            SetArtwork(isPoster, file.Path);
            status.Text = LocalizationService.Get("Image sélectionnée. Enregistrez pour appliquer.");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (source.IsCancellationRequested || _artworkLifetime.IsCancellationRequested) return;
            status.Text = LocalizationService.Get("Impossible de charger cette image. Réessayez ou choisissez une autre image.");
            UiPerformanceTrace.Event("ARTWORK_GALLERY_SELECTION_FAILED", $"tmdb={_tmdbId} cause={error.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_posterSelectionCancellation, source)) _posterSelectionCancellation = null;
            if (ReferenceEquals(_backdropSelectionCancellation, source)) _backdropSelectionCancellation = null;
            source.Dispose();
            _pendingArtworkSelections--;
            if (!_artworkLifetime.IsCancellationRequested && _pendingArtworkSelections == 0)
            {
                SaveButton.IsEnabled = true;
                PosterGallery.PauseLoading(false); BackdropGallery.PauseLoading(false);
            }
        }
    }

    private void ChooseArtwork(bool isPoster)
    {
        var lastDirectory = GetLastArtworkDirectory();
        var dialog = new OpenFileDialog
        {
            Title = isPoster ? LocalizationService.Get("Choisir une affiche")
                : LocalizationService.GetKey("MediaDetail.Edit.ChooseBackdrop"),
            Filter = $"{LocalizationService.GetKey("MediaDetail.Edit.ImageFiles")}|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif",
            Multiselect = false,
            InitialDirectory = Directory.Exists(lastDirectory)
                ? lastDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) != true || !IsUsableImage(dialog.FileName))
            return;

        RememberArtworkDirectory(Path.GetDirectoryName(dialog.FileName));
        SetArtwork(isPoster, dialog.FileName);
    }

    private void ArtworkDropZone_OnDragOver(object sender, DragEventArgs e)
    {
        var path = GetDroppedImagePath(e);
        e.Effects = path is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void PosterDropZone_OnDrop(object sender, DragEventArgs e) =>
        SetDroppedArtwork(e, isPoster: true);

    private void BackdropDropZone_OnDrop(object sender, DragEventArgs e) =>
        SetDroppedArtwork(e, isPoster: false);

    private void SetDroppedArtwork(DragEventArgs e, bool isPoster)
    {
        var path = GetDroppedImagePath(e);
        if (path is null)
            return;

        RememberArtworkDirectory(Path.GetDirectoryName(path));
        SetArtwork(isPoster, path);
        e.Handled = true;
    }

    private static string? GetLastArtworkDirectory()
    {
        if (_lastArtworkDirectory is not null)
            return _lastArtworkDirectory;

        try
        {
            var saved = File.Exists(ArtworkDirectoryStatePath)
                ? File.ReadAllText(ArtworkDirectoryStatePath).Trim()
                : string.Empty;
            _lastArtworkDirectory = Directory.Exists(saved) ? saved : string.Empty;
        }
        catch (IOException)
        {
            _lastArtworkDirectory = string.Empty;
        }

        return _lastArtworkDirectory;
    }

    private static void RememberArtworkDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        _lastArtworkDirectory = directory;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ArtworkDirectoryStatePath)!);
            File.WriteAllText(ArtworkDirectoryStatePath, directory);
        }
        catch (IOException)
        {
            // Le choix de l'image reste valide même si la préférence ne peut
            // pas être enregistrée sur disque.
        }
    }

    private static string? GetDroppedImagePath(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return null;

        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        return files?.FirstOrDefault(IsUsableImage);
    }

    private void SetArtwork(bool isPoster, string path)
    {
        if (_artworkLifetime.IsCancellationRequested) return;
        if (isPoster) _posterSelectionCancellation?.Cancel();
        else _backdropSelectionCancellation?.Cancel();
        if (isPoster)
        {
            PosterSelectionChanged = true;
            _posterPath = path;
            SetArtworkPreview(_posterPath, PosterPreview, PosterPlaceholder, PosterPathText);
        }
        else
        {
            _backdropPath = path;
            SetArtworkPreview(_backdropPath, BackdropPreview, BackdropPlaceholder, BackdropPathText);
        }
    }

    private void SetArtworkPreview(string? path, Image preview,
        TextBlock placeholder, TextBlock pathText) =>
        _ = SetArtworkPreviewAsync(path, preview, placeholder, pathText);

    private async Task SetArtworkPreviewAsync(string? path, Image preview, TextBlock placeholder, TextBlock pathText)
    {
        var request = new object();
        preview.Tag = request;
        if (!IsUsableImage(path))
        {
            preview.Source = null;
            placeholder.Visibility = Visibility.Visible;
            pathText.Text = string.Empty;
            return;
        }
        try
        {
            var bitmap = await ArtworkCacheService.Shared.LoadThumbnailAsync(path!, 900,
                BackgroundWorkPriority.Visible, _artworkLifetime.Token);
            if (_artworkLifetime.IsCancellationRequested || !ReferenceEquals(preview.Tag, request)) return;
            preview.Source = bitmap;
            placeholder.Visibility = bitmap is null ? Visibility.Visible : Visibility.Collapsed;
            pathText.Text = bitmap is null ? string.Empty : path;
        }
        catch (OperationCanceledException) when (_artworkLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_artworkLifetime.IsCancellationRequested || !ReferenceEquals(preview.Tag, request)) return;
            placeholder.Visibility = Visibility.Visible;
            UiPerformanceTrace.Event("ARTWORK_EDIT_PREVIEW_FAILED", $"cause={error.GetType().Name}");
        }
    }

    private async Task LoadFolderSizeAsync()
    {
        if (string.IsNullOrWhiteSpace(_mediaFolderPath) ||
            !Directory.Exists(_mediaFolderPath))
            return;

        var size = await BackgroundTaskScheduler.Shared.Schedule(
            "dialog.folder-size", BackgroundWorkPriority.Visible,
            BackgroundResource.Disk, _ => CalculateFolderSize(_mediaFolderPath),
            key: $"folder-size:{_mediaFolderPath}");
        if (!IsVisible)
            return;

        MediaInformationText.Text = _informationHeader + Environment.NewLine +
            LocalizationService.FormatKey("MediaDetail.Edit.FolderSizeLine", FormatFileSize(size));
    }

    private static long CalculateFolderSize(string folderPath)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folderPath, "*",
                         SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // Un fichier verrouillé ne doit pas empêcher l'éditeur de s'ouvrir.
                }
                catch (UnauthorizedAccessException)
                {
                    // Un sous-dossier inaccessible est simplement ignoré.
                }
            }
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }

        return total;
    }

    private static string GetRepresentedLocationPath(string representedLocation)
    {
        var fullPath = representedLocation;
        try
        {
            fullPath = Path.GetFullPath(representedLocation);
        }
        catch (ArgumentException)
        {
            // Le chemin original sera tout de même affiché.
        }
        return fullPath;
    }

    private void ClearPoster_OnClick(object sender, RoutedEventArgs e)
    {
        _posterSelectionCancellation?.Cancel();
        PosterSelectionChanged = true;
        _posterPath = null;
        SetArtworkPreview(null, PosterPreview, PosterPlaceholder, PosterPathText);
    }

    private void ClearBackdrop_OnClick(object sender, RoutedEventArgs e)
    {
        _backdropSelectionCancellation?.Cancel();
        _backdropPath = null;
        SetArtworkPreview(null, BackdropPreview, BackdropPlaceholder, BackdropPathText);
    }

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (_pendingArtworkSelections > 0) return;
        var displayTitle = MainTitleTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(displayTitle))
        {
            MainTitleTextBox.Focus();
            return;
        }

        var sortTitle = SortTitleTextBox.Text.Trim();
        Result = new LibraryMediaEditResult(
            displayTitle,
            string.IsNullOrWhiteSpace(sortTitle) ? displayTitle : sortTitle,
            OverviewTextBox.Text.Trim(),
            _initialReleaseYear,
            _initialContentRating,
            _posterPath,
            _backdropPath);
        DialogResult = true;
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }
}
