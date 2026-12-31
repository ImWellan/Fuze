using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Models;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

public sealed record MediaLibraryAdvancedSettingsResult(
    string Visibility,
    string CertificationCountry,
    bool UseOriginalTitles,
    string ArtworkLanguagePreference,
    bool HideSingleSeason);

public partial class MediaLibraryAdvancedSettingsDialog : Window
{
    private readonly MediaLibraryData _library;
    private readonly SettingDependencies _settingDependencies = new();

    public MediaLibraryAdvancedSettingsDialog(MediaLibraryData library)
    {
        _library = library;
        InitializeComponent();
        LibraryNameText.Text = library.Name;
        LocalizationService.SetPreserveUserText(LibraryNameText, true);
        SelectByTag(VisibilityComboBox, string.IsNullOrWhiteSpace(library.Visibility)
            ? "home-search" : library.Visibility);
        SelectByTag(CertificationCountryComboBox, string.IsNullOrWhiteSpace(library.CertificationCountry)
            ? "US" : library.CertificationCountry);
        UseOriginalTitlesCheckBox.IsChecked = library.UseOriginalTitles;
        SelectByTag(ArtworkLanguageComboBox, string.IsNullOrWhiteSpace(library.ArtworkLanguagePreference)
            ? "library" : library.ArtworkLanguagePreference);
        SelectByTag(SeasonDisplayComboBox, library.HideSingleSeason ? "hide-single" : "always");
        _settingDependencies.Add(SeasonDisplaySettings,
            () => library.Type?.Trim().ToLowerInvariant() is "tv" or "television" or "series" or "anime" or "other-series");
        Closed += (_, _) => _settingDependencies.Dispose();
        LocalizationService.ApplyToWindow(this);
    }

    public MediaLibraryAdvancedSettingsResult? Result { get; private set; }

    private static void SelectByTag(ComboBox comboBox, string tag)
    {
        var item = comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(candidate =>
            string.Equals(candidate.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase));
        comboBox.SelectedItem = item ?? comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private static string SelectedTag(ComboBox comboBox, string fallback) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        Result = new MediaLibraryAdvancedSettingsResult(
            SelectedTag(VisibilityComboBox, "home-search"),
            SelectedTag(CertificationCountryComboBox, "US"),
            UseOriginalTitlesCheckBox.IsChecked == true,
            SelectedTag(ArtworkLanguageComboBox, "library"),
            string.Equals(SelectedTag(SeasonDisplayComboBox, "always"),
                "hide-single", StringComparison.OrdinalIgnoreCase));
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => Close();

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
