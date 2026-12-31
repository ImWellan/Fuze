using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record HealthMediaEntity(string MediaId, string Path);
internal sealed record HealthMediaMetadata(string Path, string Title,
    string ReleaseYear, string MediaType, int TmdbId, int? SeriesTmdbId, int? SeasonNumber,
    int? EpisodeNumber, string? PosterPath, string? BackdropPath,
    string Payload);
internal sealed record HealthLibraryFile(string LibraryKey, string Path);
internal sealed record HealthBaseline(string LibraryKey, string Path,
    string MediaId, long FileLength, long CreationTicks);
internal sealed record HealthPlaylist(string Id, string Payload);
internal sealed record HealthPlaylistMedia(string PlaylistId, string? MediaId,
    string Path);
internal sealed record HealthCast(string Path, int PersonId, string Name = "",
    string Character = "", string? PortraitPath = null);
internal sealed record HealthPerson(int PersonId, string Language,
    string Payload, string Name, long UpdatedTicks = 0);
internal sealed record HealthPersonSource(int PersonId, string Field, string Language, string Payload);
internal sealed record HealthMediaAlias(string OldMediaId, string MediaId);
internal sealed record HealthProgress(string? MediaId, string Path,
    long DurationMilliseconds);
internal sealed record HealthRepositorySnapshot(
    string IntegrityResult, bool ChangedDuringCapture,
    IReadOnlyList<HealthMediaEntity> Entities,
    IReadOnlyList<HealthMediaMetadata> Metadata,
    IReadOnlyList<HealthLibraryFile> LibraryFiles,
    IReadOnlyList<HealthBaseline> Baselines,
    IReadOnlyList<HealthPlaylist> Playlists,
    IReadOnlyList<HealthPlaylistMedia> PlaylistMedia,
    IReadOnlyList<HealthCast> Cast,
    IReadOnlyList<HealthPerson> People,
    IReadOnlyList<HealthProgress> Progress,
    IReadOnlyList<HealthMediaAlias> Aliases, IReadOnlyList<string>? ConfirmedDeletedPaths = null,
    IReadOnlyList<HealthPersonSource>? PersonSources = null);

