using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FusePlayer.Controls;

public partial class SettingsSearchStrip : UserControl
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
        nameof(Placeholder), typeof(string), typeof(SettingsSearchStrip), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty SubmitLabelProperty = DependencyProperty.Register(
        nameof(SubmitLabel), typeof(string), typeof(SettingsSearchStrip), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(SettingsSearchStrip), new PropertyMetadata(Brushes.White));

    public string Placeholder { get => (string)GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }
    public string SubmitLabel { get => (string)GetValue(SubmitLabelProperty); set => SetValue(SubmitLabelProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    internal TextBox Query => QueryBox;
    internal Button Submit => SearchButton;

    public SettingsSearchStrip() => InitializeComponent();
}
