using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FusePlayer.Services;

/// <summary>Shared by LAN and relay. One budget per paired device, not per account or media ticket.</summary>
internal static class DeviceTransferLimits
{
    internal const int MinimumRate = 4, MaximumRate = 1000;
    internal static bool ValidRate(int rate) => rate is >= MinimumRate and <= MaximumRate;

    // Keep reading the existing host file and its PerGuest property.
    internal sealed record Settings(int Total, [property: JsonPropertyName("PerGuest")] int PerDevice, int Downloads,
        int? Playback = null, int? WhileHostPlays = null)
    {
        internal int PlaybackRate => Playback ?? Total;
        internal int HostPlaybackRate => WhileHostPlays ?? Math.Min(Total, 12);
        internal bool Valid => ValidRate(Total) && ValidRate(PerDevice) && PerDevice <= Total &&
            ValidRate(Downloads) && Downloads <= Total && ValidRate(PlaybackRate) && PlaybackRate <= Total &&
            ValidRate(HostPlaybackRate) && HostPlaybackRate <= Total;
    }

    private sealed class Bucket
    {
        private const double Burst = 1024 * 1024;
        internal double Balance = Burst;
        internal long Updated = Stopwatch.GetTimestamp();
        internal void Refill(long now, int mbps)
        {
            Balance = Math.Min(Burst, Balance + Stopwatch.GetElapsedTime(Updated, now).TotalSeconds * mbps * 125_000);
            Updated = now;
        }
    }

    private sealed class PriorityRead(int bytes, int? deviceRate)
    {
        internal int Bytes { get; } = bytes;
        internal int? DeviceRate { get; } = deviceRate;
        internal Bucket? Device { get; set; }
    }

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim StreamWaiters = new(2);
    private static readonly SemaphoreSlim DownloadWaiters = new(2);
    private static readonly SemaphoreSlim PriorityStreamWaiters = new(2);
    private static readonly Bucket All = new(), Downloads = new(), Playback = new();
    private static readonly Dictionary<string, Bucket> Devices = new(StringComparer.Ordinal);
    private static readonly HashSet<PriorityRead> WaitingOwnerPlayback = [];
    private static readonly Lazy<Settings> Initial = new(Load);
    private static Settings? _settings;
    private static long _lastSample;
    private static bool _hostPlaying;
    private static string SettingsPath => Path.Combine(StorageRootService.AppDataRoot, "guest-transfer-limits.json");
    internal static Settings Current => Volatile.Read(ref _settings) ?? Initial.Value;

    private static Settings Load()
    {
        try
        {
            if (JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) is { Valid: true } saved)
                return saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new(60, 25, 12);
    }

