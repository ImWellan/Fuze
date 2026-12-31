using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FusePlayer.Controls;

/// <summary>The page owns vertical wheel input unless a drop-down owns it; internal scrollbars remain directly usable.</summary>
public static class MainSettingsScrollBehavior
{
    public static readonly DependencyProperty OwnsMouseWheelProperty = DependencyProperty.RegisterAttached(
        "OwnsMouseWheel", typeof(bool), typeof(MainSettingsScrollBehavior),
        new PropertyMetadata(false, Changed));
    public static void SetOwnsMouseWheel(DependencyObject target, bool value) => target.SetValue(OwnsMouseWheelProperty, value);
    public static bool GetOwnsMouseWheel(DependencyObject target) => (bool)target.GetValue(OwnsMouseWheelProperty);
    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ScrollViewer viewer) return;
        if ((bool)args.OldValue) viewer.RemoveHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(Wheel));
        if ((bool)args.NewValue) viewer.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(Wheel), true);
    }
    private static void Wheel(object sender, MouseWheelEventArgs args)
    {
        if (sender is not ScrollViewer viewer) return;
        if (ComboBoxScrollPriority.TryHandleMouseWheel(viewer, args) || args.Handled) return;
        args.Handled = true;
        // Let WPF's normal wheel engine handle delta, precision, system preferences and boundaries.
        // This bubble begins at the main viewer, never in a nested list or a closed ComboBox.
        viewer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
        { RoutedEvent = UIElement.MouseWheelEvent, Source = viewer });
    }
}
