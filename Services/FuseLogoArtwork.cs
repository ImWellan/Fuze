using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FusePlayer.Services;

/// <summary>The official two-part mark. White F; only the arrow takes an accent.</summary>
public static class FuseLogoArtwork
{
    private static readonly Lazy<(BitmapSource Letter, BitmapSource Arrow, BitmapSource Light)> Masks = new(() =>
        (LoadMask("FuseLetter.png"), LoadMask("FuseArrowMask.png"), LoadMask("FuseArrowLight.png")));

    private static Rect SymbolBounds(Rect bounds) => new(bounds.Width * .15, bounds.Height * .15,
        bounds.Width * .70, bounds.Height * .70);

    // The animation mask and the official logo share the same inset/viewport.
    private static readonly Lazy<DrawingImage> PositionedArrow = new(() =>
    {
        var mask = Masks.Value.Arrow;
        var bounds = new Rect(0, 0, mask.PixelWidth, mask.PixelHeight);
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(bounds)));
        drawing.Children.Add(new ImageDrawing(mask, SymbolBounds(bounds)));
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    });
    public static ImageSource ArrowMask => PositionedArrow.Value;

    private static BitmapSource LoadMask(string name)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri("pack://application:,,,/Fuze;component/Assets/Branding/" + name);
        image.EndInit();
        image.Freeze();
        return image;
    }

    public static DrawingImage Create(Brush arrow) => Create(Masks.Value.Letter, Masks.Value.Arrow, Masks.Value.Light, arrow);

    // Shared with the build-only icon generator. It never needs ThemeService,
    // storage, a running application or a window to compose the official mark.
    internal static DrawingImage Create(BitmapSource letter, BitmapSource arrow, BitmapSource light, Brush accent)
    {
        var bounds = new Rect(0, 0, letter.PixelWidth, letter.PixelHeight);
        var symbol = SymbolBounds(bounds);
        static DrawingGroup Layer(BitmapSource mask, Brush paint, Rect area)
        {
            var group = new DrawingGroup { OpacityMask = new ImageBrush(mask) { Stretch = Stretch.Fill } };
            group.Children.Add(new GeometryDrawing(paint, null, new RectangleGeometry(area)));
            return group;
        }
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Black, null, new EllipseGeometry(bounds)));
        // Retain the official F's neutral white/silver relief and black edge.
        // It is an image layer, never an accent-painted alpha silhouette.
        drawing.Children.Add(new ImageDrawing(letter, symbol));
        var arrowDrawing = new DrawingGroup { OpacityMask = new ImageBrush(arrow) { Stretch = Stretch.Fill } };
        arrowDrawing.Children.Add(new GeometryDrawing(Brushes.Black, null, new RectangleGeometry(symbol)));
        arrowDrawing.Children.Add(Layer(light, accent, symbol));
        drawing.Children.Add(arrowDrawing);
        // Do not freeze a drawing that contains the live accent brush.
        return new DrawingImage(drawing);
    }

    internal static BitmapFrame Rasterize(ImageSource source, int size)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen()) context.DrawImage(source, new Rect(0, 0, size, size));
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        var frame = BitmapFrame.Create(bitmap);
        frame.Freeze();
        return frame;
    }
}
