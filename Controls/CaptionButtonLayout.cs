using System.Windows;

namespace FusePlayer.Controls;

/// <summary>Visual cap only; never constrains the caption button's input area.</summary>
public static class CaptionButtonLayout
{
    public static readonly DependencyProperty MaximumVisualSizeProperty = DependencyProperty.RegisterAttached(
        "MaximumVisualSize", typeof(Size), typeof(CaptionButtonLayout),
        new FrameworkPropertyMetadata(new Size(double.PositiveInfinity, double.PositiveInfinity)),
        value => value is Size size && size.Width >= 0 && size.Height >= 0);

    public static Size GetMaximumVisualSize(DependencyObject element) => (Size)element.GetValue(MaximumVisualSizeProperty);
    public static void SetMaximumVisualSize(DependencyObject element, Size value) => element.SetValue(MaximumVisualSizeProperty, value);
}
