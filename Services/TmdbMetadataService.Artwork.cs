using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed record ArtworkChoiceFile(string Path, bool CacheHit, double LookupMs, double DownloadMs);

public sealed partial class TmdbMetadataService
{
    private sealed record ArtworkListSnapshot(int Version, DateTime FetchedUtc, TmdbArtworkOption[] Options);
    private readonly ConcurrentDictionary<string, ArtworkListSnapshot> _artworkLists = new();
    private readonly ConcurrentDictionary<string, long> _artworkListRefreshTicks = new();
    // A gallery never consumes every scheduler/transport connection. Acquire
    // outside the scheduler, so a waiting gallery holds no resource slot.
    private static readonly SemaphoreSlim ArtworkChoiceDownloads = new(2, 2);
    private static int _activeArtworkChoiceDownloads;

    private async Task<IReadOnlyList<TmdbArtworkOption>> LoadArtworkDescriptorListAsync(
        string route, int id, CancellationToken ct)
    {
        if (id <= 0) return [];
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        if (_artworkLists.TryGetValue(route, out var memory) && IsFreshArtworkList(memory))
        {
            TraceArtworkList("memory", route, watch.Elapsed.TotalMilliseconds, memory.Options.Length);
            return memory.Options;
        }
        // This derived cache is separate from media metadata and manual choices.
        var path = ArtworkListPath(route);
        var disk = await BackgroundTaskScheduler.Shared.Schedule("artwork.gallery-list-cache",
            BackgroundWorkPriority.Visible, BackgroundResource.Disk, _ => ReadArtworkList(path),
            key: "artwork-list-disk:" + path, cancellationToken: ct).ConfigureAwait(false);
        if (disk is not null && IsFreshArtworkList(disk))
        {
            RememberArtworkList(route, disk);
            TraceArtworkList("disk", route, watch.Elapsed.TotalMilliseconds, disk.Options.Length);
            return disk.Options;
        }
        var previous = disk is not null && (memory is null || disk.FetchedUtc >= memory.FetchedUtc) ? disk : memory;
        if (previous is not null)
        {
            RememberArtworkList(route, previous);
            // Expiration is not a reason to hide cached posters behind HTTP.
            // Revalidate for the next visit without reordering this open strip.
            _ = RefreshStaleArtworkListAsync(route, ct);
            TraceArtworkList("stale-cache", route, watch.Elapsed.TotalMilliseconds, previous.Options.Length);
            return previous.Options;
        }
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token)) return disk?.Options ?? memory?.Options ?? [];
        try
        {
            var remoteStarted = Stopwatch.GetTimestamp();
            var response = await GetAsync<TmdbImagesResponse>(route, token, ct,
                workPriority: BackgroundWorkPriority.Visible,
                requestProgress: (stage, detail) => BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_TMDB_PHASE",
                    $"route={route} stage={stage} elapsed_ms={Stopwatch.GetElapsedTime(remoteStarted).TotalMilliseconds:F1} detail={detail}"))
                .ConfigureAwait(false);
            var snapshot = CreateArtworkList(response);
            ct.ThrowIfCancellationRequested();
            RememberArtworkList(route, snapshot);
            TraceArtworkList("network", route, watch.Elapsed.TotalMilliseconds, snapshot.Options.Length);
            return snapshot.Options;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is
            System.Net.Http.HttpRequestException or JsonException or OperationCanceledException)
        {
            if (disk is null && memory is null) throw;
            BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_LIST_STALE", $"route={route} cause={error.GetType().Name}");
            return disk?.Options ?? memory!.Options;
        }
    }

    private async Task RefreshStaleArtworkListAsync(string route, CancellationToken ct)
    {
        var tick = Environment.TickCount64;
        if (_artworkListRefreshTicks.TryGetValue(route, out var previous) && tick - previous < 60000) return;
        _artworkListRefreshTicks[route] = tick;
        try
        {
            var token = _credentials.LoadToken();
            if (string.IsNullOrWhiteSpace(token)) return;
            await GetAsync<TmdbImagesResponse>(route, token, ct,
                workPriority: BackgroundWorkPriority.ProbableNavigation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { _artworkListRefreshTicks.TryRemove(route, out _); }
        catch (Exception error)
        { BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_LIST_REFRESH_FAILED", $"route={route} cause={error.GetType().Name}"); }
    }

    private static ArtworkListSnapshot CreateArtworkList(TmdbImagesResponse response)
    {
        var posters = (response.Posters ?? [])
                .Where(image => ValidGalleryRemotePath(image.FilePath))
                .DistinctBy(image => image.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select((image, index) => new { Image = image, Index = index })
                .OrderBy(entry => GetPosterLanguagePriority(entry.Image.Iso6391))
                .ThenBy(entry => entry.Index)
                .Select(entry => new TmdbArtworkOption { RemotePath = entry.Image.FilePath!, IsBackdrop = false });
        var backdrops = (response.Backdrops ?? [])
            .Where(image => ValidGalleryRemotePath(image.FilePath))
            .DistinctBy(image => image.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(image => new TmdbArtworkOption { RemotePath = image.FilePath!, IsBackdrop = true });
        return new ArtworkListSnapshot(1, DateTime.UtcNow, [.. posters, .. backdrops]);
    }

    private string ArtworkListPath(string route) => Path.Combine(_repository.ImagesDirectory, "gallery-lists",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(route))) + ".json");

    // Synchronization already fetches these galleries to pick preferred
    // artwork. Reuse that successful response across editor reopen/processes.
    private void RememberArtworkResponse(string route, TmdbImagesResponse response, CancellationToken ct)
    {
        if (!route.EndsWith("/images", StringComparison.Ordinal) ||
            !(route.StartsWith("tv/", StringComparison.Ordinal) || route.StartsWith("movie/", StringComparison.Ordinal))) return;
        var snapshot = CreateArtworkList(response);
        RememberArtworkList(route, snapshot);
        _ = PersistArtworkListAsync(ArtworkListPath(route), snapshot, ct);
    }

    private static bool IsFreshArtworkList(ArtworkListSnapshot value) => value.Version == 1 &&
        value.FetchedUtc <= DateTime.UtcNow.AddMinutes(5) && DateTime.UtcNow - value.FetchedUtc < TimeSpan.FromDays(1);

    private void RememberArtworkList(string route, ArtworkListSnapshot value)
    {
        if (_artworkLists.Count >= 128)
            foreach (var key in _artworkLists.OrderBy(pair => pair.Value.FetchedUtc).Take(16).Select(pair => pair.Key))
            { _artworkLists.TryRemove(key, out _); _artworkListRefreshTicks.TryRemove(key, out _); }
        _artworkLists[route] = value;
    }

    private static ArtworkListSnapshot? ReadArtworkList(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            var value = JsonSerializer.Deserialize<ArtworkListSnapshot>(File.ReadAllText(path));
            return value is { Version: 1, Options: not null } && value.Options.All(option =>
                option is not null && ValidGalleryRemotePath(option.RemotePath)) ? value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return null; }
    }

    private static async Task PersistArtworkListAsync(string path, ArtworkListSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            await BackgroundTaskScheduler.Shared.ScheduleAsync("artwork.gallery-list-save",
                BackgroundWorkPriority.Offscreen, BackgroundResource.Disk, async scheduled =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(snapshot), scheduled).ConfigureAwait(false);
                        scheduled.ThrowIfCancellationRequested();
                        File.Move(temporary, path, true);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }, key: "artwork-list-save:" + path, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        { BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_LIST_CACHE_WRITE", $"cause={error.GetType().Name}"); }
    }

    private static void TraceArtworkList(string source, string route, double ms, int count) =>
        BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_LIST", $"source={source} route={route} elapsed_ms={ms:F1} count={count}");

    private static bool ValidGalleryRemotePath(string? path) => !string.IsNullOrWhiteSpace(path) &&
        path.StartsWith('/') && path == "/" + Path.GetFileName(path) &&
        !path.Contains('\\') && !path.Contains('?') && !path.Contains('#') &&
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";

    // TMDB /configuration's documented poster/backdrop sizes. Decode and
    // download follow the card's physical pixel width, including monitor DPI.
    internal static string ArtworkThumbnailVariant(bool backdrop, int width) => backdrop
        ? width <= 300 ? "w300" : width <= 780 ? "w780" : "w1280"
        : width <= 185 ? "w185" : width <= 342 ? "w342" : width <= 500 ? "w500" : "w780";

    internal Task<ArtworkChoiceFile> LoadArtworkChoiceFileAsync(TmdbArtworkOption option,
        int tmdbId, string mediaType, int? season, int pixelWidth, bool finalSize,
        BackgroundWorkPriority priority, CancellationToken ct) =>
        LoadArtworkChoiceFileCoreAsync(option, tmdbId, mediaType, season,
            finalSize ? CacheProfileService.Current.KeepOriginalImages
                ? option.IsBackdrop ? "w1280" : "original" : "w780"
                : ArtworkThumbnailVariant(option.IsBackdrop, pixelWidth), finalSize, priority, ct);

    internal Task<ArtworkChoiceFile?> TryLoadCachedArtworkChoiceAsync(TmdbArtworkOption option,
        int id, string type, int? season, int width, BackgroundWorkPriority priority, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var paths = ArtworkChoiceCachePaths(option, id, type, season,
            ArtworkThumbnailVariant(option.IsBackdrop, width), false).ToArray();
        return BackgroundTaskScheduler.Shared.Schedule<ArtworkChoiceFile?>("artwork.gallery-cache", priority,
            BackgroundResource.Disk, _ => paths.FirstOrDefault(IsReadableGalleryCache) is { } path
                ? new(path, true, Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0) : null,
            cancellationToken: ct);
    }

    private async Task<ArtworkChoiceFile> LoadArtworkChoiceFileCoreAsync(TmdbArtworkOption option,
        int id, string mediaType, int? season, string variant, bool finalSize,
        BackgroundWorkPriority priority, CancellationToken ct)
    {
        if (!ValidGalleryRemotePath(option.RemotePath)) throw new IOException("Invalid gallery image path.");
        var watch = Stopwatch.StartNew();
        var paths = ArtworkChoiceCachePaths(option, id, mediaType, season, variant, finalSize).ToArray();
        var cached = await BackgroundTaskScheduler.Shared.Schedule("artwork.gallery-cache",
            priority, BackgroundResource.Disk, _ => paths.FirstOrDefault(IsReadableGalleryCache),
            cancellationToken: ct).ConfigureAwait(false);
        var lookup = watch.Elapsed.TotalMilliseconds;
        if (cached is not null) return new(cached, true, lookup, 0);
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("TMDB is not configured.");
        await ArtworkChoiceDownloads.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = paths[0];
            var started = Stopwatch.GetTimestamp();
            var loaded = await BackgroundTaskScheduler.Shared.ScheduleAsync("tmdb.image-download",
                priority, BackgroundResource.Network, async scheduled =>
                {
                    var active = Interlocked.Increment(ref _activeArtworkChoiceDownloads);
                    BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_DOWNLOAD", $"phase=start active={active} variant={variant}");
                    try
                    {
                        return await DownloadImageAsync(option.RemotePath, path, variant, "gallery-choice",
                            token, scheduled, propagateErrors: true, validateExisting: true).ConfigureAwait(false);
                    }
                    finally { Interlocked.Decrement(ref _activeArtworkChoiceDownloads); }
                }, key: "tmdb-image:" + path, cancellationToken: ct, awaitCancellationCompletion: true).ConfigureAwait(false);
            if (loaded is null) throw new IOException("Artwork cache quota unavailable.");
            return new(loaded, false, lookup, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally { ArtworkChoiceDownloads.Release(); }
    }

    private IEnumerable<string> ArtworkChoiceCachePaths(TmdbArtworkOption option, int id,
        string type, int? season, string variant, bool finalSize)
    {
        var remote = option.RemotePath;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remote)));
        var extension = Path.GetExtension(remote);
        string Shared(string size) => Path.Combine(_repository.ImagesDirectory, $"gallery-{hash[..24]}-{size}{extension}");
        yield return Shared(variant);
        var variants = option.IsBackdrop ? new[] { "w300", "w780", "w1280", "original" }
            : ["w185", "w342", "w500", "w780", "w1280", "original"];
        foreach (var size in variants.SkipWhile(size => size != variant).Skip(1)) yield return Shared(size);
        // Exact-source legacy caches, not an unverified generic poster or a
        // manual file. Reuse by reference; never copy or overwrite a user choice.
        var legacyKind = option.IsBackdrop ? "backdrop-choice" : season.HasValue ? "season-poster-choice" : "poster-choice";
        foreach (var size in finalSize ? new[] { "w1280", "w780" } : ["w780", "w1280"])
        {
            if (finalSize && variant != "w780" && size == "w780") continue;
            yield return Path.Combine(_repository.ImagesDirectory, $"{legacyKind}-{Path.GetFileNameWithoutExtension(remote)}-{id}-{size}{extension}");
            if (!option.IsBackdrop)
                yield return Path.Combine(_repository.ImagesDirectory, season.HasValue
                    ? $"season-{id}-{hash[..16]}-{size}{extension}"
                    : $"{type}-preferred-{hash[..12]}-{id}-{size}{extension}");
        }
    }

    private static bool IsReadableGalleryCache(string path) => ValidCachedPortrait(path) && LibraryThumbnailStore.IsImageReadable(path);
}
