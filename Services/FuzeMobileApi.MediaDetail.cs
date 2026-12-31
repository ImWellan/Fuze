using System.IO;
using System.Windows.Media.Imaging;
using FusePlayer.Models;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private static readonly SemaphoreSlim MobileArtworkSlots = new(2);

    private static async Task<IResult> PlayerArtworkAsync(HttpContext context, string playbackId)
    {
        if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
        if (!Guid.TryParseExact(playbackId, "N", out _)) return Results.BadRequest();
        var snapshot = await OnMainWindow(context, main => main.CaptureMobilePlayback()).ConfigureAwait(false);
        if (snapshot is null) return Results.StatusCode(503);
        if (snapshot.PlaybackId != playbackId || snapshot.Path.Length == 0) return Results.NotFound();
        var grant = LocalAccounts.AuthorizeMobilePlayback(bearer, snapshot.Path, null, null, snapshot.Libraries);
        if (!grant.Current) return Results.NotFound();
        if (!await MobileArtworkSlots.WaitAsync(TimeSpan.FromSeconds(1), context.RequestAborted).ConfigureAwait(false))
            return Results.StatusCode(503);
        try
        {
            TmdbMediaMetadata? metadata;
            using (var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true))
            using (var transaction = connection.BeginTransaction(deferred: true))
                metadata = TmdbMetadataStore.LoadOneCatalog(connection, transaction, snapshot.Path);
            metadata = await OnMainWindow(context, main => main.OrganizationPresentationMetadata(snapshot.Path, metadata)).ConfigureAwait(false);
            var kind = snapshot.IsEpisode || metadata?.MediaType == "episode" ? "still" : "backdrop";
            var path = MobileArtworkPath(metadata, kind);
            if (path is null) return Results.NotFound();
            var bytes = await Task.Run(() => EncodeMobileArtwork(path, 900), context.RequestAborted).ConfigureAwait(false);
            if (bytes is null) return Results.NotFound();
            var current = await OnMainWindow(context, main => main.CaptureMobilePlayback()).ConfigureAwait(false);
            return current is { Path.Length: > 0 } && current.PlaybackId == playbackId &&
                string.Equals(current.Path, snapshot.Path, StringComparison.OrdinalIgnoreCase)
                ? Results.Bytes(bytes, "image/jpeg") : Results.NotFound();
        }
        finally { MobileArtworkSlots.Release(); }
    }

    private static async Task<IResult> MediaDetailAsync(HttpContext context, string libraryId, Guid mediaId, string? kind)
    {
        if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
        if (!IsLibraryId(libraryId) || kind is not (null or "poster" or "backdrop" or "still")) return Results.BadRequest();
        var access = LocalAccounts.ReadMobileDetail(bearer, libraryId, mediaId.ToString("N"), exactFile: kind == "still");
        if (access is null) return Results.NotFound();
        var metadata = access.Metadata;
        if (kind is not null)
        {
            if (await OnMainWindow(context, main => main.CaptureMobileLibrary(libraryId)).ConfigureAwait(false) is null)
                return Results.NotFound();
            if (kind == "still")
                metadata = await OnMainWindow(context, main => main.OrganizationPresentationMetadata(access.Path, metadata, libraryId)).ConfigureAwait(false);
            var path = MobileArtworkPath(metadata, kind);
            if (path is null) return Results.NotFound();
            if (!await MobileArtworkSlots.WaitAsync(TimeSpan.FromSeconds(2), context.RequestAborted).ConfigureAwait(false))
                return Results.StatusCode(503);
            try
            {
                var bytes = await Task.Run(() => EncodeMobileArtwork(path, kind is "poster" or "still" ? 360 : 900),
                    context.RequestAborted).ConfigureAwait(false);
                return bytes is null ? Results.NotFound() : Results.Bytes(bytes, "image/jpeg");
            }
            finally { MobileArtworkSlots.Release(); }
        }

        var display = await OnMainWindow(context, main => main.DescribeMobileMedia(libraryId, access)).ConfigureAwait(false);
        if (display is null) return Results.NotFound();
        return Results.Ok(new
        {
            title = MobileText(display.Title, 300),
            type = display.Type,
            year = MobileText(metadata?.ReleaseYear, 16),
            runtime = display.Type == "movie" && metadata?.RuntimeMinutes is > 0
                ? MediaRuntimeFormat.Minutes(metadata.RuntimeMinutes) : "",
            rating = MobileText(display.Rating, 24),
            genres = MobileText(metadata?.Genres, 350),
            overview = MobileText(display.Type == "series" && metadata?.MediaType == "episode"
                ? metadata.SeriesOverview : metadata?.Overview, 5000),
            directors = MobileText(metadata?.Directors, 350),
            cast = metadata?.Cast?.Where(person => !string.IsNullOrWhiteSpace(person?.Name)).Take(12)
                .Select(person => new { name = MobileText(person.Name, 120), character = MobileText(person.Character, 120) })
                .ToArray(),
            originalTitle = MobileText(metadata?.OriginalTitle, 300),
            collection = display.Type == "movie" ? MobileText(metadata?.CollectionName, 200) : "",
            studios = MobileText(metadata?.Studios, 350),
            countries = MobileText(metadata?.Countries, 350),
            score = metadata?.TmdbRating is > 0 and <= 10 ? (int?)Math.Round(metadata.TmdbRating.Value * 10) : null,
            canPlay = access.CanPlay,
            phoneVideoAvailable = access.Guest ? MobileVideoEnabled : access.CanPlay,
            phoneOfflineAvailable = access.CanDownload && MobileVideoEnabled,
            guest = access.Guest,
            canEditProgress = access.CanEditProgress,
            hasPoster = MobileArtworkPath(metadata, "poster") is not null,
            hasBackdrop = MobileArtworkPath(metadata, "backdrop") is not null
        });
    }

    private static string MobileText(string? value, int limit)
    {
        value = value?.Trim() ?? "";
        return value.Length > limit ? value[..limit] : value;
    }

    // No HTTP parameter supplies a file name. Only a managed cached artwork
    // or the exact local image explicitly chosen in the Windows editor qualifies.
    private static string? MobileArtworkPath(TmdbMediaMetadata? metadata, string kind)
    {
        if (metadata is null) return null;
        var poster = kind == "poster";
        var path = kind == "still" ? metadata.EpisodeStillLocalPath : poster ? metadata.PosterLocalPath : metadata.BackdropLocalPath;
        var custom = kind != "still" &&
            metadata.UserEditedFields.HasFlag(poster ? TmdbMediaEditedFields.Poster : TmdbMediaEditedFields.Backdrop);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length < 4 ||
            path[1] != ':' || path.IndexOf(':', 2) >= 0) return null;
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(FuzeStoragePaths.ImagesDirectory).TrimEnd(Path.DirectorySeparatorChar);
            if (!custom && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetExtension(full).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp"
                ? full : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static byte[]? EncodeMobileArtwork(string path, int width)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is <= 0 or > 24_000_000) return null;
            for (FileSystemInfo? entry = file; entry is not null;
                 entry = entry is FileInfo f ? f.Directory : ((DirectoryInfo)entry).Parent)
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 24_000_000) return null;
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None).Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 ||
                (long)frame.PixelWidth * frame.PixelHeight > 32_000_000) return null;
            input.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = input;
            if (frame.PixelHeight > frame.PixelWidth * 2L)
                image.DecodePixelHeight = Math.Min(frame.PixelHeight, width * 2);
            else image.DecodePixelWidth = Math.Min(frame.PixelWidth, width);
            image.EndInit();
            var encoder = new JpegBitmapEncoder { QualityLevel = 84 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.Length <= 1_500_000 ? output.ToArray() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null; // An unavailable image must not make the fiche inaccessible.
        }
    }
}
