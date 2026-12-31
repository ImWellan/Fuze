using System.IO;

namespace FusePlayer.Services;

public sealed record MediaIdentityPathMove(
    string MediaId,
    string OldPath,
    string NewPath);

public sealed record MediaIdentityScanResult(
    IReadOnlyList<LibraryRecentBaselineEntry> Entries,
    IReadOnlyList<LibraryRecentBaselineEntry> Additions,
    IReadOnlyList<MediaIdentityPathMove> PathMoves,
    bool BaselineChanged);

/// <summary>
/// Owns file-to-media identity matching during library scans. This service
/// only analyzes filesystem snapshots; MediaRepository remains responsible
/// for all durable identity reads and writes.
/// </summary>
public sealed class MediaIdentityService
{
    public static MediaIdentityService Shared { get; } = new();

    public LibraryRecentBaselineEntry CreateBaselineEntry(string path, CancellationToken cancellation = default)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            BackgroundTaskScheduler.Shared.YieldToPlayback(cancellation);
            var file = new FileInfo(path);
            if (file.Exists)
            {
                return new LibraryRecentBaselineEntry(
                    Path.GetFullPath(path), file.Length,
                    file.CreationTimeUtc.Ticks, 0,
                    Guid.NewGuid().ToString("N"), MediaFileFingerprint.Capture(path, hash: false, cancellation));
            }
        }
        catch (Exception exception) when (exception is ArgumentException or
                                          IOException or UnauthorizedAccessException or
                                          NotSupportedException)
        {
            // Fall back to path-only identity when the filesystem cannot
            // provide a stable physical signature.
        }

        return new LibraryRecentBaselineEntry(path, -1, 0, 0,
            Guid.NewGuid().ToString("N"));
    }

    public MediaIdentityScanResult AnalyzeBaseline(string[] files,
        LibraryRecentBaselineEntry[] previous, bool hasBaseline, CancellationToken cancellation = default)
    {
        var entries = new List<LibraryRecentBaselineEntry>(files.Length);
        if (!hasBaseline)
        {
            foreach (var path in files) entries.Add(CreateBaselineEntry(path, cancellation));
            return new MediaIdentityScanResult(entries, [], [], true);
        }

        var persisted = MediaFileFingerprint.Load();
        previous = previous.Select(entry => entry with
        { Fingerprint = persisted.GetValueOrDefault(entry.MediaId) ?? entry.Fingerprint }).ToArray();

        var previousByPath = previous
            .GroupBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        var unmatchedPaths = new List<LibraryRecentBaselineEntry>();
        var currentPaths = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var absentByPhysical = previous.Where(entry => !currentPaths.Contains(entry.FilePath) &&
                entry.Fingerprint is { PhysicalId.Length: > 0, SampleHash.Length: > 0 })
            .GroupBy(entry => entry.Fingerprint!.PhysicalId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var path in files)
        {
            cancellation.ThrowIfCancellationRequested();
            BackgroundTaskScheduler.Shared.YieldToPlayback(cancellation);
            var current = previousByPath.TryGetValue(path, out var old)
                ? old with { Fingerprint = old.Fingerprint ?? MediaFileFingerprint.Capture(path, hash: false, cancellation) }
                : CreateBaselineEntry(path, cancellation);
            if (old is null) unmatchedPaths.Add(current);
            if (string.IsNullOrWhiteSpace(current.MediaId))
                current = current with { MediaId = Guid.NewGuid().ToString("N") };
            entries.Add(current with { FilePath = path });
        }
        var currentByPhysical = entries.Where(entry => entry.Fingerprint is { PhysicalId.Length: > 0 })
            .GroupBy(entry => entry.Fingerprint!.PhysicalId).ToDictionary(group => group.Key, group => group.Count());
        var pathMoves = new List<MediaIdentityPathMove>();
        for (var index = 0; index < entries.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            BackgroundTaskScheduler.Shared.YieldToPlayback(cancellation);
            var current = entries[index];
            if (previousByPath.ContainsKey(current.FilePath) || current.Fingerprint is not { } fingerprint ||
                !absentByPhysical.TryGetValue(fingerprint.PhysicalId, out var candidates) || candidates.Length != 1 ||
                currentByPhysical.GetValueOrDefault(fingerprint.PhysicalId) != 1) continue;
            var prior = candidates[0];
            var verified = MediaFileFingerprint.Capture(current.FilePath, hash: true, cancellation);
            if (verified is null || !prior.Fingerprint!.CertainMatch(verified)) continue;
            entries[index] = prior with { FilePath = current.FilePath, Fingerprint = verified };
            unmatchedPaths.RemoveAll(entry => entry.FilePath.Equals(current.FilePath, StringComparison.OrdinalIgnoreCase));
            pathMoves.Add(new(prior.PersistentMediaId, prior.FilePath, current.FilePath));
        }

        var netIncrease = Math.Max(0, files.Length - previous.Length);
        var newAdditionPaths = unmatchedPaths
            .OrderByDescending(entry => entry.CreationUtcTicks)
            .ThenBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase)
            .Take(netIncrease)
            .Select(entry => entry.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (newAdditionPaths.Count > 0)
        {
            var addedUtcTicks = DateTime.UtcNow.Ticks;
            for (var index = 0; index < entries.Count; index++)
            {
                if (newAdditionPaths.Contains(entries[index].FilePath))
                    entries[index] = entries[index] with
                    {
                        AddedUtcTicks = addedUtcTicks
                    };
            }
        }

        var additions = entries
            .Where(entry => newAdditionPaths.Contains(entry.FilePath))
            .ToArray();
        var currentPathSet = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baselineChanged = previous.Length != entries.Count ||
                              !previous.Select(entry => entry.FilePath)
                                  .ToHashSet(StringComparer.OrdinalIgnoreCase)
                                  .SetEquals(currentPathSet) ||
                              previous.Any(entry => !entry.HasStableIdentity &&
                                  currentPathSet.Contains(entry.FilePath)) ||
                              entries.Any(entry => previousByPath.TryGetValue(
                                  entry.FilePath, out var old) &&
                                  old.AddedUtcTicks != entry.AddedUtcTicks);

        return new MediaIdentityScanResult(entries, additions, pathMoves,
            baselineChanged);
    }

}
