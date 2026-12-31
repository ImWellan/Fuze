using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum FuzeOperationState
{
    Pending,
    InProgress,
    Completed,
    UndoAvailable,
    UndoInProgress,
    Undone,
    Failed,
    RecoveryRequired
}

internal sealed record FuzeJournalPathMove(string OldPath, string NewPath,
    bool IsDirectory, long FileLength = -1, long CreationUtcTicks = 0,
    string? MediaId = null, long WrittenUtcTicks = 0, string[]? DisplacedMediaIds = null);

internal sealed record FuzePlaylistRelation(string PlaylistId,
    string LibraryName, bool ShowInLibrary);

internal sealed record FuzePlaylistPathState(string PlaylistId,
    string MediaId, string Location, string AuthoritativePath);

internal sealed record FuzePlaylistEdit(string PlaylistId, string Name,
    string LibraryName, bool ShowInLibrary, string CustomImagePath,
    DateTime ModifiedUtc, SmartPlaylistRuleGroup? SmartRules = null,
    string Kind = "Normal");

internal sealed record FuzeDeletedPlaylist(int Ordinal,
    CustomPlaylistData Playlist, CustomPlaylistResumeData? Resume = null);

internal sealed record FuzeWatchSnapshot(string MediaId, string Path,
    bool HasProgress, long PositionMilliseconds,
    long DurationMilliseconds, bool IsWatched);

internal sealed record FuzeUserStateSnapshot(string MediaId, string Path,
    MediaUserStateField Field, bool Value);

internal sealed record FuzeJournalEntry(
    string Id, string Type, string Description, string EntityId,
    string BeforeJson, string AfterJson, string ResourcesJson,
    string BackupId, FuzeOperationState State, bool Undoable,
    DateTime CreatedUtc, DateTime UpdatedUtc, string Error)
{
    public T? Before<T>() => JsonSerializer.Deserialize<T>(BeforeJson);
    public T? After<T>() => JsonSerializer.Deserialize<T>(AfterJson);
    public T? Resources<T>() => JsonSerializer.Deserialize<T>(ResourcesJson);
}

/// <summary>
/// Persistent write-ahead journal for user mutations. The catalogue remains
/// authoritative; this table records the intent before the first side effect.
/// An undo must be checked against the current catalogue/files before it is
/// marked UndoInProgress. SQLite snapshots include this table automatically.
/// </summary>
internal sealed partial class FuzeOperationJournal
{
    // Ignore historical commands for retired user-state fields. Numeric values
    // of the remaining enum are stable; no dead command is revived by Undo or
    // startup recovery, nor allowed to block an unrelated later-operation check.
    private static readonly string CurrentUserStateFields =
        string.Join(',', Enum.GetValues<MediaUserStateField>().Select(field => (int)field));
    private static readonly string CurrentOperationPredicate =
        "CASE operation_type WHEN 'MediaUserState' THEN CASE WHEN json_valid(before_json) " +
        "THEN json_extract(before_json, '$.Field') IN (" + CurrentUserStateFields + ") ELSE 1 END " +
        "WHEN 'Undo' THEN NOT EXISTS (SELECT 1 FROM operation_journal AS retired " +
        "WHERE retired.operation_id=operation_journal.entity_id AND retired.operation_type='MediaUserState' " +
        "AND CASE WHEN json_valid(retired.before_json) THEN json_extract(retired.before_json, '$.Field') NOT IN (" +
        CurrentUserStateFields + ") ELSE 0 END) ELSE 1 END";

