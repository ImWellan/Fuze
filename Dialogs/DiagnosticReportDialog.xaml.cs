using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Presentation only: accepting this window never writes a report itself.</summary>
public partial class DiagnosticReportDialog : Window
{
    internal DiagnosticReportDialog(string privacyInformation)
    {
        InitializeComponent();
        PrivacyInformationText.Text = privacyInformation;
        SecondaryWindowService.SetContentViewport(this, InformationViewport);
        Loaded += (_, _) => CancelButton.Focus();
        LocalizationService.ApplyToWindow(this);
    }

    public bool Confirmed { get; private set; }

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Cancel_OnClick(sender, e);
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;
        DragMove();
    }
}
