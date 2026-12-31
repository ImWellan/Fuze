using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>HSV and HEX edit one opaque RGB color; there is no theme or persistence write here.</summary>
public partial class FuseColorPicker : UserControl
{
    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(
        nameof(SelectedColor), typeof(Color), typeof(FuseColorPicker),
        new FrameworkPropertyMetadata(Colors.Black, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (sender, args) => ((FuseColorPicker)sender).SelectedColorChanged((Color)args.NewValue)));
    private static readonly DependencyPropertyKey IsInputValidPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsInputValid), typeof(bool), typeof(FuseColorPicker), new PropertyMetadata(true));
    public static readonly DependencyProperty IsInputValidProperty = IsInputValidPropertyKey.DependencyProperty;

    public Color SelectedColor
    {
        get => (Color)GetValue(SelectedColorProperty);
        set
        {
            var color = Color.FromRgb(value.R, value.G, value.B);
            if (_ready && SelectedColor == color) RefreshControls();
            else SetValue(SelectedColorProperty, color);
        }
    }
    public bool IsInputValid => (bool)GetValue(IsInputValidProperty);
    public string SelectedHex => $"#{SelectedColor.R:X2}{SelectedColor.G:X2}{SelectedColor.B:X2}";
    public event Action<Color>? ColorChanged;

    private readonly SolidColorBrush _hueBrush = new(), _selectedBrush = new();
    private double _hue, _saturation, _value;
    private bool _ready, _updatingControls, _fromHsv, _editingHex;

    public FuseColorPicker()
    {
        InitializeComponent();
        SaturationValueSquare.Background = _hueBrush;
        SelectedSwatch.Background = _selectedBrush;
        _ready = true;
        SelectedColorChanged(SelectedColor);
    }

    private void SelectedColorChanged(Color color)
    {
        if (!_ready) return;
        if (!_fromHsv)
        {
            var r = color.R / 255d; var g = color.G / 255d; var b = color.B / 255d;
            var max = Math.Max(r, Math.Max(g, b)); var min = Math.Min(r, Math.Min(g, b));
            var delta = max - min;
            _value = max;
            _saturation = max == 0 ? 0 : delta / max;
            // Gray/black do not destroy the last useful hue selection.
            if (delta > 0)
            {
                var sector = max == r ? (g - b) / delta : max == g ? (b - r) / delta + 2 : (r - g) / delta + 4;
                _hue = (sector * 60 + 360) % 360;
            }
        }
        RefreshControls();
        ColorChanged?.Invoke(color);
    }

    private void RefreshControls()
    {
        _updatingControls = true;
        try
        {
            _hueBrush.Color = FromHsv(_hue, 1, 1);
            _selectedBrush.Color = SelectedColor;
            HueSlider.Value = _hue;
            if (!_editingHex) HexTextBox.Text = SelectedHex;
            RgbText.Text = LocalizationService.FormatKey("Settings.ColorPicker.Rgb",
                SelectedColor.R, SelectedColor.G, SelectedColor.B);
            SetInputValid(true);
            PositionMarker();
        }
        finally { _updatingControls = false; }
    }

    private void SetInputValid(bool valid)
    {
        SetValue(IsInputValidPropertyKey, valid);
        InputErrorText.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PositionMarker()
    {
        Canvas.SetLeft(SquareMarker, _saturation * SaturationValueSquare.ActualWidth - SquareMarker.Width / 2);
        Canvas.SetTop(SquareMarker, (1 - _value) * SaturationValueSquare.ActualHeight - SquareMarker.Height / 2);
    }

    private void CommitHsv()
    {
        var color = FromHsv(_hue, _saturation, _value);
        _fromHsv = true;
        try
        {
            if (SelectedColor == color) RefreshControls();
            else SetCurrentValue(SelectedColorProperty, color);
        }
        finally { _fromHsv = false; }
    }

    private void PickSquare(Point position)
    {
        if (SaturationValueSquare.ActualWidth <= 0 || SaturationValueSquare.ActualHeight <= 0) return;
        _saturation = Math.Clamp(position.X / SaturationValueSquare.ActualWidth, 0, 1);
        _value = 1 - Math.Clamp(position.Y / SaturationValueSquare.ActualHeight, 0, 1);
        CommitHsv();
    }

    private void Square_OnMouseDown(object sender, MouseButtonEventArgs args)
    {
        SaturationValueSquare.Focus();
        SaturationValueSquare.CaptureMouse();
        PickSquare(args.GetPosition(SaturationValueSquare));
        args.Handled = true;
    }

    private void Square_OnMouseMove(object sender, MouseEventArgs args)
    {
        if (!SaturationValueSquare.IsMouseCaptured || args.LeftButton != MouseButtonState.Pressed) return;
        PickSquare(args.GetPosition(SaturationValueSquare));
        args.Handled = true;
    }

    private void Square_OnMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (!SaturationValueSquare.IsMouseCaptured) return;
        PickSquare(args.GetPosition(SaturationValueSquare));
        SaturationValueSquare.ReleaseMouseCapture();
        args.Handled = true;
    }

    private void Square_OnKeyDown(object sender, KeyEventArgs args)
    {
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .1 : .01;
        switch (args.Key)
        {
            case Key.Left: _saturation = Math.Max(0, _saturation - step); break;
            case Key.Right: _saturation = Math.Min(1, _saturation + step); break;
            case Key.Up: _value = Math.Min(1, _value + step); break;
            case Key.Down: _value = Math.Max(0, _value - step); break;
            default: return;
        }
        CommitHsv();
        args.Handled = true;
    }

    private void Square_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_ready) PositionMarker();
    }

    private void Hue_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (!_ready || _updatingControls) return;
        _hue = args.NewValue;
        CommitHsv();
    }

    private void Hex_OnTextChanged(object sender, TextChangedEventArgs args)
    {
        if (!_ready || _updatingControls) return;
        var hex = HexTextBox.Text.Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;
        if (!Models.ThemeAppearance.IsColor(hex)) { SetInputValid(false); return; }
        var color = Color.FromRgb(
            byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        _editingHex = true;
        try { SetInputValid(true); SetCurrentValue(SelectedColorProperty, color); }
        finally { _editingHex = false; }
    }

    private void Hex_OnLostFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (_ready && IsInputValid) RefreshControls();
    }

    private static Color FromHsv(double hue, double saturation, double value)
    {
        var h = (hue % 360) / 60;
        var c = value * saturation;
        var x = c * (1 - Math.Abs(h % 2 - 1));
        var m = value - c;
        var (r, g, b) = (int)h switch
        {
            0 => (c, x, 0d), 1 => (x, c, 0d), 2 => (0d, c, x),
            3 => (0d, x, c), 4 => (x, 0d, c), _ => (c, 0d, x)
        };
        static byte Channel(double channel) => (byte)Math.Clamp(Math.Round(channel * 255), 0, 255);
        return Color.FromRgb(Channel(r + m), Channel(g + m), Channel(b + m));
    }
}
