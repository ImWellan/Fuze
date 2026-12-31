using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    private static void WritePlaylist(SqliteConnection connection,
        SqliteTransaction transaction, CustomPlaylistData playlist, int ordinal)
    {
        if (string.IsNullOrWhiteSpace(playlist.Id))
            return;
        // Paths live in playlist_media, keyed by stable Media IDs. The payload
        // contains only playlist properties, so an old path cannot win later.
        var payload = new CustomPlaylistData
        {
            Id = playlist.Id,
            Name = playlist.Name,
            LibraryName = playlist.LibraryName,
            ShowInLibrary = playlist.ShowInLibrary,
            IsTemporaryTestPlaylist = playlist.IsTemporaryTestPlaylist,
            CustomImagePath = playlist.CustomImagePath,
            Kind = playlist.Kind,
            SmartRules = playlist.SmartRules,
            SmartSortCriterion = playlist.SmartSortCriterion,
            SmartSortDescending = playlist.SmartSortDescending,
            CreatedUtc = playlist.CreatedUtc,
            ModifiedUtc = playlist.ModifiedUtc
        };
        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO custom_playlists(playlist_id, ordinal, payload)
                VALUES($id, $ordinal, $payload)
                ON CONFLICT(playlist_id) DO UPDATE SET
                    ordinal=excluded.ordinal, payload=excluded.payload;
                """;
            upsert.Parameters.AddWithValue("$id", playlist.Id);
            upsert.Parameters.AddWithValue("$ordinal", ordinal);
            upsert.Parameters.AddWithValue("$payload",
                JsonSerializer.Serialize(payload));
            upsert.ExecuteNonQuery();
        }
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText =
                "DELETE FROM playlist_media WHERE playlist_id = $id;";
            clear.Parameters.AddWithValue("$id", playlist.Id);
            clear.ExecuteNonQuery();
        }

        var members = playlist.Kind == "SmartPlaylist"
            ? Enumerable.Empty<(string Path, DateTime AddedUtc)>()
            : playlist.MediaItems is { Count: > 0 }
            ? playlist.MediaItems.Select(item => (item.Path, item.AddedUtc))
            : (playlist.MediaPaths ?? []).Select(path =>
                (Path: path, AddedUtc: playlist.CreatedUtc));
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO playlist_media(playlist_id, ordinal, media_id,
                location, added_ticks)
            VALUES($playlist, $ordinal, $media, $location, $added);
            """;
        insert.Parameters.AddWithValue("$playlist", playlist.Id);
        var position = insert.Parameters.Add("$ordinal", SqliteType.Integer);
        var media = insert.Parameters.Add("$media", SqliteType.Text);
        var location = insert.Parameters.Add("$location", SqliteType.Text);
        var added = insert.Parameters.Add("$added", SqliteType.Integer);
        var index = 0;
        foreach (var member in members.Where(item =>
                     !string.IsNullOrWhiteSpace(item.Path)))
        {
            position.Value = index++;
            media.Value = (object?)ResolveLocalMediaId(connection, transaction,
                member.Path) ?? DBNull.Value;
            location.Value = member.Path;
            added.Value = member.AddedUtc.Ticks;
            insert.ExecuteNonQuery();
        }
    }

    private void ReadPlaylists(SqliteConnection connection, PlayerSession session)
    {
        var playlists = new List<CustomPlaylistData>();
        var byId = new Dictionary<string, CustomPlaylistData>(
            StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT playlist_id, payload FROM custom_playlists ORDER BY ordinal;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var playlist = JsonSerializer.Deserialize<CustomPlaylistData>(
                        reader.GetString(1));
                    if (playlist is null)
                        continue;
                    playlist.Id = reader.GetString(0);
                    playlist.MediaPaths = [];
                    playlist.MediaItems = [];
                    playlists.Add(playlist);
                    byId[playlist.Id] = playlist;
                }
                catch (JsonException)
                {
                    // One corrupt playlist must not hide the others.
                }
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT p.playlist_id,
                       COALESCE(e.file_path, p.location), p.added_ticks
                FROM playlist_media AS p
                LEFT JOIN media_entities AS e ON e.media_id = p.media_id
                ORDER BY p.playlist_id, p.ordinal;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!byId.TryGetValue(reader.GetString(0), out var playlist))
                    continue;
                if (playlist.Kind == "SmartPlaylist")
                    continue;
                var path = reader.GetString(1);
                playlist.MediaPaths.Add(path);
                playlist.MediaItems.Add(new CustomPlaylistMediaData
                {
                    Path = path,
                    AddedUtc = new DateTime(Math.Clamp(reader.GetInt64(2),
                        DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks),
                        DateTimeKind.Utc)
                });
            }
        }
        session.CustomPlaylists = playlists;
        _savedPlaylists = playlists.Select((playlist, ordinal) =>
                (playlist.Id, Fingerprint: ordinal + ":" +
                    JsonSerializer.Serialize(playlist)))
            .ToDictionary(item => item.Id, item => item.Fingerprint,
                StringComparer.OrdinalIgnoreCase);
    }
}
