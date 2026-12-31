using System.Globalization;
using System.Numerics;

namespace FusePlayer.Services;

/// <summary>Source geometry, shared by ffprobe and libmpv information views.</summary>
internal static class VideoAspectRatioFormatter
{
    private const double EquivalentRatioTolerance = 0.00001;
    private const double ReadableRatioTolerance = 0.001; // At most 0.1%, never a forced cinema preset.
    private static readonly (double Ratio, string Label)[] ReadableRatios =
    [
        (1, "1:1"), (4d / 3, "4:3"), (16d / 9, "16:9"),
        (1.85, "1.85:1"), (2.35, "2.35:1"), (2.39, "2.39:1"), (2.4, "2.40:1")
    ];

    internal static string FormatResolution(long width, long height,
        string? displayAspect = null, string? pixelAspect = null, int rotation = 0)
    {
        if (width <= 0 || height <= 0) return $"{width} × {height}";
        BigInteger numerator = width, denominator = height;
        if (TryFraction(displayAspect, out var darNumerator, out var darDenominator))
        {
            numerator = darNumerator;
            denominator = darDenominator;
        }
        else if (TryFraction(pixelAspect, out var parNumerator, out var parDenominator))
        {
            numerator *= parNumerator;
            denominator *= parDenominator;
        }
        if (SwapsAxes(rotation)) (numerator, denominator) = (denominator, numerator);
        return $"{width} × {height} ({FormatFraction(numerator, denominator)})";
    }

    internal static string FormatResolution(long width, long height,
        double displayAspect, double pixelAspect, int rotation = 0)
    {
        if (width <= 0 || height <= 0) return $"{width} × {height}";
        var storageAspect = width / (double)height;
        var aspect = IsRatio(displayAspect) ? displayAspect
            : IsRatio(pixelAspect) ? storageAspect * pixelAspect : storageAspect;
        if (!IsRatio(aspect) || Math.Abs(aspect / storageAspect - 1) <= EquivalentRatioTolerance)
            return FormatResolution(width, height, rotation: rotation);
        if (SwapsAxes(rotation)) aspect = 1 / aspect;

        // mpv supplies DAR/PAR as doubles, not an exact rational. Find a small
        // faithful fraction first; otherwise explicitly show a rounded ratio.
        for (var denominator = 1; denominator <= 100; denominator++)
        {
            var numerator = Math.Round(aspect * denominator);
            if (numerator is > 0 and <= 100 &&
                Math.Abs(numerator / denominator / aspect - 1) <= EquivalentRatioTolerance)
                return $"{width} × {height} ({FormatFraction((long)numerator, denominator)})";
        }
        return $"{width} × {height} ({FormatReadableRatio(aspect)})";
    }

    private static string FormatFraction(BigInteger numerator, BigInteger denominator)
    {
        var gcd = BigInteger.GreatestCommonDivisor(numerator, denominator);
        numerator /= gcd;
        denominator /= gcd;
        if (numerator <= 100 && denominator <= 100)
            return $"{numerator}:{denominator}";
        return FormatReadableRatio((double)numerator / (double)denominator);
    }

    private static string FormatReadableRatio(double aspect)
    {
        var closest = ReadableRatios.MinBy(candidate => Math.Abs(candidate.Ratio / aspect - 1));
        if (Math.Abs(closest.Ratio / aspect - 1) <= ReadableRatioTolerance)
            return closest.Label;
        return $"≈ {aspect.ToString("0.####", CultureInfo.CurrentCulture)}:1";
    }

    private static bool TryFraction(string? text, out BigInteger numerator, out BigInteger denominator)
    {
        numerator = denominator = BigInteger.Zero;
        var parts = text?.Split([':', '/'], StringSplitOptions.TrimEntries);
        return parts is { Length: 2 } &&
            BigInteger.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out numerator) &&
            BigInteger.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out denominator) &&
            numerator > 0 && denominator > 0;
    }

    private static bool IsRatio(double value) => double.IsFinite(value) && value > 0;
    private static bool SwapsAxes(int rotation) => ((rotation % 360 + 360) % 360) is 90 or 270;
}
