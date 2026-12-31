using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace FusePlayer.Services;

internal static class StartupRecoveryActions
{
    internal static async Task<string?> OpenDiagnosticAsync(StartupCoordinator coordinator)
    {
        await coordinator.DiagnosticTask;
        var path = coordinator.FailureReport?.TextPath ?? LatestReportPath();
        if (path is null) return "Le rapport reste disponible avec « Copier le diagnostic » ; aucun emplacement local n’était accessible.";
        if (!StartupDiagnosticStore.IsReportPath(path)) return "Le chemin du diagnostic n’est pas valide. Utilisez « Copier le diagnostic ».";
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); return null; }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { coordinator.Diagnostic("STARTUP_REPORT_OPEN_FAILED", error.ToString()); return "Impossible d’ouvrir le rapport. Utilisez « Copier le diagnostic »."; }
    }

    internal static async Task<string?> CopyDiagnosticAsync(StartupCoordinator coordinator)
    {
        await coordinator.DiagnosticTask;
        try
        {
            var report = coordinator.FailureReport;
            var path = report is null ? LatestReportPath() : null;
            var text = report?.Text ?? (path is not null ? await File.ReadAllTextAsync(path) : "Aucun diagnostic d’échec disponible.");
            Clipboard.SetText(text);
            return "Diagnostic copié.";
        }
        catch (Exception error) when (error is IOException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException)
        { coordinator.Diagnostic("STARTUP_REPORT_COPY_FAILED", error.Message); return "Le presse-papiers est indisponible."; }
    }

    private static string? LatestReportPath()
    {
        var candidates = new List<FileInfo>();
        foreach (var directory in new[] { StartupDiagnosticStore.DirectoryPath, Path.Combine(Path.GetTempPath(), "Fuse", "StartupDiagnostics") })
            try { if (Directory.Exists(directory)) candidates.AddRange(new DirectoryInfo(directory).EnumerateFiles("STARTUP-*.txt")); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { UiPerformanceTrace.Event("STARTUP_REPORT_LOOKUP_FAILED", error.Message); }
        return candidates.OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault()?.FullName;
    }
}
