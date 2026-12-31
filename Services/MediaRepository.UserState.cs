using System.IO;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

// Keep existing journal values stable; retired values are not valid commands.
public enum MediaUserStateField { Watchlist = 1, Hidden = 2 }

public readonly record struct MediaUserState(string MediaId, bool Watchlist, bool Hidden)
{
    public bool ValueOf(MediaUserStateField field) => field switch
    {
        MediaUserStateField.Watchlist => Watchlist,
        MediaUserStateField.Hidden => Hidden,
        _ => false
    };
}

public sealed partial class MediaRepository
{
    private readonly object _userStateGate = new();
    private Dictionary<string, MediaUserState>? _userStateByPath;

    // One indexed SQLite read fills the accelerator for all cards. An absent
    // row is the migration-safe default (two independent false values).
    public MediaUserState GetUserState(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return default;
        try
        {
            path = Path.GetFullPath(path);
            lock (_userStateGate)
            {
                if (_userStateByPath is null)
                {
                    var loaded = new Dictionary<string, MediaUserState>(
                        StringComparer.OrdinalIgnoreCase);
                    using var connection = FuzeCatalogDatabase.OpenConnection();
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT e.file_path, e.media_id, s.watchlist,
                               s.hidden
                        FROM media_user_state AS s
                        JOIN media_entities AS e ON e.media_id = s.media_id;
                        """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        loaded[reader.GetString(0)] = new MediaUserState(
                            reader.GetString(1), reader.GetInt64(2) != 0,
                            reader.GetInt64(3) != 0);
                    _userStateByPath = loaded;
                }
                return _userStateByPath.TryGetValue(path, out var value)
                    ? value : default;
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or
                                      ArgumentException or UnauthorizedAccessException)
        {
            Diagnostic?.Invoke("MEDIA_USER_STATE_READ_FAILED", error.ToString());
            return default;
        }
    }

    public void InvalidateUserStateCache()
    {
        lock (_userStateGate) _userStateByPath = null;
    }

    // The write and its compare-and-swap precondition use the authoritative
    // Media ID in one transaction. A failed commit never changes the UI cache.
    public bool TrySetUserState(string path, MediaUserStateField field,
        bool value, bool? expected, out MediaUserState before,
        out MediaUserState after)
    {
        before = default;
        after = default;
        if (!Enum.IsDefined(field) || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            path = Path.GetFullPath(path);
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var id = FuzeCatalogDatabase.EnsureMediaId(connection, transaction,
                path);
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT watchlist, hidden FROM media_user_state
                    WHERE media_id = $id;
                    """;
                read.Parameters.AddWithValue("$id", id);
                using var reader = read.ExecuteReader();
                before = reader.Read()
                    ? new MediaUserState(id, reader.GetInt64(0) != 0,
                        reader.GetInt64(1) != 0)
                    : new MediaUserState(id, false, false);
            }
            after = field switch
            {
                MediaUserStateField.Watchlist => before with { Watchlist = value },
                MediaUserStateField.Hidden => before with { Hidden = value },
                _ => before
            };
            if (expected is not null && before.ValueOf(field) != expected)
                return false;
            if (before == after)
            {
                transaction.Commit();
                return true;
            }
            using (var write = connection.CreateCommand())
            {
                write.Transaction = transaction;
                write.CommandText = """
                    INSERT INTO media_user_state(media_id, watchlist,
                        hidden, updated_ticks)
                    VALUES($id, $watchlist, $hidden, $updated)
                    ON CONFLICT(media_id) DO UPDATE SET
                        watchlist=excluded.watchlist,
                        hidden=excluded.hidden,
                        updated_ticks=excluded.updated_ticks;
                    """;
                write.Parameters.AddWithValue("$id", id);
                write.Parameters.AddWithValue("$watchlist", after.Watchlist ? 1 : 0);
                write.Parameters.AddWithValue("$hidden", after.Hidden ? 1 : 0);
                write.Parameters.AddWithValue("$updated", DateTime.UtcNow.Ticks);
                write.ExecuteNonQuery();
            }
            transaction.Commit();
            lock (_userStateGate)
            {
                if (_userStateByPath is not null)
                    _userStateByPath[path] = after;
            }
            PublishChange(new MediaRepositoryChange("user_state:" + field,
                id, path));
            Diagnostic?.Invoke("MEDIA_USER_STATE_COMMIT",
                $"media_id={id} field={field} value={value}");
            return true;
        }
        catch (Exception error) when (error is SqliteException or IOException or
                                      ArgumentException or UnauthorizedAccessException)
        {
            Diagnostic?.Invoke("MEDIA_USER_STATE_WRITE_FAILED", error.ToString());
            return false;
        }
    }
}
