namespace FusePlayer.Services;

/// <summary>Shared semantic zoning for built-in layouts, also used by layout checks.</summary>
public static class PlayerBarCommandLayout
{
    public static IReadOnlyList<string> PrimaryTransport { get; } = Array.AsReadOnly(
        new[] { "previous", "rewind", "play", "forward", "next" });
    public static IReadOnlyList<string> Leading { get; } = Array.AsReadOnly(
        new[] { "playlist", "screenshot", "pan", "shuffle", "repeat", "title", "elapsed_time", "quit" });
    public static IReadOnlyList<string> Secondary { get; } = Array.AsReadOnly(
        new[] { "duration_time", "sync", "audio", "subtitles", "speed", "mute", "volume", "fullscreen", "options-bar" });
    public static IEnumerable<string> All => Leading.Concat(PrimaryTransport).Concat(Secondary);

    public static bool IsTransportAdjacent(string id) =>
        string.Equals(id, "elapsed_time", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, "quit", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, "duration_time", StringComparison.OrdinalIgnoreCase);

    public static PlayerCommandZone ZoneForBuiltIn(string id) =>
        PrimaryTransport.Contains(id, StringComparer.OrdinalIgnoreCase) ? PlayerCommandZone.Center :
        Leading.Contains(id, StringComparer.OrdinalIgnoreCase) || string.Equals(id, "timeline", StringComparison.OrdinalIgnoreCase)
            ? PlayerCommandZone.Left : PlayerCommandZone.Right;
}
