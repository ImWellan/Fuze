using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class PlaylistCreationDialog : Window
{
    public PlaylistCreationDialog(IEnumerable<MediaLibraryData> libraries,
        CustomPlaylistData? playlist = null)
    {
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);

        LibraryComboBox.Items.Add(new LibraryChoice(null,
            LocalizationService.Get("Aucune médiathèque")));
        foreach (var library in libraries.Where(item => item is not null)
                     .OrderBy(item => item.Name, NaturalTextComparer.Instance))
            LibraryComboBox.Items.Add(new LibraryChoice(library.Name, library.Name));
        LibraryComboBox.SelectedIndex = 0;
        SmartRules = playlist?.SmartRules is null ? null :
            System.Text.Json.JsonSerializer.Deserialize<SmartPlaylistRuleGroup>(
                System.Text.Json.JsonSerializer.Serialize(playlist.SmartRules));
        PlaylistKindComboBox.SelectedIndex = playlist?.Kind == "SmartPlaylist" ? 1 : 0;

        if (playlist is not null)
        {
            Title = LocalizationService.Get("Modifier la playlist");
            DialogTitleText.Text = Title;
            SubmitButton.Content = LocalizationService.Get("Enregistrer");
            NameTextBox.Text = playlist.Name;
            CustomImagePath = playlist.CustomImagePath;
            ShowInLibraryCheckBox.IsChecked = playlist.ShowInLibrary;
            foreach (var choice in LibraryComboBox.Items.OfType<LibraryChoice>())
                if (string.Equals(choice.Value, playlist.LibraryName,
                    StringComparison.OrdinalIgnoreCase))
                {
                    LibraryComboBox.SelectedItem = choice;
                    break;
                }
            if (!string.IsNullOrWhiteSpace(CustomImagePath))
                UpdateImagePreview();
            PlaylistKindComboBox.IsEnabled = false;
        }

        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
        };
    }

    public string PlaylistName => NameTextBox.Text.Trim();
    public string SelectedLibraryName =>
        (LibraryComboBox.SelectedItem as LibraryChoice)?.Value ?? string.Empty;
    public string CustomImagePath { get; private set; } = string.Empty;
    public bool ShowInLibrary => ShowInLibraryCheckBox.IsChecked == true;
    public string PlaylistKind => (PlaylistKindComboBox.SelectedItem as ComboBoxItem)?
        .Tag as string ?? "Normal";
    public SmartPlaylistRuleGroup? SmartRules { get; private set; }

    private void PlaylistKindComboBox_OnSelectionChanged(object sender,
        SelectionChangedEventArgs e)
    {
        if (EditRulesButton is null) return;
        var smart = PlaylistKind == "SmartPlaylist";
        EditRulesButton.Visibility = smart ? Visibility.Visible : Visibility.Collapsed;
        RulesSummaryText.Visibility = smart ? Visibility.Visible : Visibility.Collapsed;
        RulesSummaryText.Text = LocalizationService.Get(SmartRules is null ?
            "Aucune règle définie." : "Règles configurées.");
    }

    private void EditRulesButton_OnClick(object sender, RoutedEventArgs e)
    {
        var editor = new SmartPlaylistRulesDialog(SmartRules);
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(editor, this) != true) return;
        SmartRules = editor.Rules;
        RulesSummaryText.Text = LocalizationService.Get("Règles configurées.");
    }

    private sealed record LibraryChoice(string? Value, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private void ChooseImageButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Get("Choisir une affiche"),
            Filter = LocalizationService.Get(
                "Images|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|Tous les fichiers|*.*"),
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = Environment.GetFolderPath(
                Environment.SpecialFolder.MyPictures)
        };

        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) != true)
            return;

        CustomImagePath = dialog.FileName;
        UpdateImagePreview();
    }

    private void RemoveImageButton_OnClick(object sender, RoutedEventArgs e)
    {
        var confirmation = new ConfirmCloseDialog(
            "Retirer l’image",
            "Retirer l’image personnalisée ?",
            "La playlist reviendra automatiquement à son affiche générée.",
            "Retirer");
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(confirmation, this) != true || !confirmation.Confirmed)
            return;

        CustomImagePath = string.Empty;
        UpdateImagePreview();
    }

    private void UpdateImagePreview()
    {
        var hasPath = !string.IsNullOrWhiteSpace(CustomImagePath);
        RemoveImageButton.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
        ImagePreviewHost.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
        ImagePathText.Text = hasPath ? Path.GetFileName(CustomImagePath) : string.Empty;
        ImagePreview.Source = null;
        if (!hasPath || !File.Exists(CustomImagePath))
        {
            RecenterAfterContentChange();
            return;
        }

        try
        {
            ImagePreview.Source = LoadPreviewImage(CustomImagePath);
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          NotSupportedException or ArgumentException)
        {
            // Le chemin reste visible et pourra être remplacé ou retiré.
        }

        RecenterAfterContentChange();
    }

    private void RecenterAfterContentChange()
    {
        SecondaryWindowService.RecenterAfterLayout(this);
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        DragMove();
        e.Handled = true;
    }

    private static ImageSource? LoadPreviewImage(string path)
    {
        var decoder = BitmapDecoder.Create(new Uri(path, UriKind.Absolute),
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0)
            return null;

        var frame = decoder.Frames[0];
        var orientation = 1;
        if (frame.Metadata is BitmapMetadata metadata)
        {
            var value = metadata.GetQuery("/app1/ifd/{ushort=274}");
            orientation = value switch
            {
                ushort number => number,
                short number => number,
                byte number => number,
                _ => 1
            };
        }

        Transform transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => CreateExifTransform(-1, 1, 270),
            6 => new RotateTransform(90),
            7 => CreateExifTransform(-1, 1, 90),
            8 => new RotateTransform(270),
            _ => Transform.Identity
        };
        BitmapSource image = orientation is >= 2 and <= 8
            ? new TransformedBitmap(frame, transform)
            : frame;
        image.Freeze();
        return image;
    }

    private static Transform CreateExifTransform(double scaleX, double scaleY,
        double angle)
    {
        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(scaleX, scaleY));
        group.Children.Add(new RotateTransform(angle));
        return group;
    }

    private void CreateButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(PlaylistName))
        {
            ValidationText.Text = LocalizationService.Get(
                "Entrez un nom pour la playlist.");
            ValidationText.Visibility = Visibility.Visible;
            NameTextBox.Focus();
            return;
        }

        if (PlaylistKind == "SmartPlaylist" &&
            !SmartPlaylistService.Validate(SmartRules, out var error))
        {
            ValidationText.Text = LocalizationService.Get(error);
            ValidationText.Visibility = Visibility.Visible;
            return;
        }

        DialogResult = true;
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void NameTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CreateButton_OnClick(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }
}
