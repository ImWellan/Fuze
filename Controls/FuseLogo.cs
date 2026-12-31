using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>One official logo renderer for every Fuse surface.</summary>
public sealed class FuseLogo : Image
{
    public static readonly DependencyProperty ArrowBrushProperty = DependencyProperty.Register(
        nameof(ArrowBrush), typeof(Brush), typeof(FuseLogo),
        new PropertyMetadata(null, (owner, args) =>
        {
            // The drawing already references this brush and WPF repaints when
            // its color changes. Replacing the drawing inside that notification
            // changes the brush's context list while WPF is walking it.
            if (!ReferenceEquals(args.OldValue, args.NewValue) && ((FuseLogo)owner).IsLoaded)
                ((FuseLogo)owner).UpdateSource();
        }));
    public static readonly DependencyProperty ArrowOpacityProperty = DependencyProperty.Register(
        nameof(ArrowOpacity), typeof(double), typeof(FuseLogo),
        new PropertyMetadata(1d, (owner, _) => ((FuseLogo)owner).UpdateArrowOpacity()),
        value => value is double opacity && double.IsFinite(opacity) && opacity is >= 0 and <= 1);
    public double ArrowOpacity
    {
        get => (double)GetValue(ArrowOpacityProperty);
        set => SetValue(ArrowOpacityProperty, value);
    }

    public Brush ArrowBrush
    {
        get => (Brush?)GetValue(ArrowBrushProperty) ?? ThemeService.Brush("IconAccentBrush");
        set => SetValue(ArrowBrushProperty, value);
    }

    public FuseLogo()
    {
        Stretch = Stretch.Uniform;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        SetResourceReference(ArrowBrushProperty, "IconAccentBrush");
        // Resolve the local resource scope AFTER attachment. In particular the
        // isolated startup view must never capture an App-dispatcher live brush.
        Loaded += (_, _) => UpdateSource();
        System.Windows.Automation.AutomationProperties.SetName(this, "Fuze");
    }
    private void UpdateSource()
    {
        Source = FuseLogoArtwork.Create(ArrowBrush);
        UpdateArrowOpacity();
    }
    private void UpdateArrowOpacity()
    {
        if (Source is DrawingImage { Drawing: DrawingGroup group } && group.Children[2] is DrawingGroup arrow)
            arrow.Opacity = ArrowOpacity;
    }
}
