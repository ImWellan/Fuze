using System.Windows;
using System.Windows.Controls;

namespace FusePlayer.Controls;

/// <summary>A Tools-pattern settings panel, with one accent heading above its setting rows.</summary>
public sealed class SettingGroup : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingGroup), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingGroup), new PropertyMetadata(string.Empty));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }

    public SettingGroup() => SetResourceReference(StyleProperty, "FuseSettingGroup");
}
