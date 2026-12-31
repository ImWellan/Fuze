using System.Text.Json;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private static bool TryImportSynchronizationTasks(BackgroundTaskScheduler.OperationHandle task, string line)
    {
        const string prefix = "TASKS\t";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        try
        {
            var snapshot = JsonSerializer.Deserialize<BackgroundTaskView[]>(line[prefix.Length..]);
            var parent = snapshot?.FirstOrDefault(item => item.Id == task.Id);
            if (parent is not null)
            {
                task.ImportChildren(parent.Children, parent.WarningCount);
            }
        }
        catch (JsonException error)
        { UiPerformanceTrace.Event("BACKGROUND_TASK_SNAPSHOT_INVALID", error.Message); }
        return true;
    }
}
