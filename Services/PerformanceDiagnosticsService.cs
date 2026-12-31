using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FusePlayer.Playback;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record PerformanceEvent(DateTime Timestamp, string Session,
    string Category, string Name, double DurationMs, string Details, bool Anomaly)
{
    public string Display => $"{Timestamp.ToLocalTime():dd/MM HH:mm:ss}  {Category,-13}  " +
        $"{(DurationMs > 0 ? $"{DurationMs:0} ms" : "—"),7}  {Name}  {Details}";
}

internal sealed record PerformanceMeasurementSummary(int Samples, double? AverageNavigationMs,
    double? SlowestNavigationMs, int SlowMenus, int SlowSql, int UiBlocks, int SlowFrames)
{
    internal static PerformanceMeasurementSummary From(IEnumerable<PerformanceEvent> events)
    {
        var samples = 0;
        var navigationCount = 0;
        double totalNavigation = 0, maxNavigation = 0;
        int menus = 0, sql = 0, blocks = 0, frames = 0;
        foreach (var item in events)
        {
            if (item.Category == "Tâches") continue;
            samples++;
            if (item.Name == "NAVIGATION_PERF" && item.Category == "Navigation" && item.DurationMs > 0 &&
                !item.Details.Contains("action=selection.", StringComparison.OrdinalIgnoreCase))
            {
                navigationCount++;
                totalNavigation += item.DurationMs;
                maxNavigation = Math.Max(maxNavigation, item.DurationMs);
            }
            if (!item.Anomaly) continue;
            switch (item.Name)
            {
                case "MENU_PERF": menus++; break;
                case "SQL_SLOW_QUERY": sql++; break;
                case "UI_THREAD_BLOCK": blocks++; break;
                case "UI_FRAME_DROP": frames++; break;
            }
        }
        return new(samples, navigationCount > 0 ? totalNavigation / navigationCount : null,
            navigationCount > 0 ? maxNavigation : null, menus, sql, blocks, frames);
    }
}

internal sealed record PerformanceSnapshot(IReadOnlyList<PerformanceEvent> Events,
    BackgroundQueueSnapshot Queue, DateTime CollectedUtc, PerformanceMeasurementSummary Summary,
    int FailedSources);

