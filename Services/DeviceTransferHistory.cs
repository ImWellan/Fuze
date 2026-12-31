using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Media payload written by this PC, not an estimate from encoding settings or a client receipt.</summary>
internal static class DeviceTransferHistory
{
    internal enum Operation { Playback, Download, Cast }

    [Flags]
    internal enum WaitReason
    {
        None = 0, Total = 1, Device = 2, Playback = 4, Download = 8, HostPlayback = 16, OwnerPriority = 32
    }

    internal readonly record struct WaitMetrics(long Blocks, long TotalMs, long MaxMs,
        long TotalLimit, long DeviceLimit, long PlaybackLimit, long DownloadLimit, long HostLimit, long OwnerPriority)
    {
        internal static WaitMetrics FromWait(long ms, WaitReason reasons)
        {
            int Count(WaitReason reason) => (reasons & reason) != 0 ? 1 : 0;
            return new(1, ms, ms, Count(WaitReason.Total), Count(WaitReason.Device), Count(WaitReason.Playback),
                Count(WaitReason.Download), Count(WaitReason.HostPlayback), Count(WaitReason.OwnerPriority));
        }

        internal WaitMetrics Add(WaitMetrics other) => new(Blocks + other.Blocks,
            TotalMs + other.TotalMs, Math.Max(MaxMs, other.MaxMs), TotalLimit + other.TotalLimit,
            DeviceLimit + other.DeviceLimit, PlaybackLimit + other.PlaybackLimit, DownloadLimit + other.DownloadLimit,
            HostLimit + other.HostLimit, OwnerPriority + other.OwnerPriority);
    }

    private static WaitMetrics? Combine(WaitMetrics? first, WaitMetrics? second) =>
        first is { } a && second is { } b ? a.Add(b) : first ?? second;

    private const int WindowSeconds = 5, WindowsPerDay = 24 * 60 * 60 / WindowSeconds, RetentionDays = 30;
    private static readonly object Gate = new(), DiskGate = new();
    private static readonly Dictionary<(long Period, Operation Kind), Totals> Days = [];
    private static readonly Dictionary<(long Period, Operation Kind), Volume> Windows = [];
    private static readonly Operation[] Operations = Enum.GetValues<Operation>();
    private static readonly Lazy<Timer> SaveTimer = new(() => new Timer(_ => Persist(), null, 10_000, 10_000));
    private static long _revision, _savedRevision;
    private static bool _loaded, _storageError;
    private static string FilePath => Path.Combine(StorageRootService.AppDataRoot, "device-transfer-history.json");

    private readonly record struct Volume(long Bytes, long Waits, WaitMetrics? Details = null)
    {
        internal Volume Add(Volume other) =>
            new(Bytes + other.Bytes, Waits + other.Waits, Combine(Details, other.Details));
    }

    private readonly record struct Totals(long Bytes, long ActiveWindows, long PeakBytes, long Waits, WaitMetrics? Details = null)
    {
        internal Totals Add(Volume volume) => new(Bytes + volume.Bytes,
            ActiveWindows + (volume.Bytes > 0 ? 1 : 0), Math.Max(PeakBytes, volume.Bytes), Waits + volume.Waits,
            Combine(Details, volume.Details));

        internal Totals Merge(Totals other) => new(Bytes + other.Bytes, ActiveWindows + other.ActiveWindows,
            Math.Max(PeakBytes, other.PeakBytes), Waits + other.Waits, Combine(Details, other.Details));
    }

    private sealed record DayRow(long Period, Operation Kind, Totals Totals);
    private sealed record WindowRow(long Period, Operation Kind, Volume Volume);
    private sealed record Archive(DayRow[] Days, WindowRow[] Windows);
    internal sealed record Reading(Operation Kind, long Bytes, long Waits, double? CurrentMbps,
        double? AverageMbps, double? PeakMbps, WaitMetrics? WaitDetails, WaitMetrics? RecentWaitDetails);
    internal sealed record Snapshot(Reading[] Readings, bool StorageError);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / WindowSeconds;

    internal static void RecordSent(Operation operation, int bytes)
    {
        if (bytes > 0) Record(operation, new(bytes, 0));
    }

    internal static void RecordLimitWait(Operation operation, TimeSpan elapsed, WaitReason reasons) =>
        Record(operation, new(0, 1, WaitMetrics.FromWait((long)Math.Ceiling(elapsed.TotalMilliseconds), reasons)));

