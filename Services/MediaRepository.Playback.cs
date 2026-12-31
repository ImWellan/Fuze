using System.Diagnostics;
using System.IO;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    /// <summary>Essential identity and title in one indexed, read-only SQL
    /// snapshot. Deliberately bypasses ViewModels and summary accelerators:
    /// LoadSummariesForFiles may return a cached copy, not a fresh SQL read.
    /// Read only the required JSON fields (not thousands of cast records).
    /// Used in batches for episode pages/queues, and for every playback switch.</summary>
    public IReadOnlyDictionary<string, PlaybackMediaContext> LoadPlaybackContexts(
        IEnumerable<string> files, string episodeFormat = "Épisode {0}")
    {
        var paths = files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new Dictionary<string, PlaybackMediaContext>(StringComparer.OrdinalIgnoreCase);
        if (paths.Length == 0) return result;
        var started = Stopwatch.GetTimestamp();
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var batch in paths.Chunk(400))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var parameters = batch.Select((path, index) =>
            {
                var parameter = $"$p{index}";
                command.Parameters.AddWithValue(parameter, path);
                return $"({parameter})";
            });
            command.CommandText = $"""
                WITH requested(file_path) AS (VALUES {string.Join(',', parameters)})
                SELECT r.file_path, e.media_id, m.series_tmdb_id, m.season_number,
                       m.episode_number, m.media_type, m.display_title,
                       CASE WHEN json_valid(m.summary_payload)
                         THEN json_extract(m.summary_payload,'$.SecondaryText') END,
                       CASE WHEN json_valid(m.payload)
                         THEN json_extract(m.payload,'$.SecondaryText') END,
                       CASE WHEN json_valid(m.payload)
                         THEN json_extract(m.payload,'$.DisplayTitle') END,
                       canonical.file_path, common.display_title,
                       CASE WHEN json_valid(common.payload)
                         THEN json_extract(common.payload,'$.DisplayTitle') END,
                       work.work_id, m.tmdb_id,
                       CASE WHEN json_valid(m.payload)
                         THEN CAST(json_extract(m.payload,'$.UserEditedFields') AS INTEGER) END
                FROM requested r
                LEFT JOIN media_entities e ON e.file_path=r.file_path
                LEFT JOIN media_metadata m ON m.file_path=r.file_path
                LEFT JOIN movie_versions version ON version.version_id=e.media_id
                LEFT JOIN movie_works work ON work.work_id=version.work_id
                LEFT JOIN media_entities canonical ON canonical.media_id=work.canonical_media_id
                LEFT JOIN media_metadata common ON common.file_path=canonical.file_path
                  AND common.media_type='movie' COLLATE NOCASE;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string Text(int column) => reader.IsDBNull(column) ? string.Empty :
                    reader.GetValue(column) as string ?? string.Empty;
                int? Number(int column) => reader.IsDBNull(column) ? null : reader.GetInt32(column);
                var path = Text(0);
                var mediaType = Text(5);
                var canonicalPath = Text(10);
                if (canonicalPath.Length > 0 ||
                    string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase))
                {
                    // A version borrows the work's display title, never its
                    // media ID, file path or progress. DisplayTitle already
                    // includes an explicit title edited on the Fuse sheet.
                    var title = canonicalPath.Length > 0 &&
                        !string.Equals(path, canonicalPath, StringComparison.OrdinalIgnoreCase)
                            ? FirstPlaybackTitle(Text(11), Text(12)) : string.Empty;
                    var titleSource = "sql.movie.canonical_title";
                    if (title.Length == 0)
                    {
                        title = string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase)
                            ? FirstPlaybackTitle(Text(6), Text(9)) : string.Empty;
                        titleSource = title.Length > 0 ? "sql.movie.display_title" : "sql.movie.no_title";
                    }
                    result[path] = new PlaybackMediaContext(Text(1), null, string.Empty,
                        null, null, string.Empty, title, path, titleSource)
                    {
                        MovieMetadataPath = canonicalPath.Length > 0 ? canonicalPath : path,
                        MovieWorkId = Text(13)
                    };
                    continue;
                }
                var episode = Number(4);
                var season = Number(3);
                // A local folder can differ from the official association.
                // Only coordinates come from the path; the name still comes
                // exclusively from this persistent episode's title fields.
                if (LocalEpisodeStructure.TryNumbers(path, out var localSeason, out var localEpisode))
                {
                    season = LocalEpisodeStructure.TrySeason(path, out var folderSeason) ? folderSeason : localSeason;
                    episode = localEpisode;
                }
                var display = Text(6);
                string? name = null;
                var source = reader.IsDBNull(5) ? "sql.no_metadata" : "sql.metadata";
                if (episode is >= 0)
                {
                    source = "sql.no_episode_title";
                    // The full persistent field is the same data used by the
                    // detail page. A historical empty summary cannot hide it.
                    foreach (var candidate in new[]
                    {
                        (Value: Text(8), Source: "sql.payload.SecondaryText"),
                        (Value: Text(7), Source: "sql.summary.SecondaryText"),
                        (Value: string.Equals(mediaType, "episode", StringComparison.OrdinalIgnoreCase)
                            ? Text(9) : null, Source: "sql.payload.DisplayTitle"),
                        (Value: string.Equals(mediaType, "episode", StringComparison.OrdinalIgnoreCase)
                            ? display : null, Source: "sql.DisplayTitle")
                    })
                    {
                        name = EpisodeTitleResolver.NormalizeName(candidate.Value, episode.Value);
                        if (name is null) continue;
                        source = candidate.Source;
                        break;
                    }
                    display = EpisodeTitleResolver.Format(episode.Value, name, episodeFormat);
                }
                var seriesId = Number(2);
                bool catalogEpisode = string.Equals(mediaType, "episode", StringComparison.OrdinalIgnoreCase);
                result[path] = new PlaybackMediaContext(Text(1), seriesId,
                    EpisodeTitleResolver.SeriesTitle(Text(6)), season, episode,
                    name ?? string.Empty, display, path, source)
                {
                    CatalogEpisodeIdentity = catalogEpisode ? SeriesOrganizationDetailsStore.SourceIdentity(
                        "episode", seriesId, Number(14), Number(3), Number(4)) : null,
                    HasEditedEpisodeTitle = catalogEpisode &&
                        ((TmdbMediaEditedFields)(Number(15) ?? 0)).HasFlag(TmdbMediaEditedFields.DisplayTitle)
                };
            }
        }
        transaction.Commit();
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsed >= 100)
            Diagnostic?.Invoke("SQL_SLOW_QUERY", $"operation=playback.identity_title " +
                $"tables=media_entities,media_metadata rows={result.Count} duration_ms={elapsed:0.0}");
        return result;
    }

    private static string FirstPlaybackTitle(string indexedTitle, string payloadTitle) =>
        string.IsNullOrWhiteSpace(indexedTitle) ? payloadTitle.Trim() : indexedTitle.Trim();
}
