using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace FusePlayer.Services;

/// <summary>Small batched log writer, independent of the task-centre queue.
/// A diagnostic event must not create eight scheduler events or perform disk IO
/// on the media/UI thread. Loss at forced termination is diagnostic-only.</summary>
internal static class PlayerDiagnosticLog
{
    private static readonly ConcurrentQueue<(bool Startup, string Line)> Pending = new();
    private static int _queued, _writing;
    private static readonly Timer Writer = new(_ => Flush(), null, 1000, 1000);
    static PlayerDiagnosticLog() => AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();

    internal static void Enqueue(bool startup, string message)
    {
        if (Interlocked.Increment(ref _queued) > 2048)
        { Interlocked.Decrement(ref _queued); return; }
        Pending.Enqueue((startup, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}"));
    }
    private static void Flush()
    {
        if (Interlocked.Exchange(ref _writing, 1) != 0) return;
        try
        {
            if (Pending.IsEmpty) return;
            var startup = new StringBuilder(); var diagnostic = new StringBuilder();
            for (var count = 0; count < 512 && Pending.TryDequeue(out var item); count++)
            {
                Interlocked.Decrement(ref _queued);
                (item.Startup ? startup : diagnostic).AppendLine(item.Line);
            }
            var directory = StorageRootService.LogsRoot;
            Directory.CreateDirectory(directory);
            Write(Path.Combine(directory, "playback-startup.log"), startup, 2_000_000);
            Write(Path.Combine(directory, "diagnostic.log"), diagnostic, 1_000_000);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TypeInitializationException)
        { UiPerformanceTrace.Event("PLAYER_DIAGNOSTIC_WRITE_FAILED", error.GetType().Name); }
        finally { Volatile.Write(ref _writing, 0); }
    }
    private static void Write(string file, StringBuilder batch, long limit)
    {
        if (batch.Length == 0) return;
        if (File.Exists(file) && new FileInfo(file).Length > limit) File.WriteAllText(file, string.Empty);
        File.AppendAllText(file, batch.ToString());
    }
}
