using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed record OrganizationEpisodeDetails(string Path, string SourceIdentity, int SeriesId,
    int Season, int Episode, int TmdbId, string Name, string Overview, string AirDate,
    int? RuntimeMinutes, string? StillLocalPath, bool StillResolved);

/// <summary>Disposable presentation cache. Never writes catalogue associations or user state.</summary>
internal static class SeriesOrganizationDetailsStore
{
    private sealed record Document(int Version, string Key, string Fingerprint, string Language,
        bool Complete, OrganizationEpisodeDetails[] Episodes);
    private sealed record Snapshot(Document Data, SeriesOrganizationOptions Owner,
        Dictionary<string, OrganizationEpisodeDetails> ByPath);
    private static readonly object Gate = new();
    private static Dictionary<string, Snapshot> _snapshots = new(StringComparer.Ordinal);
    private static long _revision;
    internal static long Revision => Interlocked.Read(ref _revision);
    private static string DirectoryPath => System.IO.Path.Combine(StorageRootService.MetadataRoot, "series-organization-details");

    private static HashSet<string> ProtectedImages()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Volatile.Read(ref _snapshots))
            if (SeriesOrganizationStore.Get(pair.Key) is { } current &&
                (ReferenceEquals(current, pair.Value.Owner) || Fingerprint(current) == pair.Value.Data.Fingerprint))
                foreach (var row in pair.Value.Data.Episodes)
                    if (!string.IsNullOrWhiteSpace(row.StillLocalPath)) result.Add(System.IO.Path.GetFullPath(row.StillLocalPath));
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT poster_path, backdrop_path,
                json_extract(CASE WHEN json_valid(payload) THEN payload ELSE '{}' END, '$.EpisodeStillLocalPath')
            FROM media_metadata WHERE poster_path LIKE '%organization-%' OR backdrop_path LIKE '%organization-%'
                OR payload LIKE '%organization-%';
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            for (var column = 0; column < 3; column++)
                if (!reader.IsDBNull(column) && !string.IsNullOrWhiteSpace(reader.GetString(column)))
                    result.Add(System.IO.Path.GetFullPath(reader.GetString(column)));
        return result;
    }
    internal static string KeyHash(string key) => Hash(key);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Fingerprint(SeriesOrganizationOptions options) => Hash(JsonSerializer.Serialize(new
    {
        options.PreserveEpisodeNumbers,
        Folders = options.Folders.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
        options.Reference
    }));
    internal static string ImagePrefix(string key, SeriesOrganizationOptions options) =>
        "organization-" + KeyHash(key) + "-" + Fingerprint(options) + "-";
    internal static string SourceIdentity(TmdbMediaMetadata metadata) =>
        SourceIdentity(metadata.MediaType, metadata.SeriesTmdbId, metadata.TmdbId, metadata.SeasonNumber, metadata.EpisodeNumber);
    internal static string SourceIdentity(string mediaType, int? seriesId, int? tmdbId, int? season, int? episode) =>
        $"{mediaType}:{seriesId}:{tmdbId}:{season}:{episode}";

    internal static void Load()
    {
        if (!System.IO.Directory.Exists(DirectoryPath)) return;
        foreach (var file in System.IO.Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (new FileInfo(file).Length > 16 * 1024 * 1024) continue;
                var data = JsonSerializer.Deserialize<Document>(File.ReadAllText(file));
                if (data is not { Version: 1, Episodes: not null } || data.Key is null || data.Episodes.Length > 50000 ||
                    SeriesOrganizationStore.Get(data.Key) is not { } owner || data.Fingerprint != Fingerprint(owner) ||
                    System.IO.Path.GetFileName(file) != KeyHash(data.Key) + "-" + data.Fingerprint + ".json" ||
                    data.Episodes.Any(item => item is null || string.IsNullOrWhiteSpace(item.Path) ||
                        item.SeriesId <= 0 || item.Season < 0 || item.Episode < 0 || item.TmdbId <= 0)) continue;
                Publish(data, owner);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_LOAD_FAILED", error.GetType().Name); }
        }
    }

    private static void Publish(Document data, SeriesOrganizationOptions owner)
    {
        var updated = new Dictionary<string, Snapshot>(_snapshots, StringComparer.Ordinal)
        {
            [data.Key] = new(data, owner, data.Episodes.GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase))
        };
        Volatile.Write(ref _snapshots, updated);
        Interlocked.Increment(ref _revision);
    }

    internal static OrganizationEpisodeDetails[] Read(string key, SeriesOrganizationOptions owner) =>
        Volatile.Read(ref _snapshots).TryGetValue(key, out var snapshot) && ReferenceEquals(snapshot.Owner, owner)
            ? snapshot.Data.Episodes : [];

    internal static string? ApprovedPlaybackName(string key, SeriesOrganizationOptions owner,
        SeriesOrganizationMember member, string sourceIdentity, int seriesId)
    {
        // The stored name belongs to this exact file, original association and
        // approved destination. A stale snapshot cannot lend another title.
        if (!ReferenceEquals(SeriesOrganizationStore.Get(key), owner) ||
            !Volatile.Read(ref _snapshots).TryGetValue(key, out var snapshot) ||
            !snapshot.ByPath.TryGetValue(member.Source.Path, out var row) ||
            row.SourceIdentity != sourceIdentity || row.SeriesId != seriesId ||
            row.TmdbId != member.TargetEpisodeId ||
            row.Season != member.Assignment.Season || row.Episode != member.Assignment.Episode) return null;
        return EpisodeTitleResolver.NormalizeName(row.Name, row.Episode);
    }

    internal static bool IsComplete(string key, SeriesOrganizationOptions owner, string language) =>
        Volatile.Read(ref _snapshots).TryGetValue(key, out var snapshot) && ReferenceEquals(snapshot.Owner, owner) &&
        snapshot.Data.Complete && snapshot.Data.Language == language && snapshot.Data.Episodes.All(item =>
            item.StillResolved && (item.StillLocalPath is null || File.Exists(item.StillLocalPath)));

    internal static TmdbMediaMetadata? Apply(string key, SeriesOrganizationOptions owner, string path, TmdbMediaMetadata original,
        int? expectedSeason = null, int? expectedEpisode = null)
    {
        if (!ReferenceEquals(SeriesOrganizationStore.Get(key), owner) ||
            !Volatile.Read(ref _snapshots).TryGetValue(key, out var snapshot) || !ReferenceEquals(snapshot.Owner, owner) ||
            !snapshot.ByPath.TryGetValue(path, out var details) || details.SourceIdentity != SourceIdentity(original) ||
            owner.Reference is not null && (details.Season != expectedSeason || details.Episode != expectedEpisode)) return null;
        var copy = original.CreateSynchronizationSnapshot();
        if (!original.UserEditedFields.HasFlag(TmdbMediaEditedFields.DisplayTitle))
        {
            copy.SecondaryText = details.Name;
            if (original.SeasonNumber != details.Season || original.EpisodeNumber != details.Episode) copy.DisplayTitle = string.Empty;
        }
        if (!original.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview)) copy.Overview = details.Overview;
        copy.EpisodeAirDate = details.AirDate;
        copy.RuntimeMinutes ??= details.RuntimeMinutes;
        copy.EpisodeStillLocalPath = details.StillLocalPath;
        copy.EpisodeStillResolved = details.StillResolved;
        return copy; // Canonical IDs, numbering, custom fields and paths remain intact.
    }

    internal static void Rebind(string key, SeriesOrganizationOptions previous, SeriesOrganizationOptions current,
        IReadOnlyDictionary<string, string> moves, IReadOnlyDictionary<string, string> identities)
    {
        var old = Volatile.Read(ref _snapshots).GetValueOrDefault(key);
        if (old is null || !ReferenceEquals(old.Owner, previous)) return;
        var approved = current.Tracking?.Members.Where(member => member.Present).GroupBy(member => member.Assignment.Path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var rows = old.Data.Episodes.Select(row => moves.TryGetValue(row.Path, out var path) ? row with { Path = path } : row)
            .Where(row => current.Reference is null || approved?.GetValueOrDefault(row.Path) is { } member &&
                member.TargetEpisodeId == row.TmdbId && member.Assignment.Season == row.Season && member.Assignment.Episode == row.Episode)
            .Select(row => identities.TryGetValue(row.Path, out var identity) && current.Reference is not null
                ? row with { SourceIdentity = identity } : row)
            .GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.Last()).ToArray();
        Save(key, current, old.Data.Language, rows, complete: false);
    }

    internal static bool Save(string key, SeriesOrganizationOptions owner, string language,
        IEnumerable<OrganizationEpisodeDetails> episodes, bool complete)
    {
        lock (Gate)
        {
            return SeriesOrganizationStore.WhileCurrent(key, owner, () =>
            {
                var fingerprint = Fingerprint(owner);
                var data = new Document(1, key, fingerprint, language, complete, episodes.ToArray());
                System.IO.Directory.CreateDirectory(DirectoryPath);
                var file = System.IO.Path.Combine(DirectoryPath, KeyHash(key) + "-" + fingerprint + ".json");
                var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    var json = JsonSerializer.Serialize(data);
                    if (Encoding.UTF8.GetByteCount(json) > 16 * 1024 * 1024) throw new InvalidDataException("Organization details cache exceeds its size budget.");
                    File.WriteAllText(temporary, json);
                    File.Move(temporary, file, overwrite: true);
                    Publish(data, owner);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            });
        }
    }

    // Maintenance only, after retired producers have stopped. Delete this feature's
    // exact cache namespace; never shared TMDB images, videos, or canonical metadata.
    internal static void CleanRetired(string key)
    {
        lock (Gate)
        {
            var current = SeriesOrganizationStore.Get(key);
            SeriesOrganizationStore.WhileCurrent(key, current, () =>
            {
            HashSet<string>? protectedImages = null;
            var keep = current is null ? null : Fingerprint(current);
            var hash = KeyHash(key);
            var removed = 0;
            void DeleteOwned(string file, bool image = false)
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return;
                if (image && (protectedImages ??= ProtectedImages()).Contains(System.IO.Path.GetFullPath(file))) return;
                File.Delete(file); removed++;
            }
            if (System.IO.Directory.Exists(DirectoryPath))
                foreach (var file in System.IO.Directory.EnumerateFiles(DirectoryPath, hash + "-*", SearchOption.TopDirectoryOnly))
                    if (keep is null || System.IO.Path.GetFileName(file) != hash + "-" + keep + ".json") DeleteOwned(file);
            var images = FuzeStoragePaths.ImagesDirectory;
            var prefix = "organization-" + hash + "-";
            if (System.IO.Directory.Exists(images))
                foreach (var file in System.IO.Directory.EnumerateFiles(images, prefix + "*", SearchOption.TopDirectoryOnly))
                    if (keep is null || !System.IO.Path.GetFileName(file).StartsWith(prefix + keep + "-", StringComparison.Ordinal)) DeleteOwned(file, image: true);
            if (_snapshots.TryGetValue(key, out var snapshot) && !ReferenceEquals(snapshot.Owner, current))
            {
                var updated = new Dictionary<string, Snapshot>(_snapshots, StringComparer.Ordinal);
                updated.Remove(key); Volatile.Write(ref _snapshots, updated); Interlocked.Increment(ref _revision);
            }
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_DETAILS_CLEANED", $"profile={hash} cache_files_removed={removed} active={current is not null}");
            });
        }
    }

    internal static void CleanOrphans()
    {
        var keys = Volatile.Read(ref _snapshots).Keys.Concat(SeriesOrganizationStore.Snapshot().Select(item => item.Key)).ToHashSet();
        // Retired documents survive a crash/exit and carry the original key.
        if (System.IO.Directory.Exists(DirectoryPath))
            foreach (var file in System.IO.Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
                try
                {
                    if (new FileInfo(file).Length > 16 * 1024 * 1024) continue;
                    var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(file));
                    if (document?.Key is { } key && System.IO.Path.GetFileName(file).StartsWith(KeyHash(key) + "-", StringComparison.Ordinal)) keys.Add(key);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        foreach (var key in keys) CleanRetired(key);
        // If exit/crash happened between document and image deletion, no document
        // remains to recover its key. Recognize only our exact hashed namespace.
        var imageRoot = FuzeStoragePaths.ImagesDirectory;
        if (!System.IO.Directory.Exists(imageRoot)) return;
        lock (Gate)
        {
            SeriesOrganizationStore.WithSnapshot(profiles =>
            {
                var active = profiles.Select(pair => ImagePrefix(pair.Key, pair.Value)).ToArray();
                HashSet<string>? protectedImages = null;
                foreach (var image in System.IO.Directory.EnumerateFiles(imageRoot, "organization-*", SearchOption.TopDirectoryOnly))
                {
                    var name = System.IO.Path.GetFileName(image);
                    if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^organization-[0-9A-F]{64}-[0-9A-F]{64}-") ||
                        active.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) ||
                        (protectedImages ??= ProtectedImages()).Contains(System.IO.Path.GetFullPath(image)) ||
                        File.GetAttributes(image).HasFlag(FileAttributes.ReparsePoint)) continue;
                    File.Delete(image);
                }
            });
        }
    }
}
