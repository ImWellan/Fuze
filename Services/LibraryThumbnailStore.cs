using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Cache disque d'images déjà ramenées à une taille d'interface. Les originaux
/// TMDB restent intacts; le lecteur WPF n'a plus à décoder une affiche w1280
/// pour chaque carte à chaque ouverture.
/// </summary>
public static class LibraryThumbnailStore
{
    public const long MaximumCacheBytes = 2L * 1024L * 1024L * 1024L;
    private static readonly int[] PosterWidths = [256, 512, 1024];
    private static readonly int[] ProfileWidths = [256, 512];
    private static readonly int[] BackdropWidths = [640, 1280];

    public static string DirectoryPath => FuzeStoragePaths.ThumbnailsDirectory;

    public static string? GetExistingThumbnailPath(string? sourcePath,
        int requestedWidth)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return null;

        var bucket = SelectWidth(requestedWidth, PosterWidths);
        var candidate = BuildPath(sourcePath, bucket);
        if (File.Exists(candidate))
            return candidate;

        // Les portraits et certains petits visuels n'ont volontairement que
        // deux tailles. Essayer les tailles voisines avant l'original.
        foreach (var width in PosterWidths.OrderBy(width => Math.Abs(width - requestedWidth)))
        {
            candidate = BuildPath(sourcePath, width);
            if (File.Exists(candidate))
                return candidate;
        }
        foreach (var width in BackdropWidths.OrderBy(width => Math.Abs(width - requestedWidth)))
        {
            candidate = BuildPath(sourcePath, width);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    internal static (int Ready, int Total, string? ProblemPath) CountPreparedVariants(string? sourcePath,
        string kind, bool multiple, Func<string, bool>? isValid = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return (0, 0, sourcePath);
        var widths = kind switch
        {
            "backdrop" => multiple ? BackdropWidths : [BackdropWidths[0]],
            "person" => multiple ? ProfileWidths : [ProfileWidths[0]],
            _ => multiple ? PosterWidths : [PosterWidths[0]]
        };
        var ready = 0;
        string? problemPath = null;
        foreach (var width in widths)
        {
            var path = BuildPath(sourcePath, width);
            try
            {
                // Validation callbacks also observe missing expected derivatives;
                // their later creation must invalidate only the owning units.
                if (isValid is not null ? isValid(path) : new FileInfo(path).Length > 0) ready++;
                else problemPath ??= path;
            }
            catch (Exception error) when (error is IOException or
                                          UnauthorizedAccessException) { problemPath ??= path; }
        }
        return (ready, widths.Length, problemPath);
    }

    public static void PrepareMetadata(IEnumerable<TmdbMediaMetadata> metadata,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        bool includeProfiles = true)
    {
        var policy = CacheProfileService.Current;
        var posterWidths = policy.PrepareMultipleThumbnailSizes
            ? PosterWidths : [PosterWidths[0]];
        var profileWidths = policy.PrepareMultipleThumbnailSizes
            ? ProfileWidths : [ProfileWidths[0]];
        var backdropWidths = policy.PrepareMultipleThumbnailSizes
            ? BackdropWidths : [BackdropWidths[0]];
        var entries = metadata.Where(item => item is not null).ToArray();
        BackgroundTaskScheduler.Shared.ReportCurrentWork("Calcul du volume…", item: DirectoryPath);
        var requests = new List<(string Path, int[] Widths)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path, int[] widths)
        {
            BackgroundTaskScheduler.Shared.YieldToPlayback(cancellationToken);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;
            var validPath = path;
            if (seen.Add(validPath))
                requests.Add((validPath, widths));
        }

        // Préparer localement chaque illustration déjà connue du catalogue :
        // affiches, images d'épisodes, fonds, puis portraits.
        foreach (var item in entries)
            Add(item.PosterLocalPath, posterWidths);
        foreach (var item in entries)
            Add(item.EpisodeStillLocalPath, posterWidths);
        foreach (var item in entries)
            Add(item.BackdropLocalPath, backdropWidths);
        if (includeProfiles)
        {
            foreach (var item in entries)
            foreach (var cast in item.Cast ?? [])
                Add(cast.ProfileLocalPath, profileWidths);
        }

        Directory.CreateDirectory(DirectoryPath);
        var prepared = 0L;
        var total = requests.Sum(request => (long)request.Widths.Length);
        BackgroundTaskScheduler.Shared.ReportCurrentWork("Préparation des miniatures", 0, total, "variantes");
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(Path.GetFileName(request.Path));
            foreach (var width in request.Widths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BackgroundTaskScheduler.Shared.YieldToPlayback(cancellationToken);
                BackgroundTaskScheduler.Shared.ReportCurrentWork("Préparation des miniatures", prepared, total, "variantes", request.Path);
                EnsureThumbnail(request.Path, width);
                BackgroundTaskScheduler.Shared.ReportCurrentWork("Préparation des miniatures", ++prepared, total, "variantes", request.Path);
            }
        }
    }

    public static void TrimToMaximumSize(long maximumBytes = MaximumCacheBytes)
    {
        // A hash-only thumbnail filename cannot be traced back to its source
        // without rebuilding the reference map. Do not evict potentially
        // protected owned-media thumbnails from this opportunistic trim.
        if (CacheProfileService.Current.ProtectOwnedMediaData)
            return;
        if (CacheProfileService.Current.MaxCacheBytes is { } configuredLimit)
            maximumBytes = Math.Min(maximumBytes, configuredLimit);
        if (!Directory.Exists(DirectoryPath) || maximumBytes <= 0)
            return;
        try
        {
            var files = new DirectoryInfo(DirectoryPath).EnumerateFiles("*.jpg")
                .OrderBy(file => file.LastWriteTimeUtc)
                .ToArray();
            var total = files.Sum(file => file.Length);
            // Une petite marge évite de relancer une éviction à chaque nouvelle
            // affiche immédiatement après avoir atteint la limite.
            var target = (long)(maximumBytes * 0.90d);
            foreach (var file in files)
            {
                if (total <= target)
                    break;
                var length = file.Length;
                TryDelete(file.FullName);
                file.Refresh();
                if (!file.Exists)
                    total -= length;
            }
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            // Le cache est facultatif et les originaux ne sont jamais touchés.
        }
    }

    private static int SelectWidth(int requestedWidth, IReadOnlyList<int> widths)
    {
        requestedWidth = Math.Max(1, requestedWidth);
        foreach (var width in widths)
        {
            if (width >= requestedWidth)
                return width;
        }
        return widths[^1];
    }

    internal static bool IsImageReadable(string path)
    {
        try { using var image = Image.FromFile(path); return image.Width > 0 && image.Height > 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException) { return false; }
    }

    internal static void PrepareImageVariants(string sourcePath, string kind, CancellationToken cancellationToken,
        Func<string, bool>? isValid = null)
    {
        var widths = kind switch { "person" => ProfileWidths, "backdrop" => BackdropWidths, _ => PosterWidths };
        Directory.CreateDirectory(DirectoryPath);
        foreach (var width in widths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureThumbnail(sourcePath, width, validateExisting: true, isValid: isValid);
        }
    }

    private static void EnsureThumbnail(string sourcePath, int width, bool validateExisting = false,
        Func<string, bool>? isValid = null)
    {
        var destination = BuildPath(sourcePath, width);
        if (File.Exists(destination))
        {
            if (!validateExisting) return;
            try
            {
                using var existing = Image.FromFile(destination);
                if (existing.Width > 0 && existing.Height > 0 && (isValid is null || isValid(destination))) return;
            }
            catch (Exception error) when (error is IOException or ArgumentException or ExternalException) { }
            TryDelete(destination); // Only an invalid, reconstructible derivative.
        }

        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var source = Image.FromFile(sourcePath, useEmbeddedColorManagement: true);
            if (source.Width <= 0 || source.Height <= 0)
                return;

            var height = Math.Max(1, (int)Math.Round(
                source.Height * (width / (double)source.Width)));
            using var resized = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            resized.SetResolution(96f, 96f);
            using (var graphics = Graphics.FromImage(resized))
            {
                graphics.Clear(Color.Black);
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.CompositingQuality = CompositingQuality.HighQuality;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.SmoothingMode = SmoothingMode.HighQuality;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, 0, 0, width, height);
            }

            var codec = ImageCodecInfo.GetImageEncoders()
                .First(encoder => encoder.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(
                System.Drawing.Imaging.Encoder.Quality, 90L);
            resized.Save(temporary, codec, parameters);
            var bytes = new FileInfo(temporary).Length;
            if (!CacheQuotaService.CanWrite(bytes))
            {
                TryDelete(temporary);
                return;
            }
            File.Move(temporary, destination, true);
            CacheQuotaService.RecordWrite(bytes);
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          ArgumentException or
                                          ExternalException)
        {
            TryDelete(temporary);
        }
    }

    private static string BuildPath(string sourcePath, int width)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        long ticks;
        try
        {
            ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
        }
        catch
        {
            ticks = 0;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{fullPath.ToUpperInvariant()}|{ticks}|{width}")));
        return Path.Combine(DirectoryPath, $"{hash}-{width}.jpg");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Nettoyage opportuniste uniquement.
        }
    }
}