    public static string? MediaIdForPath(string path)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$path;";
        command.Parameters.AddWithValue("$path", path);
        return command.ExecuteScalar()?.ToString();
    }

    public bool HasUnresolvedRenames()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM operation_journal WHERE operation_type='FileRename' AND state IN ('Pending','InProgress','UndoInProgress','RecoveryRequired'))";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    public static string? PathForMediaId(string mediaId)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_path FROM media_entities WHERE media_id=$id;";
        command.Parameters.AddWithValue("$id", mediaId);
        return command.ExecuteScalar()?.ToString();
    }

    public FuzeJournalEntry Create(string type, string description,
        string? entityId, object? before, object? after, object? resources,
        bool undoable, string? backupId = null)
    {
        var now = DateTime.UtcNow;
        var entry = new FuzeJournalEntry(Guid.NewGuid().ToString("N"), type,
            description, entityId ?? string.Empty, Serialize(before),
            Serialize(after), Serialize(resources), backupId ?? string.Empty,
            FuzeOperationState.Pending, undoable, now, now, string.Empty);
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO operation_journal(operation_id, operation_type,
                description, entity_id, before_json, after_json, resources_json,
                backup_id, state, undoable, created_ticks, updated_ticks, error)
            VALUES ($id, $type, $description, $entity, $before, $after,
                $resources, $backup, $state, $undoable, $created, $updated, '');
            """;
        command.Parameters.AddWithValue("$id", entry.Id);
        command.Parameters.AddWithValue("$type", entry.Type);
        command.Parameters.AddWithValue("$description", entry.Description);
        command.Parameters.AddWithValue("$entity", entry.EntityId);
        command.Parameters.AddWithValue("$before", entry.BeforeJson);
        command.Parameters.AddWithValue("$after", entry.AfterJson);
        command.Parameters.AddWithValue("$resources", entry.ResourcesJson);
        command.Parameters.AddWithValue("$backup", entry.BackupId);
        command.Parameters.AddWithValue("$state", entry.State.ToString());
        command.Parameters.AddWithValue("$undoable", entry.Undoable ? 1 : 0);
        command.Parameters.AddWithValue("$created", now.Ticks);
        command.Parameters.AddWithValue("$updated", now.Ticks);
        command.ExecuteNonQuery();
        UiPerformanceTrace.Event("OPERATION_CREATED",
            $"id={entry.Id} type={type} entity={entry.EntityId} backup={entry.BackupId}");
        return entry;
    }

    public void Start(string id) => Transition(id, FuzeOperationState.Pending,
        FuzeOperationState.InProgress, "OPERATION_STARTED");

    public void UpdateAfter(string id, object after)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE operation_journal SET after_json=$after, updated_ticks=$now
            WHERE operation_id=$id AND state='InProgress';
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$after", Serialize(after));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("L’opération n’est plus en cours.");
    }

    public void Complete(string id, bool undoable) => Transition(id,
        FuzeOperationState.InProgress,
        undoable ? FuzeOperationState.UndoAvailable : FuzeOperationState.Completed,
        "OPERATION_COMPLETED");

    public void Fail(string id, Exception error)
    {
        SetError(id, FuzeOperationState.Failed, error.ToString());
        UiPerformanceTrace.Event("OPERATION_FAILED", $"id={id} error={error}");
    }

    public void RequireRecovery(string id, string reason)
    {
        SetError(id, FuzeOperationState.RecoveryRequired, reason);
        UiPerformanceTrace.Event("OPERATION_RECOVERY_REQUIRED",
            $"id={id} reason={reason}");
    }

    public FuzeJournalEntry BeginUndo(string id)
    {
        var entry = Get(id) ?? throw new InvalidDataException(
            "L’opération n’existe plus dans le journal.");
        if (!CanUndo(entry))
            throw new InvalidOperationException("Cette opération n’est plus annulable.");
        UiPerformanceTrace.Event("UNDO_REQUESTED", $"id={id} type={entry.Type}");
        Transition(id, FuzeOperationState.UndoAvailable,
            FuzeOperationState.UndoInProgress, "UNDO_STARTED");
        return entry;
    }

    public void CompleteUndo(string id) => Transition(id,
        FuzeOperationState.UndoInProgress, FuzeOperationState.Undone,
        "UNDO_COMPLETED");

    public void FailUndo(string id, Exception error, bool recoveryRequired = false)
    {
        SetError(id, recoveryRequired ? FuzeOperationState.RecoveryRequired :
            FuzeOperationState.UndoAvailable, error.ToString());
        UiPerformanceTrace.Event("UNDO_FAILED", $"id={id} error={error}");
    }

    public FuzeJournalEntry? Get(string id)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM operation_journal WHERE operation_id=$id AND (" + CurrentOperationPredicate + ");";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    internal static long UndoCutoffTicks(int days) =>
        days == 0 ? DateTime.MaxValue.Ticks : DateTime.UtcNow.AddDays(-days).Ticks;

    internal static bool CanUndo(FuzeJournalEntry entry) =>
        entry.Undoable && entry.State == FuzeOperationState.UndoAvailable &&
        entry.CreatedUtc.Ticks > UndoCutoffTicks(FuzeBackupService.LoadPreferences().UndoRetentionDays);

    // Never expire interruption/recovery records or an original operation still
    // needed to reconcile an interrupted Undo. Other diagnostics are independent.
    private const string ExpiredUndo = """
        (undoable=1 OR operation_type='Undo')
        AND state IN ('UndoAvailable','Undone','Completed','Failed')
        AND created_ticks <= $cutoff
        AND NOT EXISTS (SELECT 1 FROM operation_journal AS pending
            WHERE pending.operation_type='Undo' AND pending.entity_id=operation_journal.operation_id
            AND pending.state IN ('Pending','InProgress','UndoInProgress','RecoveryRequired'))
        """;

    private const string PendingBackupCleanup = "expired_undo_backup_ids";

    internal static HashSet<string> PruneExpiredUndo(int days)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM catalog_state WHERE key=$key;";
        command.Parameters.AddWithValue("$key", PendingBackupCleanup);
        var pending = command.ExecuteScalar() as string ?? "";
        command.Parameters.Clear();
        var backups = pending.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Where(id => Guid.TryParseExact(id, "N", out _)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        command.CommandText = "DELETE FROM operation_journal WHERE " + ExpiredUndo + " RETURNING backup_id;";
        command.Parameters.AddWithValue("$cutoff", UndoCutoffTicks(days));
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (Guid.TryParseExact(reader.GetString(0), "N", out _))
                    backups.Add(reader.GetString(0));
        if (backups.Count > 0)
        {
            command.Parameters.Clear();
            command.CommandText = "SELECT backup_id FROM operation_journal WHERE backup_id<>'';";
            using var references = command.ExecuteReader();
            while (references.Read()) backups.Remove(references.GetString(0));
        }
        // Keep only IDs (never file paths) until the archive cleanup succeeds.
        // A locked backup or a restart between SQL and disk cleanup is retryable.
        if (pending.Length != 0 || backups.Count != 0)
            FuzeCatalogDatabase.WriteState(connection, transaction, PendingBackupCleanup, string.Join(",", backups));
        transaction.Commit();
        return backups;
    }

    internal static void SavePendingBackupCleanup(IEnumerable<string> ids)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        FuzeCatalogDatabase.WriteState(connection, transaction, PendingBackupCleanup, string.Join(",", ids));
        transaction.Commit();
    }

    public IReadOnlyList<FuzeJournalEntry> Recent(int limit = 100)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM operation_journal WHERE (
            """ + CurrentOperationPredicate + ") AND NOT (" + ExpiredUndo + """
            )
            ORDER BY created_ticks DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$cutoff", UndoCutoffTicks(FuzeBackupService.LoadPreferences().UndoRetentionDays));
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        using var reader = command.ExecuteReader();
        var entries = new List<FuzeJournalEntry>();
        while (reader.Read()) entries.Add(Read(reader));
        return entries;
    }

    public bool HasLaterAppliedOperation(FuzeJournalEntry entry)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM operation_journal
            WHERE rowid > (SELECT rowid FROM operation_journal
                           WHERE operation_id=$id)
              AND state IN ('Completed', 'UndoAvailable', 'InProgress',
                            'UndoInProgress', 'RecoveryRequired')
              AND (
            """ + CurrentOperationPredicate + """
              )
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", entry.Id);
        return command.ExecuteScalar() is not null;
    }

    public IReadOnlyList<FuzeJournalEntry> Unfinished()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM operation_journal
            WHERE state IN ('Pending', 'InProgress', 'UndoInProgress',
                            'RecoveryRequired')
              AND (
            """ + CurrentOperationPredicate + """
              )
            ORDER BY created_ticks;
            """;
        using var reader = command.ExecuteReader();
        var entries = new List<FuzeJournalEntry>();
        while (reader.Read()) entries.Add(Read(reader));
        return entries;
    }

    /// <summary>
    /// Recover a rename interrupted between a filesystem move and the SQL
    /// path transaction. Never overwrite an occupied old path. Ambiguous
    /// states remain in RecoveryRequired for manual inspection.
    /// </summary>
    public void RecoverInterruptedRenames()
    {
        foreach (var entry in Unfinished())
        {
            // Start() is persisted before the first mutation. A Pending entry
            // therefore cannot have touched the authoritative data.
            if (entry.State == FuzeOperationState.Pending)
            {
                SetState(entry.Id, FuzeOperationState.Failed);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=never_started");
                continue;
            }
            if (entry.Type is "MovieVersionGroup" or "MovieVersionDetach")
            {
                try
                {
                    using var connection = FuzeCatalogDatabase.OpenConnection();
                    if (entry.Type == "MovieVersionDetach")
                    {
                        var versionId = entry.After<string>();
                        var oldWork = entry.Before<string>();
                        using var command = connection.CreateCommand();
                        command.CommandText =
                            "SELECT work_id FROM movie_versions WHERE version_id=$id;";
                        command.Parameters.AddWithValue("$id", versionId ?? "");
                        var currentWork = command.ExecuteScalar() as string;
                        SetState(entry.Id, currentWork == oldWork
                            ? FuzeOperationState.Failed : FuzeOperationState.Completed);
                    }
                    else
                    {
                        var ids = entry.Before<string[]>() ?? [];
                        var attached = new HashSet<string>(
                            StringComparer.OrdinalIgnoreCase);
                        foreach (var id in ids)
                        {
                            using var command = connection.CreateCommand();
                            command.CommandText =
                                "SELECT work_id FROM movie_versions WHERE version_id=$id;";
                            command.Parameters.AddWithValue("$id", id);
                            if (command.ExecuteScalar() is string workId)
                                attached.Add(workId);
                        }
                        if (ids.Length > 1 && attached.Count == 1)
                        {
                            using var count = connection.CreateCommand();
                            count.CommandText = """
                                SELECT COUNT(*) FROM movie_versions
                                WHERE version_id IN (
                                """ + string.Join(',', ids.Select((_, index) =>
                                    "$id" + index)) + ");";
                            for (var index = 0; index < ids.Length; index++)
                                count.Parameters.AddWithValue("$id" + index, ids[index]);
                            SetState(entry.Id,
                                Convert.ToInt32(count.ExecuteScalar()) == ids.Length
                                    ? FuzeOperationState.Completed
                                    : FuzeOperationState.RecoveryRequired);
                        }
                        else if (attached.Count == 0)
                            SetState(entry.Id, FuzeOperationState.Failed);
                        else
                            RequireRecovery(entry.Id,
                                "Regroupement interrompu : relations à examiner.");
                    }
                }
                catch (Exception error)
                {
                    RequireRecovery(entry.Id, error.ToString());
                }
                continue;
            }
            if (entry.Type is "TmdbAssociation" or "MediaEdit")
            {
                RecoverInterruptedMetadata(entry);
                continue;
            }
            if (entry.Type == "WatchState")
            {
                RecoverInterruptedWatchState(entry);
                continue;
            }
            if (entry.Type == "MediaUserState")
            {
                RecoverInterruptedUserState(entry);
                continue;
            }
            if (entry.Type is "PlaylistAssociation" or "PlaylistDelete" or
                "PlaylistEdit" or "PlaylistCreate" or
                "HealthPlaylistPathRepair")
            {
                RecoverInterruptedPlaylist(entry);
                continue;
            }
            if (entry.Type == "Undo")
            {
                var original = Get(entry.EntityId);
                if (original?.State == FuzeOperationState.Undone)
                    SetState(entry.Id, FuzeOperationState.Completed);
                else if (original?.State == FuzeOperationState.UndoAvailable)
                    SetState(entry.Id, FuzeOperationState.Failed);
                else
                    RequireRecovery(entry.Id,
                        "Annulation interrompue; état de l’opération d’origine ambigu.");
                continue;
            }
            if (entry.Type != "FileRename")
            {
                if (entry.State != FuzeOperationState.RecoveryRequired)
                    RequireRecovery(entry.Id,
                        "Opération interrompue; vérification manuelle nécessaire.");
                continue;
            }
            try
            {
                var moves = entry.Resources<FuzeJournalPathMove[]>() ?? [];
                if (moves.Length == 0)
                    throw new InvalidDataException("Chemins de renommage absents.");
                if (HasRenameChain(moves))
                {
                    RecoverRenameChain(entry, moves);
                    continue;
                }
                using var connection = FuzeCatalogDatabase.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT media_id,file_path FROM media_entities;";
                using var reader = command.ExecuteReader();
                var catalogPaths = new List<string>();
                var identities = moves.Where(move => !string.IsNullOrWhiteSpace(move.MediaId)).Select(move => move.MediaId!).ToHashSet(StringComparer.Ordinal);
                var displacedIds = moves.SelectMany(move => move.DisplacedMediaIds ?? []).ToHashSet(StringComparer.Ordinal);
                while (reader.Read())
                    if ((identities.Count == 0 || identities.Contains(reader.GetString(0))) && !displacedIds.Contains(reader.GetString(0)))
                        catalogPaths.Add(reader.GetString(1));
                reader.Close();
                var catalogAtNew = moves.Any(move => catalogPaths.Any(path =>
                    IsWithin(path, move.NewPath, move.IsDirectory)));
                var catalogAtOld = moves.Any(move => catalogPaths.Any(path =>
                    IsWithin(path, move.OldPath, move.IsDirectory)));
                var allAtNew = moves.All(move => Exists(move.NewPath, move.IsDirectory) &&
                    !Exists(move.OldPath, move.IsDirectory) &&
                    MatchesFingerprint(move, move.NewPath));
                var allAtOld = moves.All(move => Exists(move.OldPath, move.IsDirectory) &&
                    !Exists(move.NewPath, move.IsDirectory) &&
                    MatchesFingerprint(move, move.OldPath));
                if (entry.State == FuzeOperationState.UndoInProgress &&
                    catalogAtOld && !catalogAtNew && allAtOld)
                {
                    SetState(entry.Id, FuzeOperationState.Undone);
                    UiPerformanceTrace.Event("OPERATION_RECOVERED",
                        $"id={entry.Id} result=undo_committed");
                    continue;
                }
                if (entry.State == FuzeOperationState.UndoInProgress &&
                    catalogAtNew && !catalogAtOld && allAtNew)
                {
                    SetState(entry.Id, FuzeOperationState.UndoAvailable);
                    UiPerformanceTrace.Event("OPERATION_RECOVERED",
                        $"id={entry.Id} result=undo_not_applied");
                    continue;
                }
                if (catalogAtNew && !catalogAtOld && allAtNew)
                {
                    // SQLite committed, but the completion marker did not.
                    SetState(entry.Id, FuzeOperationState.UndoAvailable);
                    UiPerformanceTrace.Event("OPERATION_RECOVERED",
                        $"id={entry.Id} result=committed");
                    continue;
                }
                if (catalogAtNew)
                    throw new IOException("Catalogue et fichiers partiellement divergents.");
                var recoveryMoves = new List<MediaRenameMove>();
                foreach (var move in moves.Reverse())
                {
                    if (!Exists(move.NewPath, move.IsDirectory)) continue;
                    if (Exists(move.OldPath, move.IsDirectory))
                        throw new IOException("Ancien chemin déjà occupé : " + move.OldPath);
                    if (!MatchesFingerprint(move, move.NewPath))
                        throw new IOException("Le fichier déplacé ne correspond plus à l’opération : " +
                            move.NewPath);
                    recoveryMoves.Add(new MediaRenameMove(move.NewPath, move.OldPath, move.IsDirectory));
                }
                MediaRenameService.ApplyPhysical(recoveryMoves, CancellationToken.None);
                SetState(entry.Id, FuzeOperationState.Failed);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=rolled_back");
            }
            catch (Exception error)
            {
                RequireRecovery(entry.Id, error.ToString());
            }
        }
    }

    private void RecoverInterruptedMetadata(FuzeJournalEntry entry)
    {
        try
        {
            var paths = entry.Resources<string[]>() ?? [];
            if (paths.Length == 0)
                throw new InvalidDataException("Chemins média manquants.");
            var before = entry.Before<TmdbMediaMetadata[]>() ?? [];
            var after = entry.After<TmdbMediaMetadata[]>() ?? [];
            var current = MediaRepository.Shared.LoadForFiles(paths);
            static bool Matches(IReadOnlyDictionary<string, TmdbMediaMetadata> actual,
                IReadOnlyList<TmdbMediaMetadata> expected,
                IReadOnlyList<string> allPaths)
            {
                var expectedMap = expected.ToDictionary(item => item.FilePath,
                    item => item, StringComparer.OrdinalIgnoreCase);
                return allPaths.All(path => actual.TryGetValue(path, out var value)
                    ? expectedMap.TryGetValue(path, out var prior) &&
                      string.Equals(JsonSerializer.Serialize(value),
                          JsonSerializer.Serialize(prior), StringComparison.Ordinal)
                    : !expectedMap.ContainsKey(path));
            }
            var matchesBefore = Matches(current, before, paths);
            var matchesAfter = after.Length > 0 && Matches(current, after, paths);
            if (entry.State == FuzeOperationState.UndoInProgress &&
                matchesBefore && !matchesAfter)
            {
                SetState(entry.Id, FuzeOperationState.Undone);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=undo_committed");
            }
            else if (matchesAfter && !matchesBefore)
            {
                SetState(entry.Id, FuzeOperationState.UndoAvailable);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=applied");
            }
            else if (matchesBefore && !matchesAfter)
            {
                SetState(entry.Id, FuzeOperationState.Failed);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=not_applied");
            }
            else
                RequireRecovery(entry.Id,
                    "La fiche persistante ne correspond ni à l’état avant ni à l’état après.");
        }
        catch (Exception error)
        {
            RequireRecovery(entry.Id, error.ToString());
        }
    }

    private void RecoverInterruptedUserState(FuzeJournalEntry entry)
    {
        try
        {
            var before = entry.Before<FuzeUserStateSnapshot>() ??
                throw new InvalidDataException("État précédent absent.");
            var after = entry.After<FuzeUserStateSnapshot>() ??
                throw new InvalidDataException("Nouvel état absent.");
            var path = !string.IsNullOrWhiteSpace(after.MediaId)
                ? PathForMediaId(after.MediaId) ?? after.Path : after.Path;
            var current = MediaRepository.Shared.GetUserState(path)
                .ValueOf(after.Field);
            if (current == before.Value)
            {
                SetState(entry.Id, entry.State == FuzeOperationState.UndoInProgress
                    ? FuzeOperationState.Undone : FuzeOperationState.Failed);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=previous_state");
            }
            else if (current == after.Value)
            {
                SetState(entry.Id, FuzeOperationState.UndoAvailable);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=applied");
            }
            else
                RequireRecovery(entry.Id, "État du média ambigu.");
        }
        catch (Exception error)
        {
            RequireRecovery(entry.Id, error.ToString());
        }
    }

    private void RecoverInterruptedWatchState(FuzeJournalEntry entry)
    {
        try
        {
            var before = entry.Before<FuzeWatchSnapshot[]>() ?? [];
            var after = entry.After<FuzeWatchSnapshot[]>() ?? [];
            if (before.Length == 0)
                throw new InvalidDataException("État de visionnement antérieur absent.");
            if (WatchSnapshotsMatch(before))
            {
                SetState(entry.Id, entry.State == FuzeOperationState.UndoInProgress
                    ? FuzeOperationState.Undone : FuzeOperationState.Failed);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=previous_state");
            }
            else if (after.Length > 0 && WatchSnapshotsMatch(after))
            {
                SetState(entry.Id, FuzeOperationState.UndoAvailable);
                UiPerformanceTrace.Event("OPERATION_RECOVERED",
                    $"id={entry.Id} result=applied_state");
            }
            else
                RequireRecovery(entry.Id,
                    "La progression ne correspond à aucun des deux états journalisés.");
        }
        catch (Exception error)
        {
            RequireRecovery(entry.Id, error.ToString());
        }
    }

    public static bool WatchSnapshotsMatch(IReadOnlyList<FuzeWatchSnapshot> states)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var expected in states)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT position_ms, duration_ms, is_watched
                FROM media_progress
                WHERE ($id<>'' AND media_id=$id) OR location=$path
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$id", expected.MediaId);
            command.Parameters.AddWithValue("$path", expected.Path);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                if (expected.HasProgress) return false;
                continue;
            }
            if (!expected.HasProgress || reader.GetInt64(0) !=
                    expected.PositionMilliseconds ||
                reader.GetInt64(1) != expected.DurationMilliseconds ||
                (reader.GetInt64(2) != 0) != expected.IsWatched)
                return false;
        }
        return true;
    }

    private void RecoverInterruptedPlaylist(FuzeJournalEntry entry)
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            CustomPlaylistData? ReadPlaylist(string id)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT payload FROM custom_playlists WHERE playlist_id=$id;";
                command.Parameters.AddWithValue("$id", id);
                var payload = command.ExecuteScalar()?.ToString();
                return string.IsNullOrWhiteSpace(payload) ? null :
                    JsonSerializer.Deserialize<CustomPlaylistData>(payload);
            }
            bool beforeMatches;
            bool afterMatches;
            if (entry.Type == "HealthPlaylistPathRepair")
            {
                var before = entry.Before<FuzePlaylistPathState>();
                var after = entry.After<FuzePlaylistPathState>();
                if (before is null || after is null)
                    throw new InvalidDataException("Réparation de playlist incomplète.");
                bool Matches(FuzePlaylistPathState state)
                {
                    using var relation = connection.CreateCommand();
                    relation.CommandText = """
                        SELECT COUNT(*) FROM playlist_media
                        WHERE playlist_id=$playlist AND COALESCE(media_id,'')=$media
                          AND location=$location;
                        """;
                    relation.Parameters.AddWithValue("$playlist", state.PlaylistId);
                    relation.Parameters.AddWithValue("$media", state.MediaId);
                    relation.Parameters.AddWithValue("$location", state.Location);
                    return Convert.ToInt32(relation.ExecuteScalar()) == 1;
                }
                beforeMatches = Matches(before);
                afterMatches = Matches(after);
            }
            else if (entry.Type == "PlaylistCreate")
            {
                var created = entry.After<CustomPlaylistData>();
                if (created is null || string.IsNullOrWhiteSpace(created.Id))
                    throw new InvalidDataException("Playlist créée manquante.");
                beforeMatches = ReadPlaylist(created.Id) is null;
                afterMatches = ReadPlaylist(created.Id) is not null;
            }
            else if (entry.Type == "PlaylistEdit")
            {
                var before = entry.Before<FuzePlaylistEdit>();
                var after = entry.After<FuzePlaylistEdit>();
                if (before is null || after is null)
                    throw new InvalidDataException("Modification de playlist incomplète.");
                static bool Matches(CustomPlaylistData? actual,
                    FuzePlaylistEdit expected) => actual is not null &&
                    string.Equals(actual.Id, expected.PlaylistId,
                        StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(actual.Name, expected.Name,
                        StringComparison.Ordinal) &&
                    string.Equals(actual.LibraryName, expected.LibraryName,
                        StringComparison.OrdinalIgnoreCase) &&
                    actual.ShowInLibrary == expected.ShowInLibrary &&
                    string.Equals(actual.CustomImagePath,
                        expected.CustomImagePath, StringComparison.Ordinal) &&
                    actual.ModifiedUtc == expected.ModifiedUtc;
                var actual = ReadPlaylist(before.PlaylistId);
                beforeMatches = Matches(actual, before);
                afterMatches = Matches(actual, after);
            }
            else if (entry.Type == "PlaylistAssociation")
            {
                var before = entry.Before<FuzePlaylistRelation[]>() ?? [];
                var after = entry.After<FuzePlaylistRelation[]>() ?? [];
                if (before.Length == 0 || before.Length != after.Length)
                    throw new InvalidDataException("Relations de playlist manquantes.");
                bool Matches(IEnumerable<FuzePlaylistRelation> relations) =>
                    relations.All(expected => ReadPlaylist(expected.PlaylistId) is
                        { } actual &&
                        actual.ShowInLibrary == expected.ShowInLibrary &&
                        string.Equals(actual.LibraryName, expected.LibraryName,
                            StringComparison.OrdinalIgnoreCase));
                beforeMatches = Matches(before);
                afterMatches = Matches(after);
            }
            else
            {
                var deleted = entry.Before<FuzeDeletedPlaylist[]>() ?? [];
                if (deleted.Length == 0)
                    throw new InvalidDataException("Playlists supprimées manquantes.");
                beforeMatches = deleted.All(item =>
                    ReadPlaylist(item.Playlist.Id) is not null);
                afterMatches = deleted.All(item =>
                    ReadPlaylist(item.Playlist.Id) is null);
            }
            if (entry.State == FuzeOperationState.UndoInProgress)
            {
                if (beforeMatches && !afterMatches)
                    SetState(entry.Id, FuzeOperationState.Undone);
                else if (afterMatches && !beforeMatches)
                    SetState(entry.Id, FuzeOperationState.UndoAvailable);
                else
                    RequireRecovery(entry.Id, "Relations de playlist ambiguës après annulation.");
            }
            else if (afterMatches && !beforeMatches)
                SetState(entry.Id, FuzeOperationState.UndoAvailable);
            else if (beforeMatches && !afterMatches)
                SetState(entry.Id, FuzeOperationState.Failed);
            else
                RequireRecovery(entry.Id, "Relations de playlist ambiguës après interruption.");
            UiPerformanceTrace.Event("OPERATION_RECOVERED",
                $"id={entry.Id} state={Get(entry.Id)?.State}");
        }
        catch (Exception error)
        {
            RequireRecovery(entry.Id, error.ToString());
        }
    }

    private static bool Exists(string path, bool directory) => directory
        ? Directory.Exists(path) : File.Exists(path);

    public static bool MatchesFingerprint(FuzeJournalPathMove move, string path)
    {
        if (!Exists(path, move.IsDirectory)) return false;
        if (!move.IsDirectory && move.FileLength >= 0 &&
            new FileInfo(path).Length != move.FileLength)
            return false;
        if (move.CreationUtcTicks > 0)
        {
            var created = move.IsDirectory
                ? Directory.GetCreationTimeUtc(path).Ticks
                : File.GetCreationTimeUtc(path).Ticks;
            if (created != move.CreationUtcTicks) return false;
        }
        if (move.WrittenUtcTicks > 0 && (move.IsDirectory ? Directory.GetLastWriteTimeUtc(path).Ticks :
            File.GetLastWriteTimeUtc(path).Ticks) != move.WrittenUtcTicks) return false;
        return true;
    }

    public static bool CanUndoRename(IReadOnlyList<FuzeJournalPathMove> moves)
    {
        if (moves.Count == 0) return false;
        try
        {
            var sources = moves.Select(move => Path.GetFullPath(move.NewPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _ = RenameDependencyOrder.Order(moves, move => move.NewPath, move => move.OldPath);
            return moves.All(move => MatchesFingerprint(move, move.NewPath) &&
                (sources.Contains(Path.GetFullPath(move.OldPath)) || !File.Exists(move.OldPath) && !Directory.Exists(move.OldPath)) &&
                (string.IsNullOrWhiteSpace(move.MediaId) || string.Equals(PathForMediaId(move.MediaId), move.NewPath, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static bool IsWithin(string path, string root, bool directory) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        (directory && path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static string Serialize(object? value) =>
        value is null ? string.Empty : JsonSerializer.Serialize(value);

    private static FuzeJournalEntry Read(SqliteDataReader reader)
    {
        var state = Enum.TryParse<FuzeOperationState>(reader.GetString(
            reader.GetOrdinal("state")), out var parsed)
            ? parsed : FuzeOperationState.RecoveryRequired;
        return new FuzeJournalEntry(
            reader.GetString(reader.GetOrdinal("operation_id")),
            reader.GetString(reader.GetOrdinal("operation_type")),
            reader.GetString(reader.GetOrdinal("description")),
            reader.GetString(reader.GetOrdinal("entity_id")),
            reader.GetString(reader.GetOrdinal("before_json")),
            reader.GetString(reader.GetOrdinal("after_json")),
            reader.GetString(reader.GetOrdinal("resources_json")),
            reader.GetString(reader.GetOrdinal("backup_id")), state,
            reader.GetInt32(reader.GetOrdinal("undoable")) != 0,
            new DateTime(reader.GetInt64(reader.GetOrdinal("created_ticks")),
                DateTimeKind.Utc),
            new DateTime(reader.GetInt64(reader.GetOrdinal("updated_ticks")),
                DateTimeKind.Utc),
            reader.GetString(reader.GetOrdinal("error")));
    }

    private static void Transition(string id, FuzeOperationState expected,
        FuzeOperationState next, string log)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE operation_journal SET state=$next, updated_ticks=$now,
                error='' WHERE operation_id=$id AND state=$expected;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$expected", expected.ToString());
        command.Parameters.AddWithValue("$next", next.ToString());
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException(
                "L’état de cette opération a changé; aucune mutation n’a été lancée.");
        UiPerformanceTrace.Event(log, $"id={id} state={next}");
    }

    private static void SetError(string id, FuzeOperationState next, string error)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE operation_journal SET state=$state, error=$error,
                updated_ticks=$now WHERE operation_id=$id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$state", next.ToString());
        command.Parameters.AddWithValue("$error", error);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.ExecuteNonQuery();
    }

    private static void SetState(string id, FuzeOperationState next)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE operation_journal SET state=$state, error='',
                updated_ticks=$now WHERE operation_id=$id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$state", next.ToString());
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.ExecuteNonQuery();
    }
}
