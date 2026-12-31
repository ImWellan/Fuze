using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Read-only presentation of the existing duplicate comparison report.</summary>
public partial class DuplicateComparisonDialog : Window
{
    internal DuplicateComparisonDialog(string groupTitle, string comparison)
    {
        InitializeComponent();
        SecondaryWindowService.SetContentViewport(this, DetailsViewport);
        GroupTitleText.Text = groupTitle;
        // Keep every field of the repository-generated report. This window
        // neither computes a second comparison nor applies a merge/decision.
        ComparisonText.Text = comparison;
        Loaded += (_, _) => CloseButton.Focus();
        LocalizationService.ApplyToWindow(this);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;
        DragMove();
    }
}
