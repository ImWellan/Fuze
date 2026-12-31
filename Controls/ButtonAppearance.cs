using System.Windows;
using System.Windows.Media;

namespace FusePlayer.Controls;

public enum FuseButtonVariant { Auto, Accent, Secondary, Danger, Icon, Close, Disclosure, Card, Navigation }

/// <summary>Visual classification only; never changes button commands, values or geometry.</summary>
public static class ButtonAppearance
{
    public static readonly DependencyProperty VariantProperty = DependencyProperty.RegisterAttached(
        "Variant", typeof(FuseButtonVariant), typeof(ButtonAppearance), new PropertyMetadata(FuseButtonVariant.Auto));
    public static FuseButtonVariant GetVariant(DependencyObject element) => (FuseButtonVariant)element.GetValue(VariantProperty);
    public static void SetVariant(DependencyObject element, FuseButtonVariant value) => element.SetValue(VariantProperty, value);

    private static readonly DependencyPropertyKey ForegroundPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "Foreground", typeof(Brush), typeof(ButtonAppearance), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty ForegroundProperty = ForegroundPropertyKey.DependencyProperty;
    public static Brush? GetForeground(DependencyObject element) => (Brush?)element.GetValue(ForegroundProperty);
    internal static void SetForeground(DependencyObject element, Brush value) => element.SetValue(ForegroundPropertyKey, value);

    private static readonly DependencyPropertyKey AccentForegroundPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "AccentForeground", typeof(Brush), typeof(ButtonAppearance), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty AccentForegroundProperty = AccentForegroundPropertyKey.DependencyProperty;
    public static Brush? GetAccentForeground(DependencyObject element) => (Brush?)element.GetValue(AccentForegroundProperty);
    internal static void SetAccentForeground(DependencyObject element, Brush value) => element.SetValue(AccentForegroundPropertyKey, value);
}
