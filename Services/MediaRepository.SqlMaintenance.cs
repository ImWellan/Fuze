using System.IO;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal enum SqlMaintenanceStage
{
    QuickCheck, Indexes, WalCheckpoint, Relations, Statistics, Growth
}

internal sealed record SqlMaintenanceFinding(string Code, string Details,
    bool Critical = false);

internal sealed record SqlMaintenanceProbeResult(
    SqlMaintenanceStage Stage, IReadOnlyList<SqlMaintenanceFinding> Findings,
    long DatabaseBytes = 0, long WalBytes = 0, long MediaCount = 0,
    long ReclaimableBytes = 0, bool Changed = false);

public sealed partial class MediaRepository
{
    // Whitelist: an index name from a diagnostic result can never become
    // arbitrary SQL. These definitions mirror the catalogue's schema.
    private static readonly IReadOnlyDictionary<string, string> MaintenanceIndexes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ix_media_progress_media_id"] =
                "CREATE INDEX IF NOT EXISTS ix_media_progress_media_id ON media_progress(media_id);",
            ["ix_playlist_media_media_id"] =
                "CREATE INDEX IF NOT EXISTS ix_playlist_media_media_id ON playlist_media(media_id);",
            ["ix_media_metadata_title"] =
                "CREATE INDEX IF NOT EXISTS ix_media_metadata_title ON media_metadata(sort_title,display_title,file_path);",
            ["ix_media_metadata_tmdb"] =
                "CREATE INDEX IF NOT EXISTS ix_media_metadata_tmdb ON media_metadata(media_type,tmdb_id);",
            ["ix_media_metadata_series"] =
                "CREATE INDEX IF NOT EXISTS ix_media_metadata_series ON media_metadata(series_tmdb_id,season_number,episode_number);",
            ["ix_media_cast_person"] =
                "CREATE INDEX IF NOT EXISTS ix_media_cast_person ON media_cast(person_id,billing_order,file_path);",
            ["ix_library_files_order"] =
                "CREATE INDEX IF NOT EXISTS ix_library_files_order ON library_files(library_key,ordinal);",
            ["ix_library_recent_baseline_order"] =
                "CREATE INDEX IF NOT EXISTS ix_library_recent_baseline_order ON library_recent_baseline(library_key,ordinal);",
            ["ix_library_recent_baseline_media_id"] =
                "CREATE INDEX IF NOT EXISTS ix_library_recent_baseline_media_id ON library_recent_baseline(media_id);",
            ["ix_catalog_changes_scope"] =
                "CREATE INDEX IF NOT EXISTS ix_catalog_changes_scope ON catalog_changes(scope_key,revision);",
            ["ix_operation_journal_recent"] =
                "CREATE INDEX IF NOT EXISTS ix_operation_journal_recent ON operation_journal(created_ticks DESC);",
            ["ix_operation_journal_recovery"] =
                "CREATE INDEX IF NOT EXISTS ix_operation_journal_recovery ON operation_journal(state,created_ticks);"
        };

    internal SqlMaintenanceProbeResult RunSqlMaintenanceStage(
        SqlMaintenanceStage stage, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!File.Exists(FuzeCatalogDatabase.DatabasePath))
            return new SqlMaintenanceProbeResult(stage, []);

        // Diagnostics are read-only. Only the explicitly selected passive WAL
        // checkpoint or bounded SQLite statistics update opens for writes.
        using var connection = stage is SqlMaintenanceStage.WalCheckpoint or
            SqlMaintenanceStage.Statistics
            ? OpenMaintenanceWriteConnection()
            : OpenMaintenanceReadConnection();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 2;
        using var registration = RegisterSqliteInterrupt(connection,
            cancellation);
        var findings = new List<SqlMaintenanceFinding>();
        long databaseBytes = SafeFileLength(FuzeCatalogDatabase.DatabasePath);
        long walBytes = SafeFileLength(FuzeCatalogDatabase.DatabasePath + "-wal");
        long mediaCount = 0;
        long reclaimableBytes = 0;
        var changed = false;
        try
        {
            switch (stage)
            {
                case SqlMaintenanceStage.QuickCheck:
                    command.CommandText = "PRAGMA quick_check(1);";
                    var integrity = command.ExecuteScalar()?.ToString() ??
                        "Aucun résultat SQLite";
                    UiPerformanceTrace.Event("SQL_QUICK_CHECK", integrity);
                    if (!string.Equals(integrity, "ok",
                            StringComparison.OrdinalIgnoreCase))
                        findings.Add(new("sqlite-quick-check", integrity, true));
                    break;

                case SqlMaintenanceStage.Indexes:
                    command.CommandText =
                        "SELECT name FROM sqlite_master WHERE type='index';";
                    var present = new HashSet<string>(StringComparer.Ordinal);
                    using (var reader = command.ExecuteReader())
                        while (reader.Read())
                        {
                            cancellation.ThrowIfCancellationRequested();
                            present.Add(reader.GetString(0));
                        }
                    foreach (var missing in MaintenanceIndexes.Keys.Where(
                                 name => !present.Contains(name)))
                        findings.Add(new("index-missing:" + missing,
                            "Index standard absent : " + missing));
                    UiPerformanceTrace.Event("SQL_INDEX_CHECK",
                        $"missing={findings.Count}");
                    break;

                case SqlMaintenanceStage.WalCheckpoint:
                    if (walBytes < 32L * 1024 * 1024) break;
                    cancellation.ThrowIfCancellationRequested();
                    command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                    using (var reader = command.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            var busy = reader.GetInt32(0);
                            var frames = reader.GetInt32(1);
                            var checkpointed = reader.GetInt32(2);
                            changed = checkpointed > 0;
                            UiPerformanceTrace.Event("SQL_WAL_CHECKPOINT",
                                $"busy={busy} frames={frames} done={checkpointed} bytes={walBytes}");
                            if (busy != 0 && walBytes > 256L * 1024 * 1024)
                                findings.Add(new("wal-stalled",
                                    "Le checkpoint passif est retenu par des lecteurs actifs."));
                        }
                    }
                    break;

                case SqlMaintenanceStage.Relations:
                    command.CommandText = "PRAGMA foreign_key_check;";
                    using (var reader = command.ExecuteReader())
                        if (reader.Read())
                            findings.Add(new("foreign-key-invalid",
                                "Une relation SQLite déclarée est invalide.", true));
                    cancellation.ThrowIfCancellationRequested();
                    var orphanQueries = new (string Code, string Sql)[]
                    {
                        ("playlist-media-orphan", "SELECT 1 FROM playlist_media pm LEFT JOIN custom_playlists p ON p.playlist_id=pm.playlist_id WHERE p.playlist_id IS NULL LIMIT 1;"),
                        ("playlist-media-id-orphan", "SELECT 1 FROM playlist_media pm LEFT JOIN media_entities m ON m.media_id=pm.media_id WHERE pm.media_id IS NOT NULL AND m.media_id IS NULL LIMIT 1;"),
                        ("cast-media-orphan", "SELECT 1 FROM media_cast c LEFT JOIN media_metadata m ON m.file_path=c.file_path WHERE m.file_path IS NULL LIMIT 1;"),
                        ("progress-media-id-orphan", "SELECT 1 FROM media_progress p LEFT JOIN media_entities m ON m.media_id=p.media_id WHERE p.media_id IS NOT NULL AND m.media_id IS NULL LIMIT 1;")
                    };
                    foreach (var query in orphanQueries)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        command.CommandText = query.Sql;
                        if (command.ExecuteScalar() is not null)
                            findings.Add(new(query.Code,
                                "Relation orpheline détectée; examen requis."));
                    }
                    UiPerformanceTrace.Event("SQL_ORPHAN_CHECK",
                        $"issues={findings.Count}");
                    break;

                case SqlMaintenanceStage.Statistics:
                    cancellation.ThrowIfCancellationRequested();
                    command.CommandText =
                        "PRAGMA analysis_limit=1000; PRAGMA optimize;";
                    command.ExecuteNonQuery();
                    changed = true;
                    UiPerformanceTrace.Event("SQL_STATS_UPDATE",
                        "bounded=true");
                    break;

                case SqlMaintenanceStage.Growth:
                    command.CommandText = "PRAGMA page_count;";
                    var pages = Convert.ToInt64(command.ExecuteScalar());
                    command.CommandText = "PRAGMA freelist_count;";
                    var freePages = Convert.ToInt64(command.ExecuteScalar());
                    command.CommandText = "PRAGMA page_size;";
                    var pageSize = Convert.ToInt64(command.ExecuteScalar());
                    command.CommandText = "SELECT count(*) FROM media_entities;";
                    mediaCount = Convert.ToInt64(command.ExecuteScalar());
                    reclaimableBytes = freePages * pageSize;
                    if (pages > 0 && freePages * 100 / pages >= 30 &&
                        reclaimableBytes > 128L * 1024 * 1024)
                        findings.Add(new("compaction-candidate",
                            $"Environ {reclaimableBytes / (1024 * 1024)} Mo potentiellement récupérables. Aucune compaction automatique."));
                    if (walBytes > 256L * 1024 * 1024)
                        findings.Add(new("wal-large",
                            $"WAL de {walBytes / (1024 * 1024)} Mo; vérification nécessaire."));
                    UiPerformanceTrace.Event("SQL_COMPACTION_EVALUATED",
                        $"pages={pages} free={freePages} reclaim={reclaimableBytes}");
                    break;
            }
        }
        catch (SqliteException) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation);
        }
        cancellation.ThrowIfCancellationRequested();
        return new SqlMaintenanceProbeResult(stage, findings, databaseBytes,
            walBytes, mediaCount, reclaimableBytes, changed);
    }

    internal bool RebuildExpectedIndex(string name,
        CancellationToken cancellation)
    {
        if (!MaintenanceIndexes.TryGetValue(name, out var sql))
            throw new ArgumentException("Index non autorisé.", nameof(name));
        cancellation.ThrowIfCancellationRequested();
        using var connection = OpenMaintenanceWriteConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 10;
        command.CommandText = sql;
        using var registration = RegisterSqliteInterrupt(connection,
            cancellation);
        command.ExecuteNonQuery();
        cancellation.ThrowIfCancellationRequested();
        transaction.Commit();
        return true;
    }

    private static SqliteConnection OpenMaintenanceReadConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = FuzeCatalogDatabase.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static SqliteConnection OpenMaintenanceWriteConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = FuzeCatalogDatabase.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 1
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static CancellationTokenRegistration RegisterSqliteInterrupt(
        SqliteConnection connection, CancellationToken cancellation)
    {
        // Microsoft.Data.Sqlite.SqliteCommand.Cancel() is a documented no-op.
        // Each maintenance connection is dedicated and unpooled so the native
        // interrupt cannot affect an unrelated command or a later borrower.
        return cancellation.Register(static state =>
        {
            var active = (SqliteConnection)state!;
            if (active.Handle is { } handle)
                SQLitePCL.raw.sqlite3_interrupt(handle);
        }, connection);
    }

    private static long SafeFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        { return 0; }
    }
}
