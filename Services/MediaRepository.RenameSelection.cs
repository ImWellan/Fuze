using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum MediaRenameScope { File, Episode, Season, Series }
internal sealed record MediaRenameContext(MediaRenameScope Scope, string MediaId = "", int SeriesId = 0,
    int? SeasonNumber = null, string DisplayTitle = "");
internal sealed record MediaRenameLocalFile(string MediaId, string Path, TmdbMediaMetadata? Metadata);

public sealed partial class MediaRepository
{
    /// <summary>Read-only identity selection. Folder names and display titles never establish membership.</summary>
    internal IReadOnlyList<MediaRenameLocalFile> ReadRenameSelection(MediaLibraryData library, MediaRenameContext context,
        CancellationToken cancellation)
    {
        var libraryKey = LibraryIndexStore.GetLibraryKey(library);
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var seriesId = context.SeriesId;
        if (context.Scope is MediaRenameScope.Series or MediaRenameScope.File or MediaRenameScope.Episode)
        {
            if (!Guid.TryParseExact(context.MediaId, "N", out _) && !Guid.TryParse(context.MediaId, out _))
                throw new InvalidOperationException(LocalizationService.Get("Identité du média introuvable. Actualisez la fiche."));
            using var anchor = connection.CreateCommand();
            anchor.Transaction = transaction;
            anchor.CommandText = """
                SELECT CASE WHEN m.media_type='movie' COLLATE NOCASE THEN 0 WHEN m.series_tmdb_id>0 THEN m.series_tmdb_id
                    WHEN m.media_type='tv' COLLATE NOCASE THEN m.tmdb_id ELSE 0 END,m.media_type
                FROM media_entities e JOIN library_files f ON f.file_path=e.file_path COLLATE NOCASE
                LEFT JOIN media_metadata m ON m.file_path=e.file_path COLLATE NOCASE
                WHERE f.library_key=$library AND e.media_id=$media;
                """;
            anchor.Parameters.AddWithValue("$library", libraryKey); anchor.Parameters.AddWithValue("$media", context.MediaId);
            using var reader = anchor.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException(LocalizationService.Get("Identité du média introuvable. Actualisez la fiche."));
            if (context.Scope == MediaRenameScope.Series)
            {
                var actual = reader.GetInt32(0);
                if (actual <= 0 || !reader.IsDBNull(1) && reader.GetString(1) == "movie" || seriesId > 0 && actual != seriesId)
                    throw new InvalidOperationException(LocalizationService.Get("Association de série absente ou modifiée. Actualisez la fiche."));
                seriesId = actual;
            }
        }
        if (context.Scope == MediaRenameScope.Season && (seriesId <= 0 || context.SeasonNumber is null or < 0))
            throw new InvalidOperationException(LocalizationService.Get("Identité de saison introuvable. Actualisez la fiche."));
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandTimeout = 10;
        var structured = context.Scope is MediaRenameScope.Series or MediaRenameScope.Season;
        command.CommandText = """
            SELECT e.media_id,e.file_path,CASE WHEN m.summary_payload<>'' THEN m.summary_payload ELSE m.payload END
            FROM library_files f JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN media_metadata m ON m.file_path=e.file_path COLLATE NOCASE
            WHERE f.library_key=$library AND
            """ + (structured
                ? " (m.media_type<>'movie' COLLATE NOCASE AND (m.series_tmdb_id=$series OR (m.media_type='tv' COLLATE NOCASE AND m.tmdb_id=$series))) " +
                  (context.Scope == MediaRenameScope.Season ? " AND m.season_number=$season " : "")
                : " e.media_id=$media ") + " ORDER BY m.season_number IS NULL,m.season_number,m.episode_number IS NULL,m.episode_number,e.media_id;";
        command.Parameters.AddWithValue("$library", libraryKey);
        if (structured) command.Parameters.AddWithValue("$series", seriesId);
        else command.Parameters.AddWithValue("$media", context.MediaId);
        if (context.Scope == MediaRenameScope.Season) command.Parameters.AddWithValue("$season", context.SeasonNumber!.Value);
        using var interrupt = cancellation.Register(command.Cancel);
        using var rows = command.ExecuteReader(); var result = new List<MediaRenameLocalFile>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var ids = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            cancellation.ThrowIfCancellationRequested();
            var id = rows.GetString(0); var path = rows.GetString(1);
            if (!ids.Add(id) || !paths.Add(path)) continue;
            TmdbMediaMetadata? metadata = null;
            if (!rows.IsDBNull(2)) try { metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(rows.GetString(2)); }
                catch (JsonException) { /* Keep its stable local identity; missing naming fields remain visible in validation. */ }
            result.Add(new(id, path, metadata));
        }
        return result;
    }
}