/// <summary>Read-only projection of the existing buffered performance log.
/// Never writes to the catalogue, never copies media or raw private log text.</summary>
internal static class PerformanceDiagnosticsService
{
    private static string LogDirectory => StorageRootService.LogsRoot;
    private const string PerformancePrefix = "Fuse_Performance_";
    private static readonly Regex FieldPattern = new(@"(?<key>[a-zA-Z0-9_]+)=(?<value>[^\s]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const int MaxEvents = 3000;

    internal static PerformanceSnapshot Read(string period,
        BackgroundQueueSnapshot queue, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var now = DateTime.UtcNow;
        var cutoff = period switch
        {
            "Session" => UiPerformanceTrace.SessionStartedUtc,
            "Semaine" => now.AddDays(-7),
            _ => now.AddDays(-1)
        };
        var failures = UiPerformanceTrace.IsWriteUnavailable ? 1 : 0;
        // Do not mistake yesterday's newest file for the current session when
        // the buffered writer hasn't created today's log yet.
        FileInfo[] files = period == "Session"
            ? UiPerformanceTrace.IsEnabled ? [new FileInfo(UiPerformanceTrace.FilePath)] : []
            : ListSources(PerformancePrefix + "*.log", 14);
        if (period != "Session" && UiPerformanceTrace.IsEnabled &&
            !files.Any(file => string.Equals(file.FullName, UiPerformanceTrace.FilePath, StringComparison.OrdinalIgnoreCase)))
            files = [new FileInfo(UiPerformanceTrace.FilePath), .. files.Take(13)];

        var events = new List<PerformanceEvent>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.LastWriteTimeUtc < cutoff) continue;
                var session = Path.GetFileNameWithoutExtension(file.Name)[PerformancePrefix.Length..];
                if (session.Length < 15 || !DateTime.TryParseExact(session.AsSpan(0, 15),
                        "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                    continue;
                var day = start.Date;
                TimeSpan? previous = null;
                foreach (var line in ReadTail(file.FullName, 1024 * 1024))
                {
                    token.ThrowIfCancellationRequested();
                    var item = Parse(session, start, line, ref day, ref previous);
                    if (item is not null && item.Timestamp >= cutoff)
                        events.Add(item);
                }
            }
            catch (FileNotFoundException) { } // Retention or the first buffered flush.
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures++;
            }
        }
        // Background volume must not evict useful UI measurements from the summary.
        var summary = PerformanceMeasurementSummary.From(events);
        foreach (var file in ListSources("background-tasks-*.log", 6))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.LastWriteTimeUtc < cutoff) continue;
                foreach (var line in ReadTail(file.FullName, 256 * 1024))
                {
                    token.ThrowIfCancellationRequested();
                    var item = ParseWorker(file.Name, line);
                    if (item is not null && item.Timestamp >= cutoff)
                        events.Add(item);
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { failures++; }
        }
        return new PerformanceSnapshot(events.OrderByDescending(item => item.Timestamp)
            .Take(MaxEvents).ToArray(), queue, now, summary, failures);

        FileInfo[] ListSources(string pattern, int limit)
        {
            try
            {
                return new DirectoryInfo(LogDirectory).EnumerateFiles(pattern)
                    .OrderByDescending(file => file.LastWriteTimeUtc).Take(limit).ToArray();
            }
            catch (DirectoryNotFoundException) { return []; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures++;
                return [];
            }
        }
    }

    private static IEnumerable<string> ReadTail(string path, int maximumBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maximumBytes)
            stream.Seek(-maximumBytes, SeekOrigin.End);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (stream.Position > 0) reader.ReadLine(); // Partial first line.
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    private static PerformanceEvent? Parse(string session, DateTime start, string line,
        ref DateTime day, ref TimeSpan? previous)
    {
        if (line.Length < 20 || line[0] != '[') return null;
        var close = line.IndexOf(']');
        if (close < 0 || !TimeSpan.TryParseExact(line.AsSpan(1, close - 1),
                "hh\\:mm\\:ss\\.fff", CultureInfo.InvariantCulture, out var time))
            return null;
        // Older logs have no date per line; carry the day across midnight.
        if (previous is null ? time < start.TimeOfDay : previous.Value - time > TimeSpan.FromHours(12))
            day = day.AddDays(1);
        previous = time;
        var body = line[(close + 1)..].Trim();
        var parts = body.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return null;
        var name = parts[2];
        var details = parts.Length > 3 ? parts[3] : string.Empty;
        var timestamp = (day + time).ToUniversalTime();
        const string timestampPrefix = "trace_utc=";
        if (details.StartsWith(timestampPrefix, StringComparison.Ordinal))
        {
            var end = details.IndexOf(' ');
            var timestampField = end < 0 ? details.AsSpan(timestampPrefix.Length)
                : details.AsSpan(timestampPrefix.Length, end - timestampPrefix.Length);
            if (DateTimeOffset.TryParseExact(timestampField, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var precise))
                timestamp = precise.UtcDateTime;
            details = end < 0 ? string.Empty : details[(end + 1)..];
        }
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in FieldPattern.Matches(details))
            fields[match.Groups["key"].Value] = match.Groups["value"].Value;
        double Number(string key) => fields.TryGetValue(key, out var value) &&
            TryParseMetric(value, out var number) ? number : 0;
        var category = name switch
        {
            "NAVIGATION_PERF" when fields.TryGetValue("action", out var action) &&
                action == "menu.open" => "Menus",
            "NAVIGATION_PERF" or "FIRST_RENDER" or "FULLY_INTERACTIVE" or
                "HOME_FIRST_RENDER" or "DETAIL_FIRST_RENDER" => "Navigation",
            "MENU_PERF" or "MENU_VISIBLE" or "MENU_REBUILT" => "Menus",
            "SQL_SLOW_QUERY" => "SQL",
            "UI_FRAME_DROP" or "FRAME" or "SCROLL_SAMPLE" => "Frames",
            "IMAGE_LOAD_PERF" or "image.decode" or "disk.image_read_decode" => "Images",
            "UI_THREAD_BLOCK" or "UI_BLOCK" => "Thread UI",
            "GC_PAUSE" => "Mémoire",
            "TASK_QUEUE_STATS" or "BACKGROUND_TASK_START" or "BACKGROUND_TASK_STARTED" or
                "BACKGROUND_TASK_DEDUPLICATED" or "BACKGROUND_TASK_CANCELLED" => "Tâches",
            "CARD_REBUILD_STATS" => "Cartes",
            _ when name.StartsWith("sql.", StringComparison.OrdinalIgnoreCase) => "SQL",
            _ => "Autres"
        };
        if (category == "Autres") return null;
        var duration = Number("duration_ms");
        if (duration == 0) duration = Number("click_to_interactive_ms");
        if (duration == 0) duration = Number("click_to_visible_ms");
        if (duration == 0) duration = Number("queue_wait_ms");
        if (duration == 0) duration = Number("elapsed_ms");
        if (name == "NAVIGATION_PERF" && Number("interactive_ms") is > 0 and var interactive) duration = interactive;
        if (name == "SCROLL_SAMPLE" && Number("max_frame_ms") is > 0 and var maxFrame) duration = maxFrame;
        var threshold = category switch
        {
            "Navigation" => UiPerformanceTrace.Thresholds.NavigationMs,
            "Menus" => UiPerformanceTrace.Thresholds.MenuMs,
            "SQL" => UiPerformanceTrace.Thresholds.SqlMs,
            "Images" => UiPerformanceTrace.Thresholds.ImageMs,
            "Thread UI" => UiPerformanceTrace.Thresholds.UiBlockMs,
            "Frames" => UiPerformanceTrace.Thresholds.FrameMs,
            _ => double.MaxValue
        };
        var anomaly = duration >= threshold || name is "MENU_REBUILT" or
            "BACKGROUND_TASK_CANCELLED" ||
            name == "MENU_PERF" && details.Contains("ready=False", StringComparison.OrdinalIgnoreCase) ||
            name == "SCROLL_SAMPLE" && Number("dropped_estimate") > 0;
        return new PerformanceEvent(timestamp, session, category,
            name, duration, details, anomaly);
    }

    private static PerformanceEvent? ParseWorker(string filename, string line)
    {
        var separator = line.IndexOf(' ');
        if (separator <= 0 || !DateTime.TryParse(line[..separator],
                CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal,
                out var timestamp)) return null;
        var rest = line[(separator + 1)..];
        var next = rest.IndexOf(' ');
        var name = next < 0 ? rest : rest[..next];
        if (!name.StartsWith("BACKGROUND_TASK_", StringComparison.Ordinal)) return null;
        var details = next < 0 ? "" : rest[(next + 1)..];
        var match = FieldPattern.Matches(details).Cast<Match>()
            .FirstOrDefault(item => item.Groups["key"].Value == "wait_ms");
        _ = TryParseMetric(match?.Groups["value"].Value, out var waited);
        return new PerformanceEvent(timestamp.ToUniversalTime(), filename,
            "Tâches", name, waited, details,
            name is "BACKGROUND_TASK_FAILED" or "BACKGROUND_TASK_CANCELLED" ||
            waited >= UiPerformanceTrace.Thresholds.NavigationMs);
    }

    private static bool TryParseMetric(string? value, out double number)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number)) return true;
        if (value is not null && value.IndexOf(',') is >= 0 and var comma &&
            comma == value.LastIndexOf(',') && !value.Contains('.') &&
            double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number)) return true;
        number = 0;
        return false;
    }

    internal static void CreateReport(string destination, PerformanceSnapshot snapshot)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                AddJson(archive, "manifest.json", new
                {
                    CreatedUtc = DateTime.UtcNow,
                    FuseVersion = typeof(PerformanceDiagnosticsService).Assembly.GetName().Version?.ToString(),
                    Included = new[] { "performance", "recent-log-summary", "scheduler", "sql-health", "system", "operation-status", "safe-mode", "sync-status", "cache-summary", "audio-failures" },
                    Excluded = new[] { "secrets", "raw settings", "raw logs", "media files", "media names", "full paths", "watch history", "personal statistics" },
                    PartialSourcesAllowed = true
                });
                AddJson(archive, "performance.json", snapshot.Events
                    .Where(item => !IsPersonalViewingEvent(item.Name)).Select(item => new
                {
                    item.Timestamp, item.Session, item.Category, item.Name,
                    item.DurationMs, item.Anomaly,
                    NumericDetails = SafeNumericFields(item.Details)
                }).ToArray());
                AddJson(archive, "scheduler.json", snapshot.Queue);
                AddJson(archive, "system.json", new
                {
                    OS = Environment.OSVersion.VersionString,
                    Architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
                    Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                    ProcessorCount = Environment.ProcessorCount,
                    MemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes
                });
                AddOptional(archive, "sql-health.json", () =>
                {
                    var state = SqlMaintenanceService.LoadSnapshot();
                    return new
                    {
                        state.LastAttemptUtc, state.LastSuccessUtc,
                        state.LastAnomalyUtc, state.LastQuickCheckUtc,
                        state.LastDatabaseBytes, state.LastWalBytes,
                        Issues = state.Issues.Select(item => new
                        { item.Code, item.Stage, item.Critical, item.DetectedUtc }).ToArray()
                    };
                });
                AddOptional(archive, "database.json", DatabaseSummary);
                AddOptional(archive, "recent-log-events.json", RecentDiagnosticSummary);
                AddOptional(archive, "audio-failures.json", RecentAudioFailures);
                AddOptional(archive, "health-center.json", HealthSummary);
                AddOptional(archive, "safe-mode.json", SafeModeSummary);
                AddOptional(archive, "synchronizations.json", SynchronizationSummary);
                AddOptional(archive, "cache-summary.json", CacheSummary);
            }
            File.Move(temporary, destination, overwrite: true);
            UiPerformanceTrace.Event("DIAGNOSTIC_REPORT_CREATED", "sections=12");
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("DIAGNOSTIC_REPORT_FAILED", error.GetType().Name);
            throw;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
        }
    }

    private static Dictionary<string, double> SafeNumericFields(string details)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "duration_ms", "interactive_ms", "first_render_ms", "click_to_visible_ms",
          "click_to_interactive_ms", "queue_wait_ms", "frames", "gt16", "gt33",
          "gt50", "dropped_estimate", "gc_pause_ms", "cards_created",
          "image_decode_attempts", "image_cache_hits", "layout_passes", "items",
          "cards_unloaded", "cards_recycled", "card_sources", "source_rows_before",
          "source_rows_after" };
        allowed.Add("managed_before_bytes");
        allowed.Add("managed_after_bytes");
        allowed.Add("active");
        allowed.Add("pending");
        allowed.Add("oldest_wait_ms");
        allowed.Add("cancelled");
        allowed.Add("deduplicated");
        var output = new Dictionary<string, double>();
        foreach (Match match in FieldPattern.Matches(details))
            if (allowed.Contains(match.Groups["key"].Value) &&
                TryParseMetric(match.Groups["value"].Value, out var number))
                output[match.Groups["key"].Value] = number;
        return output;
    }

    private static bool IsPersonalViewingEvent(string name) =>
        name.StartsWith("WATCH_", StringComparison.Ordinal) ||
        name is "REWATCH_DETECTED" or "LONGEST_SESSION_UPDATED" or "STATISTICS_PAGE_OPENED";

    private static object DatabaseSummary()
    {
        if (!File.Exists(FuzeCatalogDatabase.DatabasePath))
            return new { Available = false };
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FuzeCatalogDatabase.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 2;
        command.CommandText = "PRAGMA user_version;";
        var schema = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        command.CommandText = "SELECT state, count(*) FROM operation_journal GROUP BY state;";
        var states = new Dictionary<string, long>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) states[reader.GetString(0)] = reader.GetInt64(1);
        return new { Available = true, SchemaVersion = schema,
            DatabaseBytes = new FileInfo(FuzeCatalogDatabase.DatabasePath).Length,
            OperationStates = states };
    }

    private static object RecentDiagnosticSummary()
    {
        var path = Path.Combine(LogDirectory, "diagnostic.log");
        if (!File.Exists(path)) return new { Available = false };
        var lines = ReadTail(path, 512 * 1024).ToArray();
        // Raw messages may contain secrets, media names and full paths.
        return new { Available = true, RecentLines = lines.Length,
            Errors = lines.Count(line => line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("erreur", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("exception", StringComparison.OrdinalIgnoreCase)) };
    }

    private static object RecentAudioFailures()
    {
        var path = Path.Combine(LogDirectory, "diagnostic.log");
        if (!File.Exists(path)) return new { Available = false };
        var entries = new List<AudioFailureDiagnostic>();
        foreach (var line in ReadTail(path, 512 * 1024))
        {
            var marker = line.IndexOf(MpvPlayer.AudioFailureReportMarker, StringComparison.Ordinal);
            if (marker < 0) continue;
            try
            {
                var json = line[(marker + MpvPlayer.AudioFailureReportMarker.Length)..];
                if (json.Length <= 2_048 &&
                    JsonSerializer.Deserialize<AudioFailureDiagnostic>(json) is { } issue &&
                    (issue.MpvError == MpvPlayer.AudioOutputInitFailed ||
                     issue.MpvError is null && issue.WasapiEvidence))
                    entries.Add(issue);
            }
            catch (JsonException) { /* An incomplete last line must not break the report. */ }
        }
        // Only numeric/context fields and our own stable labels; never export
        // the adjacent local line containing device IDs or native free text.
        return new
        {
            Available = true,
            Events = entries.TakeLast(96).Select(issue => new
            {
                issue.Utc, issue.ProcessId, issue.Playback, issue.MpvError,
                Failure = issue.MpvError.HasValue ? "audio_output_initialization_failed" : "wasapi_native_error",
                issue.WasapiEvidence,
                WindowsHResult = issue.WindowsHResult is uint code ? $"0x{code:X8}" : null,
                WindowsError = MpvPlayer.DescribeWindowsAudioError(issue.WindowsHResult),
                issue.Exclusive, issue.Passthrough, issue.LastSampleRate,
                issue.TailAfterCreditsMs, issue.MillisecondsSinceCredits
            }).ToArray()
        };
    }

    private static object HealthSummary()
    {
        var path = Path.Combine(LogDirectory, "health-center", "last-scan.json");
        if (!File.Exists(path)) return new { Available = false };
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("Issues", out var issues) ||
            issues.ValueKind != JsonValueKind.Array)
            return new { Available = false };
        return new { Available = true, Issues = issues.GetArrayLength() };
    }

    private static object SafeModeSummary()
    {
        var path = Path.Combine(LogDirectory, "startup-recovery.json");
        if (!File.Exists(path)) return new { Available = false };
        var state = JsonSerializer.Deserialize<StartupRecoveryState>(File.ReadAllText(path));
        if (state is null) return new { Available = false };
        return new { Available = true, state.ConsecutiveFailures,
            state.SafeModeFailures, state.LastAttemptSafeMode,
            state.AttemptStatus, state.LastValidatedUtc,
            Suspended = state.LastAttemptSafeMode &&
                state.ReenabledComponents.Count < Enum.GetValues<SafeModeComponent>().Length };
    }

    private static object SynchronizationSummary()
    {
        if (!File.Exists(FuzeCatalogDatabase.DatabasePath))
            return new { Available = false };
        using var connection = OpenReadOnlyCatalog();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 2;
        command.CommandText = "SELECT status, count(*) FROM tmdb_sync_runs GROUP BY status;";
        var statuses = new Dictionary<string, long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) statuses[reader.GetString(0)] = reader.GetInt64(1);
        return new { Available = true, Statuses = statuses };
    }

    private static object CacheSummary()
    {
        var root = Path.Combine(LogDirectory, "metadata");
        if (!Directory.Exists(root)) return new { Available = false };
        long count = 0, bytes = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*",
                     SearchOption.AllDirectories).Take(50000))
        {
            var info = new FileInfo(file);
            count++;
            bytes += info.Length;
        }
        return new { Available = true, FilesSampled = count,
            Truncated = count == 50000, BytesSampled = bytes };
    }

    private static SqliteConnection OpenReadOnlyCatalog()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FuzeCatalogDatabase.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void AddOptional<T>(ZipArchive archive, string name, Func<T> producer)
    {
        try { AddJson(archive, name, producer()); }
        catch (Exception error)
        {
            AddJson(archive, name, new { Available = false,
                Error = error.GetType().Name });
        }
    }

    private static void AddJson<T>(ZipArchive archive, string name, T data)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(JsonSerializer.Serialize(data,
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
