using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Transient presentation state for the selected library. Durable media data
/// is read through MediaRepository; these collections are never persisted
/// back as an authority over that repository.
/// </summary>
internal sealed class LibraryViewModel
{
    public MediaLibraryData? CurrentLibrary { get; set; }
    public string[] AllFiles { get; set; } = [];
    public IReadOnlyDictionary<string, TmdbMediaMetadata> MetadataByFile
    {
        get; set;
    } = new Dictionary<string, TmdbMediaMetadata>(
        StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, TmdbMediaMetadata> FullMetadataByFile { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CustomPlaylistData> EmbeddedPlaylists { get; } =
        new(StringComparer.OrdinalIgnoreCase);
}
