using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed record RenameDisplacedMedia(string ArchiveId, string OriginalPath, string ArchivePath,
    string? MediaId, bool HadMetadata);

/// <summary>Logical catalogue addresses only: never creates directories or moves
/// video files. Displaced identities, metadata and personal data remain separate.</summary>
public static class RenameCatalogueArchive
{
    private static string Root => Path.Combine(StorageRootService.Root, "catalogue-history");

    public static RenameDisplacedMedia Plan(string path, string? id, bool metadata)
    {
        var key = Guid.NewGuid().ToString("N");
        return new(key, Path.GetFullPath(path), Path.Combine(Root, key, Path.GetFileName(path)), id, metadata);
    }

    public static bool Valid(RenameDisplacedMedia item) => Guid.TryParseExact(item.ArchiveId, "N", out _)
        && Path.IsPathFullyQualified(item.OriginalPath)
        && string.Equals(item.ArchivePath, Path.Combine(Root, item.ArchiveId, Path.GetFileName(item.OriginalPath)), StringComparison.OrdinalIgnoreCase);

    public static (string? Id, bool Metadata) Read(SqliteConnection c, SqliteTransaction tx, string path)
    {
        using var q = c.CreateCommand(); q.Transaction = tx;
        q.CommandText = "SELECT (SELECT media_id FROM media_entities WHERE file_path=$path), EXISTS(SELECT 1 FROM media_metadata WHERE file_path=$path)";
        q.Parameters.AddWithValue("$path", path);
        using var r = q.ExecuteReader(); r.Read();
        return (r.IsDBNull(0) ? null : r.GetString(0), r.GetInt64(1) != 0);
    }

    public static bool Matches(SqliteConnection c, SqliteTransaction tx, RenameDisplacedMedia item, bool archived = false)
    {
        if (!Valid(item)) return false;
        var value = Read(c, tx, archived ? item.ArchivePath : item.OriginalPath);
        return string.Equals(value.Id, item.MediaId, StringComparison.Ordinal) && value.Metadata == item.HadMetadata;
    }

