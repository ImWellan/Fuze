using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    // Use the stable file identity, not the parent show's ID or a synthetic
    // episode number. A regular library sync can never overwrite this choice.
    internal void SaveOtherSeasonMatch(string path, OtherSeasonMatch match)
    {
        // Outside Autre, only a specific episode may override a file.
        // Whole-series matches still use the regular series catalog.
        if (match.Id <= 0 || (match.Type == "episode"
            ? match is not { SeriesId: > 0, Season: >= 0, Episode: >= 0 }
            : !LocalEpisodeStructure.IsOtherFile(path) || match.Type is not ("tv" or "movie")))
            throw new ArgumentException(nameof(path));
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var id = FuzeCatalogDatabase.EnsureMediaId(connection, transaction, Path.GetFullPath(path));
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO other_season_associations(media_id, details) VALUES ($id, $details)
            ON CONFLICT(media_id) DO UPDATE SET details = excluded.details;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$details", JsonSerializer.Serialize(match));
        command.ExecuteNonQuery();
        TmdbMetadataStore.AllowTmdbMatch(connection, transaction, path);
        transaction.Commit();
    }

    // A late thumbnail must not undo a newer manual selection.
    internal bool TryUpdateOtherArtwork(string path, OtherSeasonMatch expected, OtherSeasonMatch updated)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE other_season_associations SET details = $updated
            WHERE media_id = (SELECT media_id FROM media_entities WHERE file_path = $path)
              AND details = $expected;
            """;
        command.Parameters.AddWithValue("$path", Path.GetFullPath(path));
        command.Parameters.AddWithValue("$expected", JsonSerializer.Serialize(expected));
        command.Parameters.AddWithValue("$updated", JsonSerializer.Serialize(updated));
        return command.ExecuteNonQuery() == 1;
    }

    internal Dictionary<string, OtherSeasonMatch> LoadOtherSeasonMatches(string[] paths)
    {
        var matches = new Dictionary<string, OtherSeasonMatch>(StringComparer.OrdinalIgnoreCase);
        if (paths.Length == 0) return matches;
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var batch in paths.Chunk(400))
        {
            using var command = connection.CreateCommand();
            var keys = batch.Select((_, i) => "$p" + i).ToArray();
            command.CommandText = $"""
                SELECT m.file_path, a.details FROM media_entities m
                JOIN other_season_associations a ON m.media_id = a.media_id
                WHERE m.file_path IN ({string.Join(",", keys)});
                """;
            for (int i = 0; i < keys.Length; i++)
                command.Parameters.AddWithValue(keys[i], batch[i]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    if (JsonSerializer.Deserialize<OtherSeasonMatch>(reader.GetString(1)) is { Id: > 0 } match)
                        matches[reader.GetString(0)] = match;
                }
                catch (JsonException error) { Diagnostic?.Invoke("OTHER_SEASON_MATCH_INVALID", error.Message); }
            }
        }
        return matches;
    }
}
