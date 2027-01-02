using System.IO;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

/// <summary>
/// Point d'entrée partagé du catalogue local. Le fichier est volontairement
/// distinct des médias : Fuze et Fuze Library peuvent l'ouvrir simultanément,
/// et le mode WAL laisse l'interface lire pendant que le worker publie une
/// association ou un nouvel index.
/// </summary>
public static class FuzeCatalogDatabase
{
    private static readonly object InitializationGate = new();
    private static bool _initialized;
    private const int StartupSchemaVersion = 2;
    public static string? LastSchemaBackupPath { get; private set; }

    public static string DatabasePath { get; } = Path.Combine(
        StorageRootService.MetadataRoot, "fuze-catalog.db");

    public static string MigrationMarkerPath => DatabasePath + ".migration-pending";

    public static bool HasInterruptedMigration()
    {
        var directory = Path.GetDirectoryName(MigrationMarkerPath)!;
        if (!Directory.Exists(directory)) return false;
        try
        {
            foreach (var marker in Directory.EnumerateFiles(directory,
                         Path.GetFileName(MigrationMarkerPath) + "*"))
            {
                try
                {
                    var owner = File.ReadAllText(marker).Split('|');
                    if (owner.Length == 2 && int.TryParse(owner[0], out var pid) &&
                        long.TryParse(owner[1], out var startedTicks))
                    {
                        using var process = Process.GetProcessById(pid);
                        if (process.StartTime.ToUniversalTime().Ticks == startedTicks)
                            continue; // A live host or worker owns this marker.
                    }
                }
                catch (Exception error) when (error is IOException or
                                              UnauthorizedAccessException or
                                              ArgumentException or
                                              InvalidOperationException or
                                              System.ComponentModel.Win32Exception)
                {
                    // The owning process may already have exited.
                }
                return true;
            }
            return false;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            return true; // An unreadable marker is suspicious.
        }
    }

    /// <summary>Recovery may create missing schema objects to allow reads,
    /// but must not replay catalog-wide identity backfills automatically.</summary>
    public static bool SkipDataBackfillForRecovery { get; set; }

    public static SqliteConnection OpenConnection() => OpenConnection(isolatedCache: false);

    /// <summary>Long read-only projections use a private cache so shared-cache
    /// table locks cannot hold up ordinary catalogue writes. WAL still provides
    /// a consistent snapshot; the storage root and schema remain centralized.</summary>
    public static SqliteConnection OpenConnection(bool isolatedCache)
    {
        EnsureCreated();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = isolatedCache ? SqliteCacheMode.Private : SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 30
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        ConfigureConnection(connection);
        return connection;
    }

