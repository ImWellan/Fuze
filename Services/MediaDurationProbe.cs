using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FusePlayer.Services;

/// <summary>
/// Obtient rapidement la durée du conteneur sans ouvrir mpv. Cette information
/// technique sert au matching et à l'affichage, jamais depuis le runtime TMDB.
/// </summary>
public static class MediaDurationProbe
{
    private static readonly string? FfprobePath = FindFfprobe();
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, ActualMediaDuration> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record FileStamp(string Path, long Length, long LastWriteUtcTicks, long CreationUtcTicks);
    internal sealed record ActualMediaDuration(FileStamp File, double Seconds);

    internal static FileStamp? ReadStamp(string mediaPath)
    {
        try
        {
            var file = new FileInfo(mediaPath);
            return file.Exists ? new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    internal static bool IsCurrent(ActualMediaDuration duration) =>
        ReadStamp(duration.File.Path) == duration.File && CanRead(duration.File.Path);

    private static bool CanRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void RememberAnalyzedSeconds(FileStamp? file, double seconds)
    {
        if (file is null || !double.IsFinite(seconds) || seconds <= 0 ||
            seconds > TimeSpan.MaxValue.TotalSeconds || ReadStamp(file.Path) != file) return;
        lock (CacheGate)
        {
            Cache[file.Path] = new(file, seconds);
            while (Cache.Count > 256) Cache.Remove(Cache.Keys.First());
        }
    }

    internal static async Task<ActualMediaDuration?> GetActualDurationAsync(string mediaPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = ReadStamp(mediaPath);
        if (file is null || !CanRead(file.Path)) return null;
        lock (CacheGate)
        {
            if (Cache.TryGetValue(file.Path, out var cached))
            {
                if (cached.File == file) return cached;
                Cache.Remove(file.Path);
            }
        }
        var seconds = await BackgroundTaskScheduler.Shared.ScheduleAsync("media.actual-duration",
            BackgroundTaskScheduler.CurrentPriority, BackgroundResource.Disk,
            token => ProbeSecondsAsync(file.Path, token),
            key: $"actual-duration:{file.Path}:{file.Length}:{file.LastWriteUtcTicks}:{file.CreationUtcTicks}",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (seconds is null || ReadStamp(file.Path) != file) return null;
        RememberAnalyzedSeconds(file, seconds.Value);
        return new(file, seconds.Value);
    }

    public static async Task<double?> GetSecondsAsync(string mediaPath,
        CancellationToken cancellationToken = default) =>
        (await GetActualDurationAsync(mediaPath, cancellationToken).ConfigureAwait(false))?.Seconds;

    private static async Task<double?> ProbeSecondsAsync(string mediaPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(FfprobePath) || !File.Exists(mediaPath))
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var startInfo = new ProcessStartInfo
        {
            FileName = FfprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("format=duration");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(mediaPath);

        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            if (!(started = process.Start()))
                return null;

            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = (await outputTask).Trim();
            _ = await errorTask;
            return process.ExitCode == 0 &&
                   double.TryParse(output, NumberStyles.Float, CultureInfo.InvariantCulture,
                       out var seconds) && double.IsFinite(seconds) && seconds > 0d && seconds <= TimeSpan.MaxValue.TotalSeconds
                ? seconds
                : null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or
                                          Win32Exception or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            // Dispose alone does not terminate ffprobe after timeout/closing.
            // Only the process created by this probe is eligible for termination.
            try { if (started && !process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
            { BackgroundSchedulerTrace.Event("MEDIA_DURATION_PROBE_CLEANUP_FAILED", error.Message); }
        }
    }

    private static string? FindFfprobe()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("FUZE_FFPROBE"),
            Path.Combine(AppContext.BaseDirectory, "ffprobe.exe"),
            Path.Combine(AppContext.BaseDirectory, "Tools", "ffprobe.exe"),
            @"C:\FFMPEG Program\ffprobe.exe"
        };

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            candidates.AddRange(path.Split(Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries)
                .Select(folder => Path.Combine(folder.Trim().Trim('"'), "ffprobe.exe")));
        }

        return candidates.FirstOrDefault(candidate =>
            !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate));
    }
}

internal static class MediaRuntimeFormat
{
    internal static int? RoundedMinutes(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return null;
        var minutes = Math.Max(1d, Math.Round(seconds / 60d, MidpointRounding.AwayFromZero));
        return minutes <= int.MaxValue ? (int)minutes : null;
    }

    internal static string Minutes(int? value, bool showMinuteUnit = false)
    {
        if (value is not > 0) return "—";
        var hours = value.Value / 60;
        var minutes = value.Value % 60;
        return hours > 0 ? $"{hours} h {minutes:00}" + (showMinuteUnit ? " min" : "") : $"{minutes} min";
    }
}
