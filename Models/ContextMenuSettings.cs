namespace FusePlayer.Models;

// Numeric values and action IDs are durable identities, never translated labels.
public enum ContextMenuContext
{
    Film = 0, Series = 1, Season = 2, Episode = 3,
    Actor = 4, Playlist = 5, Library = 6
}

public sealed class ContextMenuSettings
{
    public int Version { get; set; } = 1;
    public List<ContextMenuProfile> Profiles { get; set; } = [];

    public ContextMenuSettings Clone() => new()
    {
        Version = Version,
        Profiles = (Profiles ?? []).Where(profile => profile is not null)
            .Select(profile => profile.Clone()).ToList()
    };
}

public sealed class ContextMenuProfile
{
    public ContextMenuContext Context { get; set; }
    public List<ContextMenuActionSettings> Actions { get; set; } = [];

    public ContextMenuProfile Clone() => new()
    {
        Context = Context,
        Actions = (Actions ?? []).Where(action => action is not null)
            .Select(action => action.Clone()).ToList()
    };
}

public sealed class ContextMenuActionSettings
{
    public string ActionId { get; set; } = string.Empty;
    public int Order { get; set; }
    public bool IsVisible { get; set; } = true;
    public bool IsPrimary { get; set; }

    public ContextMenuActionSettings Clone() => new()
    {
        ActionId = ActionId, Order = Order,
        IsVisible = IsVisible, IsPrimary = IsPrimary
    };
}
