using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Single mutation boundary for the repository's live playlist collection.
/// Dialogs and card refreshes are presentation concerns left to MainWindow.
/// </summary>
internal sealed class PlaylistService(MediaRepository repository)
{
    public IReadOnlyList<CustomPlaylistData> Playlists =>
        repository.LivePlaylists;

    public void ReplaceAll(IEnumerable<CustomPlaylistData> playlists)
    {
        var snapshot = playlists.ToArray();
        repository.LivePlaylists.Clear();
        repository.LivePlaylists.AddRange(snapshot);
    }

    public void Add(CustomPlaylistData playlist) =>
        repository.LivePlaylists.Add(playlist);

    public void Insert(int index, CustomPlaylistData playlist) =>
        repository.LivePlaylists.Insert(
            Math.Clamp(index, 0, repository.LivePlaylists.Count), playlist);

    public bool Remove(CustomPlaylistData playlist) =>
        repository.LivePlaylists.Remove(playlist);

    public int RemoveByIds(IReadOnlySet<string> ids) =>
        repository.LivePlaylists.RemoveAll(playlist => ids.Contains(playlist.Id));

    public bool IsAccessibleFromLibrary(CustomPlaylistData playlist,
        IReadOnlyCollection<MediaLibraryData> libraries) =>
        playlist.ShowInLibrary &&
        !string.IsNullOrWhiteSpace(playlist.LibraryName) &&
        libraries.Any(library => string.Equals(library.Name,
            playlist.LibraryName, StringComparison.OrdinalIgnoreCase));

    public CustomPlaylistData[] GetUnassociated(
        IReadOnlyCollection<MediaLibraryData> libraries)
    {
        var names = libraries.Where(library =>
                !string.IsNullOrWhiteSpace(library.Name))
            .Select(library => library.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return repository.LivePlaylists.Where(playlist =>
            !playlist.ShowInLibrary ||
            string.IsNullOrWhiteSpace(playlist.LibraryName) ||
            !names.Contains(playlist.LibraryName)).ToArray();
    }

    public void Assign(CustomPlaylistData playlist, string libraryName,
        DateTime modifiedUtc)
    {
        playlist.LibraryName = libraryName;
        playlist.ShowInLibrary = true;
        playlist.ModifiedUtc = modifiedUtc;
    }

    public void AssignBatch(
        IReadOnlyDictionary<CustomPlaylistData, string> assignments)
    {
        var modifiedUtc = DateTime.UtcNow;
        foreach (var (playlist, libraryName) in assignments)
            Assign(playlist, libraryName, modifiedUtc);
    }
}
