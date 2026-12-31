using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record HealthMetadataRemoval(CatalogueFileScope Scope, string Signature);

public sealed partial class MediaRepository
{
    internal HealthMetadataRemoval PrepareHealthMetadataRemoval(IReadOnlyList<FuzeHealthIssue> issues,
        IReadOnlyList<MediaLibraryData> libraries)
    {
        ValidateMetadataSelection(issues, libraries);
        using var c = FuzeCatalogDatabase.OpenConnection();
        using var tx = c.BeginTransaction(deferred: true);
        return CaptureMetadataRemoval(c, tx, issues);
    }

    private void ValidateMetadataSelection(IReadOnlyList<FuzeHealthIssue> issues, IReadOnlyList<MediaLibraryData> libraries)
    {
        if (issues.Count == 0 || !issues.All(FuzeHealthCenterService.CanRemoveMetadata))
            throw new InvalidOperationException("La sélection ne contient pas uniquement des entrées de catalogue supprimables.");
        var scoped = HealthLibraryScope.Build(CaptureHealthSnapshot(false, CancellationToken.None), libraries, CancellationToken.None);
        foreach (var issue in issues.Where(issue => issue.Rule == "library-reference-orphan"))
            if (!scoped.Orphans.Any(current => current.Id == issue.Id && current.Path.Equals(issue.Path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Cette référence n’est plus orpheline. Actualisez le Centre de santé avant de la retirer.");
    }

    private static HealthMetadataRemoval CaptureMetadataRemoval(SqliteConnection c, SqliteTransaction tx, IReadOnlyList<FuzeHealthIssue> issues)
    {
        var targets = issues.DistinctBy(issue => issue.Path, StringComparer.OrdinalIgnoreCase).Select(issue =>
        {
            using var identity = c.CreateCommand(); identity.Transaction = tx;
            identity.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$path";
            identity.Parameters.AddWithValue("$path", issue.Path);
            // Never trust an old finding's ID: it may now alias a live medium
            // elsewhere. Only the current object at this exact path is owned.
            return new CatalogueFileTarget(identity.ExecuteScalar() as string ?? "", issue.Path);
        }).ToArray();
        foreach (var target in targets)
        {
            using var exists = c.CreateCommand(); exists.Transaction = tx;
            exists.CommandText = """
                SELECT 1 FROM media_entities WHERE file_path=$path
                UNION ALL SELECT 1 FROM media_metadata WHERE file_path=$path
                UNION ALL SELECT 1 FROM media_cast WHERE file_path=$path
                UNION ALL SELECT 1 FROM media_progress WHERE location=$path
                UNION ALL SELECT 1 FROM playlist_media WHERE location=$path
                UNION ALL SELECT 1 FROM library_files WHERE file_path=$path
                UNION ALL SELECT 1 FROM library_recent_baseline WHERE file_path=$path LIMIT 1
                """;
            exists.Parameters.AddWithValue("$path", target.Path);
            if (exists.ExecuteScalar() is null) throw new InvalidOperationException("Cette entrée a déjà été retirée du catalogue.");
        }
        var scope = CreateFileScope(c, tx, targets);
        using (var membership = c.CreateCommand())
        {
            membership.Transaction = tx;
            membership.CommandText = $"SELECT library_key FROM library_recent_baseline WHERE media_id IN {SqlSet(targets.Select(target => target.MediaId).Concat(scope.ExtraMediaIds))}";
            var keys = new List<string>();
            using (var reader = membership.ExecuteReader()) while (reader.Read()) keys.Add(reader.GetString(0));
            scope = scope with { LibraryKeys = scope.LibraryKeys.Concat(keys).Distinct().Order().ToArray() };
        }
        using (var relations = c.CreateCommand())
        {
            relations.Transaction = tx;
            var paths = SqlSet(targets.Select(target => target.Path));
            relations.CommandText = $"SELECT media_id FROM playlist_media WHERE location IN {paths} UNION SELECT media_id FROM media_progress WHERE location IN {paths}";
            var ids = new List<string>();
            using (var reader = relations.ExecuteReader()) while (reader.Read()) if (!reader.IsDBNull(0)) ids.Add(reader.GetString(0));
            scope = scope with { RelationMediaIds = ids.SelectMany(original =>
                ResolveMetadataRelation(c, tx, original) is { } live ? new[] { original, live.Id } : new[] { original })
                .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray() };
        }
        return new(scope, Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(CaptureFileRows(c, tx, scope)))));
    }

    internal string RemoveHealthMetadata(IReadOnlyList<FuzeHealthIssue> issues, IReadOnlyList<MediaLibraryData> libraries,
        HealthMetadataRemoval expected, string? backupId)
    {
        ValidateMetadataSelection(issues, libraries);
        var id = Guid.NewGuid().ToString("N");
        string[] removedPaths;
        using (var c = FuzeCatalogDatabase.OpenConnection())
        using (var tx = c.BeginTransaction())
        {
            var current = CaptureMetadataRemoval(c, tx, issues);
            if (current.Signature != expected.Signature)
                throw new InvalidOperationException("Les données ont changé depuis la confirmation. Aucune entrée n’a été supprimée.");
            var scope = current.Scope;
            var before = CaptureFileRows(c, tx, scope);
            Execute(c, tx, """
                INSERT INTO operation_journal(operation_id,operation_type,description,entity_id,before_json,after_json,
                    resources_json,backup_id,state,undoable,created_ticks,updated_ticks,error)
                VALUES($id,'HealthMetadataDelete',$description,'',$before,'','',$backup,'InProgress',1,$now,$now,'')
                """, ("$id", id), ("$description", $"Métadonnées obsolètes retirées — {scope.Targets.Length}"),
                ("$before", JsonSerializer.Serialize(before)), ("$backup", backupId ?? ""), ("$now", DateTime.UtcNow.Ticks));
            foreach (var target in scope.Targets)
            {
                PreserveLiveMetadataRelations(c, tx, target);
                // Exact-path rows only: no descendants, other seasons, people,
                // shared artwork, season/series caches or physical files.
                Execute(c, tx, """
                    DELETE FROM media_cast WHERE file_path=$path;
                    DELETE FROM media_metadata WHERE file_path=$path;
                    DELETE FROM media_progress WHERE location=$path;
                    DELETE FROM playlist_media WHERE location=$path;
                    DELETE FROM library_files WHERE file_path=$path;
                    DELETE FROM library_recent_baseline WHERE file_path=$path;
                    """, ("$path", target.Path));
                if (target.MediaId.Length > 0)
                {
                    Execute(c, tx, """
                        DELETE FROM media_progress WHERE media_id=$id;
                        DELETE FROM playlist_media WHERE media_id=$id;
                        DELETE FROM media_file_fingerprints WHERE media_id=$id;
                        DELETE FROM library_recent_baseline WHERE media_id=$id;
                        DELETE FROM media_entities WHERE media_id=$id AND file_path=$path;
                        """, ("$id", target.MediaId), ("$path", target.Path));
                }
            }
            var ownedIds = SqlSet(scope.Targets.Select(target => target.MediaId).Concat(scope.ExtraMediaIds));
            Execute(c, tx, $"DELETE FROM media_progress WHERE media_id IN {ownedIds}; DELETE FROM playlist_media WHERE media_id IN {ownedIds};");
            foreach (var work in scope.WorkIds)
                Execute(c, tx, """
                    DELETE FROM movie_works WHERE work_id=$work AND NOT EXISTS(SELECT 1 FROM movie_versions WHERE work_id=$work);
                    UPDATE movie_works SET canonical_media_id=CASE WHEN NOT EXISTS(SELECT 1 FROM movie_versions WHERE version_id=canonical_media_id)
                        THEN (SELECT version_id FROM movie_versions WHERE work_id=$work ORDER BY ordinal LIMIT 1) ELSE canonical_media_id END,
                        default_version_id=CASE WHEN NOT EXISTS(SELECT 1 FROM movie_versions WHERE version_id=default_version_id)
                        THEN (SELECT version_id FROM movie_versions WHERE work_id=$work ORDER BY ordinal LIMIT 1) ELSE default_version_id END,
                        last_version_id=CASE WHEN NOT EXISTS(SELECT 1 FROM movie_versions WHERE version_id=last_version_id) THEN '' ELSE last_version_id END
                    WHERE work_id=$work;
                    """, ("$work", work));
            foreach (var key in scope.LibraryKeys)
                Execute(c, tx, "UPDATE library_indexes SET files_json=(SELECT json_group_array(file_path) FROM (SELECT file_path FROM library_files WHERE library_key=$key ORDER BY ordinal)),updated_ticks=$now WHERE library_key=$key",
                    ("$key", key), ("$now", DateTime.UtcNow.Ticks));
            BumpFileState(c, tx);
            var after = CaptureFileRows(c, tx, scope);
            Execute(c, tx, "UPDATE operation_journal SET state='UndoAvailable',after_json=$after,updated_ticks=$now WHERE operation_id=$id",
                ("$after", JsonSerializer.Serialize(after)), ("$now", DateTime.UtcNow.Ticks), ("$id", id));
            tx.Commit();
            removedPaths = scope.Targets.Select(target => target.Path).ToArray();
        }
        InvalidateReadCache(); InvalidateMovieVersionIndex();
        PublishChange(new("catalogue_files_removed", "", "", Paths: removedPaths));
        UiPerformanceTrace.Event("HEALTH_METADATA_REMOVAL_COMPLETE", $"operation={id} entries={removedPaths.Length} physical_files_changed=false");
        return id;
    }

    private static void PreserveLiveMetadataRelations(SqliteConnection c, SqliteTransaction tx, CatalogueFileTarget target)
    {
        using var query = c.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT media_id FROM playlist_media WHERE location=$path UNION SELECT media_id FROM media_progress WHERE location=$path";
        query.Parameters.AddWithValue("$path", target.Path);
        var ids = new List<string>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) if (!reader.IsDBNull(0)) ids.Add(reader.GetString(0));
        foreach (var original in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ResolveMetadataRelation(c, tx, original) is not { } live || live.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase)) continue;
            // A stale path is mutable; a valid identity must keep its playlist
            // membership and progress. Correct the relation instead of deleting it.
            Execute(c, tx, "UPDATE playlist_media SET location=$new,media_id=$canonical WHERE location=$old AND media_id=$original; " +
                "UPDATE media_progress SET location=$new,media_id=$canonical WHERE location=$old AND media_id=$original;",
                ("$new", live.Path), ("$canonical", live.Id), ("$old", target.Path), ("$original", original));
        }
    }

    private static (string Id, string Path)? ResolveMetadataRelation(SqliteConnection c, SqliteTransaction tx, string original)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var canonical = original;
        while (canonical.Length > 0 && visited.Add(canonical))
        {
            using var resolve = c.CreateCommand(); resolve.Transaction = tx;
            resolve.Parameters.AddWithValue("$id", canonical);
            resolve.CommandText = "SELECT media_id FROM watch_media_aliases WHERE old_media_id=$id";
            if (resolve.ExecuteScalar() is string replacement) { canonical = replacement; continue; }
            resolve.CommandText = "SELECT file_path FROM media_entities WHERE media_id=$id";
            return resolve.ExecuteScalar() is string path ? (canonical, path) : null;
        }
        return null;
    }
}
