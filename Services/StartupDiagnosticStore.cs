using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace FusePlayer.Services;

internal sealed record StartupExceptionDetail(string Type, string Message, int HResult, string? StackTrace);
internal sealed record StartupReport(string Id, string AttemptId, DateTime CreatedUtc, string Version,
    string Windows, string Runtime, int ProcessId, int FailureThreadId, double ElapsedMilliseconds,
    string Phase, string Service, string Classification, string Summary, string Exception,
    StartupExceptionDetail[] Exceptions, StartupStepSnapshot[] Steps, Dictionary<string, string> Context,
    string[] Events, string[] ConfigurationChanges, string? Recovery);
internal sealed record StartupReportLocation(string Id, string? JsonPath, string? TextPath, string Text, string? WriteError);
internal sealed record StartupHealthObservation(string Id, string Phase, string Summary, string? Path, bool Active, DateTime CreatedUtc);

/// <summary>Local, bounded diagnostic data only. Never opens/migrates the catalogue
/// or serializes media/session objects. Available even when data-root resolution fails.</summary>
internal static class StartupDiagnosticStore
{
    private static readonly object Gate = new();
    private static StartupHealthObservation[]? _activeCache;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fuze", "StartupDiagnostics");
    private static string FallbackDirectory => Path.Combine(Path.GetTempPath(), "Fuse", "StartupDiagnostics");
    internal static string NewId() => "STARTUP-" + DateTime.UtcNow.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    internal static bool IsReportPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            return Path.GetExtension(full).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(full).StartsWith("STARTUP-", StringComparison.Ordinal) &&
                new[] { DirectoryPath, FallbackDirectory }.Any(directory =>
                    string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    internal static async Task<StartupReportLocation> SaveAsync(StartupReport report) =>
        await Task.Run(() => Save(report)).ConfigureAwait(false);

    internal static StartupReportLocation Save(StartupReport report)
    {
        var text = Format(report);
        var failures = new List<string>();
        foreach (var directory in new[] { DirectoryPath, FallbackDirectory })
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(directory);
                    var jsonPath = Path.Combine(directory, report.Id + ".json");
                    var textPath = Path.Combine(directory, report.Id + ".txt");
                    AtomicWrite(jsonPath, JsonSerializer.Serialize(report, Json));
                    AtomicWrite(textPath, text);
                    TrimReports(directory);
                    return new(report.Id, jsonPath, textPath, text, failures.Count == 0 ? null : string.Join("\n", failures));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { failures.Add(directory + ": " + error.Message); }
        }
        // Keep the full report available for Copy even if both local locations
        // are unwritable. Diagnostic failure is never a second startup failure.
        return new(report.Id, null, null, text, string.Join("\n", failures));
    }

    internal static string[] ChangesFromLastGood(IReadOnlyDictionary<string, string> current)
    {
        try
        {
            var path = Path.Combine(DirectoryPath, "last-known-good.json");
            if (!File.Exists(path)) return [];
            var old = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return current.Where(item => item.Key.StartsWith("theme.", StringComparison.Ordinal) ||
                    item.Key.StartsWith("layout.", StringComparison.Ordinal) || item.Key is "application.version" or "db.schema")
                .Where(item => old is not null && old.TryGetValue(item.Key, out var previous) && previous != item.Value)
                .Select(item => $"{item.Key}: {old![item.Key]} → {item.Value}").ToArray();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        { return ["Dernier état validé non lisible : " + error.Message]; }
    }

    internal static Task CompleteAttemptAsync(string attemptId, bool success, bool safeMode,
        double duration, string phase, Dictionary<string, string> context) => Task.Run(() =>
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                var path = Path.Combine(DirectoryPath, "attempts.json");
                var entries = Read<List<Dictionary<string, string>>>(path) ?? [];
                entries.Add(new()
                {
                    ["attempt"] = attemptId,
                    ["utc"] = DateTime.UtcNow.ToString("O"),
                    ["result"] = success ? safeMode ? "safe-ready" : "ready" : "failed",
                    ["phase"] = phase,
                    ["recoveries"] = context.GetValueOrDefault("startup.recovery_ids", ""),
                    ["duration_ms"] = duration.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                });
                AtomicWrite(path, JsonSerializer.Serialize(entries.TakeLast(25), Json));
                if (success && !safeMode)
                {
                    context["last-success.utc"] = DateTime.UtcNow.ToString("O");
                    AtomicWrite(Path.Combine(DirectoryPath, "last-known-good.json"), JsonSerializer.Serialize(context, Json));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { UiPerformanceTrace.Event("STARTUP_TELEMETRY_WRITE_FAILED", error.ToString()); }
    });

    internal static Task ObserveRecoveryAsync(StartupReportLocation report, string phase, string summary) => Task.Run(() =>
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                var path = Path.Combine(DirectoryPath, "health-observations.json");
                var observations = ReadObservations(path);
                observations.Add(new(report.Id, phase, summary, report.TextPath, true, DateTime.UtcNow));
                AtomicWrite(path, JsonSerializer.Serialize(observations.TakeLast(25), Json));
                _activeCache = observations.TakeLast(25).Where(item => item.Active).ToArray();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { UiPerformanceTrace.Event("STARTUP_RECOVERY_HEALTH_WRITE_FAILED", error.Message); }
    });

