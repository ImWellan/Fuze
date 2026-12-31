using System.Windows;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private TextDisclosureSettings _textDisclosureBeforePreview = new();
    private bool _textDisclosureInitialized;

    public TextDisclosureSettings TextDisclosureSettings => new()
    {
        MediaSynopsisEnabled = MediaSynopsisDisclosureCheckBox.IsChecked == true,
        ActorBiographyEnabled = ActorBiographyDisclosureCheckBox.IsChecked == true
    };

    private void InitializeTextDisclosureEditor()
    {
        _textDisclosureBeforePreview = TextDisclosureService.Current;
        MediaSynopsisDisclosureCheckBox.IsChecked = _textDisclosureBeforePreview.MediaSynopsisEnabled;
        ActorBiographyDisclosureCheckBox.IsChecked = _textDisclosureBeforePreview.ActorBiographyEnabled;
        _textDisclosureInitialized = true;
        Closed += (_, _) =>
        {
            if (DialogResult != true && !SettingsImported)
                TextDisclosureService.Apply(_textDisclosureBeforePreview);
        };
    }

    private void TextDisclosurePreference_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_textDisclosureInitialized)
            TextDisclosureService.Apply(TextDisclosureSettings);
    }
}
