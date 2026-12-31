using System.Windows;
using System.Windows.Controls;
using FusePlayer.Controls;

namespace FusePlayer.Services;

/// <summary>Shared rendering only; never changes commands, order or availability.</summary>
internal static class ContextMenuIconService
{
    internal static bool RecoveryRendering { get; set; }
    internal static void Apply(MenuItem item, string? actionId, bool active = false) =>
        Apply(item, ContextMenuCatalog.ResolveIcon(actionId ?? "", active), ContextMenuCatalog.IsDestructive(actionId ?? ""));

    internal static void Apply(MenuItem item, CardActionIcon icon, bool destructive)
    {
        var visual = new FuseActionIcon { Icon = RecoveryRendering || icon == CardActionIcon.None ? CardActionIcon.Information : icon };
        visual.SetResourceReference(FrameworkElement.StyleProperty,
            destructive ? "FuzeDestructiveContextActionIconStyle" : "FuzeContextActionIconStyle");
        item.Icon = visual;
    }

    internal static void Ensure(MenuItem item, string? actionId)
    {
        // Includes disabled informational rows / an empty customized menu.
        // Keep any already-resolved dynamic icon (seen/unseen, watchlist, hidden).
        if (item.Icon is null) Apply(item, actionId);
    }
}
