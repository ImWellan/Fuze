using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;

namespace FusePlayer.Services;

/// <summary>
/// Journal temporaire de navigation. Le thread UI n'effectue aucune écriture disque.
/// FUZE_UI_PERF_TRACE=0 permet de désactiver le diagnostic après les essais.
/// </summary>
internal static class UiPerformanceTrace
{
    internal static class Thresholds
    {
        internal const double NavigationMs = 500;
        internal const double MenuMs = 120;
        internal const double SqlMs = 100;
        internal const double ImageMs = 100;
        internal const double UiBlockMs = 50;
        internal const double FrameMs = 33;
    }
    private static readonly bool Enabled =
        !string.Equals(Environment.GetEnvironmentVariable("FUZE_UI_PERF_TRACE"),
            "0", StringComparison.Ordinal);
    private static readonly ConcurrentQueue<string> Pending = new();
    private static readonly DateTimeOffset SessionStarted = DateTimeOffset.Now;
    private static readonly string SessionId =
        FormattableString.Invariant($"{SessionStarted:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
    private static readonly string LogPath = ResolveLogPath();

    private static string ResolveLogPath()
    {
        try { return Path.Combine(StorageRootService.LogsRoot, $"Fuse_Performance_{SessionId}.log"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TypeInitializationException)
        {
            // Logging must survive an unavailable/corrupt storage bootstrap.
            // Never poison this static type and break the recovery UI as well.
            Pending.Enqueue($"# Data-root log fallback: {error}");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Fuze", "StartupDiagnostics", $"Fuse_Performance_{SessionId}.log");
        }
    }
    private static readonly Timer? FlushTimer;
    private static int _flushing;
    private static int _flushFailed;
    private static int _queued;
    private static int _dropped;
    private static long _nextInteractionId;
    private static long _lastInputStamp;
    private static long _lastInputId;
    private static long _cardsCreated;
    private static long _cardsUnloaded;
    private static long _cardsRecycled;
    private static long _metadataRequests;
    private static long _imageDecodeAttempts;
    private static long _imageCacheHits;
    private static long _layoutPasses;
    private static readonly ConcurrentQueue<string> PlaybackEvents = new();
    private static int _playbackEventsCount;
    private static string _currentUiOperation = "idle";
    private static string _lastInputDescription = "none";
    internal static string CurrentUiOperation => Volatile.Read(ref _currentUiOperation);
    internal static string LastInputDescription => Volatile.Read(ref _lastInputDescription);
    internal static string[] RecentPlaybackEvents() => PlaybackEvents.ToArray();

    internal static IDisposable EnterUiOperation(string name)
    {
        var previous = Interlocked.Exchange(ref _currentUiOperation, name);
        return new UiOperation(previous, name);
    }
    private sealed class UiOperation(string previous, string name) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        public void Dispose()
        {
            Volatile.Write(ref _currentUiOperation, previous);
            EndIfSlow("PLAYBACK_NAMED_UI_OPERATION", _started, 100, name);
        }
    }

    static UiPerformanceTrace()
    {
        if (!Enabled)
            return;
        Pending.Enqueue($"# Fuse Performance Session {SessionId} UTC={DateTime.UtcNow:O} pid={Environment.ProcessId}");
        _queued = 1;
        FlushTimer = new Timer(_ => Flush(), null, 1000, 1000);
        ThreadPool.QueueUserWorkItem(_ => RetainRecentLogs());
    }

    internal static bool IsEnabled => Enabled;
    internal static bool IsWriteUnavailable => Volatile.Read(ref _flushFailed) != 0;
    internal static string FilePath => LogPath;
    internal static DateTime SessionStartedUtc => SessionStarted.UtcDateTime;
    internal static (long Cards, long Unloaded, long Recycled,
        long Metadata, long Images, long ImageHits, long Layouts) Counters =>
        (Volatile.Read(ref _cardsCreated), Volatile.Read(ref _cardsUnloaded),
         Volatile.Read(ref _cardsRecycled), Volatile.Read(ref _metadataRequests),
         Volatile.Read(ref _imageDecodeAttempts), Volatile.Read(ref _imageCacheHits),
         Volatile.Read(ref _layoutPasses));

    internal static void CardCreated() { if (Enabled) Interlocked.Increment(ref _cardsCreated); }
    internal static void CardUnloaded() { if (Enabled) Interlocked.Increment(ref _cardsUnloaded); }
    internal static void CardRecycled() { if (Enabled) Interlocked.Increment(ref _cardsRecycled); }
    internal static void MetadataRequested() { if (Enabled) Interlocked.Increment(ref _metadataRequests); }
    internal static void ImageDecodeAttempted() { if (Enabled) Interlocked.Increment(ref _imageDecodeAttempts); }
    internal static void ImageCacheHit() { if (Enabled) Interlocked.Increment(ref _imageCacheHits); }
    internal static void LayoutPass() { if (Enabled) Interlocked.Increment(ref _layoutPasses); }

    internal static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void End(string operation, long started, string? detail = null)
    {
        if (!Enabled || started == 0)
            return;

        var elapsed = Elapsed(started);
        Event(operation, $"duration_ms={elapsed:F1}" +
            (string.IsNullOrWhiteSpace(detail) ? "" : $" {Clean(detail)}"));
        if (operation.StartsWith("sql.", StringComparison.OrdinalIgnoreCase) &&
            elapsed >= Thresholds.SqlMs)
            Event("SQL_SLOW_QUERY", $"operation={operation} duration_ms={elapsed:F1}");
    }

    internal static void EndIfSlow(string operation, long started,
        double thresholdMilliseconds, string? detail = null)
    {
        if (!Enabled || started == 0)
            return;
        var elapsed = Elapsed(started);
        if (elapsed >= thresholdMilliseconds)
        {
            Event(operation, $"duration_ms={elapsed:F1}" +
                (string.IsNullOrWhiteSpace(detail) ? "" : $" {Clean(detail)}"));
            if (operation.StartsWith("sql.", StringComparison.OrdinalIgnoreCase) &&
                elapsed >= Thresholds.SqlMs)
                Event("SQL_SLOW_QUERY", $"operation={operation} duration_ms={elapsed:F1}");
        }
    }

    internal static void Event(string operation, string? detail = null)
    {
        if (operation.StartsWith("PLAYBACK_", StringComparison.Ordinal) ||
            operation.StartsWith("MPV_", StringComparison.Ordinal) ||
            operation is "PLAYER_OPEN" or "HOME_WATCH_STATE_APPLIED" or "VIDEO_NATIVE_SURFACE_CREATED" or "VIDEO_NATIVE_SURFACE_DESTROYED")
        {
            PlaybackEvents.Enqueue($"{DateTime.UtcNow:O} {operation} {Clean(detail ?? string.Empty)}");
            if (Interlocked.Increment(ref _playbackEventsCount) > 64 && PlaybackEvents.TryDequeue(out _))
                Interlocked.Decrement(ref _playbackEventsCount);
        }
        if (!Enabled)
            return;
        if (Interlocked.Increment(ref _queued) > 20000)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _dropped);
            return;
        }
        var timestamp = DateTimeOffset.Now;
        Pending.Enqueue(FormattableString.Invariant($"[{timestamp:HH:mm:ss.fff}] session={SessionId} thread={Environment.CurrentManagedThreadId} {operation} trace_utc={timestamp.ToUniversalTime():O}") +
            (string.IsNullOrWhiteSpace(detail) ? "" : $" {Clean(detail)}"));
    }

    internal static long RecordInput(string kind, string screen)
    {
        Volatile.Write(ref _lastInputDescription, $"{DateTime.UtcNow:O} {kind} {screen}");
        if (!Enabled)
            return 0;
        var id = Interlocked.Increment(ref _nextInteractionId);
        Volatile.Write(ref _lastInputStamp, Stopwatch.GetTimestamp());
        Volatile.Write(ref _lastInputId, id);
        Event("INPUT", $"id={id} kind={kind} screen={Clean(screen)}");
        return id;
    }

    internal static NavigationInteraction? BeginInteraction(string action,
        string screen, string? detail = null)
    {
        if (!Enabled)
            return null;
        var now = Stopwatch.GetTimestamp();
        var lastInput = Volatile.Read(ref _lastInputStamp);
        var inputId = lastInput != 0 && Stopwatch.GetElapsedTime(lastInput, now) <
            TimeSpan.FromSeconds(2) ? Volatile.Read(ref _lastInputId) : 0;
        var interaction = new NavigationInteraction(
            Interlocked.Increment(ref _nextInteractionId), now, action, screen);
        Event("NAV_START", $"id={interaction.Id} input_id={inputId} " +
            $"input_to_handler_ms={(inputId == 0 ? -1 : Elapsed(lastInput)):F1} " +
            $"screen={Clean(screen)} action={Clean(action)} " +
            (string.IsNullOrWhiteSpace(detail) ? "" : Clean(detail)));
        return interaction;
    }

    internal static void Reaction(NavigationInteraction? interaction)
    {
        if (interaction is not null)
            Event("FIRST_REACTION", $"id={interaction.Id} elapsed_ms={Elapsed(interaction.Started):F1}");
    }

    internal static void RenderAndInteractive(NavigationInteraction? interaction,
        Dispatcher dispatcher)
    {
        if (interaction is null)
            return;
        dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            interaction.FirstRenderMs = Elapsed(interaction.Started);
            Event("FIRST_RENDER", $"id={interaction.Id} elapsed_ms={interaction.FirstRenderMs:F1} action={Clean(interaction.Action)}");
            dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                new Action(() =>
                {
                    var interactiveMs = Elapsed(interaction.Started);
                    Event("FULLY_INTERACTIVE", $"id={interaction.Id} elapsed_ms={interactiveMs:F1} action={Clean(interaction.Action)}");
                    Event("NAVIGATION_PERF", $"id={interaction.Id} action={Clean(interaction.Action)} screen={Clean(interaction.Screen)} " +
                        $"first_render_ms={interaction.FirstRenderMs:F1} interactive_ms={interactiveMs:F1} duration_ms={interactiveMs:F1}");
                    Event("INTERACTIVE", $"id={interaction.Id} elapsed_ms={interactiveMs:F1} " +
                        $"gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)}");
                }));
        }));
    }

    internal static double Elapsed(long started) =>
        Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal static void FlushNow()
    {
        if (!Enabled)
            return;
        for (var attempt = 0; attempt < 20 && !Pending.IsEmpty; attempt++)
        {
            Flush();
            if (Volatile.Read(ref _flushing) != 0)
                Thread.Sleep(5);
        }
    }

    private static string Clean(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');

    private static void Flush()
    {
        if (Interlocked.CompareExchange(ref _flushing, 1, 0) != 0)
            return;
        try
        {
            var lines = new List<string>(1024);
            while (lines.Count < 4096 && Pending.TryDequeue(out var line))
            {
                lines.Add(line);
                Interlocked.Decrement(ref _queued);
            }
            var dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
                lines.Add($"[{DateTime.Now:HH:mm:ss.fff}] LOG_DROPPED count={dropped}");
            if (lines.Count == 0)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            using (var writer = new StreamWriter(LogPath, append: true, Encoding.UTF8))
                foreach (var line in lines)
                    writer.WriteLine(line);
            Volatile.Write(ref _flushFailed, 0);
        }
        catch (IOException) { Volatile.Write(ref _flushFailed, 1); }
        catch (UnauthorizedAccessException) { Volatile.Write(ref _flushFailed, 1); }
        finally
        {
            Interlocked.Exchange(ref _flushing, 0);
        }
    }

    private static void RetainRecentLogs()
    {
        try
        {
            var directory = Path.GetDirectoryName(LogPath)!;
            if (!Directory.Exists(directory)) return;
            var files = new DirectoryInfo(directory)
                .EnumerateFiles("Fuse_Performance_*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
            foreach (var old in files.Skip(14))
                if (!string.Equals(old.FullName, LogPath, StringComparison.OrdinalIgnoreCase))
                    old.Delete();
            foreach (var old in files.Take(14).Where(file =>
                         file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14)))
                if (!string.Equals(old.FullName, LogPath, StringComparison.OrdinalIgnoreCase))
                    old.Delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Retention is opportunistic and must never affect the UI.
        }
    }
}

internal sealed record NavigationInteraction(long Id, long Started,
    string Action, string Screen)
{
    internal double FirstRenderMs { get; set; }
}
