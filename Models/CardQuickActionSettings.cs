namespace FusePlayer.Models;

public enum CardQuickActionCorner { TopLeft, TopRight, BottomLeft, BottomRight }

public sealed class CardQuickActionSettings
{
    public int Version { get; set; } = 2;
    // Named identities are authoritative in v2. Null means a legacy session
    // whose Actions order still needs migration; empty means an intentionally empty corner.
    public string? TopLeft { get; set; }
    public string? TopRight { get; set; }
    public string? BottomLeft { get; set; }
    public string? BottomRight { get; set; }
    // Retained for existing session/export consumers and older installations.
    public List<string> Actions { get; set; } = ["SelectionMode", "ContextMenu", "", ""];
    public string ActionAt(CardQuickActionCorner corner) => (corner switch
    {
        CardQuickActionCorner.TopLeft => TopLeft,
        CardQuickActionCorner.TopRight => TopRight,
        CardQuickActionCorner.BottomLeft => BottomLeft,
        _ => BottomRight
    }) ?? Actions?.ElementAtOrDefault((int)corner) ?? "";

    public CardQuickActionSettings Clone() => new()
    {
        Version = Version, TopLeft = TopLeft, TopRight = TopRight,
        BottomLeft = BottomLeft, BottomRight = BottomRight, Actions = [.. Actions ?? []]
    };
}
