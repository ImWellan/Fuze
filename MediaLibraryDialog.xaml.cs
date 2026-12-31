using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MediaLibraryDialog : Window
{
    private const int MaximumVisibleFolderCount = 5;
    private const double FolderListRowHeight = 42;
    private const double FolderListChromeHeight = 14;
    private const double FolderListMaximumHeight = 228;

    private sealed class LibraryTypeOption
    {
        public required string Id { get; init; }
        public required string Label { get; init; }
        public required string Cover { get; init; }

        public override string ToString() => $"{Cover}  {Label}";
    }

    private sealed class FolderItem
    {
        public required string Path { get; init; }
        public string DisplayName => System.IO.Path.GetFileName(
            Path.TrimEnd(System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar));
    }

    private readonly ObservableCollection<FolderItem> _folders = [];
    private readonly IReadOnlyList<MediaLibraryData> _existingLibraries;
    private readonly MediaLibraryData? _libraryToEdit;
    // Conserver le type historique lors de l'édition d'une médiathèque afin
    // que le regroupement « Autre série » ne force pas une resynchronisation
    // simplement parce que son identifiant interne a été normalisé.
    private readonly string? _editingLibraryType;
    private string _lastFolderPath;

    public MediaLibraryDialog(string? initialFolderPath = null,
        IEnumerable<MediaLibraryData>? existingLibraries = null,
        MediaLibraryData? libraryToEdit = null)
    {
        InitializeComponent();
        _folders.CollectionChanged += (_, _) => UpdateFolderScrollBarVisibility();
        _existingLibraries = (existingLibraries ?? [])
            .Where(library => library is not null)
            .Select(library => new MediaLibraryData
            {
                NavigationId = library.NavigationId,
                Name = library.Name,
                Type = library.Type,
                Cover = library.Cover,
                Language = library.Language,
                Visibility = library.Visibility,
                CertificationCountry = library.CertificationCountry,
                UseOriginalTitles = library.UseOriginalTitles,
                ArtworkLanguagePreference = library.ArtworkLanguagePreference,
                HideSingleSeason = library.HideSingleSeason,
                AutoSynchronize = library.AutoSynchronize,
                IsSynchronized = library.IsSynchronized,
                SynchronizedElementCount = library.SynchronizedElementCount,
                SynchronizedFiles = [.. (library.SynchronizedFiles ?? [])],
                Folders = [.. (library.Folders ?? [])],
                Files = [.. (library.Files ?? [])]
            })
            .ToArray();
        _editingLibraryType = libraryToEdit?.Type;
        _libraryToEdit = libraryToEdit;
        _lastFolderPath = Directory.Exists(initialFolderPath)
            ? initialFolderPath
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        LibraryTypeComboBox.ItemsSource = new[]
        {
            new LibraryTypeOption { Id = "other-series", Label = LocalizationService.Get("Autre série"), Cover = "📚" },
            new LibraryTypeOption { Id = "other-video", Label = LocalizationService.Get("Autre vidéo"), Cover = "📹" },
            new LibraryTypeOption { Id = "documentary", Label = LocalizationService.Get("Documentaires"), Cover = "📖" },
            new LibraryTypeOption { Id = "movie", Label = LocalizationService.Get("Films"), Cover = "🎬" },
            new LibraryTypeOption { Id = "animated-movie", Label = LocalizationService.Get("Films animés"), Cover = "✨" },
            new LibraryTypeOption { Id = "music", Label = LocalizationService.Get("Musique"), Cover = "🎵" },
            new LibraryTypeOption { Id = "anime", Label = LocalizationService.Get("Séries animées"), Cover = "🌸" },
            new LibraryTypeOption { Id = "tv", Label = LocalizationService.Get("Séries télévisées"), Cover = "📺" }
        }.OrderBy(option => option.Label, NaturalTextComparer.Instance)
            .ToArray();
        LibraryTypeComboBox.SelectedIndex = 0;
        LibraryFoldersItemsControl.ItemsSource = _folders;
        UpdateFolderScrollBarVisibility();
        RemoveFolderButton.IsEnabled = false;
        LocalizationService.ApplyToWindow(this);
        LibraryNamePlaceholder.Text = LocalizationService.CurrentLanguage == "fr"
            ? "Nom de la médiathèque"
            : "Media library name";
        LibraryNamePlaceholder.Visibility = Visibility.Visible;

        if (libraryToEdit is not null)
        {
            DialogTitleText.Text = LocalizationService.Get("MODIFIER LA MÉDIATHÈQUE");
            ConfirmButton.Content = LocalizationService.Get("Enregistrer les modifications");
            LibraryNameTextBox.Text = libraryToEdit.Name;
            var typeIndex = LibraryTypeComboBox.Items
                .OfType<LibraryTypeOption>()
                .ToList()
                .FindIndex(option => string.Equals(option.Id,
                    LibraryMediaTypePolicy.EditorKey(libraryToEdit.Type), StringComparison.Ordinal));
            if (typeIndex >= 0)
                LibraryTypeComboBox.SelectedIndex = typeIndex;
            else
            {
                // Preserve an unrecognized persisted type rather than silently
                // selecting the first (possibly Series) entry during an edit.
                var options = LibraryTypeComboBox.Items.OfType<LibraryTypeOption>().ToList();
                options.Add(new LibraryTypeOption { Id = libraryToEdit.Type,
                    Label = libraryToEdit.Type, Cover = libraryToEdit.Cover });
                LibraryTypeComboBox.ItemsSource = options;
                LibraryTypeComboBox.SelectedIndex = options.Count - 1;
            }
            var languageIndex = LibraryLanguageComboBox.Items
                .OfType<ComboBoxItem>()
                .ToList()
                .FindIndex(item => string.Equals(item.Tag as string, libraryToEdit.Language,
                    StringComparison.OrdinalIgnoreCase));
            LibraryLanguageComboBox.SelectedIndex = languageIndex >= 0 ? languageIndex : 0;
            AutoSynchronizeCheckBox.IsChecked = libraryToEdit.AutoSynchronize;
            foreach (var folder in libraryToEdit.Folders ?? [])
            {
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                    _folders.Add(new FolderItem { Path = folder });
            }
            FoldersEmptyText.Visibility = _folders.Count == 0
                ? Visibility.Visible : Visibility.Hidden;
            RemoveFolderButton.IsEnabled = _folders.Count > 0;
            LibraryNamePlaceholder.Visibility = Visibility.Collapsed;
        }
    }

    public MediaLibraryData? Result { get; private set; }
    public string LastFolderPath => _lastFolderPath;




    private void UpdateFolderScrollBarVisibility()
    {
        if (LibraryFoldersScrollViewer is null)
            return;

        var hasOverflow = _folders.Count > MaximumVisibleFolderCount;
        if (hasOverflow)
        {
            // Au-delà de cinq dossiers, rendre la hauteur à la limite prévue
            // pour que le sixième soit le premier élément réellement défilable.
            LibraryFoldersScrollViewer.ClearValue(FrameworkElement.HeightProperty);
        }
        else
        {
            // Ajuster la hauteur au nombre exact de lignes, avec quelques
            // pixels de jeu pour absorber les bordures et les arrondis WPF.
            var rowCount = Math.Max(1, _folders.Count);
            var desiredHeight = Math.Min(FolderListMaximumHeight,
                rowCount * FolderListRowHeight + FolderListChromeHeight);
            LibraryFoldersScrollViewer.Height = desiredHeight;
            LibraryFoldersScrollViewer.ScrollToTop();
        }

        // Cinq dossiers tiennent maintenant réellement dans la zone : aucun
        // défilement ne peut révéler un emplacement vide. Il devient
        // disponible uniquement lorsqu'un sixième dossier existe.
        var visibility = hasOverflow
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;
        LibraryFoldersScrollViewer.VerticalScrollBarVisibility = visibility;
    }

    private void LibraryNameTextBox_OnTextChanged(object sender, TextChangedEventArgs e) =>
        LibraryNamePlaceholder.Visibility = string.IsNullOrWhiteSpace(LibraryNameTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void LibraryNameTextBox_OnGotFocus(object sender, RoutedEventArgs e) =>
        LibraryNamePlaceholder.Visibility = Visibility.Collapsed;

    private void LibraryNameTextBox_OnLostFocus(object sender, RoutedEventArgs e) =>
        LibraryNamePlaceholder.Visibility = string.IsNullOrWhiteSpace(LibraryNameTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void AddFolder_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = LocalizationService.Get("Choisir un dossier de médiathèque"),
            Multiselect = true,
            InitialDirectory = Directory.Exists(_lastFolderPath)
                ? _lastFolderPath
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) != true)
            return;

        var selectedFolders = (dialog.FolderNames ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();
        if (selectedFolders.Count == 0 && !string.IsNullOrWhiteSpace(dialog.FolderName))
            selectedFolders.Add(dialog.FolderName);

        // OpenFolderDialog navigue dans le dossier indiqué par InitialDirectory.
        // Conserver le dossier parent du choix évite que la prochaine ouverture
        // descende automatiquement d'un niveau dans le dossier sélectionné.
        var firstSelectedFolder = selectedFolders.FirstOrDefault(Directory.Exists);
        if (!string.IsNullOrWhiteSpace(firstSelectedFolder))
            _lastFolderPath = GetPickerDirectory(firstSelectedFolder);

        var addedCount = 0;
        var invalidSelection = false;
        var normalizedSelections = new List<string>();

        foreach (var selectedFolder in selectedFolders
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string folder;
            try
            {
                folder = System.IO.Path.GetFullPath(selectedFolder.Trim());
            }
            catch (Exception exception) when (exception is ArgumentException or
                                              NotSupportedException or PathTooLongException)
            {
                invalidSelection = true;
                continue;
            }

            if (_folders.Any(item => string.Equals(item.Path, folder,
                    StringComparison.OrdinalIgnoreCase)))
                continue;

            normalizedSelections.Add(folder);
        }

        var conflictingFolderCount = normalizedSelections.Count(folder =>
            _existingLibraries.Any(library => (library.Folders ?? [])
                .Any(existingFolder => PathsOverlap(existingFolder, folder))));
        var applyConflictDecisionToAll = false;
        foreach (var folder in normalizedSelections)
        {
            var conflictingLibraries = _existingLibraries
                .Where(library => (library.Folders ?? [])
                    .Any(existingFolder => PathsOverlap(existingFolder, folder)))
                .Select(library => library.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (conflictingLibraries.Length > 0 && !applyConflictDecisionToAll)
            {
                var decision = ConfirmFolderReuse(folder, conflictingLibraries,
                    showApplyToAll: conflictingFolderCount > 1);
                if (!decision.Confirmed)
                    continue;

                applyConflictDecisionToAll = decision.ApplyToAll;
            }

            _folders.Add(new FolderItem { Path = folder });
            addedCount++;
        }

        if (addedCount > 0)
        {
            FoldersEmptyText.Visibility = Visibility.Hidden;
            RemoveFolderButton.IsEnabled = true;
            ValidationText.Visibility = Visibility.Collapsed;
        }
        else if (invalidSelection)
        {
            ValidationText.Text = LocalizationService.Get("Le dossier choisi n’est pas valide.");
            ValidationText.Visibility = Visibility.Visible;
        }
    }

    private static string GetPickerDirectory(string folder)
    {
        try
        {
            var fullPath = System.IO.Path.GetFullPath(folder.Trim());
            return Directory.GetParent(fullPath)?.FullName ?? fullPath;
        }
        catch (Exception exception) when (exception is ArgumentException or
                                          NotSupportedException or PathTooLongException)
        {
            return folder;
        }
    }

    private (bool Confirmed, bool ApplyToAll) ConfirmFolderReuse(
        string folder, IReadOnlyList<string> conflictingLibraries,
        bool showApplyToAll)
    {
        var libraryNames = string.Join(", ", conflictingLibraries);
        var folderName = System.IO.Path.GetFileName(folder.TrimEnd(
            System.IO.Path.DirectorySeparatorChar,
            System.IO.Path.AltDirectorySeparatorChar));
        var description = LocalizationService.Format(
            "Le dossier « {0} » est déjà associé à la médiathèque « {1} ». Voulez-vous quand même l’ajouter à cette nouvelle médiathèque?",
            string.IsNullOrWhiteSpace(folderName) ? folder : folderName,
            libraryNames);
        var confirmation = new ConfirmCloseDialog(
            "Dossier déjà utilisé",
            "Ce dossier a déjà été ajouté à une autre médiathèque.",
            description,
            "Ajouter quand même",
            showApplyToAll);
        var confirmed = FusePlayer.Services.SecondaryWindowService.ShowDialog(confirmation, this) == true && confirmation.Confirmed;
        return (confirmed, confirmed && confirmation.ApplyToAll);
    }

    private static bool PathsOverlap(string first, string second)
    {
        try
        {
            var firstPath = System.IO.Path.GetFullPath(first.Trim())
                .TrimEnd(System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar);
            var secondPath = System.IO.Path.GetFullPath(second.Trim())
                .TrimEnd(System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar);
            if (string.Equals(firstPath, secondPath, StringComparison.OrdinalIgnoreCase))
                return true;

            var separator = System.IO.Path.DirectorySeparatorChar.ToString();
            return firstPath.StartsWith(secondPath + separator,
                       StringComparison.OrdinalIgnoreCase) ||
                   secondPath.StartsWith(firstPath + separator,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or
                                          NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void RemoveFolderItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FolderItem item })
            return;

        _folders.Remove(item);
        FoldersEmptyText.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Hidden;
        RemoveFolderButton.IsEnabled = _folders.Count > 0;
        e.Handled = true;
    }

    private void RemoveAllFolders_OnClick(object sender, RoutedEventArgs e)
    {
        _folders.Clear();
        FoldersEmptyText.Visibility = Visibility.Visible;
        RemoveFolderButton.IsEnabled = false;
    }

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        var name = LibraryNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ValidationText.Text = LocalizationService.Get("Donnez un nom à la médiathèque.");
            ValidationText.Visibility = Visibility.Visible;
            LibraryNameTextBox.Focus();
            return;
        }

        if (_folders.Count == 0)
        {
            ValidationText.Text = LocalizationService.Get("Ajoutez au moins un dossier à la médiathèque.");
            ValidationText.Visibility = Visibility.Visible;
            return;
        }

        if (LibraryTypeComboBox.SelectedItem is not LibraryTypeOption type)
            return;

        var language = (LibraryLanguageComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system";
        var resultType = type.Id;
        if (_editingLibraryType is not null && string.Equals(type.Id,
                LibraryMediaTypePolicy.EditorKey(_editingLibraryType), StringComparison.Ordinal))
            resultType = _editingLibraryType!;

        Result = new MediaLibraryData
        {
            NavigationId = _libraryToEdit?.NavigationId ?? Guid.NewGuid().ToString("N"),
            Name = name,
            Type = resultType,
            Cover = type.Cover,
            Language = language,
            AutoSynchronize = AutoSynchronizeCheckBox.IsChecked == true,
            Visibility = _libraryToEdit?.Visibility ?? "home-search",
            CertificationCountry = _libraryToEdit?.CertificationCountry ?? "US",
            UseOriginalTitles = _libraryToEdit?.UseOriginalTitles ?? false,
            ArtworkLanguagePreference = _libraryToEdit?.ArtworkLanguagePreference ?? "library",
            HideSingleSeason = _libraryToEdit?.HideSingleSeason ?? false,
            IsSynchronized = _libraryToEdit?.IsSynchronized ?? false,
            SynchronizedElementCount = _libraryToEdit?.SynchronizedElementCount,
            SynchronizedFiles = [.. (_libraryToEdit?.SynchronizedFiles ?? [])],
            Folders = _folders.Select(item => item.Path).ToList(),
            Files = [.. (_libraryToEdit?.Files ?? [])]
        };
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.FocusedElement is not Button)
        {
            Confirm_OnClick(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        DragMove();
        e.Handled = true;
    }
}
