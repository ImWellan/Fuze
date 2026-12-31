using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>The same caption controls survive bootstrap, Home and playback.</summary>
public partial class WindowTopBar : Border
{
    public WindowTopBar() => InitializeComponent();

    internal void UpdateMaximizeButton(bool maximized)
    {
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? LocalizationService.GetKey("Common.RestoreWindow")
            : LocalizationService.GetKey("Common.MaximizeWindow");
    }
}
