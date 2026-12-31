namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    // Structural recovery needs only IDs/ownership, not every JSON metadata,
    // artwork, actor or episode projection. One representative per association.
    internal (int SeriesId, string MediaId, string Path, string Title)[] LoadSeriesStructureOwners()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH roots AS (
                SELECT CASE WHEN series_tmdb_id>0 THEN series_tmdb_id ELSE tmdb_id END AS series_id,
                       MIN(file_path) AS file_path
                FROM media_metadata
                WHERE media_type IN ('tv','episode','season')
                  AND (series_tmdb_id>0 OR (media_type='tv' AND tmdb_id>0))
                GROUP BY CASE WHEN series_tmdb_id>0 THEN series_tmdb_id ELSE tmdb_id END
            )
            SELECT roots.series_id,COALESCE(entity.media_id,''),roots.file_path,metadata.display_title
            FROM roots JOIN media_metadata metadata ON metadata.file_path=roots.file_path
            LEFT JOIN media_entities entity ON entity.file_path=roots.file_path;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<(int, string, string, string)>();
        while (reader.Read()) rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return rows.ToArray();
    }

    // Light diagnostic ownership lookup, never a full metadata/cast payload.
    internal (string Path, string Title)? FindSeriesCountRepresentative(int seriesId, Func<string, bool> inScope)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT file_path,display_title FROM media_metadata
            WHERE series_tmdb_id=$series AND media_type IN ('tv','episode','season')
            ORDER BY file_path;
            """;
        command.Parameters.AddWithValue("$series", seriesId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (inScope(reader.GetString(0))) return (reader.GetString(0), reader.GetString(1));
        return null;
    }
}
