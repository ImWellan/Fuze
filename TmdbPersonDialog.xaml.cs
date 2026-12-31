using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FusePlayer.Models;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

public partial class TmdbPersonDialog : Window
{
    private readonly Action<string>? _openOwnedMedia;
    private readonly IReadOnlyDictionary<int, string> _ownedMedia;
    private IReadOnlyList<TmdbKnownForMetadata> _knownForItems = [];
    private readonly ExpandableTextController _biographyDisclosure;

    public TmdbPersonDialog(TmdbPersonMetadata person,
        IReadOnlyDictionary<int, string>? ownedMedia = null,
        Action<string>? openOwnedMedia = null)
    {
        InitializeComponent();
        _biographyDisclosure = new(BiographyText, BiographyTogglePanel,
            TextDisclosureKind.ActorBiography);
        Closed += (_, _) => _biographyDisclosure.Dispose();
        _ownedMedia = ownedMedia ?? new Dictionary<int, string>();
        _openOwnedMedia = openOwnedMedia;
        UpdatePerson(person);
        LocalizationService.ApplyToWindow(this);
    }

    public void UpdatePerson(TmdbPersonMetadata person)
    {
        HeaderText.Text = person.Name;
        NameText.Text = person.Name;
        DepartmentText.Text = string.IsNullOrWhiteSpace(person.KnownForDepartment)
            ? LocalizationService.Get("Informations TMDB")
            : person.KnownForDepartment;
        PersonalInfoText.Text = BuildPersonalInfo(person);
        _biographyDisclosure.SetText(string.IsNullOrWhiteSpace(person.Biography)
            ? LocalizationService.Get("Aucune biographie disponible.")
            : person.Biography, person.TmdbId);
        SetImage(ProfileImage, person.ProfileLocalPath);
        BuildSocialLinks(person);
        BuildKnownFor(person.KnownFor);
    }

    private static string BuildPersonalInfo(TmdbPersonMetadata person)
    {
        var values = new List<string>();
        if (person.Birthday is DateTime birthday)
        {
            var age = DateTime.Today.Year - birthday.Year;
            if (birthday.Date > DateTime.Today.AddYears(-age))
                age--;
            values.Add($"Né(e) le {birthday:dd MMMM yyyy} ({Math.Max(0, age)} ans)");
        }
        if (!string.IsNullOrWhiteSpace(person.PlaceOfBirth))
            values.Add($"Lieu de naissance : {person.PlaceOfBirth}");
        return values.Count == 0 ? LocalizationService.Get("Informations personnelles indisponibles")
            : string.Join(Environment.NewLine, values);
    }

    private void BuildSocialLinks(TmdbPersonMetadata person)
    {
        SocialLinksPanel.Children.Clear();
        AddSocialLink("Instagram", person.Instagram,
            id => $"https://instagram.com/{id}");
        AddSocialLink("Facebook", person.Facebook,
            id => $"https://facebook.com/{id}");
        AddSocialLink("X", person.Twitter,
            id => $"https://x.com/{id}");
    }

    private void AddSocialLink(string label, string? value, Func<string, string> urlBuilder)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var button = new Button
        {
            Content = label,
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 7, 0),
            Background = global::FusePlayer.Services.ThemeService.Brush("AccentPrimaryShade024"),
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade001"),
            BorderThickness = new Thickness(0),
            Tag = urlBuilder(value)
        };
        button.Click += (_, _) =>
        {
            if (button.Tag is not string url)
                return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception exception) when (exception is InvalidOperationException or
                                              System.ComponentModel.Win32Exception)
            {
            }
        };
        SocialLinksPanel.Children.Add(button);
    }

    private void BuildKnownFor(IEnumerable<TmdbKnownForMetadata> items)
    {
        _knownForItems = items.ToArray();
        RenderKnownForItems(_knownForItems);
    }

    private void RenderKnownForItems(IEnumerable<TmdbKnownForMetadata> items)
    {
        KnownForPanel.Children.Clear();
        foreach (var item in items.Take(20))
        {
            var card = new StackPanel
            {
                Width = 112,
                Margin = new Thickness(0, 0, 10, 0)
            };
            var poster = new Border
            {
                Width = 104,
                Height = 136,
                Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade001"),
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true
            };
            SetImage(poster, item.PosterLocalPath);
            card.Children.Add(poster);
            card.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Year) ? item.Title : $"{item.Title} ({item.Year})",
                Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade023"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0)
            });

            if (_ownedMedia.TryGetValue(item.TmdbId, out var ownedPath))
            {
                var ownedButton = new Button
                {
                    Content = LocalizationService.Get("Ouvrir"),
                    Height = 26,
                    Margin = new Thickness(0, 5, 0, 0),
                    Background = global::FusePlayer.Services.ThemeService.Brush("AccentPrimaryShade001"),
                    Foreground = global::FusePlayer.Services.ThemeService.Brush("TextOnAccentShade003"),
                    BorderThickness = new Thickness(0),
                    Tag = ownedPath
                };
                ownedButton.Click += OwnedMediaButton_OnClick;
                card.Children.Add(ownedButton);
            }
            else
            {
                card.Children.Add(new TextBlock
                {
                    Text = LocalizationService.Get("Non présent dans cette médiathèque"),
                    Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade032"),
                    FontSize = 9.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 5, 0, 0)
                });
            }

            KnownForPanel.Children.Add(card);
        }
    }

    private void KnownForFilterComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KnownForFilterComboBox.SelectedItem is not ComboBoxItem { Tag: string filter })
            return;
        var filtered = filter switch
        {
            "movie" => _knownForItems.Where(item => item.MediaType.Equals("movie",
                StringComparison.OrdinalIgnoreCase)),
            "tv" => _knownForItems.Where(item => item.MediaType.Equals("tv",
                StringComparison.OrdinalIgnoreCase)),
            "acting" => _knownForItems.Where(item => item.Department.Contains("Acting",
                StringComparison.OrdinalIgnoreCase)),
            "production" => _knownForItems.Where(item => item.Department.Contains("Production",
                StringComparison.OrdinalIgnoreCase)),
            "writing" => _knownForItems.Where(item => item.Department.Contains("Writing",
                StringComparison.OrdinalIgnoreCase)),
            _ => _knownForItems
        };
        RenderKnownForItems(filtered);
    }

    private void OwnedMediaButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            _openOwnedMedia?.Invoke(path);
            Close();
        }
    }

    private static void SetImage(Border border, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 300;
            image.EndInit();
            image.Freeze();
            // Conserver le portrait complet dans l’encadré, sans recadrage.
            border.Child = new Image { Source = image, Stretch = Stretch.UniformToFill };
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
        }
    }

    private static void SetImage(Image imageControl, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 300;
            image.EndInit();
            image.Freeze();
            imageControl.Source = image;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
        }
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
