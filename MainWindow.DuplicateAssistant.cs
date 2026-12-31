using System.Windows;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private DuplicateAssistantDialog? _duplicateAssistantDialog;

    private void OpenDuplicateAssistant(string? groupId = null, Action? returnToHealth = null)
    {
        if (_duplicateAssistantDialog is { IsVisible: true } existing)
        {
            if (returnToHealth is not null) existing.SetHealthReturn(returnToHealth, groupId);
            existing.Activate();
            return;
        }
        var dialog = new DuplicateAssistantDialog(
            new DuplicateAssistantService(_mediaRepository,
                _backgroundTaskScheduler),
            () => _mediaLibraries.Select(CloneMediaLibrary).ToArray(), groupId);
        if (returnToHealth is not null) dialog.SetHealthReturn(returnToHealth, groupId);
        _duplicateAssistantDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_duplicateAssistantDialog, dialog))
                _duplicateAssistantDialog = null;
        };
        dialog.Loaded += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
        dialog.Activated += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
        FusePlayer.Services.SecondaryWindowService.Show(dialog, this);
    }
}
