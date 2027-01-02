using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

internal enum OriginalPlayback { Normal, SkipWatched, Skip, Ask }

// A link refers to two real library entries. Never assign a synthetic episode
// number, create a second catalogue row or store a second playback position.
internal sealed record EpisodeAddress(string Library, string Path, string Series, string Number);
internal sealed record EpisodeLink(Guid Id, EpisodeAddress After, EpisodeAddress[] Sources,
    OriginalPlayback Policy, bool Enabled = true);

internal static class EpisodeLinkStore
{
    private static readonly object Gate = new();
    private static EpisodeLink[] _links = [];
    private static bool _failed;
    internal static EpisodeLink[] Snapshot => Volatile.Read(ref _links);
    private static string Location => Path.Combine(StorageRootService.ConfigRoot, "episode-links.json");

    private static bool Valid(EpisodeAddress? item) =>
        item is not null && !string.IsNullOrWhiteSpace(item.Library) &&
        !string.IsNullOrWhiteSpace(item.Path) && Path.IsPathFullyQualified(item.Path) &&
        !string.IsNullOrWhiteSpace(item.Series) && !string.IsNullOrWhiteSpace(item.Number);

    private static bool Valid(EpisodeLink[] items) =>
        items.All(link => link is not null && link.Id != Guid.Empty && Valid(link.After) &&
            Enum.IsDefined(link.Policy) && link.Sources is { Length: > 0 } &&
            link.Sources.All(item => Valid(item) && !string.Equals(item.Path, link.After.Path, StringComparison.OrdinalIgnoreCase))) &&
        items.DistinctBy(link => link.Id).Count() == items.Length &&
        items.SelectMany(link => link.Sources).DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Count() ==
            items.Sum(link => link.Sources.Length);

    internal static void Load()
    {
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(Location);
                if (!file.Exists) return;
                if (file.Length > 8 * 1024 * 1024) throw new InvalidDataException();
                var links = JsonSerializer.Deserialize<EpisodeLink[]>(File.ReadAllBytes(file.FullName));
                if (links is null || !Valid(links)) throw new InvalidDataException();
                Volatile.Write(ref _links, links);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
            {
                _failed = true; // Do not overwrite an unreadable profile.
            }
        }
    }

    internal static void Save(EpisodeLink[] expected, EpisodeLink[] updated)
    {
        lock (Gate)
        {
            if (_failed || !ReferenceEquals(expected, Snapshot) || !Valid(updated)) throw new InvalidDataException();
            var data = JsonSerializer.SerializeToUtf8Bytes(updated);
            if (data.Length > 8 * 1024 * 1024) throw new InvalidDataException();
            Directory.CreateDirectory(StorageRootService.ConfigRoot);
            var file = Location;
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, file, true);
                Volatile.Write(ref _links, updated);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
