using FusePlayer.Models;

namespace FusePlayer.Services;

[Flags]
internal enum LibraryContentKinds { None = 0, Movies = 1, Series = 2, Other = 4, Mixed = Movies | Series }
internal enum LibraryMediaKind { Unknown, Movie, Series }
internal readonly record struct LibraryMediaTypeResolution(LibraryMediaKind Kind, string Origin, bool Mismatch);

/// <summary>Shared library capabilities. Presentation uses established metadata only.</summary>
internal static class LibraryMediaTypePolicy
{
    internal static string Normalize(string? type) => type?.Trim().ToLowerInvariant() ?? string.Empty;

    internal static LibraryContentKinds ContentKinds(string? type) => Normalize(type) switch
    {
        "movie" or "film" or "films" or "animated-movie" or "documentary" => LibraryContentKinds.Movies,
        "tv" or "television" or "series" or "anime" or "other-series" => LibraryContentKinds.Series,
        "other-video" or "mixed" or "mixed-video" => LibraryContentKinds.Mixed,
        _ => LibraryContentKinds.Other
    };

    internal static bool SupportsTmdb(string? type) =>
        (ContentKinds(type) & LibraryContentKinds.Mixed) != 0;

    internal static string EditorKey(string? type) => Normalize(type) switch
    {
        "film" or "films" => "movie",
        "television" => "tv",
        "series" => "other-series",
        _ => Normalize(type)
    };

    internal static LibraryMediaKind MetadataKind(TmdbMediaMetadata? metadata) => Normalize(metadata?.MediaType) switch
    {
        "movie" => LibraryMediaKind.Movie,
        "tv" or "episode" or "season" => LibraryMediaKind.Series,
        _ => LibraryMediaKind.Unknown
    };

    internal static LibraryMediaTypeResolution Resolve(string? libraryType, TmdbMediaMetadata? metadata)
    {
        var configured = ContentKinds(libraryType);
        var established = MetadataKind(metadata);
        if (configured == LibraryContentKinds.Movies)
            return new(LibraryMediaKind.Movie, "configured-library:movie",
                established == LibraryMediaKind.Series || metadata?.SeriesTmdbId is > 0);
        // An explicitly identified movie stays a movie even in a series scope.
        if (established == LibraryMediaKind.Movie)
            return new(established, "media:movie", configured == LibraryContentKinds.Series || metadata?.SeriesTmdbId is > 0);
        if (established == LibraryMediaKind.Series)
            return new(established, "media:tmdb-type", false);
        return configured == LibraryContentKinds.Series
            ? new(LibraryMediaKind.Series, "configured-library:series", false)
            : new(LibraryMediaKind.Unknown, "no-established-media-type", false);
    }
}
