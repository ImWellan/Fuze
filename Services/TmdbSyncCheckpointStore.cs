using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

/// <summary>
/// Durable TMDB synchronization journal. A stage is completed only after its
/// results have been written; actor IDs, rather than an array offset, identify
/// work that can be reused after a crash or a changed cast order.
/// </summary>
public sealed class TmdbSyncCheckpointStore
{
    public const string Metadata = "metadata";
    public const string Episodes = "episodes";
    public const string Actors = "actors";
    public const string Thumbnails = "thumbnails";
    public const string Finalize = "finalize";

    public sealed record Snapshot(string RunId, string Status,
        IReadOnlyDictionary<string, string> Stages, bool ExistingRun)
    {
        public bool Completed(string stage) =>
            Stages.TryGetValue(stage, out var state) && state == "Completed";
    }

    private readonly string _key;
    private readonly string _libraryName;

    public TmdbSyncCheckpointStore(string key, string libraryName)
    {
        _key = key;
        _libraryName = libraryName;
    }

    /// <summary>Read-only eligibility; never creates or resets a run.</summary>
    public bool HasPersistedCheckpoint()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var tables = connection.CreateCommand();
            tables.CommandTimeout = 1;
            tables.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('tmdb_sync_runs','tmdb_sync_stages')";
            if (Convert.ToInt64(tables.ExecuteScalar()) != 2) return false;
            using var command = connection.CreateCommand();
            command.CommandTimeout = 1;
            command.CommandText = """
                SELECT COUNT(*) FROM tmdb_sync_runs r WHERE r.sync_key=$key
                AND length(r.run_id)>0 AND length(r.source_signature)>0
                AND EXISTS(SELECT 1 FROM tmdb_sync_stages s WHERE s.sync_key=r.sync_key);
                """;
            command.Parameters.AddWithValue("$key", _key);
            return Convert.ToInt64(command.ExecuteScalar()) > 0;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            BackgroundSchedulerTrace.Event("BACKGROUND_TASK_CHECKPOINT_UNAVAILABLE", $"key={_key} error={error.Message}");
            return false;
        }
    }

    public static string Signature(IEnumerable<string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files.Where(path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            long length = -1;
            long ticks = 0;
            try
            {
                var info = new FileInfo(file);
                if (info.Exists)
                {
                    length = info.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
            }
            catch (Exception error) when (error is IOException or
                                           UnauthorizedAccessException)
            {
                // A missing/inaccessible file has a distinct signature.
            }
            hash.AppendData(Encoding.UTF8.GetBytes(
                $"{file.ToUpperInvariant()}\t{length}\t{ticks}\n"));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS tmdb_sync_runs (
                sync_key TEXT PRIMARY KEY,
                run_id TEXT NOT NULL,
                library_name TEXT NOT NULL,
                source_signature TEXT NOT NULL,
                stage TEXT NOT NULL DEFAULT 'metadata',
                status TEXT NOT NULL DEFAULT 'Pending',
                total INTEGER NOT NULL DEFAULT 0,
                completed INTEGER NOT NULL DEFAULT 0,
                errors INTEGER NOT NULL DEFAULT 0,
                updated_ticks INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tmdb_sync_stages (
                sync_key TEXT NOT NULL,
                stage TEXT NOT NULL,
                status TEXT NOT NULL,
                total INTEGER NOT NULL DEFAULT 0,
                completed INTEGER NOT NULL DEFAULT 0,
                errors INTEGER NOT NULL DEFAULT 0,
                updated_ticks INTEGER NOT NULL,
                PRIMARY KEY(sync_key, stage)
            );
            CREATE TABLE IF NOT EXISTS tmdb_sync_actors (
                sync_key TEXT NOT NULL,
                person_id INTEGER NOT NULL,
                language TEXT NOT NULL,
                status TEXT NOT NULL,
                error TEXT NOT NULL DEFAULT '',
                updated_ticks INTEGER NOT NULL,
                PRIMARY KEY(sync_key, person_id, language)
            );
            """;
        command.ExecuteNonQuery();
    }

    public Snapshot Begin(string signature, bool resumeRequested)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        EnsureSchema(connection);
        using var transaction = connection.BeginTransaction();
        string? oldSignature = null;
        string? oldStatus = null;
        string? oldRunId = null;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT run_id, source_signature, status FROM tmdb_sync_runs WHERE sync_key=$key";
            read.Parameters.AddWithValue("$key", _key);
            using var reader = read.ExecuteReader();
            if (reader.Read())
            {
                oldRunId = reader.GetString(0);
                oldSignature = reader.GetString(1);
                oldStatus = reader.GetString(2);
            }
        }

        var reuse = resumeRequested && oldRunId is not null &&
                    oldSignature == signature;
        var runId = reuse ? oldRunId! : Guid.NewGuid().ToString("N");
        if (!reuse)
        {
            using var clear = connection.CreateCommand();
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM tmdb_sync_stages WHERE sync_key=$key";
            clear.Parameters.AddWithValue("$key", _key);
            clear.ExecuteNonQuery();
            // Keep actor checkpoints across a changed file set. Each item is
            // verified against the current person record and portrait before
            // being considered complete again.
        }

        using (var pending = connection.CreateCommand())
        {
            pending.Transaction = transaction;
            pending.CommandText = """
                INSERT OR IGNORE INTO tmdb_sync_stages
                    (sync_key,stage,status,updated_ticks)
                VALUES($key,$stage,'Pending',$now);
                """;
            pending.Parameters.AddWithValue("$key", _key);
            var stage = pending.Parameters.Add("$stage", SqliteType.Text);
            pending.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            foreach (var name in new[] { Metadata, Episodes, Actors,
                         Thumbnails, Finalize })
            {
                stage.Value = name;
                pending.ExecuteNonQuery();
            }
        }

        using (var write = connection.CreateCommand())
        {
            write.Transaction = transaction;
            write.CommandText = """
                INSERT INTO tmdb_sync_runs(sync_key,run_id,library_name,source_signature,
                                           stage,status,updated_ticks)
                VALUES($key,$run,$name,$signature,'metadata',$status,$now)
                ON CONFLICT(sync_key) DO UPDATE SET
                    run_id=excluded.run_id, library_name=excluded.library_name,
                    source_signature=excluded.source_signature,
                    stage=CASE WHEN $reuse=1 THEN tmdb_sync_runs.stage ELSE 'metadata' END,
                    status=excluded.status, updated_ticks=excluded.updated_ticks;
                """;
            write.Parameters.AddWithValue("$key", _key);
            write.Parameters.AddWithValue("$run", runId);
            write.Parameters.AddWithValue("$name", _libraryName);
            write.Parameters.AddWithValue("$signature", signature);
            write.Parameters.AddWithValue("$status", reuse && oldStatus == "Completed"
                ? "Completed" : "Running");
            write.Parameters.AddWithValue("$reuse", reuse ? 1 : 0);
            write.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            write.ExecuteNonQuery();
        }

        var stages = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var readStages = connection.CreateCommand())
        {
            readStages.Transaction = transaction;
            readStages.CommandText = "SELECT stage,status FROM tmdb_sync_stages WHERE sync_key=$key";
            readStages.Parameters.AddWithValue("$key", _key);
            using var reader = readStages.ExecuteReader();
            while (reader.Read())
                stages[reader.GetString(0)] = reader.GetString(1);
        }
        transaction.Commit();
        BackgroundSchedulerTrace.Event("SYNC_RESUME",
            $"key={_key} run={runId} reused={reuse} previous={oldStatus} " +
            $"stage={string.Join(',', stages.Select(pair => pair.Key + ':' + pair.Value))}");
        return new Snapshot(runId, reuse && oldStatus == "Completed"
            ? "Completed" : "Running", stages, oldRunId is not null);
    }

    public void SetStage(string stage, string status, int total = 0,
        int completed = 0, int errors = 0)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        EnsureSchema(connection);
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO tmdb_sync_stages(sync_key,stage,status,total,completed,errors,updated_ticks)
                VALUES($key,$stage,$status,$total,$completed,$errors,$now)
                ON CONFLICT(sync_key,stage) DO UPDATE SET status=excluded.status,
                    total=excluded.total, completed=excluded.completed,
                    errors=excluded.errors, updated_ticks=excluded.updated_ticks;
                """;
            command.Parameters.AddWithValue("$key", _key);
            command.Parameters.AddWithValue("$stage", stage);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$total", total);
            command.Parameters.AddWithValue("$completed", completed);
            command.Parameters.AddWithValue("$errors", errors);
            command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            command.ExecuteNonQuery();
        }
        using (var run = connection.CreateCommand())
        {
            run.Transaction = transaction;
            run.CommandText = """
                UPDATE tmdb_sync_runs SET stage=$stage,status=$status,total=$total,
                    completed=$completed,errors=$errors,updated_ticks=$now
                WHERE sync_key=$key;
                """;
            run.Parameters.AddWithValue("$key", _key);
            run.Parameters.AddWithValue("$stage", stage);
            run.Parameters.AddWithValue("$status", stage == Finalize && status == "Completed"
                ? "Completed" : status == "Failed" ? "Failed" : "Running");
            run.Parameters.AddWithValue("$total", total);
            run.Parameters.AddWithValue("$completed", completed);
            run.Parameters.AddWithValue("$errors", errors);
            run.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            run.ExecuteNonQuery();
        }
        transaction.Commit();
        BackgroundSchedulerTrace.Event("SYNC_CHECKPOINT",
            $"key={_key} stage={stage} status={status} completed={completed} total={total} errors={errors}");
    }

    public HashSet<int> CompletedActors(string language)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        EnsureSchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT person_id FROM tmdb_sync_actors
            WHERE sync_key=$key AND language=$language AND status='Completed';
            """;
        command.Parameters.AddWithValue("$key", _key);
        command.Parameters.AddWithValue("$language", language);
        using var reader = command.ExecuteReader();
        var result = new HashSet<int>();
        while (reader.Read())
            result.Add(reader.GetInt32(0));
        return result;
    }

    public bool IsStageCompleted(string stage)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        EnsureSchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT status FROM tmdb_sync_stages
            WHERE sync_key=$key AND stage=$stage;
            """;
        command.Parameters.AddWithValue("$key", _key);
        command.Parameters.AddWithValue("$stage", stage);
        return string.Equals(command.ExecuteScalar() as string,
            "Completed", StringComparison.Ordinal);
    }

    public void RecordActors(string language, IReadOnlyCollection<int> successful,
        IReadOnlyDictionary<int, string> failed, int total, int completed,
        int totalErrors)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        EnsureSchema(connection);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO tmdb_sync_actors(sync_key,person_id,language,status,error,updated_ticks)
            VALUES($key,$person,$language,$status,$error,$now)
            ON CONFLICT(sync_key,person_id,language) DO UPDATE SET
                status=excluded.status,error=excluded.error,updated_ticks=excluded.updated_ticks;
            """;
        command.Parameters.AddWithValue("$key", _key);
        var person = command.Parameters.Add("$person", SqliteType.Integer);
        command.Parameters.AddWithValue("$language", language);
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var error = command.Parameters.Add("$error", SqliteType.Text);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        foreach (var personId in successful)
        {
            person.Value = personId;
            status.Value = "Completed";
            error.Value = "";
            command.ExecuteNonQuery();
        }
        foreach (var item in failed)
        {
            person.Value = item.Key;
            status.Value = "Failed";
            error.Value = item.Value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        SetStage(Actors, "Running", total, completed, totalErrors);
        BackgroundSchedulerTrace.Event("SYNC_ITEMS_COMPLETED",
            $"key={_key} completed={completed} total={total} batch={successful.Count}");
        BackgroundSchedulerTrace.Event("SYNC_ITEMS_REMAINING",
            $"key={_key} remaining={Math.Max(0, total - completed)}");
    }

    public void Pause(string reason)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        EnsureSchema(connection);
        using var transaction = connection.BeginTransaction();
        using (var stage = connection.CreateCommand())
        {
            stage.Transaction = transaction;
            stage.CommandText = """
                UPDATE tmdb_sync_stages SET status='Paused',updated_ticks=$now
                WHERE sync_key=$key AND status='Running';
                """;
            stage.Parameters.AddWithValue("$key", _key);
            stage.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            stage.ExecuteNonQuery();
        }
        using (var run = connection.CreateCommand())
        {
            run.Transaction = transaction;
            run.CommandText = """
                UPDATE tmdb_sync_runs SET status='Paused',updated_ticks=$now
                WHERE sync_key=$key AND status<>'Completed';
                """;
            run.Parameters.AddWithValue("$key", _key);
            run.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            run.ExecuteNonQuery();
        }
        transaction.Commit();
        BackgroundSchedulerTrace.Event("SYNC_CHECKPOINT", $"key={_key} status=Paused reason={reason}");
    }
}
