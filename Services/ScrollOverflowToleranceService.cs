using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FusePlayer.Services;

/// <summary>Suppress only rounding-sized overflow on pixel-scrolling details.
/// Does not resize the window or touch logical/virtualized item scrolling.</summary>
public static class ScrollOverflowToleranceService
{
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached("Enabled", typeof(bool),
            typeof(ScrollOverflowToleranceService), new PropertyMetadata(false, Changed));
    public static bool GetEnabled(DependencyObject value) => (bool)value.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject value, bool enabled) => value.SetValue(EnabledProperty, enabled);
    private static void Changed(DependencyObject value, DependencyPropertyChangedEventArgs args)
    {
        if (value is not ScrollViewer scroll) return;
        scroll.ScrollChanged -= OnScrollChanged;
        if (args.NewValue is true) scroll.ScrollChanged += OnScrollChanged;
    }
    private static void OnScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (sender is not ScrollViewer scroll || !ReferenceEquals(args.OriginalSource, scroll) ||
            scroll.CanContentScroll || scroll.ViewportHeight <= 0) return;
        var tolerance = 2 / VisualTreeHelper.GetDpi(scroll).DpiScaleY;
        var visibility = scroll.ExtentHeight - scroll.ViewportHeight <= tolerance
            ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        if (scroll.VerticalScrollBarVisibility != visibility)
            scroll.SetCurrentValue(ScrollViewer.VerticalScrollBarVisibilityProperty, visibility);
    }
}
