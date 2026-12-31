using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FusePlayer.Services;

/// <summary>
/// Decodes artwork off the UI thread and owns the bounded, frozen-bitmap cache.
/// Metadata and image paths remain authoritative in MediaRepository.
/// </summary>
internal sealed class ArtworkCacheService
{
    internal static ArtworkCacheService Shared { get; } = new(BackgroundTaskScheduler.Shared);
    private const int Capacity = 4096;
    private static readonly long ByteBudget = CalculateByteBudget();
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, BitmapImage> _images =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _sizes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _decodedSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = [];
    private long _bytes;
    private readonly BackgroundTaskScheduler _scheduler;

    public ArtworkCacheService(BackgroundTaskScheduler scheduler) =>
        _scheduler = scheduler;

    public bool TryGet(string? path, int width, out BitmapImage? image)
    {
        image = null;
        var key = GetKey(path, width);
        if (key is null)
            return false;
        lock (_cacheLock)
            return _images.TryGetValue(key, out image);
    }

    public bool TryGetWithFallback(string? path, string? fallbackPath,
        int width, out BitmapImage? image)
    {
        if (TryGet(path, width, out image))
            return true;
        // A warm fallback is not a cache hit for a primary now present on disk.
        // Returning it here skipped primary decoding forever.
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            return false;
        return !string.Equals(path, fallbackPath,
                   StringComparison.OrdinalIgnoreCase) &&
               TryGet(fallbackPath, width, out image);
    }

    public BitmapImage? LoadCached(string? path, int width)
    {
        if (TryGet(path, width, out var cached))
        {
            UiPerformanceTrace.ImageCacheHit();
            return cached;
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        var started = UiPerformanceTrace.Start();
        var optimizedPath = LibraryThumbnailStore.GetExistingThumbnailPath(
            path, width) ?? path;
        var loaded = DecodeImage(optimizedPath, width);
        UiPerformanceTrace.EndIfSlow("disk.image_read_decode", started, 15,
            $"file={Path.GetFileName(path)} " +
            $"source={(string.Equals(path, optimizedPath, StringComparison.OrdinalIgnoreCase) ? "original" : "thumbnail")} " +
            $"width={width}");
        if (UiPerformanceTrace.Elapsed(started) >= UiPerformanceTrace.Thresholds.ImageMs)
            UiPerformanceTrace.Event("IMAGE_LOAD_PERF",
                $"duration_ms={UiPerformanceTrace.Elapsed(started):F1} " +
                $"kind=artwork width={width} cache=miss");
        if (loaded is not null)
            Cache(path, width, loaded, optimizedPath);
        return loaded;
    }

    public Task<BitmapImage?> LoadAsync(string? path, string? fallbackPath,
        int width, bool normalizeExifOrientation, Func<bool> isClosing)
    {
        var key = TaskKey(path, fallbackPath, width, normalizeExifOrientation);
        return _scheduler.Schedule("artwork.visible", BackgroundWorkPriority.Visible,
            BackgroundResource.Image, token =>
            {
                if (token.IsCancellationRequested || isClosing())
                    return null;
                var decodeStarted = UiPerformanceTrace.Start();
                UiPerformanceTrace.ImageDecodeAttempted();
                var source = normalizeExifOrientation
                    ? DecodeImageWithExifOrientation(path, width)
                    : LoadCached(path, width);
                if (source is null && !string.Equals(path, fallbackPath,
                        StringComparison.OrdinalIgnoreCase))
                    source = normalizeExifOrientation
                        ? DecodeImageWithExifOrientation(fallbackPath, width)
                        : LoadCached(fallbackPath, width);
                UiPerformanceTrace.EndIfSlow("image.decode", decodeStarted,
                    15, $"file={Path.GetFileName(path)} width={width} " +
                        $"hit={source is not null}");
                return source;
            }, key);
    }

    internal Task<BitmapImage?> LoadThumbnailAsync(string path, int width,
        BackgroundWorkPriority priority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (TryGet(path, width, out var cached)) return Task.FromResult(cached);
        return _scheduler.Schedule("artwork.gallery-decode", priority, BackgroundResource.Image,
            token => { token.ThrowIfCancellationRequested(); return LoadCached(path, width); },
            key: TaskKey(path, null, width, false), cancellationToken: ct);
    }

    public async Task WarmupAsync(IEnumerable<(string Path, int Width)> requests,
        Func<bool> shouldAbort)
    {
        var profile = CacheProfileService.ActiveProfile;
        var limit = profile switch
        {
            CacheProfile.LocalIntegral => 1600,
            CacheProfile.LocalIntelligent => 800,
            CacheProfile.Balanced => 160,
            CacheProfile.SpaceSaving => 40,
            _ => CacheProfileService.Current.ActorPreloadDepth switch
            {
                0 => 120,
                1 => 600,
                _ => 1600
            }
        };
        foreach (var request in requests.Take(limit))
        {
            if (shouldAbort())
                return;
            try
            {
                await _scheduler.Schedule("artwork.prefetch",
                    BackgroundWorkPriority.Offscreen, BackgroundResource.Image,
                    token => token.IsCancellationRequested || shouldAbort()
                        ? null : LoadCached(request.Path, request.Width),
                    TaskKey(request.Path, null, request.Width, false)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shouldAbort())
            {
                return;
            }
        }
    }

    private static string TaskKey(string? path, string? fallbackPath,
        int width, bool normalizeExifOrientation) =>
        $"artwork:{GetKey(path, width)}|{GetKey(fallbackPath, width)}|" +
        (normalizeExifOrientation ? "exif-normalized" : "standard");

    public void Clear()
    {
        lock (_cacheLock)
        {
            _images.Clear();
            _sizes.Clear();
            _decodedSources.Clear();
            _order.Clear();
            _bytes = 0;
        }
    }

    // Invalidate only images affected by a source/thumbnail repair. Do not
    // reset the actor or artwork caches globally.
    internal bool Invalidate(string path)
    {
        var prefix = Path.GetFullPath(path) + "|";
        lock (_cacheLock)
        {
            var affected = _images.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                _decodedSources.TryGetValue(key, out var source) && string.Equals(source, path, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var key in affected)
            {
                _images.Remove(key); _decodedSources.Remove(key);
                if (_sizes.Remove(key, out var bytes)) _bytes = Math.Max(0, _bytes - bytes);
            }
            var retained = _order.Where(key => _images.ContainsKey(key)).ToArray();
            _order.Clear(); foreach (var key in retained) _order.Enqueue(key);
            return affected.Length > 0;
        }
    }

    private void Cache(string? path, int width, BitmapImage image, string? decodedSource = null)
    {
        var key = GetKey(path, width);
        if (key is null)
            return;
        var estimatedBytes = Math.Max(1L, image.PixelWidth) *
                             Math.Max(1L, image.PixelHeight) * 4L;
        if (estimatedBytes > ByteBudget)
            return;

        lock (_cacheLock)
        {
            if (_images.ContainsKey(key))
                return;
            while ((_order.Count >= Capacity || _bytes + estimatedBytes > ByteBudget) &&
                   _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                _images.Remove(oldest);
                _decodedSources.Remove(oldest);
                if (_sizes.Remove(oldest, out var removedBytes))
                    _bytes = Math.Max(0, _bytes - removedBytes);
            }
            _images[key] = image;
            _decodedSources[key] = decodedSource ?? path!;
            _sizes[key] = estimatedBytes;
            _bytes += estimatedBytes;
            _order.Enqueue(key);
        }
    }

    private static string? GetKey(string? path, int width)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return $"{Path.GetFullPath(path)}|{Math.Max(1, width)}";
        }
        catch (ArgumentException)
        {
            return $"{path.Trim()}|{Math.Max(1, width)}";
        }
    }

