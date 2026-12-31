using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>Shared Fuse glyphs; no label/Unicode placeholder is rendered as an action icon.</summary>
public sealed class FuseActionIcon : Viewbox
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(CardActionIcon), typeof(FuseActionIcon), new PropertyMetadata(CardActionIcon.None, IconChanged));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(FuseActionIcon), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits));
    public CardActionIcon Icon { get => (CardActionIcon)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    static FuseActionIcon()
    {
        // Defaults must remain overridable by shared menu/icon styles.
        WidthProperty.OverrideMetadata(typeof(FuseActionIcon), new FrameworkPropertyMetadata(20d));
        HeightProperty.OverrideMetadata(typeof(FuseActionIcon), new FrameworkPropertyMetadata(20d));
    }

    public FuseActionIcon()
    {
        Stretch = Stretch.Uniform;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
    }

    private static void IconChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) => ((FuseActionIcon)target).Build();

    private void Paint(Shape shape, bool stroke = false) => shape.SetBinding(
        stroke ? Shape.StrokeProperty : Shape.FillProperty, new Binding(nameof(Foreground)) { Source = this });

    private Path Line(string geometry, double thickness = 1.8)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geometry), StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
        };
        Paint(path, true);
        return path;
    }

    // The existing Watchlist plus: lower-right corner of a 20-DIP viewport,
    // same six-DIP arms, 1.8-DIP stroke and rounded ends for every composite.
    private Path CreatePlusBadge(bool useAccent = false)
    {
        var plus = Line("M15,12 V18 M12,15 H18");
        if (useAccent) plus.SetResourceReference(Shape.StrokeProperty, "IconAccentBrush");
        return plus;
    }

    private void Build()
    {
        Child = null;
        if (Icon == CardActionIcon.None) return;
        if (Icon == CardActionIcon.AdvancedRename)
        {
            var composite = new Grid { Width = 20, Height = 20 };
            // Reuse the exact Rename renderer, not another pencil/glyph.
            // Its 14-DIP area ends before the plus's stroked horizontal or
            // vertical arm (14.1 DIP), keeping both shapes unobscured.
            var rename = new FuseActionIcon
            {
                Icon = CardActionIcon.Rename, Width = 14, Height = 14,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            rename.SetBinding(ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
            composite.Children.Add(rename);
            var badge = new Canvas { Width = 20, Height = 20 };
            badge.Children.Add(CreatePlusBadge(useAccent: true));
            composite.Children.Add(badge);
            Child = composite;
            return;
        }
        if (Icon is CardActionIcon.Synchronize or CardActionIcon.Desynchronize)
        {
            // Exact 24-DIP geometry formerly owned by LibrarySyncButton.
            // The reference button, selection bar, menus and previews now
            // consume this one source instead of the unrelated E895 glyph.
            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(Line("M 4,10 A 8,8 0 0 1 16,4", 2.1));
            var firstArrow = new Path { Data = Geometry.Parse("M 16,1 L 20,4 L 16,7 Z") };
            Paint(firstArrow);
            canvas.Children.Add(firstArrow);
            canvas.Children.Add(Line("M 20,14 A 8,8 0 0 1 8,20", 2.1));
            var secondArrow = new Path { Data = Geometry.Parse("M 8,23 L 4,20 L 8,17 Z") };
            Paint(secondArrow);
            canvas.Children.Add(secondArrow);
            // Same official Fuse synchronization geometry, with a disabling slash.
            if (Icon == CardActionIcon.Desynchronize) canvas.Children.Add(Line("M 3,3 L 21,21", 2.1));
            Child = canvas;
            return;
        }
        if (FuseActionGeometries.Resolve(Icon) is { } geometry)
        {
            var canvas = new Canvas { Width = 20, Height = 20 };
            var path = new Path { Data = geometry };
            Paint(path);
            canvas.Children.Add(path);
            Child = canvas;
            return;
        }
        var surface = new Grid { Width = 20, Height = 20 };
        Child = surface;
        if (Icon is CardActionIcon.Selection or CardActionIcon.Selected)
        {
            var shape = CreateSelectionGlyph(Icon == CardActionIcon.Selected, 28);
            BindingOperations.ClearBinding(shape, Shape.StrokeProperty);
            Paint(shape, true);
            surface.Children.Add(shape);
        }
        else if (Icon == CardActionIcon.Menu)
        {
            var dots = CreateMenuGlyph(28);
            foreach (var dot in dots.Children.OfType<Ellipse>()) Paint(dot);
            surface.Children.Add(dots);
        }
        else if (Icon == CardActionIcon.AddToPlaylist)
        {
            // Exact geometry of LibrarySelectionAddToExistingPlaylistButton.
            var canvas = new Canvas { Width = 20, Height = 20 };
            canvas.Children.Add(Line("M2,4 H9 M2,9 H9 M2,14 H9"));
            canvas.Children.Add(Line("M18,9 H10 M10,9 L13,6 M10,9 L13,12"));
            surface.Children.Add(canvas);
        }
        else if (Icon is CardActionIcon.Watchlist or CardActionIcon.WatchlistActive)
        {
            // Reuse Fuse's list + geometry instead of a stand-alone text '+'.
            var canvas = new Canvas { Width = 20, Height = 20 };
            canvas.Children.Add(Line("M2,4 H12 M2,9 H12 M2,14 H12"));
            canvas.Children.Add(Icon == CardActionIcon.WatchlistActive
                ? Line("M12,15 L14,17 L19,12") : CreatePlusBadge());
            surface.Children.Add(canvas);
        }
        else if (Icon == CardActionIcon.Play)
        {
            var play = CreatePlayGlyph(28);
            Paint(play);
            surface.Children.Add(play);
        }
        else
        {
            // Private-use glyphs from Fuse's existing Segoe Fluent Icons font,
            // notably the exact seen/unseen glyphs in the selection action bar.
            var glyph = CardActionIconCatalog.Glyph(Icon);
            var text = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 17,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            text.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
            surface.Children.Add(text);
        }
    }

    // Keep Path/Ellipse roots: existing selection visibility/state logic uses
    // their identity. Cards and the preview consume the same geometry.
    public static Shape CreateSelectionGlyph(bool selected, double size)
    {
        Shape shape = selected ? new Path
        {
            Data = Geometry.Parse("M 1,8 L 5.5,12.5 L 14,3"), Width = size * .5, Height = size * .5,
            Stretch = Stretch.Fill, StrokeThickness = Math.Max(1.5, size * .07),
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
        } : new Ellipse
        {
            Width = size * .48, Height = size * .48, StrokeThickness = Math.Max(1.5, size * .065)
        };
        shape.HorizontalAlignment = HorizontalAlignment.Center;
        shape.VerticalAlignment = VerticalAlignment.Center;
        shape.SetBinding(Shape.StrokeProperty, new Binding
        {
            Path = new PropertyPath(ButtonAppearance.ForegroundProperty),
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });
        return shape;
    }

    public static Path CreatePlayGlyph(double size)
    {
        var play = new Path
        {
            Data = Geometry.Parse("M 0,0 L 14,8 L 0,16 Z"),
            Width = size >= 40 ? 18 : 14, Height = size >= 40 ? 20 : 16,
            Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, RenderTransform = new TranslateTransform(size >= 40 ? 3 : 2, 0)
        };
        play.SetBinding(Shape.FillProperty, new Binding
        {
            Path = new PropertyPath(ButtonAppearance.ForegroundProperty),
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });
        return play;
    }

    public static StackPanel CreateMenuGlyph(double size)
    {
        var dots = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (var index = 0; index < 3; index++)
        {
            var dot = new Ellipse
            {
                Width = size >= 30 ? 3.2 : 2.8, Height = size >= 30 ? 3.2 : 2.8,
                Margin = new Thickness(0, index == 0 ? 0 : 1.1, 0, 0)
            };
            dot.SetBinding(Shape.FillProperty, new Binding
            {
                Path = new PropertyPath(ButtonAppearance.ForegroundProperty),
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
            dots.Children.Add(dot);
        }
        return dots;
    }
}
