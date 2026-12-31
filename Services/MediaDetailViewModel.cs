using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Keeps the identity and local detail/season/person data stable while
/// secondary metadata arrives. WPF controls are owned by MainWindow only.
/// </summary>
internal sealed class MediaDetailViewModel
{
    public string? CurrentPath { get; set; }
    public TmdbMediaMetadata? CurrentMetadata { get; set; }
    public int? SelectedSeasonNumber { get; set; }
    public bool EpisodesPageVisible { get; set; }
    public int EpisodesSeriesId { get; set; }
    public IReadOnlyList<TmdbSeriesSeasonMetadata> Seasons { get; set; } = [];
    public IReadOnlyList<TmdbSeriesSeasonMetadata> TotalSeasons { get; set; } = [];
    public int PersonTmdbId { get; set; }
    public IReadOnlyList<TmdbKnownForMetadata> PersonKnownFor { get; set; } = [];
    public IReadOnlyList<TmdbPersonCreditMetadata> PersonCredits { get; set; } = [];
    public Dictionary<string, TmdbMediaMetadata> StableMetadataByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> MetadataHydrationPaths { get; } =
        new(StringComparer.OrdinalIgnoreCase);
}
