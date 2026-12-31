using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    private sealed record SavedProgress(string EntityKey, long Position,
        long Duration, bool Watched, long UpdatedTicks);

    private readonly object _sessionGate = new();
    // Mutable working sets are owned here. The UI can edit them immediately;
    // every durable checkpoint is reconciled with SQLite by this repository.
    public Dictionary<string, MediaWatchProgressData> LiveProgress { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<CustomPlaylistData> LivePlaylists { get; } = [];
    private Dictionary<string, SavedProgress> _savedProgress =
        new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _savedPlaylists =
        new(StringComparer.OrdinalIgnoreCase);
    private long _sessionMediaRevision;

    // The first load imports the old session. A newer JSON checkpoint repairs
    // a database write interrupted after the session was saved.
    public void LoadSessionMediaState(PlayerSession session,
        bool allowMigration = true, bool failOnError = false)
    {
        lock (_sessionGate)
        {
            try
            {
                using var connection = FuzeCatalogDatabase.OpenConnection();
                var catalogRevision = long.TryParse(
                    FuzeCatalogDatabase.ReadState(connection,
                        "session_media_revision"), out var parsed)
                    ? parsed : 0;
                var migrated = FuzeCatalogDatabase.ReadState(connection,
                    "session_media_migrated") == "1";
                if (allowMigration &&
                    (!migrated || session.MediaStateRevision > catalogRevision))
                {
                    using var transaction = connection.BeginTransaction();
                    using (var clear = connection.CreateCommand())
                    {
                        clear.Transaction = transaction;
                        clear.CommandText =
                            "DELETE FROM playlist_media; DELETE FROM custom_playlists; " +
                            "DELETE FROM media_progress;";
                        clear.ExecuteNonQuery();
                    }
                    foreach (var pair in session.LibraryMediaProgress ?? [])
                        WriteProgress(connection, transaction, pair.Key, pair.Value);
                    var ordinal = 0;
                    foreach (var playlist in session.CustomPlaylists ?? [])
                        WritePlaylist(connection, transaction, playlist, ordinal++);
                    catalogRevision = Math.Max(DateTime.UtcNow.Ticks,
                        Math.Max(catalogRevision, session.MediaStateRevision) + 1);
                    FuzeCatalogDatabase.WriteState(connection, transaction,
                        "session_media_revision", catalogRevision.ToString());
                    FuzeCatalogDatabase.WriteState(connection, transaction,
                        "session_media_migrated", "1");
                    transaction.Commit();
                    Diagnostic?.Invoke("MEDIA_REPOSITORY_MIGRATION",
                        $"progress={session.LibraryMediaProgress?.Count ?? 0} " +
                        $"playlists={session.CustomPlaylists?.Count ?? 0}");
                }
                ReadProgress(connection, session);
                ReadPlaylists(connection, session);
                _sessionMediaRevision = catalogRevision;
                session.MediaStateRevision = catalogRevision;
            }
            catch (Exception exception) when (exception is SqliteException or
                                              IOException or JsonException or
                                              ArgumentException)
            {
                Diagnostic?.Invoke("MEDIA_REPOSITORY_RECOVERY",
                    $"source=session reason={exception.GetType().Name}");
                if (failOnError) throw;
            }
        }
    }

    public bool SaveSessionMediaState(PlayerSession session)
    {
        lock (_sessionGate)
        {
            try
            {
                var currentProgress = session.LibraryMediaProgress ?? [];
                var currentPlaylists = session.CustomPlaylists ?? [];
                var changedProgress = currentProgress
                    .Where(pair => !_savedProgress.TryGetValue(pair.Key,
                        out var old) || old.Position != pair.Value.PositionMilliseconds ||
                        old.Duration != pair.Value.DurationMilliseconds ||
                        old.Watched != pair.Value.IsWatched ||
                        old.UpdatedTicks != pair.Value.UpdatedUtc.Ticks)
                    .ToArray();
                var playlistPayloads = currentPlaylists
                    .Where(playlist => !string.IsNullOrWhiteSpace(playlist.Id))
                    .Select((playlist, ordinal) =>
                        (Playlist: playlist, Ordinal: ordinal,
                         Fingerprint: ordinal + ":" +
                             JsonSerializer.Serialize(playlist)))
                    .ToArray();
                var changedPlaylists = playlistPayloads
                    .Where(item => !_savedPlaylists.TryGetValue(item.Playlist.Id,
                        out var old) || old != item.Fingerprint)
                    .ToArray();
                var removedPlaylists = _savedPlaylists.Keys
                    .Except(playlistPayloads.Select(item => item.Playlist.Id),
                        StringComparer.OrdinalIgnoreCase).ToArray();
                var removedProgress = _savedProgress.Keys
                    .Except(currentProgress.Keys, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (changedProgress.Length == 0 && changedPlaylists.Length == 0 &&
                    removedPlaylists.Length == 0 && removedProgress.Length == 0)
                {
                    session.MediaStateRevision = _sessionMediaRevision;
                    return true;
                }

                using var connection = FuzeCatalogDatabase.OpenConnection();
                using var transaction = connection.BeginTransaction();
                var nextProgress = new Dictionary<string, SavedProgress>(
                    _savedProgress, StringComparer.OrdinalIgnoreCase);
                foreach (var pair in changedProgress)
                    nextProgress[pair.Key] = WriteProgress(connection, transaction,
                        pair.Key, pair.Value);
                var activeKeys = nextProgress
                    .Where(pair => currentProgress.ContainsKey(pair.Key))
                    .Select(pair => pair.Value.EntityKey)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var location in removedProgress)
                {
                    if (!nextProgress.Remove(location, out var old) ||
                        activeKeys.Contains(old.EntityKey))
                        continue;
                    using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText =
                        "DELETE FROM media_progress WHERE entity_key = $key;";
                    delete.Parameters.AddWithValue("$key", old.EntityKey);
                    delete.ExecuteNonQuery();
                }

                if (changedPlaylists.Length > 0)
                {
                    // Deleting an early playlist moves all following rows. Their
                    // members do not need to be deleted and indexed again.
                    using var move = connection.CreateCommand();
                    move.Transaction = transaction;
                    move.CommandText = "UPDATE custom_playlists SET ordinal=$ordinal WHERE playlist_id=$id;";
                    var ordinal = move.Parameters.Add("$ordinal", SqliteType.Integer);
                    var idParameter = move.Parameters.Add("$id", SqliteType.Text);
                    foreach (var item in changedPlaylists)
                    {
                        if (_savedPlaylists.TryGetValue(item.Playlist.Id, out var previous) &&
                            previous.AsSpan(previous.IndexOf(':') + 1)
                                .SequenceEqual(item.Fingerprint.AsSpan(item.Fingerprint.IndexOf(':') + 1)))
                        {
                            ordinal.Value = item.Ordinal;
                            idParameter.Value = item.Playlist.Id;
                            if (move.ExecuteNonQuery() == 1) continue;
                        }
                        WritePlaylist(connection, transaction, item.Playlist, item.Ordinal);
                    }
                }
                foreach (var id in removedPlaylists)
                {
                    using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText =
                        "DELETE FROM custom_playlists WHERE playlist_id = $id;";
                    delete.Parameters.AddWithValue("$id", id);
                    delete.ExecuteNonQuery();
                }

                var revision = Math.Max(DateTime.UtcNow.Ticks,
                    _sessionMediaRevision + 1);
                FuzeCatalogDatabase.WriteState(connection, transaction,
                    "session_media_revision", revision.ToString());
                transaction.Commit();
                _sessionMediaRevision = revision;
                session.MediaStateRevision = revision;
                _savedProgress = nextProgress;
                _savedPlaylists = playlistPayloads.ToDictionary(
                    item => item.Playlist.Id, item => item.Fingerprint,
                    StringComparer.OrdinalIgnoreCase);
                Diagnostic?.Invoke("MEDIA_REPOSITORY_COMMIT",
                    $"progress={changedProgress.Length} " +
                    $"playlists={changedPlaylists.Length} " +
                    $"removed={removedProgress.Length + removedPlaylists.Length}");
                if (changedProgress.Length + removedProgress.Length > 0)
                    PublishChange(new MediaRepositoryChange("progress", "", ""));
                if (changedPlaylists.Length + removedPlaylists.Length > 0)
                    PublishChange(new MediaRepositoryChange("playlist", "", ""));
                return true;
            }
            catch (Exception exception) when (exception is SqliteException or
                                              IOException or JsonException or
                                              ArgumentException)
            {
                session.MediaStateRevision = Math.Max(DateTime.UtcNow.Ticks,
                    _sessionMediaRevision + 1);
                Diagnostic?.Invoke("MEDIA_REPOSITORY_WRITE_FAILED",
                    $"source=session reason={exception.GetType().Name}");
                return false;
            }
        }
    }

    private static SavedProgress WriteProgress(SqliteConnection connection,
        SqliteTransaction transaction, string location,
        MediaWatchProgressData progress)
    {
        var mediaId = ResolveLocalMediaId(connection, transaction, location);
        var entityKey = mediaId ?? "location:" + location;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO media_progress(entity_key, media_id, location,
                position_ms, duration_ms, is_watched, updated_ticks)
            VALUES($key, $id, $location, $position, $duration, $watched, $updated)
            ON CONFLICT(entity_key) DO UPDATE SET
                media_id=excluded.media_id,
                location=excluded.location,
                position_ms=excluded.position_ms,
                duration_ms=excluded.duration_ms,
                is_watched=excluded.is_watched,
                updated_ticks=excluded.updated_ticks;
            """;
        command.Parameters.AddWithValue("$key", entityKey);
        command.Parameters.AddWithValue("$id", (object?)mediaId ?? DBNull.Value);
        command.Parameters.AddWithValue("$location", location);
        command.Parameters.AddWithValue("$position", progress.PositionMilliseconds);
        command.Parameters.AddWithValue("$duration", progress.DurationMilliseconds);
        command.Parameters.AddWithValue("$watched", progress.IsWatched ? 1 : 0);
        command.Parameters.AddWithValue("$updated", progress.UpdatedUtc.Ticks);
        command.ExecuteNonQuery();
        return new SavedProgress(entityKey, progress.PositionMilliseconds,
            progress.DurationMilliseconds, progress.IsWatched,
            progress.UpdatedUtc.Ticks);
    }

    private static string? ResolveLocalMediaId(SqliteConnection connection,
        SqliteTransaction transaction, string location)
    {
        if (string.IsNullOrWhiteSpace(location) ||
            !Path.IsPathFullyQualified(location))
            return null;
        try
        {
            return FuzeCatalogDatabase.EnsureMediaId(connection,
                transaction, location);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void ReadProgress(SqliteConnection connection, PlayerSession session)
    {
        var progress = new Dictionary<string, MediaWatchProgressData>(
            StringComparer.OrdinalIgnoreCase);
        var signatures = new Dictionary<string, SavedProgress>(
            StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.entity_key,
                   COALESCE(e.file_path, p.location),
                   p.position_ms, p.duration_ms, p.is_watched,
                   p.updated_ticks
            FROM media_progress AS p
            LEFT JOIN media_entities AS e ON e.media_id = p.media_id;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var location = reader.GetString(1);
            var updatedTicks = reader.GetInt64(5);
            var data = new MediaWatchProgressData
            {
                PositionMilliseconds = reader.GetInt64(2),
                DurationMilliseconds = reader.GetInt64(3),
                IsWatched = reader.GetInt64(4) != 0,
                UpdatedUtc = new DateTime(Math.Clamp(updatedTicks,
                    DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks),
                    DateTimeKind.Utc)
            };
            progress[location] = data;
            signatures[location] = new SavedProgress(reader.GetString(0),
                data.PositionMilliseconds, data.DurationMilliseconds,
                data.IsWatched, updatedTicks);
        }
        session.LibraryMediaProgress = progress;
        _savedProgress = signatures;
    }
}
