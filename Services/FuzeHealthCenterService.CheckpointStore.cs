using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    // Reconstructible diagnostics only, in a separate local database. This
    // avoids rewriting every verified unit and every finding at each checkpoint.
    private static SqliteConnection OpenCheckpointStore()
    {
        Directory.CreateDirectory(StateDirectory);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(StateDirectory, "analysis-cache.sqlite3"), DefaultTimeout = 5 }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS verified_units (
                    deep INTEGER NOT NULL, stage TEXT NOT NULL, unit_id TEXT NOT NULL,
                    payload TEXT NOT NULL, PRIMARY KEY(deep,stage,unit_id));
                CREATE TABLE IF NOT EXISTS verified_stages (
                    deep INTEGER NOT NULL, stage TEXT NOT NULL, payload TEXT NOT NULL,
                    PRIMARY KEY(deep,stage));
                """;
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void StoreVerifiedStage(bool deep, string stage, VerifiedStage value, HashSet<string> modified)
    {
        using var connection = OpenCheckpointStore();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO verified_units(deep,stage,unit_id,payload) VALUES($deep,$stage,$id,$payload)
            ON CONFLICT(deep,stage,unit_id) DO UPDATE SET payload=excluded.payload;
            """;
        command.Parameters.AddWithValue("$deep", deep ? 1 : 0);
        command.Parameters.AddWithValue("$stage", stage);
        command.Parameters.AddWithValue("$id", ""); command.Parameters.AddWithValue("$payload", "");
        foreach (var id in modified)
        {
            if (!value.Units.TryGetValue(id, out var unit)) continue;
            command.Parameters["$id"].Value = id;
            command.Parameters["$payload"].Value = JsonSerializer.Serialize(unit);
            command.ExecuteNonQuery();
        }
        if (value.Complete)
        {
            using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT unit_id FROM verified_units WHERE deep=$deep AND stage=$stage;";
            read.Parameters.AddWithValue("$deep", deep ? 1 : 0); read.Parameters.AddWithValue("$stage", stage);
            var obsolete = new List<string>();
            using (var reader = read.ExecuteReader())
                while (reader.Read()) if (!value.Units.ContainsKey(reader.GetString(0))) obsolete.Add(reader.GetString(0));
            command.CommandText = "DELETE FROM verified_units WHERE deep=$deep AND stage=$stage AND unit_id=$id;";
            command.Parameters.RemoveAt("$payload");
            foreach (var id in obsolete)
            { command.Parameters["$id"].Value = id; command.ExecuteNonQuery(); }
        }
        // Global checks (not an individual unit) are stored only once. Unit
        // findings already reside in their own rows, without JSON duplication.
        var metadata = value with { Units = [], Issues = value.Issues.Where(i => i.CheckUnit.Length == 0).ToArray(),
            External = true, StoredUnitCount = value.Units.Count };
        using var stageCommand = connection.CreateCommand();
        stageCommand.Transaction = transaction;
        stageCommand.CommandText = """
            INSERT INTO verified_stages(deep,stage,payload) VALUES($deep,$stage,$payload)
            ON CONFLICT(deep,stage) DO UPDATE SET payload=excluded.payload;
            """;
        stageCommand.Parameters.AddWithValue("$deep", deep ? 1 : 0); stageCommand.Parameters.AddWithValue("$stage", stage);
        stageCommand.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(metadata));
        stageCommand.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void WriteAnalysisCheckpoint(AnalysisCheckpoint checkpoint)
    {
        var small = checkpoint with
        {
            // The manifest is small, with cursor/state/dependencies only. The
            // transaction committed just before it contains all diagnostic rows.
            Issues = [], Stages = (checkpoint.Stages ?? []).ToDictionary(p => p.Key,
                p => p.Value.External ? p.Value with { Units = [], Issues = [] } : p.Value)
        };
        WriteAtomically(CheckpointPath(checkpoint.Deep), JsonSerializer.Serialize(small));
    }

    private static AnalysisCheckpoint HydrateCheckpoint(AnalysisCheckpoint checkpoint)
    {
        if (checkpoint.Stages is null || !checkpoint.Stages.Values.Any(s => s.External)) return checkpoint;
        using var connection = OpenCheckpointStore();
        var stages = new Dictionary<string, VerifiedStage>(checkpoint.Stages, StringComparer.Ordinal);
        foreach (var (name, saved) in checkpoint.Stages.Where(p => p.Value.External))
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT payload FROM verified_stages WHERE deep=$deep AND stage=$stage;";
                command.Parameters.AddWithValue("$deep", checkpoint.Deep ? 1 : 0); command.Parameters.AddWithValue("$stage", name);
                var text = command.ExecuteScalar()?.ToString();
                var metadata = text is null ? null : JsonSerializer.Deserialize<VerifiedStage>(text);
                var units = new Dictionary<string, VerifiedUnit>(StringComparer.Ordinal);
                command.CommandText = "SELECT unit_id,payload FROM verified_units WHERE deep=$deep AND stage=$stage;";
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                    {
                        try
                        {
                            var unit = JsonSerializer.Deserialize<VerifiedUnit>(reader.GetString(1));
                            if (unit is { Source: not null, TaskId: not null, Issues: not null } && unit.Issues.All(ValidStoredIssue))
                                units[reader.GetString(0)] = unit;
                        }
                        catch (JsonException error) { UiPerformanceTrace.Event("HEALTH_CHECKPOINT_UNIT_INVALID", error.ToString()); }
                    }
                // A crash after SQL commit but before manifest replacement is
                // safe: source hashes still validate each recovered unit. Never
                // claim an old stage is complete against a different source.
                var compatible = metadata?.Source == saved.Source && metadata.TaskId == saved.TaskId &&
                    metadata.SchemaVersion == saved.SchemaVersion && units.Count == metadata.StoredUnitCount;
                var globals = metadata?.Issues?.Where(ValidStoredIssue) ?? [];
                stages[name] = saved with { Units = units, Complete = saved.Complete && compatible,
                    Issues = globals.Concat(units.Values.SelectMany(u => u.Issues)).DistinctBy(i => i.Id).ToArray() };
            }
            catch (Exception error) when (error is SqliteException or JsonException)
            {
                stages[name] = saved with { Complete = false, Units = [], Issues = [] };
                UiPerformanceTrace.Event("HEALTH_CHECKPOINT_STAGE_INVALID", $"stage={name} error={error}");
            }
        }
        return checkpoint with { Stages = stages, Issues = stages.Values.SelectMany(s => s.Issues).DistinctBy(i => i.Id).ToArray() };
    }
}