public sealed partial class MediaRepository
{
    internal string ReadHealthSourceRevision()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        // Person/index writers do not all increment metadata_revision. Include
        // their local timestamps/counts and the personal-state revision too.
        // No payload, media file or watch-event history is read here.
        command.CommandText = """
            SELECT COALESCE((SELECT group_concat(v,'|') FROM
                (SELECT key || ':' || value AS v FROM catalog_state ORDER BY key)),'') || '|' ||
                (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_ticks),0) FROM person_metadata) || '|' ||
                (SELECT COUNT(*) || ':' || COALESCE(MAX(verified_ticks),0) FROM person_source_data) || '|' ||
                (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_ticks),0) FROM library_indexes) || '|' ||
                (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_ticks),0) FROM duplicate_decisions);
            """;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(command.ExecuteScalar()?.ToString() ?? "")));
    }
    internal bool IsPlaylistRelationRepairCurrent(string playlistId,
        string expectedMediaId, string expectedLocation,
        string authoritativeMediaId, string authoritativePath)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM playlist_media
            WHERE playlist_id=$playlist AND COALESCE(media_id,'')=$expectedMedia
              AND location=$expected AND EXISTS(
                  SELECT 1 FROM media_entities
                  WHERE media_id=$authorityMedia AND file_path=$authority
              );
            """;
        BindPlaylistRepair(command, playlistId, expectedMediaId,
            expectedLocation, authoritativeMediaId, authoritativePath);
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    internal bool TrySetPlaylistRelation(string playlistId,
        string expectedMediaId, string expectedLocation, string replacementMediaId,
        string replacementLocation, string authoritativeMediaId, string authoritativePath)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE playlist_media SET media_id=NULLIF($replacementMedia,''),
                location=$replacement
            WHERE playlist_id=$playlist AND COALESCE(media_id,'')=$expectedMedia
              AND location=$expected AND EXISTS(
                  SELECT 1 FROM media_entities
                  WHERE media_id=$authorityMedia AND file_path=$authority
              );
            """;
        BindPlaylistRepair(command, playlistId, expectedMediaId,
            expectedLocation, authoritativeMediaId, authoritativePath);
        command.Parameters.AddWithValue("$replacementMedia", replacementMediaId);
        command.Parameters.AddWithValue("$replacement", replacementLocation);
        // More than one matching relation is ambiguous. Disposal rolls back
        // the entire write, rather than silently modifying multiple entries.
        if (command.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        PublishChange(new MediaRepositoryChange("playlist", authoritativeMediaId,
            replacementLocation, expectedLocation));
        return true;
    }

    private static void BindPlaylistRepair(SqliteCommand command,
        string playlistId, string expectedMediaId, string expectedLocation,
        string authoritativeMediaId, string authoritativePath)
    {
        command.Parameters.AddWithValue("$playlist", playlistId);
        command.Parameters.AddWithValue("$expectedMedia", expectedMediaId);
        command.Parameters.AddWithValue("$expected", expectedLocation);
        command.Parameters.AddWithValue("$authorityMedia", authoritativeMediaId);
        command.Parameters.AddWithValue("$authority", authoritativePath);
    }

    internal bool IsPlaylistPathRepairCurrent(string playlistId,
        string mediaId, string oldPath, string newPath) =>
        IsPlaylistRelationRepairCurrent(playlistId, mediaId, oldPath, mediaId, newPath);

    /// <summary>
    /// Read-only catalogue snapshot for health diagnostics. No UI/cache object
    /// can replace the persistent rows when the scan decides an issue exists.
    /// </summary>
    internal HealthRepositorySnapshot CaptureHealthSnapshot(bool deep,
        CancellationToken cancellationToken, int? personId = null, string? mediaId = null)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        long DataVersion()
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA data_version;";
            return Convert.ToInt64(command.ExecuteScalar());
        }
        var firstVersion = DataVersion();
        using var transaction = connection.BeginTransaction(deferred: true);
        var targeted = personId.HasValue || mediaId is not null;
        var actorPaths = mediaId is null ? "file_path IN (SELECT file_path FROM media_cast WHERE person_id=$person)"
            : "file_path IN (SELECT file_path FROM media_entities WHERE media_id=$media)";
        List<T> Read<T>(string sql, Func<SqliteDataReader, T> convert, string? targetFilter = null)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = targeted && targetFilter is not null
                ? sql.Trim().TrimEnd(';') + " " + targetFilter + ";" : sql;
            if (personId.HasValue && targetFilter?.Contains("$person", StringComparison.Ordinal) == true)
                command.Parameters.AddWithValue("$person", personId.Value);
            if (mediaId is not null && targetFilter?.Contains("$media", StringComparison.Ordinal) == true)
                command.Parameters.AddWithValue("$media", mediaId);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                rows.Add(convert(reader));
            }
            return rows;
        }

        using var integrityCommand = connection.CreateCommand();
        integrityCommand.Transaction = transaction;
        integrityCommand.CommandText = deep
            ? "PRAGMA integrity_check(1);" : "PRAGMA quick_check(1);";
        var integrity = (targeted ? "ok" : integrityCommand.ExecuteScalar()?.ToString()) ??
            "Aucun résultat de vérification SQLite";
        var entities = Read("SELECT media_id,file_path FROM media_entities;",
            reader => new HealthMediaEntity(reader.GetString(0),
                reader.GetString(1)), "WHERE " + actorPaths);
        var mediaPayload = deep ? "payload" : """
            CASE WHEN json_valid(payload) THEN json_object(
                'FilePath',file_path,'DisplayTitle',display_title,'MediaType',media_type,
                'TmdbId',tmdb_id,'SeriesTmdbId',series_tmdb_id,
                'SeasonNumber',season_number,'EpisodeNumber',episode_number,
                'SourceData',json(COALESCE(json_extract(payload,'$.SourceData'),'{}')),
                'Overview',COALESCE(json_extract(payload,'$.Overview'),''),
                'MetadataSchemaVersion',COALESCE(json_extract(payload,'$.MetadataSchemaVersion'),0),
                'PosterLocalPath',poster_path,'BackdropLocalPath',backdrop_path,
                'EpisodeStillLocalPath',json_extract(payload,'$.EpisodeStillLocalPath')) ELSE payload END
            """;
        var metadata = Read($"""
            SELECT file_path,display_title,release_year,media_type,tmdb_id,series_tmdb_id,
                   season_number,episode_number,poster_path,backdrop_path,
                   {mediaPayload} FROM media_metadata;
            """, reader => new HealthMediaMetadata(reader.GetString(0),
                reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetString(10)), "WHERE " + actorPaths + (mediaId is not null ? "" :
                " OR (media_type='tv' AND tmdb_id IN (SELECT series_tmdb_id FROM media_metadata WHERE " + actorPaths + "))"));
        var libraryFiles = Read(
            "SELECT library_key,file_path FROM library_files;",
            reader => new HealthLibraryFile(reader.GetString(0),
                reader.GetString(1)), "WHERE " + actorPaths);
        var baselines = Read("""
            SELECT library_key,file_path,media_id,file_length,creation_ticks
            FROM library_recent_baseline;
            """, reader => new HealthBaseline(reader.GetString(0),
                reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetInt64(4)), "WHERE " + actorPaths);
        var playlists = Read("SELECT playlist_id,payload FROM custom_playlists;",
            reader => new HealthPlaylist(reader.GetString(0), reader.GetString(1)), "WHERE 0");
        var playlistMedia = Read("""
            SELECT playlist_id,media_id,location FROM playlist_media;
            """, reader => new HealthPlaylistMedia(reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2)), "WHERE 0");
        // Names enrich the authoritative media_cast identities. Read local
        // credits once per metadata row, rather than reparsing a payload or
        // opening SQLite for each actor in the health center.
        var castDetails = Read("""
            SELECT m.file_path,
                CAST(json_extract(CASE WHEN c.type='object' THEN c.value ELSE '{}' END,'$.TmdbId') AS INTEGER),
                CAST(COALESCE(json_extract(CASE WHEN c.type='object' THEN c.value ELSE '{}' END,'$.Name'),'') AS TEXT),
                CAST(COALESCE(json_extract(CASE WHEN c.type='object' THEN c.value ELSE '{}' END,'$.Character'),'') AS TEXT),
                CAST(json_extract(CASE WHEN c.type='object' THEN c.value ELSE '{}' END,'$.ProfileLocalPath') AS TEXT)
            FROM media_metadata m, json_each(
                CASE WHEN json_valid(m.payload) THEN m.payload ELSE '{}' END,'$.Cast') c
            WHERE c.type='object' AND CAST(json_extract(
                CASE WHEN c.type='object' THEN c.value ELSE '{}' END,'$.TmdbId') AS INTEGER)>0;
            """, reader => new HealthCast(reader.GetString(0), reader.GetInt32(1),
                reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)), "AND m." + actorPaths)
            .GroupBy(item => (item.Path.ToUpperInvariant(), item.PersonId))
            .ToDictionary(group => group.Key, group => group.First());
        var cast = Read("SELECT file_path,person_id FROM media_cast;",
            reader => castDetails.GetValueOrDefault((reader.GetString(0).ToUpperInvariant(), reader.GetInt32(1)))
                ?? new HealthCast(reader.GetString(0), reader.GetInt32(1)), mediaId is null ? "WHERE person_id=$person" : "WHERE 0");
        // Availability only needs these persisted fields. Avoid moving every
        // biography and filmography into memory for a quick health scan.
        var personPayload = deep ? "payload" : """
            CASE WHEN json_valid(payload) THEN json_object(
                'TmdbId',json_extract(payload,'$.TmdbId'),
                'Name',COALESCE(json_extract(payload,'$.Name'),''),
                'DataVersion',COALESCE(json_extract(payload,'$.DataVersion'),0),
                'CachedDetailFlags',COALESCE(json_extract(payload,'$.CachedDetailFlags'),3),
                'HasCachedBiography',json(CASE WHEN length(trim(COALESCE(json_extract(payload,'$.Biography'),'')))>0 THEN 'true' ELSE 'false' END),
                'HasCachedFilmography',json(CASE WHEN COALESCE(json_array_length(payload,'$.Credits'),0)>0 THEN 'true' ELSE 'false' END),
                'SourceData',json(COALESCE(json_extract(payload,'$.SourceData'),'{}')),
                'ProfileLocalPath',json_extract(payload,'$.ProfileLocalPath')) ELSE payload END
            """;
        var people = Read($"""
            SELECT person_id,language,{personPayload},
                CASE WHEN json_valid(payload) THEN CAST(COALESCE(json_extract(payload,'$.Name'),'') AS TEXT) ELSE '' END,
                updated_ticks
            FROM person_metadata;
            """,
            reader => new HealthPerson(reader.GetInt32(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt64(4)), mediaId is null ? "WHERE person_id=$person" : "WHERE 0");
        var personSources = Read("SELECT person_id,field,language,payload FROM person_source_data;",
            reader => new HealthPersonSource(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)),
            mediaId is null ? "WHERE person_id=$person" : "WHERE 0");
        var progress = Read("SELECT media_id,location,duration_ms FROM media_progress;",
            reader => new HealthProgress(reader.IsDBNull(0) ? null :
                reader.GetString(0), reader.GetString(1), reader.GetInt64(2)), "WHERE 0");
        var aliases = Read("SELECT old_media_id,media_id FROM watch_media_aliases;",
            reader => new HealthMediaAlias(reader.GetString(0), reader.GetString(1)));
        var confirmedDeleted = Read("SELECT file_path FROM catalogue_removed_files;", reader => reader.GetString(0), "WHERE 0").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        transaction.Commit();
        return new HealthRepositorySnapshot(integrity,
            firstVersion != DataVersion(), entities, metadata, libraryFiles,
            baselines, playlists, playlistMedia, cast, people, progress, aliases,
            confirmedDeleted, personSources);
    }
}
