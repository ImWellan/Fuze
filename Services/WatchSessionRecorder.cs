using System.Diagnostics;
using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Hot path only measures cached MPV positions. No SQL, disk, UI or
/// metadata access occurs in engine callbacks. Immutable IDs make retries and
/// crash recovery idempotent. Intervals close every 30 measured seconds; their
/// durable checkpoint follows through the scheduler.</summary>
internal sealed class WatchSessionRecorder : IDisposable
{
    internal const int ContinuousGapSeconds = 120;
    internal const int SignificantViewingMilliseconds = 60_000;
    private readonly MediaRepository _repository;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly List<WatchInterval> _pending = [];
    private readonly System.Threading.Timer _timer;
    private string _location = "", _mediaId = "", _session = "", _group = "";
    private string _day = "";
    private bool _playing, _closed, _anchor, _seeking, _maximumDirty;
    private bool _recoveryPending = true;
    private long _lastStamp, _lastPosition, _from, _to, _duration, _startTicks, _endTicks, _maximumPosition;
    private double _played;
    private float _rate = 1;
    private DateTime _lastActivityUtc;
    private static string SpoolRoot => Path.Combine(StorageRootService.MetadataRoot, "WatchHistoryPending");

    public WatchSessionRecorder(MediaRepository repository)
    {
        _repository = repository;
        _timer = new System.Threading.Timer(_ => _ = FlushSafelyAsync(), null, 5000, 5000);
        _ = FlushSafelyAsync(); // replay validated, idempotent pending batches
    }

    public void Begin(string? location, bool playing)
    {
        lock (_gate)
        {
            if (_closed) return;
            CloseInterval();
            _location = location ?? "";
            _mediaId = "";
            _session = Guid.NewGuid().ToString("N");
            if (_group.Length == 0 || (DateTime.UtcNow - _lastActivityUtc).TotalSeconds > ContinuousGapSeconds)
                _group = Guid.NewGuid().ToString("N");
            _playing = playing;
            _anchor = false; _seeking = false;
            _lastPosition = _from = _to = _duration = _maximumPosition = 0;
            _maximumDirty = false;
        }
        // Bind the stable identity off the engine thread, before first checkpoint.
        var session = _session;
        var path = location;
        _ = BindIdentityAsync(session, path);
    }

    private async Task BindIdentityAsync(string session, string? path)
    {
        try
        {
            var id = await BackgroundTaskScheduler.Shared.Schedule("Identité de session de lecture",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                _ => string.IsNullOrWhiteSpace(path) ? "" : _repository.FindMediaId(path) ?? "");
            lock (_gate) if (_session == session) _mediaId = id;
        }
        catch (Exception error) { UiPerformanceTrace.Event("WATCH_SESSION_ID_UNAVAILABLE", error.GetType().Name); }
    }

