using System.Windows;
using System.Windows.Media;
using FusePlayer.Models;

namespace FusePlayer.Services;

// Immutable values/frozen images only. The startup dispatcher never receives
// a live ThemeService brush, Style, visual or view model from the application UI.
internal sealed record StartupVisualPalette(Color Background, Color Foreground, Color Accent,
    Color Hover, Color HoverForeground, Color Danger, Color DangerForeground,
    double CaptionHeight, CornerRadius Corner, bool ReducedMotion, ImageSource Icon)
{
    internal static StartupVisualPalette Capture()
    {
        Application.Current.Dispatcher.VerifyAccess();
        var accent = ThemeService.StartupArrowColor();
        var icon = FuseLogoArtwork.Rasterize(FuseLogoArtwork.Create(new SolidColorBrush(accent)), 256);
        return new(SystemParameters.HighContrast ? SystemColors.WindowColor : ThemeService.Brush("VideoSurface").Color,
            SystemParameters.HighContrast ? SystemColors.WindowTextColor : ThemeService.Brush("TextOnImage").Color,
            accent, ThemeService.Brush("MenuItemHoverBackground").Color,
            ThemeService.Brush("ButtonSecondaryForeground").Color,
            ThemeService.Brush("ButtonDangerBackground").Color,
            ThemeService.Brush("ButtonDangerForeground").Color,
            (double)Application.Current.FindResource("FuseWindowTitleBarMinHeight"),
            (CornerRadius)Application.Current.FindResource("CornerShape003"),
            ThemeService.Current.Selected == FuseTheme.HighContrast, icon);
    }
}
