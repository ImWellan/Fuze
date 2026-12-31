using System.Windows;
using FusePlayer.Services;

namespace FusePlayer.Controls;

public static class PlayerBarDimensions
{
    public static GridLength ProgressRowHeight => new(PlayerControlMetrics.ProgressHeight);
    public static GridLength VolumePercentColumn => GridLength.Auto;
    public static GridLength VolumeLabelGapColumn => new(PlayerControlMetrics.VolumeLabelGap);
    public static Thickness HorizontalInset => new(PlayerControlMetrics.HorizontalPadding, 0, PlayerControlMetrics.HorizontalPadding, 0);
}
