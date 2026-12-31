using System.Windows;
using System.Windows.Controls;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// In-memory presentation authority. No filesystem, repository, network or
/// business calls on menu open. Attached metadata never replaces menu Tag or
/// the existing click/lifetime handlers. The settings editor holds only a draft.
/// </summary>
public sealed class ContextMenuConfigurationService
{
    private static readonly DependencyProperty ContextProperty = DependencyProperty.RegisterAttached(
        "Context", typeof(ContextMenuContext?), typeof(ContextMenuConfigurationService));
    private static readonly DependencyProperty ActionIdProperty = DependencyProperty.RegisterAttached(
        "ActionId", typeof(string), typeof(ContextMenuConfigurationService));
    private static readonly DependencyProperty BindingsProperty = DependencyProperty.RegisterAttached(
        "Bindings", typeof(MenuItem[]), typeof(ContextMenuConfigurationService));
    private sealed record PresentedAction(ContextMenuActionSettings Settings, ContextMenuActionDefinition Definition);
    private ContextMenuSettings _current = ContextMenuCatalog.Normalize(null);
    private IReadOnlyDictionary<ContextMenuContext, PresentedAction[]> _plans = new Dictionary<ContextMenuContext, PresentedAction[]>();

    public ContextMenuConfigurationService() => Load(null);
    public ContextMenuSettings Snapshot => _current.Clone();

    public void Load(ContextMenuSettings? settings)
    {
        var current = ContextMenuCatalog.Normalize(settings);
        var plans = current.Profiles.ToDictionary(profile => profile.Context, profile =>
        {
            var definitions = ContextMenuCatalog.For(profile.Context).ToDictionary(action => action.Id);
            return profile.Actions.Where(action => action.IsVisible)
                .OrderByDescending(action => action.IsPrimary).ThenBy(action => action.Order)
                .Select(action => new PresentedAction(action, definitions[action.ActionId])).ToArray();
        });
        _current = current;
        _plans = plans;
    }

    public static void Register(ContextMenu menu, ContextMenuContext context) => menu.SetValue(ContextProperty, context);
    public static void Identify(MenuItem item, string actionId) => item.SetValue(ActionIdProperty, actionId);
    // Command lookup is independent of menu visibility/order. Quick shortcuts
    // can invoke an existing binding without opening or customizing a popup.
    public static MenuItem? FindAction(ContextMenu menu, string actionId) =>
        menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
            Equals(item.GetValue(ActionIdProperty), actionId) && item.IsEnabled);

    public void Apply(ContextMenu menu, Func<Separator> separatorFactory)
    {
        if (menu.GetValue(ContextProperty) is not ContextMenuContext context || !_plans.TryGetValue(context, out var plan)) return;
        // Only actions actually supplied by the context builder can be shown.
        // A queued/reopened popup may be composed again after a preference
        // change. Retain its supplied bindings, including previously hidden
        // ones, rather than treating the filtered UI as the source of truth.
        var supplied = menu.GetValue(BindingsProperty) as MenuItem[];
        if (supplied is null)
        {
            supplied = menu.Items.OfType<MenuItem>().ToArray();
            menu.SetValue(BindingsProperty, supplied);
        }
        var byId = supplied.Where(item => item.GetValue(ActionIdProperty) is string)
            .DistinctBy(item => (string)item.GetValue(ActionIdProperty))
            .ToDictionary(item => (string)item.GetValue(ActionIdProperty));
        var messages = supplied.Where(item => item.GetValue(ActionIdProperty) is not string && !item.IsEnabled).ToArray();
        var unknown = supplied.Where(item => item.IsEnabled && (item.GetValue(ActionIdProperty) is string id
            ? !ContextMenuCatalog.For(context).Any(definition => definition.Id == id)
            : true)).ToArray();
        menu.Items.Clear();
        string? previousGroup = null;
        foreach (var action in plan)
        {
            if (!byId.TryGetValue(action.Settings.ActionId, out var item) || !item.IsEnabled) continue;
            var group = action.Settings.IsPrimary ? "Primary" : action.Definition.Group;
            if (previousGroup is not null && previousGroup != group) menu.Items.Add(separatorFactory());
            menu.Items.Add(item);
            previousGroup = group;
        }
        // Fail visibly and safely if a future binding was not yet catalogued;
        // never silently lose an existing action or its safety confirmation.
        foreach (var item in unknown)
        {
            menu.Items.Add(item);
            UiPerformanceTrace.Event("CONTEXT_MENU_ACTION_UNREGISTERED", $"context={context} id={item.GetValue(ActionIdProperty)}");
        }
        foreach (var message in messages) menu.Items.Add(message);
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem
        {
            Header = LocalizationService.Get("Aucune action disponible dans ce menu."), IsEnabled = false
        });
        foreach (var item in menu.Items.OfType<MenuItem>())
            ContextMenuIconService.Ensure(item, item.GetValue(ActionIdProperty) as string);
    }
}
