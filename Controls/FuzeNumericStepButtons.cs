using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>Shared pair of themed arrows for a numerical setting.
/// Keeps the caller's existing TextBox validation and value-change handling.</summary>
public sealed class FuzeNumericStepButtons : StackPanel
{
    public static readonly DependencyProperty InlineContentProperty = DependencyProperty.RegisterAttached(
        "InlineContent", typeof(UIElement), typeof(FuzeNumericStepButtons), new PropertyMetadata(null));
    public static UIElement? GetInlineContent(DependencyObject target) => (UIElement?)target.GetValue(InlineContentProperty);
    public static void SetInlineContent(DependencyObject target, UIElement? value) => target.SetValue(InlineContentProperty, value);

    private readonly TextBox _input;
    private readonly Func<int, bool> _canStep;
    private readonly Action<int> _applyStep;
    private readonly DecimalRange? _range;
    private readonly Button _decrease, _increase;

    internal FuzeNumericStepButtons(TextBox input, double minimum, double maximum, double step,
        Func<double> lastValid) : this(input, new DecimalRange(input, minimum, maximum, step, lastValid)) { }

    private FuzeNumericStepButtons(TextBox input, DecimalRange range) : this(input, range.CanStep, range.Step)
        => _range = range;

    internal FuzeNumericStepButtons(TextBox input, Func<int, bool> canStep, Action<int> applyStep)
    {
        _input = input;
        _canStep = canStep;
        _applyStep = applyStep;

        Orientation = Orientation.Vertical;
        VerticalAlignment = VerticalAlignment.Center;
        _decrease = CreateButton("\uE70D", "Common.Number.Decrease", -1);
        _increase = CreateButton("\uE70E", "Common.Number.Increase", 1);
        Children.Add(_increase);
        Children.Add(_decrease);
        // The SettingsNumberBox template reserves a column to the right of
        // the editor, inside InputBorder and without changing its height.
        SetInlineContent(input, this);

        input.TextChanged += (_, _) => UpdateButtons();
        input.IsEnabledChanged += (_, _) => UpdateButtons();
        input.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || args.Key is not (Key.Up or Key.Down)) return;
            if (!CanEdit) return;
            StepBy(args.Key == Key.Up ? 1 : -1);
            _input.SelectAll();
            args.Handled = true;
        };
        UpdateButtons();
    }

    internal bool TryRead(out double value)
    {
        value = default;
        return _range is not null && _range.TryRead(out value);
    }

    internal static string Format(double value) => value.ToString("0.############", LocalizationService.CurrentCulture);

    private bool CanEdit => _input.IsEnabled && !_input.IsReadOnly;

    private void StepBy(int direction)
    {
        if (CanEdit && _canStep(direction)) _applyStep(direction);
    }

    private void UpdateButtons()
    {
        _decrease.IsEnabled = CanEdit && _canStep(-1);
        _increase.IsEnabled = CanEdit && _canStep(1);
    }

    private Button CreateButton(string glyph, string labelKey, int direction)
    {
        var name = LocalizationService.GetKey(labelKey);
        var button = new Button
        {
            Width = 24, Height = 17, Padding = new Thickness(0),
            FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 10,
            Content = glyph, ToolTip = name
        };
        button.SetResourceReference(StyleProperty, "FuseIconButton");
        button.SetResourceReference(Control.ForegroundProperty, "IconAccentBrush");
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => StepBy(direction);
        return button;
    }

    private sealed class DecimalRange
    {
        private readonly TextBox _input;
        private readonly Func<double> _lastValid;
        private readonly double _minimum, _maximum, _step;

        internal DecimalRange(TextBox input, double minimum, double maximum, double step, Func<double> lastValid)
        {
            if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || minimum > maximum)
                throw new ArgumentOutOfRangeException(nameof(maximum));
            if (!double.IsFinite(step) || step <= 0) throw new ArgumentOutOfRangeException(nameof(step));
            _input = input;
            _minimum = minimum;
            _maximum = maximum;
            _step = step;
            _lastValid = lastValid;
        }

        internal bool TryRead(out double value) =>
            double.TryParse(_input.Text.Trim().Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value) && double.IsFinite(value) && value >= _minimum && value <= _maximum;

        private double Current()
        {
            if (TryRead(out var value)) return value;
            var fallback = _lastValid();
            return double.IsFinite(fallback) ? Math.Clamp(fallback, _minimum, _maximum) : _minimum;
        }

        internal bool CanStep(int direction) => direction < 0 ? Current() > _minimum : Current() < _maximum;

        internal void Step(int direction)
        {
            var next = Math.Clamp(Current() + direction * _step, _minimum, _maximum);
            _input.SetCurrentValue(TextBox.TextProperty, Format(next));
        }
    }
}
