using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Current configuration + persistent membership, without disk traversal.</summary>
internal sealed class HealthLibraryScope
{
    internal required HealthRepositorySnapshot Data { get; init; }
    internal required IReadOnlyList<FuzeHealthIssue> Orphans { get; init; }

    internal static HealthLibraryScope Build(HealthRepositorySnapshot source,
        IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        var current = libraries.GroupBy(LibraryIndexStore.GetLibraryKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Link(string path, string key)
        {
            if (string.IsNullOrWhiteSpace(path) || !current.ContainsKey(key)) return;
            if (!paths.TryGetValue(path, out var values)) paths[path] = values = new(StringComparer.OrdinalIgnoreCase);
            values.Add(key);
        }
        foreach (var row in source.LibraryFiles) Link(row.Path, row.LibraryKey);
        foreach (var row in source.Baselines) Link(row.Path, row.LibraryKey);
        var aliases = source.Aliases.ToDictionary(row => row.OldMediaId, row => row.MediaId, StringComparer.OrdinalIgnoreCase);
        string CanonicalId(string id)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (aliases.TryGetValue(id, out var replacement))
            {
                if (!visited.Add(id)) return "";
                id = replacement;
            }
            return id;
        }
        var byIdentity = source.Baselines.Where(row => current.ContainsKey(row.LibraryKey) && row.MediaId.Length > 0)
            .GroupBy(row => CanonicalId(row.MediaId), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.Select(row => row.LibraryKey).Distinct().ToArray(),
                StringComparer.OrdinalIgnoreCase);
        foreach (var row in source.Entities)
            foreach (var key in byIdentity.GetValueOrDefault(CanonicalId(row.MediaId)) ?? []) Link(row.Path, key);

        // An already persisted medium under a currently configured root is
        // legitimate even before its library index has finished updating.
        var roots = current.SelectMany(pair => (pair.Value.Folders ?? [])
            .Select(path => (Path: Normalize(path), Key: pair.Key, Folder: true))
            .Concat((pair.Value.Files ?? []).Select(path => (Path: Normalize(path), Key: pair.Key, Folder: false))))
            .Where(root => root.Path.Length > 0).ToArray();
        var references = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Reference(string path, string reason)
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
            if (!references.TryGetValue(path, out var reasons)) references[path] = reasons = [];
            reasons.Add(reason);
        }
        foreach (var row in source.Entities) Reference(row.Path, "Identité média persistante");
        foreach (var row in source.Metadata) Reference(row.Path, "Métadonnées locales");
        foreach (var row in source.LibraryFiles) Reference(row.Path, "Ancien index de médiathèque");
        foreach (var row in source.Baselines) Reference(row.Path, "Historique d’identité / de chemin");
        foreach (var row in source.Progress) Reference(row.Path, "Progression persistante");
        foreach (var row in source.Cast) Reference(row.Path, "Relation média / acteur");
        foreach (var row in source.PlaylistMedia) Reference(row.Path, "Relation de playlist");
        foreach (var path in references.Keys)
        {
            token.ThrowIfCancellationRequested();
            var normalized = Normalize(path);
            if (normalized.Length == 0) continue;
            foreach (var root in roots)
                if (normalized.Equals(root.Path, StringComparison.OrdinalIgnoreCase) || root.Folder &&
                    normalized.StartsWith(root.Path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)) Link(path, root.Key);
        }
        var entities = source.Entities.Where(row => paths.ContainsKey(row.Path)).ToArray();
        var ids = entities.Select(row => row.MediaId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool InScopeIdentity(string? id)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!string.IsNullOrWhiteSpace(id) && visited.Add(id))
            {
                if (ids.Contains(id)) return true;
                id = aliases.GetValueOrDefault(id);
            }
            return false;
        }
        var relations = source.PlaylistMedia.Where(row => paths.ContainsKey(row.Path) || InScopeIdentity(row.MediaId)).ToArray();
        var migratedPaths = relations.Where(row => InScopeIdentity(row.MediaId)).Select(row => row.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var playlistIds = relations.Select(row => row.PlaylistId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var libraryNames = current.Values.Select(library => library.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var playlistNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var playlistLibraries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in source.Playlists)
        {
            try
            {
                var playlist = JsonSerializer.Deserialize<CustomPlaylistData>(row.Payload);
                if (playlist is null) continue;
                playlistNames[row.Id] = playlist.Name;
                if (!string.IsNullOrWhiteSpace(playlist.LibraryName)) playlistLibraries[row.Id] = playlist.LibraryName;
                if (libraryNames.Contains(playlist.LibraryName ?? "")) playlistIds.Add(row.Id);
            }
            catch (JsonException) { /* An invalid playlist is retained for catalogue diagnosis. */ playlistIds.Add(row.Id); }
        }
        var metadata = source.Metadata.Where(row => paths.ContainsKey(row.Path)).ToArray();
        var cast = source.Cast.Where(row => paths.ContainsKey(row.Path)).ToArray();
        var people = cast.Select(row => row.PersonId).ToHashSet();
        var entitiesByPath = source.Entities.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var titles = source.Metadata.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Title, StringComparer.OrdinalIgnoreCase);
        var oldLibraries = source.LibraryFiles.Concat(source.Baselines.Select(row => new HealthLibraryFile(row.LibraryKey, row.Path)))
            .Where(row => !current.ContainsKey(row.LibraryKey)).GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => row.LibraryKey).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        var oldPlaylists = source.PlaylistMedia.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => playlistNames.GetValueOrDefault(row.PlaylistId, "Playlist non disponible"))
                .Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        var oldLibraryNames = source.PlaylistMedia.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => playlistLibraries.GetValueOrDefault(row.PlaylistId, ""))
                .Where(name => name.Length > 0 && !libraryNames.Contains(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var oldIds = source.Baselines.Select(row => (row.Path, row.MediaId))
            .Concat(source.Progress.Select(row => (row.Path, MediaId: row.MediaId ?? "")))
            .Concat(source.PlaylistMedia.Select(row => (row.Path, MediaId: row.MediaId ?? "")))
            .Where(row => row.MediaId.Length > 0).GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => row.MediaId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var orphans = new List<FuzeHealthIssue>();
        foreach (var (path, reasons) in references.Where(pair => !paths.ContainsKey(pair.Key)))
        {
            token.ThrowIfCancellationRequested();
            // A migrated playlist path is still attached to its current stable
            // identity; it must not turn into a false orphan or missing medium.
            if (reasons.Count == 1 && reasons.Contains("Relation de playlist") &&
                migratedPaths.Contains(path)) continue;
            var knownIds = oldIds.GetValueOrDefault(path) ?? [];
            var entityId = entitiesByPath.GetValueOrDefault(path)?.MediaId ?? (knownIds.Length == 1 ? knownIds[0] : "");
            var title = titles.GetValueOrDefault(path);
            var signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("health-library-orphan|" + entityId + "|" + path)));
            orphans.Add(new FuzeHealthIssue(signature, "library-reference-orphan",
                oldLibraries.ContainsKey(path) ? FuzeHealthCategory.Libraries : FuzeHealthCategory.Database,
                FuzeHealthSeverity.Information, "Référence orpheline — aucune médiathèque associée",
                "Cette référence interne n’appartient à aucune médiathèque actuelle. Le fichier ou dossier externe n’a pas été inspecté.\n" +
                "Origine : " + string.Join(", ", reasons) +
                (oldLibraryNames.TryGetValue(path, out var previousNames) && previousNames.Length > 0
                    ? "\nAncienne médiathèque : " + string.Join(", ", previousNames) : "") +
                (oldPlaylists.TryGetValue(path, out var playlists) ? "\nPlaylists enregistrées : " + string.Join(", ", playlists) : ""),
                entityId, path, EntityLabel: string.IsNullOrWhiteSpace(title) ? "Ancienne référence du catalogue" : title,
                Association: string.IsNullOrWhiteSpace(title) ? "Ancienne entrée persistante" : title,
                TechnicalDetails: (oldLibraries.TryGetValue(path, out var keys) ? "Anciens index de médiathèque : " + string.Join(", ", keys) : "") +
                    (knownIds.Length > 0 ? "\nMedia ID enregistrés : " + string.Join(", ", knownIds) : "")));
        }
        return new HealthLibraryScope
        {
            Orphans = orphans,
            Data = source with
            {
                Entities = entities, Metadata = metadata,
                LibraryFiles = paths.SelectMany(pair => pair.Value.Select(key => new HealthLibraryFile(key, pair.Key))).ToArray(),
                Baselines = source.Baselines.SelectMany(row => paths.TryGetValue(row.Path, out var keys)
                    ? keys.Select(key => row with { LibraryKey = key }) : []).Distinct().ToArray(),
                Playlists = source.Playlists.Where(row => playlistIds.Contains(row.Id)).ToArray(), PlaylistMedia = relations,
                Cast = cast, People = source.People.Where(row => people.Contains(row.PersonId)).ToArray(),
                PersonSources = (source.PersonSources ?? []).Where(row => people.Contains(row.PersonId)).ToArray(),
                Progress = source.Progress.Where(row => paths.ContainsKey(row.Path) || InScopeIdentity(row.MediaId)).ToArray()
            }
        };
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path).TrimEnd('\\', '/') : ""; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }
}
