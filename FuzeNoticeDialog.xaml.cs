using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

public partial class FuzeNoticeDialog : Window
{
    public FuzeNoticeDialog(string title, string message, MessageBoxImage icon)
    {
        InitializeComponent();
        Title = LocalizationService.Get(title);
        DialogTitleText.Text = Title;
        MessageText.Text = LocalizationService.Get(message);
        MessageIcon.Text = icon == MessageBoxImage.Information ? "i" : "!";
        LocalizationService.ApplyToWindow(this);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        DragMove();
        e.Handled = true;
    }
}

internal static class FuzeMessageBox
{
    public static MessageBoxResult Show(Window owner, string message, string title,
        MessageBoxButton buttons, MessageBoxImage icon)
    {
        // Les appels actuels sont tous des avis à bouton unique.
        if (buttons != MessageBoxButton.OK)
            throw new System.NotSupportedException("Cette fenêtre ne prend en charge que le bouton OK.");

        var dialog = new FuzeNoticeDialog(title, message, icon);
        FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, owner);
        return MessageBoxResult.OK;
    }
}
