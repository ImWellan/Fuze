namespace FusePlayer.Models;

/// <summary>Independent presentation preferences. Missing settings keep disclosure enabled.</summary>
public sealed record TextDisclosureSettings
{
    public bool MediaSynopsisEnabled { get; init; } = true;
    public bool ActorBiographyEnabled { get; init; } = true;
}
