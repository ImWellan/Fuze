using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record CatalogueFileTarget(string MediaId, string Path, string NewPath = "", MediaFileFingerprint? ExpectedFingerprint = null);
internal sealed record CatalogueFileScope(CatalogueFileTarget[] Targets, string[] PlaylistIds, string[] WorkIds, string[] LibraryKeys, string[] ExtraMediaIds,
    string[]? RelationMediaIds = null);
internal sealed record CatalogueFileSnapshot(CatalogueFileScope Scope,
    Dictionary<string, Dictionary<string, JsonElement>[]> Tables);

public sealed partial class MediaRepository
{
    // Whitelist of file-owned rows only. People, images, series, seasons and
    // measured watch intervals are deliberately not cascading deletion targets.
    private static readonly string[] FileTables = ["media_entities", "media_metadata", "media_cast", "catalogue_removed_files",
        "media_user_state", "media_file_fingerprints", "media_progress", "custom_playlists", "playlist_media",
        "movie_works", "movie_versions", "movie_version_pins", "library_indexes", "library_files", "library_recent_baseline"];

    internal bool CanRelocateTo(string mediaId, string newPath)
    {
        using var c = FuzeCatalogDatabase.OpenConnection();
        using var tx = c.BeginTransaction(deferred: true);
        return DestinationIsEmpty(c, tx, mediaId, newPath);
    }