    private static long CalculateByteBudget()
    {
        const long megabyte = 1024L * 1024L;
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return available <= 0 ? 512L * megabyte :
            Math.Clamp(available / 10L, 384L * megabyte, 1536L * megabyte);
    }

    public static BitmapImage? DecodeImage(string? path, int width)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.DecodePixelWidth = width;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is ArgumentException or IOException or FormatException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static BitmapImage? DecodeImageWithExifOrientation(string? path,
        int width)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            var decoder = BitmapDecoder.Create(new Uri(path, UriKind.Absolute),
                BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;
            var frame = decoder.Frames[0];
            var orientation = frame.Metadata is BitmapMetadata metadata
                ? metadata.GetQuery("/app1/ifd/{ushort=274}") switch
                {
                    ushort number => number,
                    short number => number,
                    byte number => number,
                    _ => 1
                }
                : 1;
            BitmapSource source = frame;
            if (orientation is >= 2 and <= 8)
            {
                Transform transform = orientation switch
                {
                    2 => new ScaleTransform(-1, 1),
                    3 => new RotateTransform(180),
                    4 => new ScaleTransform(1, -1),
                    5 => CreateExifTransform(-1, 1, 270),
                    6 => new RotateTransform(90),
                    7 => CreateExifTransform(-1, 1, 90),
                    8 => new RotateTransform(270),
                    _ => Transform.Identity
                };
                source = new TransformedBitmap(frame, transform);
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var buffer = new MemoryStream();
            encoder.Save(buffer);
            buffer.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = buffer;
            if (width > 0)
                image.DecodePixelWidth = width;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is ArgumentException or IOException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static Transform CreateExifTransform(double scaleX, double scaleY,
        double angle)
    {
        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(scaleX, scaleY));
        group.Children.Add(new RotateTransform(angle));
        return group;
    }
}
