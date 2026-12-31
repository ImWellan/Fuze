using System.Windows;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>
/// Technical compositor aligned to the player's live viewport, not a dialog.
/// Its role must be known even while the implicit Window style is being applied.
/// </summary>
internal sealed class PlayerOverlayWindow : Window
{
    public PlayerOverlayWindow()
    {
        SecondaryWindowService.SetExempt(this, true);
        SecondaryWindowService.SetManaged(this, false);
        // Keep the shared Window appearance/cursor policy, but not placement.
        SetResourceReference(StyleProperty, typeof(Window));
        SizeToContent = SizeToContent.Manual;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
    }
}
