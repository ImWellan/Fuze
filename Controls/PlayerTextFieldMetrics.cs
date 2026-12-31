using System.Globalization;
using System.Windows.Controls;
using System.Windows.Media;

namespace FusePlayer.Controls;

/// <summary>Font-based capacity, independent of the currently displayed number.</summary>
internal static class PlayerTextFieldMetrics
{
    internal static string FontKey(TextBlock field) => FormattableString.Invariant(
        $"{VisualTreeHelper.GetDpi(field).PixelsPerDip}|{field.FontSize}|{field.FontFamily}|{field.FontStyle}|{field.FontWeight}|{field.FontStretch}|{field.FlowDirection}|{field.Padding}");

    internal static double NumericCapacity(TextBlock field, string pattern, double minimum)
    {
        var dpi = VisualTreeHelper.GetDpi(field).PixelsPerDip;
        var typeface = new Typeface(field.FontFamily, field.FontStyle, field.FontWeight, field.FontStretch);
        var width = 0d;
        // Do not assume that 8 is the widest digit in a fallback/proportional font.
        // This only runs when format/font/DPI changes, never for each timer tick.
        for (var digit = '0'; digit <= '9'; digit++)
        {
            var formatted = new FormattedText(pattern.Replace('8', digit),
                CultureInfo.CurrentUICulture, field.FlowDirection, typeface,
                field.FontSize, field.Foreground ?? Brushes.White, dpi);
            width = Math.Max(width, formatted.WidthIncludingTrailingWhitespace);
        }
        // Keep the existing small text safety inset; round outward in device pixels.
        width += field.Padding.Left + field.Padding.Right + 2;
        return Math.Ceiling(Math.Max(minimum, width) * dpi) / dpi;
    }
}
