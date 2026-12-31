using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Owns watched/progress decisions over the repository's live session state.
/// Publishes changes after updating the shared state; consumers decide their
/// own presentation cadence without changing playback/persistence cadence.
/// </summary>
internal sealed class WatchStateService(MediaRepository repository)
{
    private readonly HashSet<string> _watched =
        new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> WatchedMedia => _watched;

    public event EventHandler<WatchStateChange>? Changed;

    // Explicit edits/undo can affect several episodes in one transaction.
    public void NotifyChanged(IEnumerable<string> paths)
    {
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            repository.LiveProgress.TryGetValue(path, out var state);
            Changed?.Invoke(this, new WatchStateChange(path, 0, 0, false,
                state?.PositionMilliseconds ?? 0,
                state?.DurationMilliseconds ?? 0,
                _watched.Contains(path) || state?.IsWatched == true, true));
        }
    }

    public static bool ReachedStarted(long positionMilliseconds,
        long durationMilliseconds, string mode, double value) =>
        ReachedElapsedThreshold(positionMilliseconds, durationMilliseconds,
            mode, value);

    public static bool ReachedNextEpisode(long positionMilliseconds,
        long durationMilliseconds, string mode, double value) =>
        ReachedElapsedThreshold(positionMilliseconds, durationMilliseconds,
            mode, value);

    private static bool ReachedElapsedThreshold(long positionMilliseconds,
        long durationMilliseconds, string mode, double value)
    {
        if (positionMilliseconds <= 0 || durationMilliseconds <= 0)
            return false;
        var position = Math.Clamp(positionMilliseconds, 0, durationMilliseconds);
        return string.Equals(mode, "percentage", StringComparison.OrdinalIgnoreCase)
            ? position / (double)durationMilliseconds * 100d >= value
            : position >= value * 60_000d;
    }

    public static bool ReachedWatched(long positionMilliseconds,
        long durationMilliseconds, string mode, double value)
    {
        if (positionMilliseconds <= 0 || durationMilliseconds <= 0)
            return false;
        var position = Math.Clamp(positionMilliseconds, 0, durationMilliseconds);
        return string.Equals(mode, "percentage", StringComparison.OrdinalIgnoreCase)
            ? 100d - position / (double)durationMilliseconds * 100d <= value
            : durationMilliseconds - position <= value * 60_000d;
    }

    public void ApplyWatchedThreshold(string mode, double value)
    {
        foreach (var pair in repository.LiveProgress)
        {
            if (pair.Value.IsWatched || !ReachedWatched(
                    pair.Value.PositionMilliseconds,
                    pair.Value.DurationMilliseconds, mode, value))
                continue;
            pair.Value.IsWatched = true;
            pair.Value.UpdatedUtc = DateTime.UtcNow;
            _watched.Add(pair.Key);
            NotifyChanged([pair.Key]);
        }
    }

    public (bool HasProgress, bool IsWatched, double Percent,
        long RemainingMilliseconds, long DurationMilliseconds) GetProgressState(
        string path, long? currentPosition, long? currentDuration,
        long? metadataDuration)
    {
        repository.LiveProgress.TryGetValue(path, out var stored);
        var position = stored?.PositionMilliseconds ?? 0;
        var duration = stored?.DurationMilliseconds ?? 0;
        if (currentPosition.HasValue && currentDuration > 0)
        {
            position = Math.Max(0, currentPosition.Value);
            duration = Math.Max(0, currentDuration.Value);
        }
        if (duration <= 0 && metadataDuration > 0)
            duration = metadataDuration.Value;

        var hasProgress = position > 0 && duration > 0;
        var percent = duration > 0
            ? Math.Clamp(position / (double)duration * 100d, 0d, 100d)
            : 0d;
        // Do not recompute watched on read. Explicit Unwatched must remain
        // visible until a new progress checkpoint is recorded.
        var watched = _watched.Contains(path) || stored?.IsWatched == true;
        var remaining = duration > 0 ? Math.Max(0, duration - position) : 0;
        return (hasProgress, watched, percent, remaining, duration);
    }

    public bool RecordProgress(string? location, long positionMilliseconds,
        long durationMilliseconds, string watchedMode, double watchedValue,
        bool forceWatched = false)
    {
        if (string.IsNullOrWhiteSpace(location) || durationMilliseconds <= 0)
            return false;

        var path = location.Trim();
        var position = Math.Clamp(positionMilliseconds, 0, durationMilliseconds);
        repository.LiveProgress.TryGetValue(path, out var existing);
        var wasWatched = _watched.Contains(path) || existing?.IsWatched == true;
        var watched = forceWatched || wasWatched || ReachedWatched(position,
            durationMilliseconds, watchedMode, watchedValue);
        repository.LiveProgress[path] = new MediaWatchProgressData
        {
            PositionMilliseconds = position,
            DurationMilliseconds = durationMilliseconds,
            IsWatched = watched,
            UpdatedUtc = DateTime.UtcNow
        };
        if (watched)
            _watched.Add(path);
        else
            _watched.Remove(path);
        if (existing?.PositionMilliseconds != position ||
            existing?.DurationMilliseconds != durationMilliseconds ||
            wasWatched != watched)
            Changed?.Invoke(this, new WatchStateChange(path,
                existing?.PositionMilliseconds ?? 0,
                existing?.DurationMilliseconds ?? 0, wasWatched,
                position, durationMilliseconds, watched, false));
        return watched && !wasWatched;
    }
}

internal sealed record WatchStateChange(string Path,
    long PreviousPosition, long PreviousDuration, bool PreviouslyWatched,
    long Position, long Duration, bool IsWatched, bool ExplicitEdit);