    /// <summary>Resolve physical movie versions to their shared work's
    /// metadata source in one read; synchronization does not download the
    /// same TMDB work independently for every attached file.</summary>
    public static IReadOnlyDictionary<string, string> LoadMovieCanonicalPaths(
        IEnumerable<string> requestedPaths)
    {
        var requested = requestedPaths.ToHashSet(
            StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0)
            return new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT physical.file_path,canonical.file_path
            FROM movie_versions version
            JOIN movie_works work ON work.work_id=version.work_id
            JOIN media_entities physical
              ON physical.media_id=version.version_id
            JOIN media_entities canonical
              ON canonical.media_id=work.canonical_media_id
            JOIN media_metadata common
              ON common.file_path=canonical.file_path AND common.tmdb_id>0
            WHERE version.version_id<>work.canonical_media_id;
            """;
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var path = reader.GetString(0);
            if (requested.Contains(path))
                result[path] = reader.GetString(1);
        }
        return result;
    }

    /// <summary>
    /// A full backup restore replaces the database contents while the process
    /// remains alive. Re-run the idempotent schema migration before consumers
    /// reopen it, including when the snapshot came from an older Fuse build.
    /// </summary>
    public static void RefreshSchemaAfterRestore()
    {
        lock (InitializationGate)
            _initialized = false;
        EnsureCreated();
    }

    public static void EnsureCreated()
    {
        if (_initialized && File.Exists(DatabasePath))
            return;

        lock (InitializationGate)
        {
            if (_initialized && File.Exists(DatabasePath))
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared,
                Pooling = true,
                DefaultTimeout = 30
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            ConfigureConnection(connection);
            using (var version = connection.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version";
                var previousVersion = Convert.ToInt32(version.ExecuteScalar());
                if (previousVersion > StartupSchemaVersion)
                    throw new InvalidDataException("Ce catalogue utilise un schéma plus récent. Aucune rétrogradation automatique n’a été effectuée.");
                if (previousVersion < StartupSchemaVersion && new FileInfo(DatabasePath).Length > 0)
                {
                    // SQLite's backup API includes committed WAL pages. A raw
                    // file copy here could silently omit the latest user data.
                    var backupPath = DatabasePath + ".before-schema-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Environment.ProcessId + ".bak";
                    using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
                    backup.Open();
                    connection.BackupDatabase(backup);
                    LastSchemaBackupPath = backupPath;
                    System.Diagnostics.Trace.WriteLine($"STARTUP_SCHEMA_BACKUP path={backupPath} from={previousVersion} to={StartupSchemaVersion}");
                }
            }
            // DDL/ALTER/index creation is one atomic mutation. Backfill helpers
            // below retain their own transactions and interruption journal.
            StartupSchemaCommand(connection, "BEGIN IMMEDIATE");
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = """
                CREATE TABLE IF NOT EXISTS catalog_state (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS media_metadata (
                    file_path TEXT PRIMARY KEY COLLATE NOCASE,
                    display_title TEXT NOT NULL DEFAULT '',
                    sort_title TEXT NOT NULL DEFAULT '',
                    release_year TEXT NOT NULL DEFAULT '',
                    media_type TEXT NOT NULL DEFAULT '',
                    tmdb_id INTEGER NOT NULL DEFAULT 0,
                    series_tmdb_id INTEGER,
                    season_number INTEGER,
                    episode_number INTEGER,
                    poster_path TEXT,
                    backdrop_path TEXT,
                    file_write_ticks INTEGER NOT NULL DEFAULT 0,
                    matched_ticks INTEGER NOT NULL DEFAULT 0,
                    summary_payload TEXT NOT NULL DEFAULT '',
                    payload TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS media_entities (
                    media_id TEXT PRIMARY KEY,
                    file_path TEXT NOT NULL UNIQUE COLLATE NOCASE
                );

                -- A bonus may point to a completely different series. Do not
                -- feed that identity back into the parent series synchronizer.
                CREATE TABLE IF NOT EXISTS other_season_associations (
                    media_id TEXT PRIMARY KEY REFERENCES media_entities(media_id) ON DELETE CASCADE,
                    details TEXT NOT NULL
                );

                -- A deliberate non-match follows the local file, not a TMDB ID shared by other copies.
                CREATE TABLE IF NOT EXISTS tmdb_match_exclusions (
                    media_id TEXT PRIMARY KEY REFERENCES media_entities(media_id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS rename_displaced_media (
                    archive_id TEXT PRIMARY KEY, operation_id TEXT NOT NULL,
                    original_path TEXT NOT NULL COLLATE NOCASE, archive_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    media_id TEXT, had_metadata INTEGER NOT NULL, created_ticks INTEGER NOT NULL,
                    restored_ticks INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS ix_rename_displaced_operation ON rename_displaced_media(operation_id,restored_ticks);
                CREATE INDEX IF NOT EXISTS ix_rename_displaced_path ON rename_displaced_media(original_path,restored_ticks);

                CREATE TABLE IF NOT EXISTS media_user_state (
                    media_id TEXT PRIMARY KEY,
                    watchlist INTEGER NOT NULL DEFAULT 0,
                    hidden INTEGER NOT NULL DEFAULT 0,
                    updated_ticks INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(media_id) REFERENCES media_entities(media_id)
                        ON DELETE CASCADE
                );
                -- Retire the unused legacy index. Existing tables may retain
                -- the inert defaulted column; no table rebuild/user-data loss.
                DROP INDEX IF EXISTS ix_media_user_state_favorite;
                CREATE INDEX IF NOT EXISTS ix_media_user_state_watchlist
                    ON media_user_state(watchlist) WHERE watchlist = 1;
                CREATE INDEX IF NOT EXISTS ix_media_user_state_hidden
                    ON media_user_state(hidden) WHERE hidden = 1;

                CREATE TABLE IF NOT EXISTS duplicate_decisions (
                    group_key TEXT PRIMARY KEY,
                    signature TEXT NOT NULL,
                    decision TEXT NOT NULL,
                    updated_ticks INTEGER NOT NULL
                );

                -- A work is distinct from every physical file. Existing Fuse
                -- Media IDs remain the stable IDs of their file versions.
                CREATE TABLE IF NOT EXISTS movie_works (
                    work_id TEXT PRIMARY KEY,
                    canonical_media_id TEXT NOT NULL,
                    default_version_id TEXT NOT NULL,
                    last_version_id TEXT NOT NULL DEFAULT '',
                    updated_ticks INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS movie_versions (
                    version_id TEXT PRIMARY KEY,
                    work_id TEXT NOT NULL,
                    label TEXT NOT NULL DEFAULT '',
                    edition TEXT NOT NULL DEFAULT '',
                    file_size INTEGER NOT NULL DEFAULT -1,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    technical_json TEXT NOT NULL DEFAULT '{}',
                    ordinal INTEGER NOT NULL DEFAULT 0,
                    updated_ticks INTEGER NOT NULL,
                    FOREIGN KEY(version_id) REFERENCES media_entities(media_id)
                        ON DELETE CASCADE,
                    FOREIGN KEY(work_id) REFERENCES movie_works(work_id)
                        ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS ix_movie_versions_work
                    ON movie_versions(work_id, ordinal);
                CREATE TABLE IF NOT EXISTS movie_version_pins (
                    work_id TEXT PRIMARY KEY,
                    version_id TEXT NOT NULL,
                    FOREIGN KEY(work_id) REFERENCES movie_works(work_id) ON DELETE CASCADE,
                    FOREIGN KEY(version_id) REFERENCES movie_versions(version_id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS rename_templates (
                    template_id TEXT PRIMARY KEY,
                    name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    pattern TEXT NOT NULL,
                    updated_ticks INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS media_progress (
                    entity_key TEXT PRIMARY KEY,
                    media_id TEXT,
                    location TEXT NOT NULL COLLATE NOCASE,
                    position_ms INTEGER NOT NULL DEFAULT 0,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    is_watched INTEGER NOT NULL DEFAULT 0,
                    updated_ticks INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS ix_media_progress_media_id
                    ON media_progress(media_id);

                -- Immutable measured playback intervals, not inferred from Vu.
                -- No cascading FK: deleting a catalogue entry must not erase
                -- real viewing history. Derived tables can always be rebuilt.
                CREATE TABLE IF NOT EXISTS watch_intervals (
                    interval_id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    group_id TEXT NOT NULL,
                    media_id TEXT NOT NULL,
                    started_ticks INTEGER NOT NULL,
                    ended_ticks INTEGER NOT NULL,
                    local_day TEXT NOT NULL,
                    played_ms INTEGER NOT NULL CHECK(played_ms >= 0),
                    from_ms INTEGER NOT NULL,
                    to_ms INTEGER NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    reached_watched INTEGER NOT NULL DEFAULT 0,
                    maximum_position_ms INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS ix_watch_intervals_media
                    ON watch_intervals(media_id, started_ticks, interval_id);
                CREATE INDEX IF NOT EXISTS ix_watch_intervals_date
                    ON watch_intervals(local_day, session_id);
                CREATE INDEX IF NOT EXISTS ix_watch_intervals_started
                    ON watch_intervals(started_ticks, interval_id);
                CREATE TABLE IF NOT EXISTS watch_daily (
                    local_day TEXT NOT NULL, media_id TEXT NOT NULL,
                    played_ms INTEGER NOT NULL,
                    PRIMARY KEY(local_day, media_id)
                );
                CREATE TABLE IF NOT EXISTS watch_groups (
                    group_id TEXT NOT NULL, local_day TEXT NOT NULL,
                    played_ms INTEGER NOT NULL,
                    PRIMARY KEY(group_id, local_day)
                );
                CREATE INDEX IF NOT EXISTS ix_watch_groups_date
                    ON watch_groups(local_day, group_id);
                CREATE TABLE IF NOT EXISTS watch_viewings (
                    viewing_id TEXT PRIMARY KEY, media_id TEXT NOT NULL,
                    local_day TEXT NOT NULL, completed_ticks INTEGER NOT NULL,
                    ordinal INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_watch_viewings_date
                    ON watch_viewings(local_day, media_id);
                CREATE TABLE IF NOT EXISTS watch_coverage (
                    media_id TEXT PRIMARY KEY, ranges_json TEXT NOT NULL,
                    completed_count INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS watch_media_aliases (
                    old_media_id TEXT PRIMARY KEY, media_id TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS custom_playlists (
                    playlist_id TEXT PRIMARY KEY,
                    ordinal INTEGER NOT NULL DEFAULT 0,
                    payload TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS playlist_media (
                    playlist_id TEXT NOT NULL,
                    ordinal INTEGER NOT NULL,
                    media_id TEXT,
                    location TEXT NOT NULL COLLATE NOCASE,
                    added_ticks INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(playlist_id, ordinal),
                    FOREIGN KEY(playlist_id) REFERENCES custom_playlists(playlist_id)
                        ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS ix_playlist_media_media_id
                    ON playlist_media(media_id);

                CREATE INDEX IF NOT EXISTS ix_media_metadata_title
                    ON media_metadata(sort_title, display_title, file_path);
                CREATE INDEX IF NOT EXISTS ix_media_metadata_tmdb
                    ON media_metadata(media_type, tmdb_id);
                CREATE INDEX IF NOT EXISTS ix_media_metadata_series
                    ON media_metadata(series_tmdb_id, season_number, episode_number);

                CREATE TABLE IF NOT EXISTS media_cast (
                    file_path TEXT NOT NULL COLLATE NOCASE,
                    person_id INTEGER NOT NULL,
                    billing_order INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(file_path, person_id),
                    FOREIGN KEY(file_path) REFERENCES media_metadata(file_path)
                        ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS ix_media_cast_person
                    ON media_cast(person_id, billing_order, file_path);

                CREATE TABLE IF NOT EXISTS person_metadata (
                    person_id INTEGER NOT NULL,
                    language TEXT NOT NULL,
                    payload TEXT NOT NULL,
                    updated_ticks INTEGER NOT NULL,
                    PRIMARY KEY(person_id, language)
                );

                -- Source evidence also survives when no person sheet exists.
                -- Portrait/Profile availability is language-independent.
                CREATE TABLE IF NOT EXISTS person_source_data (
                    person_id INTEGER NOT NULL,
                    field TEXT NOT NULL,
                    language TEXT NOT NULL,
                    payload TEXT NOT NULL,
                    verified_ticks INTEGER NOT NULL,
                    PRIMARY KEY(person_id, field, language)
                );

                CREATE TABLE IF NOT EXISTS cache_removed_artwork (
                    image_path TEXT PRIMARY KEY COLLATE NOCASE,
                    removed_ticks INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS library_indexes (
                    library_key TEXT PRIMARY KEY,
                    source_signature TEXT NOT NULL DEFAULT '',
                    updated_ticks INTEGER NOT NULL DEFAULT 0,
                    files_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS library_files (
                    library_key TEXT NOT NULL,
                    ordinal INTEGER NOT NULL,
                    file_path TEXT NOT NULL COLLATE NOCASE,
                    PRIMARY KEY(library_key, file_path)
                );
                CREATE INDEX IF NOT EXISTS ix_library_files_order
                    ON library_files(library_key, ordinal);

                CREATE TABLE IF NOT EXISTS catalogue_removed_files (
                    file_path TEXT PRIMARY KEY COLLATE NOCASE,
                    media_id TEXT NOT NULL,
                    confirmed_ticks INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS media_file_fingerprints (
                    media_id TEXT PRIMARY KEY,
                    size INTEGER NOT NULL,
                    created_ticks INTEGER NOT NULL,
                    write_ticks INTEGER NOT NULL,
                    physical_id TEXT NOT NULL DEFAULT '',
                    sample_hash TEXT NOT NULL DEFAULT '',
                    version INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IF NOT EXISTS ix_media_file_fingerprints_size ON media_file_fingerprints(size);

                CREATE TABLE IF NOT EXISTS library_recent_baseline (
                    library_key TEXT NOT NULL,
                    ordinal INTEGER NOT NULL,
                    file_path TEXT NOT NULL COLLATE NOCASE,
                    media_id TEXT NOT NULL DEFAULT '',
                    file_length INTEGER NOT NULL DEFAULT -1,
                    creation_ticks INTEGER NOT NULL DEFAULT 0,
                    added_ticks INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(library_key, file_path)
                );
                CREATE INDEX IF NOT EXISTS ix_library_recent_baseline_order
                    ON library_recent_baseline(library_key, ordinal);

                CREATE TABLE IF NOT EXISTS catalog_changes (
                    revision INTEGER PRIMARY KEY AUTOINCREMENT,
                    scope_key TEXT NOT NULL DEFAULT '',
                    entity_key TEXT NOT NULL DEFAULT '',
                    change_kind TEXT NOT NULL,
                    changed_ticks INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_catalog_changes_scope
                    ON catalog_changes(scope_key, revision);

                CREATE TABLE IF NOT EXISTS operation_journal (
                    operation_id TEXT PRIMARY KEY,
                    operation_type TEXT NOT NULL,
                    description TEXT NOT NULL,
                    entity_id TEXT NOT NULL DEFAULT '',
                    before_json TEXT NOT NULL DEFAULT '',
                    after_json TEXT NOT NULL DEFAULT '',
                    resources_json TEXT NOT NULL DEFAULT '',
                    backup_id TEXT NOT NULL DEFAULT '',
                    state TEXT NOT NULL,
                    undoable INTEGER NOT NULL DEFAULT 0,
                    created_ticks INTEGER NOT NULL,
                    updated_ticks INTEGER NOT NULL,
                    error TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS ix_operation_journal_recent
                    ON operation_journal(created_ticks DESC);
                CREATE INDEX IF NOT EXISTS ix_operation_journal_recovery
                    ON operation_journal(state, created_ticks);

                CREATE VIEW IF NOT EXISTS library_card_catalog AS
                SELECT lf.library_key,
                       lf.ordinal,
                       lf.file_path,
                       COALESCE(NULLIF(mm.display_title, ''), lf.file_path)
                           AS display_title,
                       COALESCE(NULLIF(mm.sort_title, ''),
                                NULLIF(mm.display_title, ''), lf.file_path)
                           AS sort_title,
                       COALESCE(mm.release_year, '') AS release_year,
                       COALESCE(mm.media_type, '') AS media_type,
                       mm.tmdb_id,
                       mm.series_tmdb_id,
                       mm.season_number,
                       mm.episode_number,
                       mm.poster_path,
                       mm.file_write_ticks,
                       mm.matched_ticks
                FROM library_files AS lf
                LEFT JOIN media_metadata AS mm
                       ON mm.file_path = lf.file_path;
                """;
                command.ExecuteNonQuery();
                EnsureColumn(connection, "media_metadata", "summary_payload",
                    "TEXT NOT NULL DEFAULT ''");
                EnsureColumn(connection, "watch_intervals", "maximum_position_ms",
                    "INTEGER NOT NULL DEFAULT 0");
                EnsureColumn(connection, "library_recent_baseline", "file_length",
                    "INTEGER NOT NULL DEFAULT -1");
                EnsureColumn(connection, "library_recent_baseline", "creation_ticks",
                    "INTEGER NOT NULL DEFAULT 0");
                EnsureColumn(connection, "library_recent_baseline", "added_ticks",
                    "INTEGER NOT NULL DEFAULT 0");
                EnsureColumn(connection, "library_recent_baseline", "media_id",
                    "TEXT NOT NULL DEFAULT ''");
                using (var mediaIdIndex = connection.CreateCommand())
                {
                    mediaIdIndex.CommandText = """
                    CREATE INDEX IF NOT EXISTS ix_library_recent_baseline_media_id
                    ON library_recent_baseline(media_id);
                    """;
                    mediaIdIndex.ExecuteNonQuery();
                }
                StartupSchemaCommand(connection, $"PRAGMA user_version = {StartupSchemaVersion}");
                StartupSchemaCommand(connection, "COMMIT");
            }
            catch (Exception migrationError)
            {
                try { StartupSchemaCommand(connection, "ROLLBACK"); }
                catch (Exception rollbackError)
                { throw new AggregateException("Migration et rollback du schéma en échec. La sauvegarde précédente est conservée.", migrationError, rollbackError); }
                throw;
            }
            if (!SkipDataBackfillForRecovery)
            {
                // A crash between schema changes and the identity backfill
                // leaves an explicit marker. A normal trial can retry the
                // idempotent backfill; safe mode only inspects the catalog.
                using var owner = Process.GetCurrentProcess();
                var marker = MigrationMarkerPath + "." + owner.Id;
                File.WriteAllText(marker,
                    $"{owner.Id}|{owner.StartTime.ToUniversalTime().Ticks}");
                BackfillPersistentMediaIds(connection);
                BackfillMediaEntities(connection);
                File.Delete(marker);
            }
            _initialized = true;
        }
    }

    private static void StartupSchemaCommand(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void BackfillPersistentMediaIds(SqliteConnection connection)
    {
        using var paths = connection.CreateCommand();
        paths.CommandText = """
            SELECT DISTINCT file_path
            FROM library_recent_baseline
            WHERE file_path <> '' AND media_id = '';
            """;
        using var reader = paths.ExecuteReader();
        var missing = new List<string>();
        while (reader.Read())
            missing.Add(reader.GetString(0));
        reader.Close();
        if (missing.Count == 0)
            return;

        using var transaction = connection.BeginTransaction();
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE library_recent_baseline
            SET media_id = $mediaId
            WHERE file_path = $path AND media_id = '';
            """;
        var mediaId = update.Parameters.Add("$mediaId", SqliteType.Text);
        var path = update.Parameters.Add("$path", SqliteType.Text);
        foreach (var filePath in missing)
        {
            mediaId.Value = Guid.NewGuid().ToString("N");
            path.Value = filePath;
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void BackfillMediaEntities(SqliteConnection connection)
    {
        if (ReadState(connection, "media_entities_backfilled") == "1")
            return;

        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO media_entities(media_id, file_path)
            SELECT MIN(media_id), file_path
            FROM library_recent_baseline
            WHERE file_path <> '' AND media_id <> ''
            GROUP BY file_path;

            INSERT OR IGNORE INTO media_entities(media_id, file_path)
            SELECT lower(hex(randomblob(16))), file_path
            FROM media_metadata WHERE file_path <> '';

            INSERT OR IGNORE INTO media_entities(media_id, file_path)
            SELECT lower(hex(randomblob(16))), file_path
            FROM library_recent_baseline
            WHERE file_path <> ''
            GROUP BY file_path;
            """;
        command.ExecuteNonQuery();
        using var reconcile = connection.CreateCommand();
        reconcile.Transaction = transaction;
        reconcile.CommandText = """
            UPDATE library_recent_baseline
            SET media_id = (SELECT media_id FROM media_entities
                            WHERE media_entities.file_path =
                                  library_recent_baseline.file_path)
            WHERE file_path <> '' AND EXISTS
                (SELECT 1 FROM media_entities
                 WHERE media_entities.file_path =
                       library_recent_baseline.file_path);
            """;
        reconcile.ExecuteNonQuery();
        WriteState(connection, transaction, "media_entities_backfilled", "1");
        transaction.Commit();
    }

    public static string EnsureMediaId(SqliteConnection connection,
        SqliteTransaction transaction, string filePath, string? preferredId = null)
    {
        var path = Path.GetFullPath(filePath);
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText =
                "SELECT media_id FROM media_entities WHERE file_path = $path;";
            read.Parameters.AddWithValue("$path", path);
            if (read.ExecuteScalar() is string existing)
                return existing;
        }

        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            using var previous = connection.CreateCommand();
            previous.Transaction = transaction;
            previous.CommandText =
                "SELECT file_path FROM media_entities WHERE media_id = $id;";
            previous.Parameters.AddWithValue("$id", preferredId);
            if (previous.ExecuteScalar() is string previousPath &&
                !string.Equals(previousPath, path,
                    StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(previousPath) && File.Exists(path))
            {
                // A rescan recognized the same file after an external rename.
                // Preserve its Fuse identity instead of minting a new one.
                MoveMediaId(connection, transaction, previousPath, path);
                return preferredId;
            }
        }

        var candidate = string.IsNullOrWhiteSpace(preferredId)
            ? Guid.NewGuid().ToString("N") : preferredId;
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR IGNORE INTO media_entities(media_id, file_path)
            VALUES($id, $path);
            """;
        insert.Parameters.AddWithValue("$path", path);
        var id = insert.Parameters.Add("$id", SqliteType.Text);
        id.Value = candidate;
        if (insert.ExecuteNonQuery() == 1)
            return candidate;

        // A historical baseline can contain a duplicate ID for another file.
        // Keep that file intact and allocate a new identity for this path.
        id.Value = Guid.NewGuid().ToString("N");
        insert.ExecuteNonQuery();
        return (string)id.Value;
    }

    public static void MoveMediaId(SqliteConnection connection,
        SqliteTransaction transaction, string oldPath, string newPath)
    {
        var source = Path.GetFullPath(oldPath);
        var destination = Path.GetFullPath(newPath);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            return; // Windows case-only changes must not delete the identity.
        using var sourceLookup = connection.CreateCommand();
        sourceLookup.Transaction = transaction;
        sourceLookup.CommandText =
            "SELECT media_id FROM media_entities WHERE file_path = $old;";
        sourceLookup.Parameters.AddWithValue("$old", source);
        if (sourceLookup.ExecuteScalar() is not string sourceId)
            return;

        // Reconnect measured history before dropping a provisional scan ID.
        // Pending checkpoints may still carry that ID, so keep an alias too.
        using (var reconnectHistory = connection.CreateCommand())
        {
            reconnectHistory.Transaction = transaction;
            reconnectHistory.CommandText = """
                INSERT INTO watch_media_aliases(old_media_id,media_id)
                SELECT media_id,$source FROM media_entities
                WHERE file_path=$new AND media_id<>$source
                ON CONFLICT(old_media_id) DO UPDATE SET media_id=excluded.media_id;
                UPDATE watch_intervals SET media_id=$source
                WHERE media_id IN (SELECT media_id FROM media_entities
                    WHERE file_path=$new AND media_id<>$source);
                INSERT INTO catalog_state(key,value)
                SELECT 'watch_aggregate_version','0' WHERE EXISTS
                    (SELECT 1 FROM media_entities WHERE file_path=$new AND media_id<>$source)
                ON CONFLICT(key) DO UPDATE SET value='0';
                INSERT INTO catalog_state(key,value)
                SELECT 'watch_history_epoch',$epoch WHERE EXISTS
                    (SELECT 1 FROM media_entities WHERE file_path=$new AND media_id<>$source)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value;
                """;
            reconnectHistory.Parameters.AddWithValue("$source", sourceId);
            reconnectHistory.Parameters.AddWithValue("$new", destination);
            reconnectHistory.Parameters.AddWithValue("$epoch", DateTime.UtcNow.Ticks.ToString());
            reconnectHistory.ExecuteNonQuery();
        }

        // A destination row can have been created by a scan that saw the new
        // path before the rename was reconciled. The source ID is the stable
        // identity; discard only that provisional destination identity.
        using var removeDestination = connection.CreateCommand();
        removeDestination.Transaction = transaction;
        removeDestination.CommandText =
            "DELETE FROM media_entities WHERE file_path = $new;";
        removeDestination.Parameters.AddWithValue("$new", destination);
        removeDestination.ExecuteNonQuery();

        using var move = connection.CreateCommand();
        move.Transaction = transaction;
        move.CommandText = """
            UPDATE media_entities SET file_path = $new
            WHERE file_path = $old;
            """;
        move.Parameters.AddWithValue("$old", source);
        move.Parameters.AddWithValue("$new", destination);
        move.ExecuteNonQuery();
    }

    private static void EnsureColumn(SqliteConnection connection, string table,
        string column, string definition)
    {
        using var inspect = connection.CreateCommand();
        inspect.CommandText = $"PRAGMA table_info({table});";
        using var reader = inspect.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column,
                    StringComparison.OrdinalIgnoreCase))
                return;
        }
        reader.Close();

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    public static void ConfigureConnection(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA temp_store=MEMORY;
            PRAGMA cache_size=-262144;
            PRAGMA mmap_size=536870912;
            PRAGMA busy_timeout=30000;
            PRAGMA foreign_keys=ON;
            """;
        command.ExecuteNonQuery();
    }

    public static long ReadRevision(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM catalog_state WHERE key = 'metadata_revision';";
        return long.TryParse(command.ExecuteScalar()?.ToString(), out var revision)
            ? revision : 0L;
    }

    public static void IncrementRevision(SqliteConnection connection,
        SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO catalog_state(key, value)
            VALUES('metadata_revision', '1')
            ON CONFLICT(key) DO UPDATE SET value =
                CAST(CAST(value AS INTEGER) + 1 AS TEXT);
            """;
        command.ExecuteNonQuery();
    }

    public static string? ReadState(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM catalog_state WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar()?.ToString();
    }

    public static void WriteState(SqliteConnection connection,
        SqliteTransaction transaction, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO catalog_state(key, value) VALUES($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>Rabats le journal WAL dans la base après une grosse migration.</summary>
    public static void Checkpoint()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 30
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=30000; PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // Le WAL demeure parfaitement valide si Fuze est en train de lire;
            // un prochain démarrage pourra le compacter.
        }
    }
}