    internal static IReadOnlyList<StartupHealthObservation> ActiveObservations()
    {
        lock (Gate) return _activeCache ??= ReadObservations(Path.Combine(DirectoryPath, "health-observations.json"))
            .Where(item => item.Active).ToArray();
    }

    internal static Task ResolvePreviousObservationsAsync(IReadOnlySet<string> currentIds) => Task.Run(() =>
    {
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(DirectoryPath, "health-observations.json");
                if (!File.Exists(path)) return;
                var items = ReadObservations(path);
                var updated = items.Select(item => item with { Active = currentIds.Contains(item.Id) }).ToArray();
                AtomicWrite(path, JsonSerializer.Serialize(updated, Json));
                _activeCache = updated.Where(item => item.Active).ToArray();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { UiPerformanceTrace.Event("STARTUP_RECOVERY_HEALTH_RESOLVE_FAILED", error.Message); }
    });

    private static T? Read<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        { UiPerformanceTrace.Event("STARTUP_DIAGNOSTIC_STATE_READ_FAILED", $"path={path} error={error}"); return default; }
    }

    private static List<StartupHealthObservation> ReadObservations(string path) =>
        (Read<List<StartupHealthObservation?>>(path) ?? []).OfType<StartupHealthObservation>()
            .Where(item => !string.IsNullOrWhiteSpace(item.Id) && item.Id.StartsWith("STARTUP-", StringComparison.Ordinal)).ToList();

    private static void AtomicWrite(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream)) { writer.Write(text); writer.Flush(); stream.Flush(true); }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void TrimReports(string directory)
    {
        // Only our generated STARTUP-* reports, never session/cache/catalogue.
        foreach (var old in new DirectoryInfo(directory).EnumerateFiles("STARTUP-*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(25))
        {
            try { old.Delete(); var text = Path.ChangeExtension(old.FullName, ".txt"); if (File.Exists(text)) File.Delete(text); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { UiPerformanceTrace.Event("STARTUP_DIAGNOSTIC_RETENTION_FAILED", error.Message); }
        }
    }

    private static string Format(StartupReport report) =>
        $"Fuze — diagnostic {report.Id}\n{report.Summary}\n\n" +
        $"Date UTC : {report.CreatedUtc:O}\nVersion : {report.Version}\nWindows : {report.Windows}\n" +
        $"Phase : {report.Phase}\nService : {report.Service}\nCriticité : {report.Classification}\n" +
        $"Durée : {report.ElapsedMilliseconds:F1} ms\nThread : {report.FailureThreadId}\nRécupération : {report.Recovery ?? "aucune"}\n\n" +
        "Étapes :\n" + string.Join("\n", report.Steps.Select(step =>
            $"{step.Definition.Id} — {step.Result} — {step.DurationMilliseconds:F1} ms — essai {step.Attempt} — thread {step.ThreadId}")) +
        "\n\nContexte :\n" + string.Join("\n", report.Context.Select(item => item.Key + " = " + item.Value)) +
        "\n\nChangements depuis le dernier succès :\n" + string.Join("\n", report.ConfigurationChanges) +
        "\n\nExceptions / HRESULT :\n" + string.Join("\n", report.Exceptions.Select(error => $"{error.Type} — 0x{error.HResult:X8} — {error.Message}")) +
        "\n\nException complète :\n" + report.Exception + "\n\nDerniers événements :\n" + string.Join("\n", report.Events);
}
