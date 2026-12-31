using System.IO;

namespace FusePlayer.Services;

/// <summary>Admission guard for speculative reconstructible writes. Critical
/// user-requested sync is never refused here; protected SQL and backups are
/// deliberately outside the measured quota.</summary>
internal static class CacheQuotaService
{
    private static readonly object Gate = new();
    private static DateTime _measuredUtc;
    private static string _measuredRoot = string.Empty;
    private static long _cachedBytes;

    internal static bool CanWrite(long estimatedBytes,
        bool protectedOwnedArtwork = false)
    {
        var limit = CacheProfileService.Current.MaxCacheBytes;
        if (limit is null || protectedOwnedArtwork &&
            CacheProfileService.Current.ProtectOwnedMediaData ||
            !BackgroundTaskScheduler.IsAtOrBelowPriority(
                BackgroundTaskScheduler.CurrentPriority, BackgroundWorkPriority.Offscreen))
            return true;
        lock (Gate)
        {
            var root = FuzeStoragePaths.CacheRoot;
            if (!string.Equals(root, _measuredRoot,
                    StringComparison.OrdinalIgnoreCase) ||
                DateTime.UtcNow - _measuredUtc > TimeSpan.FromSeconds(30))
            {
                _cachedBytes = Count(FuzeStoragePaths.ImagesDirectory) +
                    Count(FuzeStoragePaths.ThumbnailsDirectory);
                _measuredRoot = root;
                _measuredUtc = DateTime.UtcNow;
            }
            var permitted = _cachedBytes + Math.Max(estimatedBytes, 1) <=
                limit.Value;
            if (!permitted)
                BackgroundSchedulerTrace.Event("CACHE_QUOTA_DEFERRED",
                    $"used={_cachedBytes} limit={limit} requested={estimatedBytes}");
            return permitted;
        }
    }

    internal static void RecordWrite(long bytes)
    {
        lock (Gate)
            if (string.Equals(_measuredRoot, FuzeStoragePaths.CacheRoot,
                    StringComparison.OrdinalIgnoreCase))
                _cachedBytes += Math.Max(0, bytes);
    }

    internal static void Invalidate()
    {
        lock (Gate) _measuredUtc = DateTime.MinValue;
    }

    private static long Count(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long bytes = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*",
                     SearchOption.AllDirectories))
        {
            try { bytes += new FileInfo(path).Length; }
            catch (Exception error) when (error is IOException or
                                          UnauthorizedAccessException) { }
        }
        return bytes;
    }
}
