using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FusePlayer.Controls;

/// <summary>
/// Affiche un texte sur plusieurs lignes, en réservant les points de
/// suspension au seul cas où la dernière ligne disponible est pleine.
/// </summary>
public sealed class MultilineEllipsisTextBlock : TextBlock
{
    private string _fullText = string.Empty;
    private int _maximumLines = 3;
    private bool _isRefreshing;

    public MultilineEllipsisTextBlock()
    {
        TextWrapping = TextWrapping.NoWrap;
        TextTrimming = TextTrimming.None;
    }

    public string FullText
    {
        get => _fullText;
        set
        {
            _fullText = value ?? string.Empty;
            RefreshEllipsis();
        }
    }

    public int MaximumLines
    {
        get => _maximumLines;
        set
        {
            _maximumLines = Math.Max(1, value);
            RefreshEllipsis();
        }
    }

    public void RefreshEllipsis() => RefreshEllipsis(ActualWidth);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RefreshEllipsis(sizeInfo.NewSize.Width);
    }

    private void RefreshEllipsis(double width)
    {
        if (_isRefreshing || width <= 1d)
            return;

        _isRefreshing = true;
        try
        {
            Text = BuildVisibleText(width);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private string BuildVisibleText(double width)
    {
        var words = _fullText.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return string.Empty;

        var lines = new List<string>(_maximumLines);
        var currentLine = string.Empty;
        var hasOverflow = false;
        foreach (var word in words)
        {
            var candidate = string.IsNullOrEmpty(currentLine) ? word : $"{currentLine} {word}";
            if (Fits(candidate, width))
            {
                currentLine = candidate;
                continue;
            }

            if (string.IsNullOrEmpty(currentLine))
            {
                lines.Add(TrimToWidth(word, width, appendEllipsis: true));
                hasOverflow = true;
                break;
            }

            lines.Add(currentLine);
            if (lines.Count >= _maximumLines)
            {
                hasOverflow = true;
                break;
            }

            if (!Fits(word, width))
            {
                lines.Add(TrimToWidth(word, width, appendEllipsis: true));
                hasOverflow = true;
                break;
            }

            currentLine = word;
        }

        if (!hasOverflow && lines.Count < _maximumLines && !string.IsNullOrEmpty(currentLine))
            lines.Add(currentLine);

        if (!hasOverflow)
            return string.Join(Environment.NewLine, lines);

        if (lines.Count == 0)
            lines.Add(currentLine);
        lines[^1] = TrimToWidth(lines[^1], width, appendEllipsis: true);
        return string.Join(Environment.NewLine, lines);
    }

    private string TrimToWidth(string value, double width, bool appendEllipsis)
    {
        const string ellipsis = "…";
        var suffix = appendEllipsis ? ellipsis : string.Empty;
        var candidate = value.TrimEnd();
        while (candidate.Length > 0 && !Fits(candidate + suffix, width))
            candidate = candidate[..^1].TrimEnd();
        return candidate + suffix;
    }

    private bool Fits(string value, double width)
    {
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var formatted = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection,
            typeface, FontSize, Foreground, pixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace <= width;
    }
}
