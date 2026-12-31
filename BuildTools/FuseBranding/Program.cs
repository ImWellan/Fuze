using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using FusePlayer.Services;

internal static class Program
{
    // Asset generation only: no application window, no interactive verification.
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("Expected source PNG, Assets directory and theme dictionary.");
        var sourcePath = Path.GetFullPath(args[0]);
        var assets = Path.GetFullPath(args[1]);
        var output = Path.Combine(assets, "Branding");
        Directory.CreateDirectory(output);
        using var input = File.OpenRead(sourcePath);
        var source = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var rgba = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var width = rgba.PixelWidth;
        var height = rgba.PixelHeight;
        var pixels = new byte[checked(width * height * 4)];
        rgba.CopyPixels(pixels, width * 4, 0);
        var labels = new int[width * height];
        var components = new List<(int Id, int Count, int Red)>();
        var queue = new Queue<int>();
        var id = 0;

        // The official F and arrow are separate alpha islands, not rectangles
        // approximated by screen coordinates. Color identifies the arrow only
        // in the archived original; white highlights belong to its whole island.
        for (var start = 0; start < labels.Length; start++)
        {
            if (labels[start] != 0 || pixels[start * 4 + 3] < 32) continue;
            id++;
            var count = 0;
            var red = 0;
            labels[start] = id;
            queue.Enqueue(start);
            while (queue.TryDequeue(out var point))
            {
                count++;
                var pixel = point * 4;
                if (pixels[pixel + 2] > pixels[pixel + 1] + 25 && pixels[pixel + 2] > pixels[pixel] + 25) red++;
                VisitNeighbours(point, next =>
                {
                    if (labels[next] != 0 || pixels[next * 4 + 3] < 32) return;
                    labels[next] = id;
                    queue.Enqueue(next);
                });
            }
            components.Add((id, count, red));
        }
        var arrow = components.OrderByDescending(part => part.Red).First();
        var letter = components.Where(part => part.Id != arrow.Id).OrderByDescending(part => part.Count).First();
        if (arrow.Red < 100 || letter.Count < 100 || letter.Red != 0)
            throw new InvalidDataException("The official logo no longer has independently identifiable F/arrow islands.");

        // Simultaneous propagation keeps antialiasing and faint alpha fringes
        // attached to the nearest original island, without shifting any pixel.
        for (var point = 0; point < labels.Length; point++)
        {
            labels[point] = labels[point] == arrow.Id ? -2 : labels[point] == letter.Id ? -1 : 0;
            if (labels[point] != 0) queue.Enqueue(point);
        }
        while (queue.TryDequeue(out var point))
            VisitNeighbours(point, next =>
            {
                if (labels[next] != 0 || pixels[next * 4 + 3] == 0) return;
                labels[next] = labels[point];
                queue.Enqueue(next);
            });

        var fPixels = new byte[pixels.Length];
        var arrowPixels = new byte[pixels.Length];
        var lightPixels = new byte[pixels.Length];
        for (var point = 0; point < labels.Length; point++)
        {
            var pixel = point * 4;
            if (pixels[pixel + 3] == 0) continue;
            var isArrow = labels[point] == -2 || labels[point] == 0 &&
                pixels[pixel + 2] > pixels[pixel + 1] + 25 && pixels[pixel + 2] > pixels[pixel] + 25;
            var target = isArrow ? arrowPixels : fPixels;
            // Neutral white/silver F is preserved, not filled with accent.
            var neutral = Math.Max(pixels[pixel], Math.Max(pixels[pixel + 1], pixels[pixel + 2]));
            target[pixel] = target[pixel + 1] = target[pixel + 2] = isArrow ? (byte)255 : neutral;
            target[pixel + 3] = pixels[pixel + 3];
            if (isArrow)
            {
                // The original red channel contains only illumination, not the
                // new hue. The outer arrow mask retains the exact alpha/edge.
                lightPixels[pixel] = lightPixels[pixel + 1] = lightPixels[pixel + 2] = 255;
                lightPixels[pixel + 3] = pixels[pixel + 2];
            }
        }
        var fMask = Mask(fPixels);
        var arrowMask = Mask(arrowPixels);
        var arrowLight = Mask(lightPixels);
        SavePng(fMask, Path.Combine(output, "FuseLetter.png"));
        SavePng(arrowMask, Path.Combine(output, "FuseArrowMask.png"));
        SavePng(arrowLight, Path.Combine(output, "FuseArrowLight.png"));

        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var colorText = XDocument.Load(args[2]).Root!.Elements()
            .Single(element => (string?)element.Attribute(xaml + "Key") == "IconAccentBrushColor").Value.Trim();
        var accent = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorText));
        var drawing = FuseLogoArtwork.Create(fMask, arrowMask, arrowLight, accent);
        var defaultPng = FuseLogoArtwork.Rasterize(drawing, width);
        SavePng(defaultPng, Path.Combine(assets, "FuseTransparentLogo.png"));
        SavePng(defaultPng, Path.Combine(assets, "FuseLogo.png"));
        SaveIcon(drawing, Path.Combine(assets, "Fuse.ico"));
        Console.WriteLine($"Fuse branding generated: white F + central default accent {colorText}; original alpha preserved.");

        BitmapSource Mask(byte[] data)
        {
            var mask = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, data, width * 4);
            mask.Freeze();
            return mask;
        }
        void VisitNeighbours(int point, Action<int> visit)
        {
            var x = point % width;
            if (x > 0) visit(point - 1);
            if (x + 1 < width) visit(point + 1);
            if (point >= width) visit(point - width);
            if (point + width < labels.Length) visit(point + width);
        }
    }

    private static byte[] Png(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
    private static void SavePng(BitmapSource source, string path) => File.WriteAllBytes(path, Png(source));

    private static void SaveIcon(ImageSource drawing, string path)
    {
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
        var frames = sizes.Select(size => Png(FuseLogoArtwork.Rasterize(drawing, size))).ToArray();
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
        var offset = 6 + 16 * sizes.Length;
        for (var index = 0; index < sizes.Length; index++)
        {
            writer.Write((byte)(sizes[index] == 256 ? 0 : sizes[index]));
            writer.Write((byte)(sizes[index] == 256 ? 0 : sizes[index]));
            writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(frames[index].Length); writer.Write(offset);
            offset += frames[index].Length;
        }
        foreach (var frame in frames) writer.Write(frame);
    }
}
