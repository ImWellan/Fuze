using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace FusePlayer.Controls;

/// <summary>Shared themed list and explicit drag handle; interacting with a setting never starts a drag.</summary>
public sealed class FuseReorderList : ListBox
{
    public static readonly DependencyProperty IsDragHandleProperty = DependencyProperty.RegisterAttached(
        "IsDragHandle", typeof(bool), typeof(FuseReorderList), new PropertyMetadata(false));
    public static void SetIsDragHandle(DependencyObject element, bool value) => element.SetValue(IsDragHandleProperty, value);
    public static bool GetIsDragHandle(DependencyObject element) => (bool)element.GetValue(IsDragHandleProperty);
    public FuseReorderList() => SetResourceReference(StyleProperty, "FuseReorderListStyle");
    internal static bool IsHandleSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (GetIsDragHandle(source)) return true;
            source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }
}
