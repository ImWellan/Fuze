using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace FusePlayer.Controls;

/// <summary>Tools settings pattern: title and explanation beside the control, or full-width for editors.</summary>
public sealed class SettingItem : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingItem), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingItem), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty IsStackedProperty = DependencyProperty.Register(
        nameof(IsStacked), typeof(bool), typeof(SettingItem), new PropertyMetadata(false));
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public bool IsStacked { get => (bool)GetValue(IsStackedProperty); set => SetValue(IsStackedProperty, value); }

    public SettingItem() => SetResourceReference(StyleProperty, "FuseSettingItem");

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("SettingTitle") is FrameworkElement title && Content is FrameworkElement control &&
            string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)) && AutomationProperties.GetLabeledBy(control) is null)
            AutomationProperties.SetLabeledBy(control, title);
    }
}