    internal static void Save(Settings settings)
    {
        if (!settings.Valid) throw new ArgumentException(nameof(settings));
        Directory.CreateDirectory(StorageRootService.AppDataRoot);
        var file = SettingsPath;
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings));
            File.Move(temp, file, overwrite: true);
            Volatile.Write(ref _settings, settings);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static bool ShouldSamplePlayback()
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastSample);
        return (last == 0 || now - last >= 1000) && Interlocked.CompareExchange(ref _lastSample, now, last) == last;
    }

    internal static void SetHostPlayback(bool active) => Volatile.Write(ref _hostPlaying, active);

    internal static async Task<bool> WaitAsync(string deviceId, int? deviceRate, int count, bool download, bool ownerPlayback,
        CancellationToken cancellation, bool cast = false)
    {
        var waiters = download ? DownloadWaiters : ownerPlayback ? PriorityStreamWaiters : StreamWaiters;
        // Cast already has its own bounded reader slots; its chunks still use
        // the exact same byte budgets as ordinary media blocks.
        if (!cast && !waiters.Wait(0, cancellation)) return false;
        var preferred = ownerPlayback && !download ? new PriorityRead(count, deviceRate) : null;
        var waitReasons = DeviceTransferHistory.WaitReason.None;
        long firstBudgetWait = 0;
        try
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                lock (Gate)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (!Devices.TryGetValue(deviceId, out var device))
                    {
                        foreach (var entry in Devices.Where(x => Stopwatch.GetElapsedTime(x.Value.Updated, now).TotalMinutes > 10).ToArray())
                            Devices.Remove(entry.Key);
                        if (Devices.Count >= 256) return false;
                        Devices.Add(deviceId, device = new Bucket { Updated = now });
                    }
                    var settings = Current;
                    var hostPlaying = Volatile.Read(ref _hostPlaying);
                    var total = hostPlaying ? settings.HostPlaybackRate : settings.Total;
                    var downloadRate = hostPlaying ? Math.Min(MinimumRate, settings.Downloads) : settings.Downloads;
                    var configuredDeviceRate = deviceRate ?? settings.PerDevice;
                    All.Refill(now, total);
                    device.Refill(now, DeviceRate(settings, total, deviceRate));
                    Downloads.Refill(now, Math.Min(downloadRate, total));
                    Playback.Refill(now, Math.Min(settings.PlaybackRate, total));
                    if (preferred is not null)
                    {
                        preferred.Device = device;
                        WaitingOwnerPlayback.Add(preferred);
                    }
                    var category = download ? Downloads : Playback;
                    var blockedBy = DeviceTransferHistory.WaitReason.None;
                    if (All.Balance < count)
                        blockedBy |= total < settings.Total ? DeviceTransferHistory.WaitReason.HostPlayback :
                            DeviceTransferHistory.WaitReason.Total;
                    if (device.Balance < count)
                        blockedBy |= total < Math.Min(configuredDeviceRate, settings.Total) ? DeviceTransferHistory.WaitReason.HostPlayback :
                            DeviceTransferHistory.WaitReason.Device;
                    if (category.Balance < count)
                    {
                        var configuredCategory = download ? settings.Downloads : settings.PlaybackRate;
                        var actualCategory = Math.Min(download ? downloadRate : settings.PlaybackRate, total);
                        blockedBy |= actualCategory < configuredCategory ? DeviceTransferHistory.WaitReason.HostPlayback :
                            download ? DeviceTransferHistory.WaitReason.Download : DeviceTransferHistory.WaitReason.Playback;
                    }
                    if (blockedBy == DeviceTransferHistory.WaitReason.None && preferred is null &&
                        OwnerPlaybackNeedsSharedBudget(now, settings, total, download, count))
                        blockedBy = DeviceTransferHistory.WaitReason.OwnerPriority;
                    if (blockedBy == DeviceTransferHistory.WaitReason.None)
                    {
                        All.Balance -= count;
                        device.Balance -= count;
                        category.Balance -= count;
                        return true;
                    }
                    if (waitReasons == DeviceTransferHistory.WaitReason.None) firstBudgetWait = now;
                    waitReasons |= blockedBy;
                }
                if (Stopwatch.GetElapsedTime(started).TotalSeconds >= 5) return false;
                await Task.Delay(50, cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            var elapsed = waitReasons != DeviceTransferHistory.WaitReason.None
                ? Stopwatch.GetElapsedTime(firstBudgetWait) : TimeSpan.Zero;
            if (preferred is not null)
                lock (Gate) WaitingOwnerPlayback.Remove(preferred);
            if (!cast) waiters.Release();
            if (waitReasons != DeviceTransferHistory.WaitReason.None)
                DeviceTransferHistory.RecordLimitWait(cast ? DeviceTransferHistory.Operation.Cast :
                    download ? DeviceTransferHistory.Operation.Download : DeviceTransferHistory.Operation.Playback,
                    elapsed, waitReasons);
        }
    }

    private static int DeviceRate(Settings settings, int total, int? configured) =>
        Math.Min(configured ?? settings.PerDevice, total);

    // Reserve shared credits only while an owner's read is ready under its
    // own device cap. Guests can still use leftover capacity, including when
    // the owner's independent stream cap is temporarily the bottleneck.
    private static bool OwnerPlaybackNeedsSharedBudget(long now, Settings settings, int total, bool download, int bytes)
    {
        foreach (var pending in WaitingOwnerPlayback)
        {
            if (pending.Device is not { } device) continue;
            device.Refill(now, DeviceRate(settings, total, pending.DeviceRate));
            if (device.Balance >= pending.Bytes && (download ? Playback.Balance >= pending.Bytes : true) &&
                (All.Balance - bytes < pending.Bytes || (!download && Playback.Balance - bytes < pending.Bytes)))
                return true;
        }
        return false;
    }
}