    public void SetPlaying(bool playing)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (!playing) CloseInterval();
            if (playing && !_playing &&
                (DateTime.UtcNow - _lastActivityUtc).TotalSeconds > ContinuousGapSeconds)
                _group = Guid.NewGuid().ToString("N");
            _playing = playing;
            _anchor = false;
        }
    }

    public void Discontinuity()
    {
        lock (_gate) { CloseInterval(); _anchor = false; _seeking = true; }
    }

    public void ResumeAfterDiscontinuity()
    {
        lock (_gate) { _anchor = false; _seeking = false; }
    }

    public void EndOfFile()
    {
        lock (_gate)
        {
            if (_closed || FuzeBackupService.RestorationInProgress ||
                FuzeBackupService.RestorationAppliedThisProcess) return;
            CloseInterval();
            _playing = false; _anchor = false;
        }
    }

    public void Sample(long position, long duration, float rate)
    {
        var stamp = Stopwatch.GetTimestamp();
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            if (_closed || !_playing || _location.Length == 0 || !float.IsFinite(rate) || rate <= 0 ||
                FuzeBackupService.RestorationInProgress ||
                FuzeBackupService.RestorationAppliedThisProcess) { _anchor = false; return; }
            _duration = Math.Max(0, duration);
            position = _duration > 0 ? Math.Clamp(position, 0, _duration) : Math.Max(0, position);
            if (position > _maximumPosition) { _maximumPosition = position; _maximumDirty = true; }
            if (_seeking) { _lastPosition = position; _anchor = false; return; }
            var day = now.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (!_anchor || _day != day || rate != _rate)
            {
                CloseInterval();
                Anchor(position, duration, rate, stamp, now, day);
                return;
            }
            var wall = Stopwatch.GetElapsedTime(_lastStamp, stamp).TotalMilliseconds;
            var movement = position - _lastPosition;
            // No movement means no credited viewing (paused/starved/stalled).
            // Keep a short anchor until a real position update arrives.
            if (movement == 0 && wall < 2000) return;
            var expected = wall * Math.Max(.01f, rate);
            if (movement <= 0 || wall > 2000 || movement > expected + Math.Max(350, expected * .40))
            {
                CloseInterval(); // seek, long event gap, or stalled decoder
                Anchor(position, duration, rate, stamp, now, day);
                return;
            }
            if (_played == 0) { _from = _lastPosition; _startTicks = now.AddMilliseconds(-wall).Ticks; }
            _played += Math.Min(wall, movement / Math.Max(.01f, rate));
            _to = position;
            _duration = Math.Max(0, duration);
            _endTicks = now.Ticks;
            _lastActivityUtc = now;
            _lastStamp = stamp;
            _lastPosition = position;
            if (_played >= 30_000) CloseInterval();
        }
    }

    private void Anchor(long position, long duration, float rate, long stamp, DateTime now, string day)
    {
        _anchor = true; _day = day; _rate = rate; _lastStamp = stamp;
        _lastPosition = position; _duration = Math.Max(0, duration);
    }

    private void CloseInterval()
    {
        if (_played >= 1 && _to > _from)
            _pending.Add(new WatchInterval(Guid.NewGuid().ToString("N"), _session, _group,
                _mediaId, _location, _startTicks, _endTicks, _day, (long)_played,
                _from, _to, _duration, WatchCompletionPolicy.Reached(_maximumPosition, _duration), _maximumPosition));
        else if (_maximumDirty && _session.Length > 0 && _location.Length > 0 && _duration > 0)
        {
            // A seek may establish a reached position, but never watch time.
            var now = DateTime.UtcNow;
            _pending.Add(new WatchInterval(Guid.NewGuid().ToString("N"), _session, _group,
                _mediaId, _location, now.Ticks, now.Ticks,
                now.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                0, _lastPosition, _lastPosition, _duration,
                WatchCompletionPolicy.Reached(_maximumPosition, _duration), _maximumPosition));
        }
        _played = 0; _maximumDirty = false;
    }

    private async Task FlushSafelyAsync()
    {
        if (!await _flushGate.WaitAsync(0)) return;
        try
        {
            WatchInterval[] batch;
            lock (_gate)
            {
                CloseInterval(); // bounded, immutable checkpoint every five seconds
                batch = _pending.ToArray();
                if (batch.Length == 0 && !_recoveryPending) return;
            }
            await BackgroundTaskScheduler.Shared.Schedule("Persistance du checkpoint de lecture",
                BackgroundWorkPriority.Visible, BackgroundResource.Disk, token =>
                {
                    token.ThrowIfCancellationRequested();
                    if (batch.Length == 0) return;
                    Directory.CreateDirectory(SpoolRoot);
                    var path = Path.Combine(SpoolRoot, batch.Min(item => item.StartedTicks).ToString("D19") +
                        "." + batch[0].Id + ".json");
                    File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(batch));
                    File.Move(path + ".tmp", path, overwrite: true);
                    // Memory may be released once the complete durable spool
                    // exists, even if SQL is temporarily unavailable.
                    lock (_gate)
                    {
                        _recoveryPending = true;
                        var ids = batch.Select(item => item.Id).ToHashSet();
                        _pending.RemoveAll(item => ids.Contains(item.Id));
                    }
                }).ConfigureAwait(false);
            var committed = await BackgroundTaskScheduler.Shared.Schedule("Checkpoint historique de lecture",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql, token =>
                {
                    if (FuzeBackupService.RestorationInProgress) return false;
                    if (!Directory.Exists(SpoolRoot)) { lock (_gate) _recoveryPending = false; return true; }
                    foreach (var path in Directory.EnumerateFiles(SpoolRoot, "*.json").Order(StringComparer.Ordinal).Take(64))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var saved = JsonSerializer.Deserialize<WatchInterval[]>(File.ReadAllText(path)) ?? [];
                            if (saved.Any(item => item is null)) throw new InvalidDataException("Checkpoint incomplet.");
                            _repository.RecordWatchIntervals(saved, token);
                        }
                        catch (Exception error) when (error is JsonException or InvalidDataException)
                        {
                            File.Move(path, path + ".invalid." + Guid.NewGuid().ToString("N"));
                            UiPerformanceTrace.Event("WATCH_SESSION_CHECKPOINT_ISOLATED", error.GetType().Name);
                            continue; // preserve diagnostic evidence; other batches continue
                        }
                        File.Delete(path); // only after validated transaction commit
                    }
                    var remainingSpools = Directory.EnumerateFiles(SpoolRoot, "*.json").Any();
                    lock (_gate) _recoveryPending = remainingSpools;
                    return true;
                }).ConfigureAwait(false);
            if (!committed) return;
        }
        catch (Exception error) { UiPerformanceTrace.Event("WATCH_SESSION_RECORD_FAILED", error.GetType().Name); }
        finally { _flushGate.Release(); }
    }

    public async Task FinishAsync()
    {
        _timer.Dispose();
        lock (_gate) { CloseInterval(); _playing = false; _closed = true; }
        // Wait asynchronously for an existing atomic checkpoint, then drain.
        await _flushGate.WaitAsync().ConfigureAwait(false);
        _flushGate.Release();
        await FlushSafelyAsync().ConfigureAwait(false);
    }

    public void Dispose() => _timer.Dispose();
}
