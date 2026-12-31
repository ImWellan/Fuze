using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FusePlayer.Controls;

/// <summary>Keeps explicit themed text colors responsive to inherited IsEnabled.
/// The normal DynamicResource stays on this property, so re-enabling restores the
/// current accent/theme rather than a captured brush. No opacity stacking.</summary>
public static class SettingPresentation
{
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.RegisterAttached(
        "IsSelected", typeof(bool), typeof(SettingPresentation), new PropertyMetadata(false));
    public static bool GetIsSelected(DependencyObject value) => (bool)value.GetValue(IsSelectedProperty);
    public static void SetIsSelected(DependencyObject value, bool selected) => value.SetValue(IsSelectedProperty, selected);

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.RegisterAttached(
        "Foreground", typeof(Brush), typeof(SettingPresentation), new PropertyMetadata(null, ColorChanged));
    private static readonly DependencyProperty DisabledForegroundProperty = DependencyProperty.RegisterAttached(
        "DisabledForeground", typeof(Brush), typeof(SettingPresentation), new PropertyMetadata(null, ColorChanged));
    private static readonly DependencyProperty InitializedProperty = DependencyProperty.RegisterAttached(
        "Initialized", typeof(bool), typeof(SettingPresentation), new PropertyMetadata(false));

    public static Brush? GetForeground(DependencyObject value) => (Brush?)value.GetValue(ForegroundProperty);
    public static void SetForeground(DependencyObject value, Brush? brush) => value.SetValue(ForegroundProperty, brush);

    private static void ColorChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element || target is not (TextBlock or Control)) return;
        // A color change on the same live brush does not change which brush
        // the control should be using. Let WPF invalidate the existing value.
        if (ReferenceEquals(args.OldValue, args.NewValue)) return;
        if (!(bool)element.GetValue(InitializedProperty))
        {
            element.SetValue(InitializedProperty, true);
            element.SetResourceReference(DisabledForegroundProperty, "TextDisabled");
            element.IsEnabledChanged += (_, _) => Update(element);
        }
        Update(element);
    }

    private static void Update(FrameworkElement element) => element.SetCurrentValue(
        element is TextBlock ? TextBlock.ForegroundProperty : Control.ForegroundProperty,
        element.IsEnabled ? GetForeground(element) : element.GetValue(DisabledForegroundProperty));
}
