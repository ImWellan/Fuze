namespace FusePlayer.Models;

// A null choice inherits the next level. Values are language tags or explicit
// subtitle modes, never transient mpv track IDs.
public sealed record SeriesTrackPreference(string? Audio = null, string? Subtitles = null);
