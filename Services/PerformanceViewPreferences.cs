using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Only the selected diagnostic period; never rewrites the player session.</summary>
internal static class PerformanceViewPreferences
{
    internal const string DefaultPeriod = "Session";
    private static string PathName => Path.Combine(StorageRootService.ConfigRoot, "performance-view.json");

    private sealed record State(string Period);
    private static bool IsKnown(string? period) => period is "Session" or "Jour" or "Semaine";

    internal static (string Period, bool ReadFailed) Load()
    {
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(PathName));
            if (!IsKnown(state?.Period)) throw new JsonException("Invalid performance view period.");
            return (state!.Period, false);
        }
        catch (FileNotFoundException) { return (DefaultPeriod, false); }
        catch (DirectoryNotFoundException) { return (DefaultPeriod, false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            UiPerformanceTrace.Event("PERFORMANCE_PERIOD_LOAD_FAILED", $"error={error.GetType().Name}");
            return (DefaultPeriod, true);
        }
    }

    internal static bool Save(string period)
    {
        if (!IsKnown(period)) return false;
        string? temporary = null;
        try
        {
            var path = PathName;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new State(period)));
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            UiPerformanceTrace.Event("PERFORMANCE_PERIOD_SAVED", $"period={period}");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("PERFORMANCE_PERIOD_SAVE_FAILED", $"period={period} error={error.GetType().Name}");
            return false;
        }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { UiPerformanceTrace.Event("PERFORMANCE_PERIOD_CLEANUP_FAILED", $"error={error.GetType().Name}"); }
        }
    }
}
