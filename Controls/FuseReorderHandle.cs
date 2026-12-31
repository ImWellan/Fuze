using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>The same visible grip and hitbox for every configurable ordered list.</summary>
public sealed class FuseReorderHandle : Border
{
    public FuseReorderHandle()
    {
        Width = 28; Height = 34;
        VerticalAlignment = VerticalAlignment.Center;
        Background = System.Windows.Media.Brushes.Transparent;
        Cursor = Cursors.Arrow;
        ToolTip = LocalizationService.Get("Maintenir et déplacer");
        FuseReorderList.SetIsDragHandle(this, true);
        var glyph = new TextBlock { Text = "⋮⋮", FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
        Child = glyph;
    }
}
