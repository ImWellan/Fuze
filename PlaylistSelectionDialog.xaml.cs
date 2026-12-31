using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class PlaylistSelectionDialog : Window
{
    private readonly List<CheckBox> _playlistChecks = [];

    public PlaylistSelectionDialog(IEnumerable<CustomPlaylistData> playlists)
    {
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);

        foreach (var playlist in playlists
                     .Where(item => item is not null && item.Kind != "SmartPlaylist")
                     .OrderBy(item => item.Name,
                         NaturalTextComparer.Instance))
        {
            var label = string.IsNullOrWhiteSpace(playlist.LibraryName)
                ? playlist.Name
                : $"{playlist.Name}  •  {playlist.LibraryName}";
            var check = new CheckBox
            {
                Content = label,
                Tag = playlist,
                IsChecked = false,
                Style = (Style)FindResource("FuseSettingsToggle"),
                Margin = new Thickness(0, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _playlistChecks.Add(check);
            PlaylistOptionsPanel.Children.Add(check);
        }

        if (_playlistChecks.Count == 0)
        {
            EmptyStateText.Visibility = Visibility.Visible;
            ConfirmButton.IsEnabled = false;
        }
    }

    public IReadOnlyList<CustomPlaylistData> SelectedPlaylists =>
        _playlistChecks
            .Where(check => check.IsChecked == true)
            .Select(check => check.Tag)
            .OfType<CustomPlaylistData>()
            .ToArray();

    private void ConfirmButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (SelectedPlaylists.Count == 0)
            return;
        DialogResult = true;
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void TitleBar_OnMouseLeftButtonDown(object sender,
        MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;
        DragMove();
        e.Handled = true;
    }
}
