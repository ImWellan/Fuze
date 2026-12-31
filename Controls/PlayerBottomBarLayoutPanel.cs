using System.Windows;
using System.Windows.Controls;

namespace FusePlayer.Controls;

/// <summary>
/// Measures the command strip, including the existing vertical arrangement.
/// Canvas normally reports no desired height and RenderTransform does not
/// participate in measurement. Neither may let commands escape the bottom
/// of the player compositor, even when ClipToBounds is false.
/// All dimensions are logical WPF DIPs, with no additional bar scale.
/// </summary>
public sealed class PlayerBottomBarLayoutPanel : Grid
{
    public static readonly DependencyProperty CenterOffsetProperty = DependencyProperty.Register(
        nameof(CenterOffset), typeof(double), typeof(PlayerBottomBarLayoutPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        value => double.IsFinite((double)value));
    public static readonly DependencyProperty ProgressAreaHeightProperty = DependencyProperty.Register(
        nameof(ProgressAreaHeight), typeof(double), typeof(PlayerBottomBarLayoutPanel),
        new FrameworkPropertyMetadata(16d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        value => double.IsFinite((double)value) && (double)value >= 0);
    public static readonly DependencyProperty VerticalContentPaddingProperty = DependencyProperty.Register(
        nameof(VerticalContentPadding), typeof(double), typeof(PlayerBottomBarLayoutPanel),
        new FrameworkPropertyMetadata(4d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        value => double.IsFinite((double)value) && (double)value >= 0);

    public double CenterOffset
    {
        get => (double)GetValue(CenterOffsetProperty);
        set => SetValue(CenterOffsetProperty, value);
    }
    public double ProgressAreaHeight
    {
        get => (double)GetValue(ProgressAreaHeightProperty);
        set => SetValue(ProgressAreaHeightProperty, value);
    }
    public double VerticalContentPadding
    {
        get => (double)GetValue(VerticalContentPaddingProperty);
        set => SetValue(VerticalContentPaddingProperty, value);
    }
    internal double RequiredContentHeight { get; private set; }
    internal double CommandHeight { get; private set; }

    protected override Size MeasureOverride(Size constraint)
    {
        var measured = base.MeasureOverride(constraint);
        var commandHeight = 0d;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (child is AdaptivePlayerCommandPanel { UseAdaptiveLayout: true } adaptive)
                commandHeight = Math.Max(commandHeight, adaptive.DesiredSize.Height);
            else if (child is Canvas canvas)
            {
                // base.MeasureOverride has measured the Canvas's children with
                // their real templates, fonts, borders, padding and margins.
                foreach (UIElement command in canvas.Children)
                    if (command.Visibility != Visibility.Collapsed)
                        commandHeight = Math.Max(commandHeight, command.DesiredSize.Height);
            }
            else commandHeight = Math.Max(commandHeight, child.DesiredSize.Height);
        }
        CommandHeight = commandHeight;
        // Commands are centered within this strip, then use the preset offset.
        // top = H/2 + offset - commandHeight/2 >= progress + padding
        // bottom = H/2 + offset + commandHeight/2 <= H - padding
        // Reserve both bounds in the actual layout, not by moving the bar.
        RequiredContentHeight = commandHeight + 2 * (VerticalContentPadding +
            Math.Max(CenterOffset, ProgressAreaHeight - CenterOffset));
        return new Size(measured.Width, Math.Max(measured.Height, RequiredContentHeight));
    }
}