    private static bool DestinationIsEmpty(SqliteConnection c, SqliteTransaction tx, string sourceId, string path)
    {
        using var query = c.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT 1 FROM media_entities e WHERE e.file_path=$path AND e.media_id<>$id AND (
              EXISTS(SELECT 1 FROM media_metadata WHERE file_path=$path) OR
              EXISTS(SELECT 1 FROM media_cast WHERE file_path=$path) OR
              EXISTS(SELECT 1 FROM media_user_state WHERE media_id=e.media_id) OR
              EXISTS(SELECT 1 FROM other_season_associations WHERE media_id=e.media_id) OR
              EXISTS(SELECT 1 FROM tmdb_match_exclusions WHERE media_id=e.media_id) OR
              EXISTS(SELECT 1 FROM media_progress WHERE media_id=e.media_id OR location=$path) OR
              EXISTS(SELECT 1 FROM playlist_media WHERE media_id=e.media_id OR location=$path) OR
              EXISTS(SELECT 1 FROM watch_intervals WHERE media_id=e.media_id) OR
              EXISTS(SELECT 1 FROM watch_media_aliases WHERE media_id=e.media_id OR old_media_id=e.media_id) OR
              EXISTS(SELECT 1 FROM movie_versions WHERE version_id=e.media_id)) LIMIT 1
            """;
        query.Parameters.AddWithValue("$path", path); query.Parameters.AddWithValue("$id", sourceId);
        return query.ExecuteScalar() is null;
    }

    internal string ChangeCatalogueFiles(CatalogueFileTarget[] targets, bool delete,
        string? backupId, CancellationToken token = default, bool discardObsoleteEntry = false)
    {
        if (targets.Length == 0 || targets.Any(t => string.IsNullOrWhiteSpace(t.MediaId) || !Path.IsPathFullyQualified(t.Path)) ||
            targets.Select(t => t.MediaId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length)
            throw new InvalidOperationException("La sélection ne contient pas uniquement des fichiers valides et distincts.");
        var captured = new Dictionary<string, MediaFileFingerprint>();
        foreach (var t in targets)
        {
            token.ThrowIfCancellationRequested();
            EnsureActuallyMissing(t.Path);
            if (!delete)
            {
                if (!Path.IsPathFullyQualified(t.NewPath) || MediaFileFingerprint.Capture(t.NewPath, true, token) is not { } value)
                    throw new IOException("Le candidat n’est plus accessible : " + t.NewPath);
                if (t.ExpectedFingerprint is { } expected && !expected.MatchesSnapshot(value))
                    throw new InvalidOperationException("Le candidat a changé depuis sa comparaison. Relancez la recherche.");
                captured[t.NewPath] = value;
            }
        }
        var id = Guid.NewGuid().ToString("N");
        using (var c = FuzeCatalogDatabase.OpenConnection())
        using (var tx = c.BeginTransaction())
        {
            foreach (var t in targets)
            {
                using var check = c.CreateCommand(); check.Transaction = tx;
                check.CommandText = "SELECT file_path FROM media_entities WHERE media_id=$id";
                check.Parameters.AddWithValue("$id", t.MediaId);
                if (!string.Equals(check.ExecuteScalar() as string, t.Path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("L’identité ou le chemin a changé depuis l’analyse.");
                EnsureActuallyMissing(t.Path);
                if (!delete && !DestinationIsEmpty(c, tx, t.MediaId, t.NewPath))
                    throw new InvalidOperationException("Le candidat possède déjà une fiche ou des données utilisateur. Utilisez l’Assistant de doublons pour examiner ce conflit sans écrasement.");
            }
            // media_cast references media_metadata.file_path without ON UPDATE
            // CASCADE. Both paths move in this transaction; enforce the relation
            // at COMMIT, not between the two UPDATE statements.
            if (!delete) Execute(c, tx, "PRAGMA defer_foreign_keys = ON;");
            var scope = CreateFileScope(c, tx, targets);
            var before = CaptureFileRows(c, tx, scope);
            // Intent precedes mutation; intent, data and final UndoAvailable
            // commit atomically, so a crash cannot leave a half-removed file.
            Execute(c, tx, """
                INSERT INTO operation_journal(operation_id,operation_type,description,entity_id,before_json,after_json,
                    resources_json,backup_id,state,undoable,created_ticks,updated_ticks,error)
                VALUES($id,$type,$description,'',$before,'','',$backup,'InProgress',1,$now,$now,'')
                """, ("$id", id), ("$type", delete ? "HealthMissingFilesDelete" : "HealthMediaRelocation"),
                ("$description", delete ? discardObsoleteEntry ? $"Anciennes entrées retirées du catalogue — {targets.Length}" :
                    $"Fichiers supprimés confirmés — {targets.Length}" : $"Relocalisation de {targets.Length} fichier(s)"),
                ("$before", JsonSerializer.Serialize(before)), ("$backup", backupId ?? ""), ("$now", DateTime.UtcNow.Ticks));
            foreach (var t in targets)
            {
                token.ThrowIfCancellationRequested(); // Never cancel mid-file; rollback covers the entire selection.
                if (delete)
                {
                    Execute(c, tx, "INSERT INTO catalogue_removed_files(file_path,media_id,confirmed_ticks) VALUES($old,$id,$now) ON CONFLICT(file_path) DO UPDATE SET media_id=excluded.media_id,confirmed_ticks=excluded.confirmed_ticks",
                        ("$old", t.Path), ("$id", t.MediaId), ("$now", DateTime.UtcNow.Ticks));
                    const string aliases = "WITH RECURSIVE deleted_ids(id) AS (SELECT $id UNION SELECT a.old_media_id FROM watch_media_aliases a JOIN deleted_ids d ON a.media_id=d.id WHERE NOT EXISTS(SELECT 1 FROM media_entities WHERE media_id=a.old_media_id)) ";
                    Execute(c, tx, aliases + "DELETE FROM playlist_media WHERE media_id IN deleted_ids OR location=$old; " + aliases + "DELETE FROM media_progress WHERE media_id IN deleted_ids OR location=$old; " +
                        "DELETE FROM media_cast WHERE file_path=$old; DELETE FROM media_metadata WHERE file_path=$old; " +
                        "DELETE FROM media_file_fingerprints WHERE media_id=$id; DELETE FROM library_files WHERE file_path=$old; " +
                        "DELETE FROM library_recent_baseline WHERE media_id=$id OR file_path=$old; DELETE FROM media_entities WHERE media_id=$id;",
                        ("$id", t.MediaId), ("$old", t.Path));
                }
                else
                {
                    // Only an empty provisional destination may be absorbed.
                    Execute(c, tx, "DELETE FROM media_file_fingerprints WHERE media_id IN (SELECT media_id FROM media_entities WHERE file_path=$new AND media_id<>$id); " +
                        "DELETE FROM media_entities WHERE file_path=$new AND media_id<>$id; UPDATE media_entities SET file_path=$new WHERE media_id=$id; " +
                        "UPDATE media_progress SET location=$new WHERE media_id=$id OR location=$old; UPDATE playlist_media SET location=$new,media_id=$id WHERE media_id=$id OR location=$old; " +
                        "UPDATE media_metadata SET file_path=$new,payload=json_set(payload,'$.FilePath',$new)," +
                        "summary_payload=CASE WHEN json_valid(summary_payload) THEN json_set(summary_payload,'$.FilePath',$new) ELSE summary_payload END WHERE file_path=$old; " +
                        "UPDATE media_cast SET file_path=$new WHERE file_path=$old;",
                        ("$id", t.MediaId), ("$old", t.Path), ("$new", t.NewPath));
                    Execute(c, tx, "DELETE FROM library_files WHERE file_path=$new AND library_key IN (SELECT library_key FROM library_files WHERE file_path=$old); " +
                        "UPDATE library_files SET file_path=$new WHERE file_path=$old; " +
                        "DELETE FROM library_recent_baseline WHERE file_path=$new AND library_key IN (SELECT library_key FROM library_recent_baseline WHERE file_path=$old); " +
                        "UPDATE library_recent_baseline SET file_path=$new WHERE file_path=$old; UPDATE library_recent_baseline SET media_id=$id WHERE file_path=$new;",
                        ("$id", t.MediaId), ("$old", t.Path), ("$new", t.NewPath));
                    MediaFileFingerprint.Store(c, tx, t.MediaId, captured[t.NewPath]);
                }
            }
            foreach (var workId in scope.WorkIds)
            {
                using var query = c.CreateCommand(); query.Transaction = tx;
                query.CommandText = "SELECT version_id FROM movie_versions WHERE work_id=$work ORDER BY ordinal LIMIT 1";
                query.Parameters.AddWithValue("$work", workId);
                var remaining = query.ExecuteScalar() as string;
                if (remaining is null) Execute(c, tx, "DELETE FROM movie_works WHERE work_id=$work", ("$work", workId));
                else Execute(c, tx, "UPDATE movie_works SET canonical_media_id=CASE WHEN NOT EXISTS(SELECT 1 FROM movie_versions WHERE version_id=canonical_media_id) THEN $v ELSE canonical_media_id END," +
                    "default_version_id=CASE WHEN NOT EXISTS(SELECT 1 FROM movie_versions WHERE version_id=default_version_id) THEN $v ELSE default_version_id END," +
                    "last_version_id=CASE WHEN NOT EXISTS(SELECT 1 FROM movie_versions WHERE version_id=last_version_id) THEN '' ELSE last_version_id END WHERE work_id=$work",
                    ("$work", workId), ("$v", remaining));
            }
            foreach (var key in scope.LibraryKeys)
                Execute(c, tx, "UPDATE library_indexes SET files_json=(SELECT json_group_array(file_path) FROM (SELECT file_path FROM library_files WHERE library_key=$key ORDER BY ordinal)),updated_ticks=$now WHERE library_key=$key",
                    ("$key", key), ("$now", DateTime.UtcNow.Ticks));
            BumpFileState(c, tx);
            var after = CaptureFileRows(c, tx, scope);
            Execute(c, tx, "UPDATE operation_journal SET state='UndoAvailable',after_json=$after,updated_ticks=$now WHERE operation_id=$id",
                ("$after", JsonSerializer.Serialize(after)), ("$now", DateTime.UtcNow.Ticks), ("$id", id));
            tx.Commit();
        }
        InvalidateReadCache();
        InvalidateMovieVersionIndex();
        PublishChange(new(delete ? "catalogue_files_removed" : "catalogue_files_relocated", "", "",
            Paths: targets.Select(t => delete ? t.Path : t.NewPath).ToArray(),
            PathMoves: delete ? null : targets.Select(t => (t.Path, t.NewPath)).ToArray()));
        UiPerformanceTrace.Event(delete ? "HEALTH_FILE_REMOVAL_COMPLETE" : "MEDIA_RELOCATION_COMPLETE", $"operation={id} count={targets.Length} physical_files_changed=false");
        return id;
    }

    internal void UndoCatalogueFiles(FuzeJournalEntry entry)
    {
        if (entry.Type is not ("HealthMissingFilesDelete" or "HealthMediaRelocation" or "HealthMetadataDelete")) throw new InvalidOperationException();
        var before = entry.Before<CatalogueFileSnapshot>() ?? throw new InvalidDataException("Aperçu de restauration absent.");
        var after = entry.After<CatalogueFileSnapshot>() ?? throw new InvalidDataException("État final absent.");
        using (var c = FuzeCatalogDatabase.OpenConnection())
        using (var tx = c.BeginTransaction())
        {
            using (var guard = c.CreateCommand())
            {
                guard.Transaction = tx;
                guard.CommandText = "UPDATE operation_journal SET state='UndoInProgress' WHERE operation_id=$id AND state='UndoAvailable' AND after_json=$after";
                guard.Parameters.AddWithValue("$id", entry.Id); guard.Parameters.AddWithValue("$after", entry.AfterJson);
                if (guard.ExecuteNonQuery() != 1) throw new InvalidOperationException("Cette opération n’est plus annulable.");
            }
            var current = CaptureFileRows(c, tx, after.Scope);
            // Older snapshots had no pin table. They still undo safely when
            // no pin was added to any of the affected works in the meantime.
            if (!after.Tables.ContainsKey("movie_version_pins") &&
                current.Tables.GetValueOrDefault("movie_version_pins") is { Length: 0 })
                current.Tables.Remove("movie_version_pins");
            if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(after))
                throw new InvalidOperationException("Des données ciblées ont changé depuis cette opération. Aucune donnée ne sera écrasée.");
            // Delete dependent rows before owners; restore owners before dependents.
            foreach (var table in FileTables.Reverse()) Execute(c, tx, $"DELETE FROM \"{table}\" WHERE {FileCondition(table, after.Scope)}");
            foreach (var table in FileTables)
            foreach (var row in before.Tables.GetValueOrDefault(table) ?? [])
            {
                using var insert = c.CreateCommand(); insert.Transaction = tx;
                var columns = TableColumns(c, tx, table);
                if (row.Keys.Any(key => !columns.Contains(key))) throw new InvalidDataException("Colonnes de restauration incompatibles.");
                insert.CommandText = $"INSERT INTO \"{table}\" ({string.Join(',', row.Keys.Select(key => '"' + key + '"'))}) VALUES ({string.Join(',', row.Keys.Select((_, index) => "$p" + index))})";
                var index = 0;
                foreach (var value in row.Values) insert.Parameters.AddWithValue("$p" + index++, value.ValueKind switch
                { JsonValueKind.Null => DBNull.Value, JsonValueKind.Number => value.TryGetInt64(out var n) ? (object)n : value.GetDouble(), _ => value.GetString() ?? "" });
                insert.ExecuteNonQuery();
            }
            BumpFileState(c, tx);
            Execute(c, tx, "UPDATE operation_journal SET state='Undone',updated_ticks=$now WHERE operation_id=$id AND state='UndoInProgress'",
                ("$now", DateTime.UtcNow.Ticks), ("$id", entry.Id));
            tx.Commit();
        }
        InvalidateReadCache();
        InvalidateMovieVersionIndex();
        PublishChange(new(entry.Type == "HealthMediaRelocation" ? "catalogue_files_relocated" : "catalogue_files_restored", "", "",
            Paths: before.Scope.Targets.Select(t => t.Path).ToArray(), PathMoves: entry.Type == "HealthMediaRelocation"
                ? before.Scope.Targets.Select(t => (t.NewPath, t.Path)).ToArray() : null));
    }

    // Called on the UI thread; no worker mutates the shared UI working sets.
    internal void ReloadFileSessionState(IReadOnlySet<string>? removedFiles = null,
        IReadOnlyList<(string OldPath, string NewPath)>? pathMoves = null)
    {
        lock (_sessionGate)
        {
            var moves = (pathMoves ?? []).GroupBy(p => p.OldPath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().NewPath, StringComparer.OrdinalIgnoreCase);
            string Map(string path) => moves.GetValueOrDefault(path, path);
            var savedProgress = _savedProgress.GroupBy(p => Map(p.Key), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
            var pendingProgress = LiveProgress.Where(p => !savedProgress.TryGetValue(p.Key, out var old) ||
                old.Position != p.Value.PositionMilliseconds || old.Duration != p.Value.DurationMilliseconds ||
                old.Watched != p.Value.IsWatched || old.UpdatedTicks != p.Value.UpdatedUtc.Ticks).ToArray();
            var pendingRemovedProgress = savedProgress.Keys.Except(LiveProgress.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
            string MappedPlaylistSignature(string signature)
            {
                if (moves.Count == 0) return signature;
                var separator = signature.IndexOf(':');
                var playlist = JsonSerializer.Deserialize<CustomPlaylistData>(signature[(separator + 1)..]);
                if (playlist is null) return signature;
                for (var i = 0; i < playlist.MediaPaths.Count; i++) playlist.MediaPaths[i] = Map(playlist.MediaPaths[i]);
                foreach (var item in playlist.MediaItems ?? []) item.Path = Map(item.Path);
                return signature[..(separator + 1)] + JsonSerializer.Serialize(playlist);
            }
            var pendingPlaylists = LivePlaylists.Select((p, ordinal) => (Playlist: p, Signature: ordinal + ":" + JsonSerializer.Serialize(p)))
                .Where(p => !_savedPlaylists.TryGetValue(p.Playlist.Id, out var old) || MappedPlaylistSignature(old) != p.Signature)
                .Select(p => p.Playlist).ToArray();
            var pendingRemovedPlaylists = _savedPlaylists.Keys.Except(LivePlaylists.Select(p => p.Id), StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var c = FuzeCatalogDatabase.OpenConnection();
            var state = new PlayerSession();
            ReadProgress(c, state); ReadPlaylists(c, state);
            // Keep edits not yet checkpointed by the UI. Reloading authoritative
            // paths must never discard a concurrent unrelated playback update.
            foreach (var path in pendingRemovedProgress) state.LibraryMediaProgress.Remove(path);
            foreach (var p in pendingProgress)
                if (removedFiles?.Contains(p.Key) != true) state.LibraryMediaProgress[p.Key] = p.Value;
            foreach (var path in removedFiles ?? new HashSet<string>()) state.LibraryMediaProgress.Remove(path);
            state.CustomPlaylists.RemoveAll(p => pendingRemovedPlaylists.Contains(p.Id));
            foreach (var p in pendingPlaylists)
            {
                if (removedFiles is not null)
                {
                    p.MediaPaths.RemoveAll(removedFiles.Contains);
                    p.MediaItems?.RemoveAll(item => removedFiles.Contains(item.Path));
                }
                var index = state.CustomPlaylists.FindIndex(item => item.Id == p.Id);
                if (index >= 0) state.CustomPlaylists[index] = p; else state.CustomPlaylists.Add(p);
            }
            LiveProgress.Clear(); foreach (var pair in state.LibraryMediaProgress) LiveProgress[pair.Key] = pair.Value;
            LivePlaylists.Clear(); LivePlaylists.AddRange(state.CustomPlaylists);
            _sessionMediaRevision = long.Parse(FuzeCatalogDatabase.ReadState(c, "session_media_revision") ?? "0");
        }
    }

    private static void EnsureActuallyMissing(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException("Le fichier existe encore ou sa disponibilité ne peut pas être confirmée : " + path);
    }
    private static void BumpFileState(SqliteConnection c, SqliteTransaction tx)
    {
        FuzeCatalogDatabase.IncrementRevision(c, tx);
        Execute(c, tx, "INSERT INTO catalog_state(key,value) VALUES('session_media_revision',$now) ON CONFLICT(key) DO UPDATE SET value=MAX(CAST(value AS INTEGER)+1,CAST(excluded.value AS INTEGER))", ("$now", DateTime.UtcNow.Ticks.ToString()));
    }
    private static void Execute(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = c.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var p in parameters) command.Parameters.AddWithValue(p.Name, p.Value);
        command.ExecuteNonQuery();
    }
    private static string SqlSet(IEnumerable<string> values)
    {
        var entries = values.Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray();
        return entries.Length == 0 ? "(NULL)" : "(" + string.Join(',', entries.Select(v => "'" + v.Replace("'", "''") + "'")) + ")";
    }
    private static string FileCondition(string table, CatalogueFileScope s)
    {
        var paths = SqlSet(s.Targets.SelectMany(t => t.NewPath.Length > 0 ? new[] { t.Path, t.NewPath } : new[] { t.Path }));
        var ids = SqlSet(s.Targets.Select(t => t.MediaId).Concat(s.ExtraMediaIds));
        return table switch
        {
            "media_entities" => $"media_id IN {ids} OR file_path IN {paths}",
            "media_metadata" or "media_cast" or "catalogue_removed_files" => $"file_path IN {paths}",
            "media_progress" => $"media_id IN {SqlSet(s.Targets.Select(t => t.MediaId).Concat(s.ExtraMediaIds).Concat(s.RelationMediaIds ?? []))} OR location IN {paths}",
            "playlist_media" or "custom_playlists" => $"playlist_id IN {SqlSet(s.PlaylistIds)}",
            "movie_versions" or "movie_works" or "movie_version_pins" => $"work_id IN {SqlSet(s.WorkIds)}",
            "library_files" or "library_recent_baseline" or "library_indexes" => $"library_key IN {SqlSet(s.LibraryKeys)}",
            _ => $"media_id IN {ids}"
        };
    }
    private static CatalogueFileScope CreateFileScope(SqliteConnection c, SqliteTransaction tx, CatalogueFileTarget[] targets)
    {
        string[] Keys(string sql)
        {
            using var query = c.CreateCommand(); query.Transaction = tx; query.CommandText = sql;
            using var reader = query.ExecuteReader(); var result = new List<string>();
            while (reader.Read()) result.Add(reader.GetString(0)); return result.Distinct().Order().ToArray();
        }
        var aliases = Keys($"WITH RECURSIVE ids(id) AS (SELECT media_id FROM media_entities WHERE media_id IN {SqlSet(targets.Select(t => t.MediaId))} UNION SELECT a.old_media_id FROM watch_media_aliases a JOIN ids ON a.media_id=ids.id WHERE NOT EXISTS(SELECT 1 FROM media_entities WHERE media_id=a.old_media_id)) SELECT id FROM ids");
        var ids = SqlSet(targets.Select(t => t.MediaId).Concat(aliases));
        var paths = SqlSet(targets.SelectMany(t => new[] { t.Path, t.NewPath }));
        return new(targets, Keys($"SELECT playlist_id FROM playlist_media WHERE media_id IN {ids} OR location IN {paths}"),
            Keys($"SELECT work_id FROM movie_versions WHERE version_id IN {ids}"),
            Keys($"SELECT library_key FROM library_files WHERE file_path IN {paths} UNION SELECT library_key FROM library_recent_baseline WHERE file_path IN {paths}"),
            Keys($"SELECT media_id FROM media_entities WHERE file_path IN {paths}").Concat(aliases).Distinct().Order().ToArray());
    }
    private static HashSet<string> TableColumns(SqliteConnection c, SqliteTransaction tx, string table)
    {
        using var query = c.CreateCommand(); query.Transaction = tx; query.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var reader = query.ExecuteReader(); var result = new HashSet<string>();
        while (reader.Read()) result.Add(reader.GetString(1)); return result;
    }
    private static CatalogueFileSnapshot CaptureFileRows(SqliteConnection c, SqliteTransaction tx, CatalogueFileScope scope)
    {
        var tables = new Dictionary<string, Dictionary<string, JsonElement>[]>();
        foreach (var table in FileTables)
        {
            using var query = c.CreateCommand(); query.Transaction = tx;
            var columns = TableColumns(c, tx, table).ToArray();
            query.CommandText = $"SELECT * FROM \"{table}\" WHERE {FileCondition(table, scope)} ORDER BY {string.Join(',', columns.Select(key => '"' + key + '"'))}";
            using var reader = query.ExecuteReader(); var rows = new List<Dictionary<string, JsonElement>>();
            while (reader.Read())
            {
                var row = new Dictionary<string, JsonElement>();
                for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = JsonSerializer.SerializeToElement(reader.IsDBNull(i) ? null : reader.GetValue(i));
                rows.Add(row);
            }
            tables[table] = rows.ToArray();
        }
        return new(scope, tables);
    }
}
