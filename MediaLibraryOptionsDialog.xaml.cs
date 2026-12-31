using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

public enum MediaLibraryOptionAction
{
    None,
    Reorder,
    Synchronize,
    Edit,
    Delete
}

public partial class MediaLibraryOptionsDialog : Window
{
    public MediaLibraryOptionsDialog(string libraryName)
    {
        InitializeComponent();
        TitleText.Text = string.IsNullOrWhiteSpace(libraryName)
            ? LocalizationService.Get("Modifier la médiathèque")
            : libraryName;
        LocalizationService.SetPreserveUserText(TitleText, !string.IsNullOrWhiteSpace(libraryName));
        LocalizationService.ApplyToWindow(this);
    }

    public MediaLibraryOptionAction SelectedAction { get; private set; }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Reorder_OnClick(object sender, RoutedEventArgs e) => SelectAction(MediaLibraryOptionAction.Reorder);

    private void Synchronize_OnClick(object sender, RoutedEventArgs e) => SelectAction(MediaLibraryOptionAction.Synchronize);

    private void Edit_OnClick(object sender, RoutedEventArgs e) => SelectAction(MediaLibraryOptionAction.Edit);

    private void Delete_OnClick(object sender, RoutedEventArgs e) => SelectAction(MediaLibraryOptionAction.Delete);

    private void SelectAction(MediaLibraryOptionAction action)
    {
        SelectedAction = action;
        DialogResult = true;
    }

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
