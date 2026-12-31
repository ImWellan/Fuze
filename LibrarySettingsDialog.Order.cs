using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    public event Action? InterfaceOrderChanged;
    public IReadOnlyList<string> HomeSectionOrder => _editedHomeSections.Select(section => section.Id).ToArray();

    private void NotifyInterfaceOrderChanged()
    {
        try { InterfaceOrderChanged?.Invoke(); }
        catch (Exception error) { UiPerformanceTrace.Event("SETTINGS_REORDER_SAVE_FAILED", error.ToString()); }
    }
}
