using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>Stable active-format capacity, measured with the actual WPF font/DPI.</summary>
public static class PlayerTimeFieldMetrics
{
    public static (double Elapsed, double Duration) Measure(TextBlock elapsed, TextBlock duration,
        int hourDigits, bool milliseconds)
    {
        var sample = new string('8', Math.Max(2, hourDigits)) + ":88:88" + (milliseconds ? ".888" : "");
        return (
            PlayerTextFieldMetrics.NumericCapacity(elapsed, sample, milliseconds ? PlayerControlMetrics.ElapsedDetailedWidth : PlayerControlMetrics.ElapsedWidth),
            PlayerTextFieldMetrics.NumericCapacity(duration, "-" + sample, milliseconds ? PlayerControlMetrics.DurationDetailedWidth : PlayerControlMetrics.DurationWidth));
    }
}
