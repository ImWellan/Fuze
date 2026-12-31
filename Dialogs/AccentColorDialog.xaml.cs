using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Transient color choice. The owner alone applies previews and persists its accepted draft.</summary>
public partial class AccentColorDialog : Window
{
    private readonly ThemeAppearance _appearance;
    private readonly Color _defaultColor;
    public event Action<string>? PreviewChanged;
    public bool Confirmed { get; private set; }
    public string SelectedHex => Picker.SelectedHex;

    internal AccentColorDialog(ThemeAppearance appearance)
    {
        InitializeComponent();
        _appearance = appearance.ValidatedCopy();
        _defaultColor = (Color)ColorConverter.ConvertFromString(ThemeAppearance.Preset(_appearance.BaseTheme).Accent);
        Picker.SelectedColor = (Color)ColorConverter.ConvertFromString(_appearance.Accent);
        Picker.ColorChanged += _ =>
        {
            UpdateContrastInformation();
            PreviewChanged?.Invoke(SelectedHex);
        };
        SecondaryWindowService.SetContentViewport(this, ColorViewport);
        Loaded += (_, _) => CancelButton.Focus();
        UpdateContrastInformation();
        LocalizationService.ApplyToWindow(this);
    }

    private void UpdateContrastInformation()
    {
        var preview = _appearance.ValidatedCopy();
        preview.Accent = SelectedHex;
        var needsReadableVariant = ThemeService.AccentContrast(preview) < 3;
        ContrastInformationText.Text = needsReadableVariant
            ? LocalizationService.Get("La couleur choisie est conservée. Un texte adapté et un accent dérivé préservent la lisibilité des contrôles critiques.")
            : string.Empty;
        ContrastInformationText.Visibility = needsReadableVariant ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Reset_OnClick(object sender, RoutedEventArgs e) => Picker.SelectedColor = _defaultColor;

    private void Apply_OnClick(object sender, RoutedEventArgs e)
    {
        if (!Picker.IsInputValid) return;
        Confirmed = true;
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Cancel_OnClick(sender, e);
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;
        DragMove();
    }
}
