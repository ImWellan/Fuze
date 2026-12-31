using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly ContextMenuConfigurationService _contextMenus = new();

    private void AddConfiguredContextAction(ContextMenu menu, string actionId,
        string label, Action action, bool iconActive = false)
    {
        // Keep the existing command, confirmation and popup-lifetime path.
        var binding = new ContextMenuActionBinding(actionId, label, action, IsActive: iconActive);
        var item = AddContextAction(menu, binding.Label, binding.Command);
        item.IsEnabled = binding.IsAvailable;
        ContextMenuIconService.Apply(item, binding.IconKey, ContextMenuCatalog.IsDestructive(binding.ActionId));
        ContextMenuConfigurationService.Identify(item, binding.ActionId);
    }

    private static void SetContextActionIcon(MenuItem item, string actionId, bool active)
        => ContextMenuIconService.Apply(item, actionId, active);
}
