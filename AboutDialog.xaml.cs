using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

public partial class AboutDialog : Window
{
    public AboutDialog() => InitializeComponent();

    internal void BeginUpdateCheck() => AboutContent.BeginUpdateCheck();
    internal void BeginSetupDownload(WindowsUpdateRelease release) => AboutContent.BeginSetupDownload(release);

    protected override void OnClosed(EventArgs e)
    {
        AboutContent.CloseUpdateView();
        base.OnClosed(e);
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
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
}