    private static void Record(Operation operation, Volume delta)
    {
        _ = SaveTimer.Value;
        lock (Gate)
        {
            var key = (Now(), operation);
            Windows[key] = Windows.GetValueOrDefault(key).Add(delta);
            _revision++;
        }
    }

    internal static Task<Snapshot> ReadAsync() => Task.Run(() =>
    {
        _ = SaveTimer.Value;
        lock (DiskGate) LoadIfNeeded();
        lock (Gate)
        {
            var now = Now();
            Compact(now);
            var readings = new Reading[Operations.Length];
            for (var i = 0; i < Operations.Length; i++)
            {
                var kind = Operations[i];
                var total = new Totals();
                foreach (var day in Days)
                    if (day.Key.Kind == kind) total = total.Merge(day.Value);
                foreach (var window in Windows)
                    if (window.Key.Kind == kind) total = total.Add(window.Value);
                // Two complete windows; an in-progress window cannot inflate this rate.
                var recent = Windows.GetValueOrDefault((now - 1, kind)).Add(Windows.GetValueOrDefault((now - 2, kind)));
                readings[i] = new(kind, total.Bytes, total.Waits,
                    total.Bytes == 0 ? null : ToMbps(recent.Bytes, 2),
                    total.ActiveWindows == 0 ? null : ToMbps(total.Bytes, total.ActiveWindows),
                    total.ActiveWindows == 0 ? null : ToMbps(total.PeakBytes, 1),
                    total.Details, recent.Details);
            }
            return new Snapshot(readings, _storageError);
        }
    });

    private static double ToMbps(long bytes, long windows) => bytes * 8d / (windows * WindowSeconds * 1_000_000d);

    // Keep recent windows so a normal restart in the same window does not count its duration twice.
    private static void Compact(long now)
    {
        var earliestDay = now / WindowsPerDay - RetentionDays + 1;
        foreach (var key in Windows.Keys.Where(key => key.Period < now - 2 || key.Period > now).ToArray())
        {
            var period = key.Period / WindowsPerDay;
            if (period >= earliestDay && period <= now / WindowsPerDay)
            {
                var day = (period, key.Kind);
                Days[day] = Days.GetValueOrDefault(day).Add(Windows[key]);
            }
            Windows.Remove(key);
        }
        foreach (var key in Days.Keys.Where(key => key.Period < earliestDay || key.Period > now / WindowsPerDay).ToArray())
        {
            Days.Remove(key);
            _revision++;
        }
    }

    private static bool LoadIfNeeded()
    {
        if (_loaded) return true;
        Archive? archive = null;
        try
        {
            using var input = File.OpenRead(FilePath);
            if (input.Length > 128 * 1024) throw new JsonException();
            archive = JsonSerializer.Deserialize<Archive>(input);
            if (archive?.Days is null || archive.Windows is null) throw new JsonException();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            lock (Gate) { _storageError = true; Compact(Now()); }
            return false;
        }
        lock (Gate)
        {
            if (archive is not null)
            {
                foreach (var row in archive.Days)
                    if (row is not null && Enum.IsDefined(row.Kind))
                    {
                        var key = (row.Period, row.Kind);
                        Days[key] = Days.GetValueOrDefault(key).Merge(row.Totals);
                    }
                foreach (var row in archive.Windows)
                    if (row is not null && Enum.IsDefined(row.Kind))
                    {
                        var key = (row.Period, row.Kind);
                        Windows[key] = Windows.GetValueOrDefault(key).Add(row.Volume);
                    }
            }
            Compact(Now());
            _storageError = false;
            _loaded = true;
        }
        return true;
    }

    private static void Persist()
    {
        if (!Monitor.TryEnter(DiskGate)) return;
        string? temporary = null;
        try
        {
            if (!LoadIfNeeded()) return;
            long revision;
            Archive snapshot;
            lock (Gate)
            {
                Compact(Now());
                revision = _revision;
                if (revision == _savedRevision) return;
                snapshot = new(Days.Select(row => new DayRow(row.Key.Period, row.Key.Kind, row.Value)).ToArray(),
                    Windows.Select(row => new WindowRow(row.Key.Period, row.Key.Kind, row.Value)).ToArray());
            }
            var file = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, snapshot);
            File.Move(temporary, file, overwrite: true);
            lock (Gate) { _savedRevision = revision; _storageError = false; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { lock (Gate) _storageError = true; }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Monitor.Exit(DiskGate);
        }
    }

    internal static void FlushOnExit()
    {
        if (!SaveTimer.IsValueCreated) return;
        SaveTimer.Value.Dispose();
        Task.Run(Persist).Wait(TimeSpan.FromMilliseconds(350));
    }
}
