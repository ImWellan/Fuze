using System.Windows;
using FusePlayer.Models;

namespace FusePlayer.Controls;

/// <summary>Logical WPF units, parent-relative anchors, identical editor/card mapping.</summary>
public static class CardQuickActionLayout
{
    public const double EdgeInset = 5;
    public const double ButtonSize = 28;
    public static readonly DependencyProperty HasLeadingActionColumnProperty = DependencyProperty.RegisterAttached(
        "HasLeadingActionColumn", typeof(bool), typeof(CardQuickActionLayout), new PropertyMetadata(false));
    public static bool GetHasLeadingActionColumn(DependencyObject target) => (bool)target.GetValue(HasLeadingActionColumnProperty);
    public static void SetHasLeadingActionColumn(DependencyObject target, bool value) => target.SetValue(HasLeadingActionColumnProperty, value);
    public static void Anchor(FrameworkElement element, CardQuickActionCorner corner)
    {
        element.HorizontalAlignment = corner is CardQuickActionCorner.TopLeft or CardQuickActionCorner.BottomLeft
            ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        element.VerticalAlignment = corner is CardQuickActionCorner.TopLeft or CardQuickActionCorner.TopRight
            ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        element.Margin = new Thickness(EdgeInset);
    }
}