    public static IReadOnlyList<RenameDisplacedMedia> Load(string operationId)
    {
        using var c = FuzeCatalogDatabase.OpenConnection();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT archive_id,original_path,archive_path,media_id,had_metadata FROM rename_displaced_media WHERE operation_id=$op AND restored_ticks=0";
        q.Parameters.AddWithValue("$op", operationId);
        using var r = q.ExecuteReader(); var result = new List<RenameDisplacedMedia>();
        while (r.Read()) result.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4) != 0));
        return result;
    }

    public static void Archive(SqliteConnection c, SqliteTransaction tx, IReadOnlyList<RenameDisplacedMedia> items, string operationId)
    {
        if (items.Count == 0) return;
        using (var journal = c.CreateCommand())
        {
            journal.Transaction = tx;
            journal.CommandText = "SELECT 1 FROM operation_journal WHERE operation_id=$op AND operation_type='FileRename' AND state='InProgress'";
            journal.Parameters.AddWithValue("$op", operationId);
            if (journal.ExecuteScalar() is null) throw new IOException("Journal de renommage absent pour conserver l’ancienne fiche.");
        }
        foreach (var item in items)
        {
            if (!Matches(c, tx, item)) throw new IOException("L’ancienne fiche a changé depuis la préparation du renommage.");
            MoveRows(c, tx, item.OriginalPath, item.ArchivePath, item.MediaId);
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = """
                INSERT INTO rename_displaced_media(archive_id,operation_id,original_path,archive_path,media_id,had_metadata,created_ticks,restored_ticks)
                VALUES($id,$op,$old,$archive,$media,$metadata,$now,0);
                """;
            q.Parameters.AddWithValue("$id", item.ArchiveId); q.Parameters.AddWithValue("$op", operationId);
            q.Parameters.AddWithValue("$old", item.OriginalPath); q.Parameters.AddWithValue("$archive", item.ArchivePath);
            q.Parameters.AddWithValue("$media", (object?)item.MediaId ?? DBNull.Value);
            q.Parameters.AddWithValue("$metadata", item.HadMetadata ? 1 : 0); q.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            q.ExecuteNonQuery();
        }
    }

    public static void Restore(SqliteConnection c, SqliteTransaction tx, IReadOnlyList<RenameDisplacedMedia> items, string operationId)
    {
        foreach (var item in items)
        {
            if (!Matches(c, tx, item, archived: true)) throw new IOException("La fiche conservée a changé d’emplacement ; annulation à vérifier.");
            using (var guard = c.CreateCommand())
            {
                guard.Transaction = tx;
                guard.CommandText = "SELECT 1 FROM rename_displaced_media WHERE archive_id=$id AND operation_id=$op AND restored_ticks=0";
                guard.Parameters.AddWithValue("$id", item.ArchiveId); guard.Parameters.AddWithValue("$op", operationId);
                if (guard.ExecuteScalar() is null) throw new IOException("L’ancienne fiche n’est plus disponible pour cette annulation.");
            }
            MoveRows(c, tx, item.ArchivePath, item.OriginalPath, item.MediaId);
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = "UPDATE rename_displaced_media SET restored_ticks=$now WHERE archive_id=$id AND operation_id=$op AND restored_ticks=0";
            q.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks); q.Parameters.AddWithValue("$id", item.ArchiveId); q.Parameters.AddWithValue("$op", operationId);
            if (q.ExecuteNonQuery() != 1) throw new IOException("La restauration de l’ancienne fiche a changé.");
        }
    }

    private static void MoveRows(SqliteConnection c, SqliteTransaction tx, string oldPath, string newPath, string? id)
    {
        var destination = Read(c, tx, newPath);
        if (destination.Id is not null || destination.Metadata || File.Exists(newPath) || Directory.Exists(newPath))
            throw new IOException("L’emplacement de conservation de la fiche est occupé.");
        var columns = new List<string>();
        using (var schema = c.CreateCommand())
        {
            schema.Transaction = tx; schema.CommandText = "PRAGMA table_info(media_metadata)";
            using var reader = schema.ExecuteReader(); while (reader.Read()) columns.Add(reader.GetString(1));
        }
        using (var copy = c.CreateCommand())
        {
            copy.Transaction = tx;
            string Quoted(string column) => '"' + column.Replace("\"", "\"\"") + '"';
            var expressions = columns.Select(column => column switch
            {
                "file_path" => "$new",
                "payload" or "summary_payload" => $"CASE WHEN json_valid({Quoted(column)}) THEN json_set({Quoted(column)},'$.FilePath',$new) ELSE {Quoted(column)} END",
                _ => Quoted(column)
            });
            copy.CommandText = $"INSERT INTO media_metadata({string.Join(',', columns.Select(Quoted))}) SELECT {string.Join(',', expressions)} FROM media_metadata WHERE file_path=$old";
            copy.Parameters.AddWithValue("$old", oldPath); copy.Parameters.AddWithValue("$new", newPath); copy.ExecuteNonQuery();
        }
        // IDs and all ID-owned rows (profiles, history, watch state, fingerprints,
        // versions and aliases) are retained. Never use MoveMediaId's merge path.
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = """
                UPDATE media_entities SET file_path=$new WHERE media_id=$id AND file_path=$old;
                UPDATE media_cast SET file_path=$new WHERE file_path=$old;
                DELETE FROM media_metadata WHERE file_path=$old;
                """;
            q.Parameters.AddWithValue("$old", oldPath); q.Parameters.AddWithValue("$new", newPath); q.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
            q.ExecuteNonQuery();
        }
        MoveReferences(c, tx, oldPath, newPath, id, includeLibraryFiles: false);
    }

    // Called in dependency order for live files, after preserving displaced
    // rows. Locations/indexes commit with IDs, not in a later crash-prone phase.
    public static IReadOnlyList<string> MoveReferences(SqliteConnection c, SqliteTransaction tx,
        string oldPath, string newPath, string? id, bool includeLibraryFiles)
    {
        var keys = new List<string>();
        if (includeLibraryFiles)
        {
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = "SELECT DISTINCT library_key FROM library_files WHERE file_path=$old OR file_path=$new";
            q.Parameters.AddWithValue("$old", oldPath); q.Parameters.AddWithValue("$new", newPath);
            using var r = q.ExecuteReader(); while (r.Read()) keys.Add(r.GetString(0));
        }
        // Keep durable playlist payloads consistent with their normalized rows.
        var playlists = new List<(string Id, string Payload)>();
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT playlist_id,payload FROM custom_playlists WHERE playlist_id IN (SELECT playlist_id FROM playlist_media WHERE location=$old OR media_id=$id)";
            q.Parameters.AddWithValue("$old", oldPath); q.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
            using var r = q.ExecuteReader(); while (r.Read()) playlists.Add((r.GetString(0), r.GetString(1)));
        }
        foreach (var playlist in playlists)
        {
            var node = JsonNode.Parse(playlist.Payload);
            if (!Remap(node, oldPath, newPath)) continue;
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = "UPDATE custom_playlists SET payload=$payload WHERE playlist_id=$id";
            q.Parameters.AddWithValue("$payload", node!.ToJsonString()); q.Parameters.AddWithValue("$id", playlist.Id); q.ExecuteNonQuery();
        }
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = """
                UPDATE media_progress SET location=$new WHERE location=$old OR media_id=$id;
                UPDATE playlist_media SET location=$new WHERE location=$old OR media_id=$id;
                DELETE FROM library_recent_baseline WHERE file_path=$new AND library_key IN (SELECT library_key FROM library_recent_baseline WHERE file_path=$old);
                UPDATE library_recent_baseline SET file_path=$new WHERE file_path=$old;
                """;
            if (includeLibraryFiles) q.CommandText += """
                DELETE FROM library_files WHERE file_path=$new AND library_key IN (SELECT library_key FROM library_files WHERE file_path=$old);
                UPDATE library_files SET file_path=$new WHERE file_path=$old;
                """;
            q.Parameters.AddWithValue("$old", oldPath); q.Parameters.AddWithValue("$new", newPath); q.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
            q.ExecuteNonQuery();
        }
        return keys;
    }

    public static void RefreshIndexes(SqliteConnection c, SqliteTransaction tx, IEnumerable<string> keys)
    {
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = """
                UPDATE library_indexes SET files_json=(SELECT json_group_array(file_path) FROM
                    (SELECT file_path FROM library_files WHERE library_key=$key ORDER BY ordinal)),updated_ticks=$now WHERE library_key=$key;
                """;
            q.Parameters.AddWithValue("$key", key); q.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks); q.ExecuteNonQuery();
        }
    }

    private static bool Remap(JsonNode? node, string oldPath, string newPath)
    {
        var changed = false;
        if (node is JsonObject obj)
            foreach (var pair in obj.ToArray())
            {
                if (pair.Key == "MediaPaths" && pair.Value is JsonArray paths)
                    for (var index = 0; index < paths.Count; index++)
                        if (paths[index] is JsonValue path && path.TryGetValue<string>(out var location) && string.Equals(location, oldPath, StringComparison.OrdinalIgnoreCase))
                        { paths[index] = newPath; changed = true; }
                if ((pair.Key is "Path" or "Location" or "FilePath") && pair.Value is JsonValue value &&
                    value.TryGetValue<string>(out var text) && string.Equals(text, oldPath, StringComparison.OrdinalIgnoreCase))
                { obj[pair.Key] = newPath; changed = true; }
                else changed |= Remap(pair.Value, oldPath, newPath);
            }
        else if (node is JsonArray array) foreach (var item in array) changed |= Remap(item, oldPath, newPath);
        return changed;
    }
}
