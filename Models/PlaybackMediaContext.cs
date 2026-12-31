namespace FusePlayer.Models;

/// <summary>A complete, immutable local identity, replaced for every media
/// transition. SeriesId is the persistent TMDB series identity, not a queue ID.
/// No metadata, image or player request is needed to display this context.</summary>
public sealed record PlaybackMediaContext(
    string MediaId,
    int? SeriesId,
    string SeriesTitle,
    int? SeasonNumber,
    int? EpisodeNumber,
    string EpisodeTitle,
    string DisplayTitle,
    string FilePath,
    string TitleSource,
    bool LocalLookupSucceeded = true)
{
    public bool IsEpisode => EpisodeNumber is >= 0;
    internal string? CatalogEpisodeIdentity { get; init; }
    internal bool HasEditedEpisodeTitle { get; init; }
    public string? MovieMetadataPath { get; init; }
    public string? MovieWorkId { get; init; }
    public bool HasCatalogMovieTitle => MovieMetadataPath is not null &&
        TitleSource is "sql.movie.canonical_title" or "sql.movie.display_title";
}
