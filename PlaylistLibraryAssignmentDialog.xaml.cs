using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class PlaylistLibraryAssignmentDialog : Window
{
    public PlaylistLibraryAssignmentDialog(string playlistName,
        IEnumerable<MediaLibraryData> libraries, int remainingCount)
    {
        InitializeComponent();
        PlaylistNameText.Text = playlistName;
        foreach (var library in libraries
                     .Where(library => library is not null &&
                         !string.IsNullOrWhiteSpace(library.Name))
                     .OrderBy(library => library.Name, NaturalTextComparer.Instance))
            LibraryComboBox.Items.Add(library.Name);
        if (LibraryComboBox.Items.Count > 0)
            LibraryComboBox.SelectedIndex = 0;
        AssignAllButton.Visibility = remainingCount > 1
            ? Visibility.Visible : Visibility.Collapsed;
        LocalizationService.ApplyToWindow(this);
    }



    public string SelectedLibraryName =>
        LibraryComboBox.SelectedItem as string ?? string.Empty;

    public bool AssignAllRemaining { get; private set; }

    private bool HasSelection() =>
        !string.IsNullOrWhiteSpace(SelectedLibraryName);

    private void AssignOne_OnClick(object sender, RoutedEventArgs e)
    {
        if (!HasSelection())
            return;
        AssignAllRemaining = false;
        DialogResult = true;
    }

    private void AssignAll_OnClick(object sender, RoutedEventArgs e)
    {
        if (!HasSelection())
            return;
        AssignAllRemaining = true;
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        DialogResult = false;
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender,
        MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;
        DragMove();
        e.Handled = true;
    }
}
