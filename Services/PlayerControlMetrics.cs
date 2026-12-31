namespace FusePlayer.Services;

/// <summary>Logical WPF dimensions. None is a monitor pixel count or DPI factor.</summary>
public static class PlayerControlMetrics
{
    public const double IconSize = 21;
    public const double HitWidth = 32;
    public const double HitHeight = 34;
    public const double PlayHitWidth = 36;
    public const double Gap = 4;
    public const double CompactGap = 2;
    public const double MinimumGap = 0;
    public const double RowGap = 4;
    public const double BarMinHeight = 52;
    public const double ProgressHeight = 16;
    public const double VerticalPadding = 4;
    public const double HorizontalPadding = 8;
    public const double ElapsedWidth = 80;
    public const double DurationWidth = 90;
    public const double ElapsedDetailedWidth = 125;
    public const double DurationDetailedWidth = 135;
    public const double TrackMinWidth = 54;
    public const double SpeedMinWidth = 52;
    public const double VolumeTriangleWidth = 100;
    // Preserve the existing preferred slider length; the label no longer
    // occupies an oversized 48-DIP column.
    public const double VolumeTrackPreferredWidth = 102;
    public const double VolumeLabelGap = Gap;
    public const double VolumeInlineWidth = VolumeTrackPreferredWidth + VolumeLabelGap + VolumePercentWidth;
    public const double VolumeTrackMinWidth = HitWidth + 2 * HorizontalPadding;
    public const double VolumeInlineMinWidth = VolumePercentWidth + VolumeLabelGap + VolumeTrackMinWidth;
    public const double VolumePercentWidth = HitWidth;
}
