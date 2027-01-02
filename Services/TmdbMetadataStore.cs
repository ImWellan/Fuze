using System.Text.Json;
using System.IO;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed record TmdbMetadataPathMove(
    string OldPath,
    string NewPath,
    string? AssociationScope = null);

/// <summary>Cache de métadonnées TMDB propre à l'ordinateur courant.</summary>
public sealed partial class TmdbMetadataStore
{
    private const string MetadataMutexName = @"Local\Fuze.TmdbMetadataCache";
    private readonly string _filePath = Path.Combine(
        StorageRootService.MetadataRoot, "tmdb-metadata.json");

    private readonly string _seriesSeasonsFilePath = Path.Combine(
        StorageRootService.MetadataRoot, "tmdb-series-seasons.json");

    public string ImagesDirectory => FuzeStoragePaths.ImagesDirectory;

    /// <summary>
    /// Empreinte légère du cache d'associations. Elle permet au processus UI
    /// de réutiliser le dictionnaire déjà chargé sans relire plusieurs
    /// centaines de mégaoctets à chaque rafraîchissement de médiathèque,
    /// tout en détectant les écritures réalisées par FuzeLibrary.
    /// </summary>
    public (DateTime LastWriteUtc, long Length) GetMetadataFileStamp()
    {
        try
        {
            FuzeCatalogDatabase.EnsureCreated();
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (IsCatalogReady(connection))
            {
                var revision = FuzeCatalogDatabase.ReadRevision(connection);
                return (new DateTime(Math.Clamp(revision, 0,
                    DateTime.MaxValue.Ticks), DateTimeKind.Utc), revision);
            }

            if (!File.Exists(_filePath))
                return (DateTime.MinValue, 0);

            var info = new FileInfo(_filePath);
            return (info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            return (DateTime.MinValue, 0);
        }
    }

    public IReadOnlyDictionary<string, TmdbMediaMetadata> Load()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (IsCatalogReady(connection))
                return LoadCatalog(connection, null);
        }
        catch (SqliteException)
        {
            // Le JSON historique reste un filet de sécurité récupérable.
        }

        return LoadLegacy();
    }

    /// <summary>
    /// Charge uniquement les fiches nécessaires à la vue demandée. Contrairement
    /// à l'ancien JSON global, le coût dépend donc de la médiathèque ouverte et
    /// non de toutes les associations créées depuis l'installation.
    /// </summary>
    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadForFiles(
        IEnumerable<string> files)
    {
        var paths = files
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.Length == 0)
            return new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);

        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (IsCatalogReady(connection))
                return LoadCatalog(connection, paths);
        }
        catch (SqliteException)
        {
            // La migration de Fuze Library peut momentanément tenir le fichier.
        }

        // Ne jamais désérialiser plusieurs centaines de Mo sur le chemin
        // d'affichage. Pendant l'unique migration, Fuse montre les titres
        // locaux; le worker republie ensuite les fiches persistées.
        return new Dictionary<string, TmdbMediaMetadata>(
            StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<TmdbMediaMetadata> LoadSeriesMembers(int seriesId)
    {
        if (seriesId <= 0) return [];
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!IsCatalogReady(connection)) return [];
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT payload FROM media_metadata
                WHERE series_tmdb_id = $series
                   OR (media_type = 'tv' AND tmdb_id = $series);
                """;
            command.Parameters.AddWithValue("$series", seriesId);
            using var reader = command.ExecuteReader();
            var result = new List<TmdbMediaMetadata>();
            while (reader.Read())
            {
                try
                {
                    var item = JsonSerializer.Deserialize<TmdbMediaMetadata>(
                        reader.GetString(0));
                    if (item is not null) result.Add(item);
                }
                catch (JsonException) { }
            }
            return result;
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    /// <summary>
    /// Version légère pour les cartes et les filtres. La distribution est la
    /// partie dominante du cache TMDB (et se répète sur chaque épisode); elle
    /// n'est chargée que lorsqu'une fiche est effectivement ouverte.
    /// </summary>
    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadSummariesForFiles(
        IEnumerable<string> files) => LoadSummariesForFiles(files, includeCast: false);

    /// <summary>
    /// Charge les résumés utilisés par les cartes. Lorsque <paramref name="includeCast"/>
    /// est vrai, les noms de distribution sont récupérés depuis le payload
    /// complet pour les anciens résumés qui ne contiennent pas encore de cast.
    /// Cette passe est réservée au filtre Acteur afin de ne pas alourdir le
    /// démarrage normal de Fuze.
    /// </summary>
    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadSummariesForFiles(
        IEnumerable<string> files, bool includeCast)
    {
        var paths = files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
            return new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);

        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!IsCatalogReady(connection))
                return new Dictionary<string, TmdbMediaMetadata>(
                    StringComparer.OrdinalIgnoreCase);

            var result = new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var batch in paths.Chunk(400))
            {
                using var command = connection.CreateCommand();
                var names = new List<string>(batch.Length);
                for (var index = 0; index < batch.Length; index++)
                {
                    var name = $"$p{index}";
                    names.Add(name);
                    command.Parameters.AddWithValue(name,
                        Path.GetFullPath(batch[index]));
                }
                // Le payload complet répète souvent la distribution sur
                // chaque épisode. Ne pas le lire depuis SQLite pour une
                // simple grille ou un filtre sans acteurs.
                command.CommandText = includeCast
                    ? $"SELECT summary_payload, payload FROM media_metadata WHERE file_path IN ({string.Join(',', names)});"
                    : $"SELECT CASE WHEN summary_payload <> '' THEN summary_payload ELSE payload END FROM media_metadata WHERE file_path IN ({string.Join(',', names)});";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var json = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    var payload = includeCast && !reader.IsDBNull(1)
                        ? reader.GetString(1) : string.Empty;
                    if (string.IsNullOrWhiteSpace(json))
                        json = payload;
                    try
                    {
                        var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(json);
                        if (metadata is null || string.IsNullOrWhiteSpace(metadata.FilePath))
                            continue;

                        // Les summaries historiques ont volontairement Cast=[]
                        // pour rester compacts. Le filtre Acteur a toutefois
                        // besoin des noms; hydrater uniquement cette recherche
                        // depuis le payload complet corrige ces caches sans
                        // pénaliser les autres filtres.
                        if (includeCast && metadata.Cast is not { Count: > 0 } &&
                            !string.IsNullOrWhiteSpace(payload))
                        {
                            try
                            {
                                var full = JsonSerializer.Deserialize<TmdbMediaMetadata>(payload);
                                if (full?.Cast is { Count: > 0 })
                                {
                                    metadata.Cast = full.Cast
                                        .Where(member => member is not null &&
                                            member.TmdbId > 0 &&
                                            !string.IsNullOrWhiteSpace(member.Name))
                                        .Select(member => new TmdbCastMemberMetadata
                                        {
                                            TmdbId = member.TmdbId,
                                            Name = member.Name,
                                            Character = member.Character
                                        })
                                        .ToList();
                                }
                            }
                            catch (JsonException)
                            {
                                // Le résumé reste utilisable même si le
                                // payload complet d'une fiche est invalide.
                            }
                        }

                        result[metadata.FilePath] = metadata;
                    }
                    catch (JsonException)
                    {
                        // Une fiche isolée corrompue ne bloque pas la vue.
                    }
                }
            }
            return result;
        }
        catch (SqliteException)
        {
            return new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Ne charge que les films/séries figurant dans « Connu pour ». Une seule
    /// requête indexée remplace la lecture de tous les épisodes du catalogue
    /// à chaque ouverture d'acteur.
    /// </summary>
    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadSummariesForTmdbIds(
        IEnumerable<int> movieIds, IEnumerable<int> seriesIds)
    {
        var movies = movieIds.Where(id => id > 0).Distinct().ToArray();
        var series = seriesIds.Where(id => id > 0).Distinct().ToArray();
        var result = new Dictionary<string, TmdbMediaMetadata>(
            StringComparer.OrdinalIgnoreCase);
        if (movies.Length == 0 && series.Length == 0)
            return result;

        // Rester sous la limite SQLite des paramètres même pour les personnes
        // ayant une filmographie exceptionnellement longue.
        const int idsPerTypePerQuery = 400;
        var movieBatches = movies.Length == 0
            ? new[] { Array.Empty<int>() }
            : movies.Chunk(idsPerTypePerQuery).ToArray();
        var seriesBatches = series.Length == 0
            ? new[] { Array.Empty<int>() }
            : series.Chunk(idsPerTypePerQuery).ToArray();

        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!IsCatalogReady(connection))
                return result;

            foreach (var movieBatch in movieBatches)
            {
                foreach (var seriesBatch in seriesBatches)
                {
                    using var command = connection.CreateCommand();
                    var conditions = new List<string>();
                    if (movieBatch.Length > 0)
                    {
                        var names = new List<string>(movieBatch.Length);
                        for (var index = 0; index < movieBatch.Length; index++)
                        {
                            var name = $"$movie{index}";
                            command.Parameters.AddWithValue(name, movieBatch[index]);
                            names.Add(name);
                        }
                        conditions.Add($"(mm.media_type = 'movie' AND mm.tmdb_id IN ({string.Join(',', names)}))");
                    }
                    if (seriesBatch.Length > 0)
                    {
                        var names = new List<string>(seriesBatch.Length);
                        for (var index = 0; index < seriesBatch.Length; index++)
                        {
                            var name = $"$series{index}";
                            command.Parameters.AddWithValue(name, seriesBatch[index]);
                            names.Add(name);
                        }
                        var ids = string.Join(',', names);
                        conditions.Add($"((mm.media_type = 'tv' AND mm.tmdb_id IN ({ids})) OR mm.series_tmdb_id IN ({ids}))");
                    }

                    command.CommandText = $"""
                WITH ranked AS (
                    SELECT mm.file_path,
                           ROW_NUMBER() OVER (
                               PARTITION BY CASE WHEN mm.media_type = 'movie'
                                   THEN 'movie:' || mm.tmdb_id
                                   ELSE 'tv:' || COALESCE(mm.series_tmdb_id, mm.tmdb_id)
                               END
                               ORDER BY CASE WHEN mm.media_type = 'tv' THEN 0 ELSE 1 END,
                                        CASE WHEN COALESCE(mm.poster_path, '') <> '' THEN 0 ELSE 1 END,
                                        mm.file_path
                           ) AS rank_in_media
                    FROM media_metadata AS mm
                    INNER JOIN library_files AS lf ON lf.file_path = mm.file_path
                WHERE {string.Join(" OR ", conditions)}
                )
                SELECT CASE WHEN mm.summary_payload <> ''
                            THEN mm.summary_payload ELSE mm.payload END
                FROM ranked AS r
                INNER JOIN media_metadata AS mm ON mm.file_path = r.file_path
                WHERE r.rank_in_media = 1;
                """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var json = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                        try
                        {
                            var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(json);
                            if (metadata is not null &&
                                !string.IsNullOrWhiteSpace(metadata.FilePath))
                                result[metadata.FilePath] = metadata;
                        }
                        catch (JsonException)
                        {
                            // Une fiche corrompue n'empêche pas les autres résultats.
                        }
                    }
                }
            }
        }
        catch (SqliteException)
        {
            // La fiche acteur continue de montrer les médias déjà en mémoire.
        }
        return result;
    }

    public bool IsCatalogReady()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            return IsCatalogReady(connection);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    public bool AreCatalogThumbnailsReady()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            return IsCatalogReady(connection) && string.Equals(
                FuzeCatalogDatabase.ReadState(connection, "thumbnail_schema"),
                "3", StringComparison.Ordinal);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    public void MarkCatalogThumbnailsReady()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "thumbnail_schema", "3");
            transaction.Commit();
            FuzeCatalogDatabase.Checkpoint();
        }
        catch (SqliteException)
        {
            // Les images déjà produites restent valides; la passe pourra être
            // reprise au prochain démarrage si le marqueur n'a pas été écrit.
        }
    }

    public bool IsCatalogCastIndexReady()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            return IsCatalogReady(connection) && string.Equals(
                FuzeCatalogDatabase.ReadState(connection, "cast_index_schema"),
                "1", StringComparison.Ordinal);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    /// <summary>
    /// Construit une fois l'index acteur -> fichiers à partir des fiches déjà
    /// persistées. Les ouvertures suivantes ne relisent plus les gros payloads
    /// JSON pour trouver les médias possédés d'un acteur.
    /// </summary>
    public int PrepareCatalogCastIndex()
    {
        var indexed = 0;
        var succeeded = WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!IsCatalogReady(connection))
                return false;

            var entries = new List<(string Path, int[] People)>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT file_path, payload FROM media_metadata;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    try
                    {
                        var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(
                            reader.GetString(1));
                        if (metadata is null)
                            continue;
                        var people = (metadata.Cast ?? [])
                            .Where(member => member.TmdbId > 0)
                            .Select(member => member.TmdbId)
                            .Distinct()
                            .ToArray();
                        entries.Add((reader.GetString(0), people));
                    }
                    catch (JsonException)
                    {
                        // Une fiche corrompue ne bloque pas l'index complet.
                    }
                }
            }

            using var transaction = connection.BeginTransaction();
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM media_cast;";
                clear.ExecuteNonQuery();
            }
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR REPLACE INTO media_cast(file_path, person_id, billing_order)
                VALUES($path, $person, $order);
                """;
            var pathParameter = insert.Parameters.Add("$path", SqliteType.Text);
            var personParameter = insert.Parameters.Add("$person", SqliteType.Integer);
            var orderParameter = insert.Parameters.Add("$order", SqliteType.Integer);
            foreach (var entry in entries)
            {
                pathParameter.Value = entry.Path;
                for (var order = 0; order < entry.People.Length; order++)
                {
                    personParameter.Value = entry.People[order];
                    orderParameter.Value = order;
                    insert.ExecuteNonQuery();
                    indexed++;
                }
            }
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "cast_index_schema", "1");
            transaction.Commit();
            return true;
        });
        if (succeeded)
            FuzeCatalogDatabase.Checkpoint();
        return succeeded ? indexed : 0;
    }

    public IReadOnlyDictionary<int, IReadOnlyList<TmdbMediaMetadata>>
        LoadSummariesForCastMembers(IEnumerable<int> personIds)
    {
        var ids = personIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0)
            return new Dictionary<int, IReadOnlyList<TmdbMediaMetadata>>();

        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!IsCatalogReady(connection))
                return new Dictionary<int, IReadOnlyList<TmdbMediaMetadata>>();

            using var command = connection.CreateCommand();
            var names = new List<string>(ids.Length);
            for (var index = 0; index < ids.Length; index++)
            {
                var name = $"$person{index}";
                names.Add(name);
                command.Parameters.AddWithValue(name, ids[index]);
            }
            command.CommandText = $"""
                SELECT mc.person_id,
                       CASE WHEN mm.summary_payload <> ''
                            THEN mm.summary_payload ELSE mm.payload END
                FROM media_cast AS mc
                INNER JOIN media_metadata AS mm ON mm.file_path = mc.file_path
                WHERE mc.person_id IN ({string.Join(',', names)})
                  AND EXISTS (
                      SELECT 1 FROM library_files AS lf
                      WHERE lf.file_path = mc.file_path)
                ORDER BY mc.person_id, mm.sort_title, mm.display_title, mm.file_path;
                """;
            using var reader = command.ExecuteReader();
            var result = ids.ToDictionary(id => id,
                _ => new List<TmdbMediaMetadata>());
            while (reader.Read())
            {
                try
                {
                    var json = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(json);
                    if (metadata is not null &&
                        !string.IsNullOrWhiteSpace(metadata.FilePath) &&
                        result.TryGetValue(reader.GetInt32(0), out var list))
                        list.Add(metadata);
                }
                catch (JsonException)
                {
                    // Ignorer seulement la fiche fautive.
                }
            }
            return result.ToDictionary(pair => pair.Key,
                pair => (IReadOnlyList<TmdbMediaMetadata>)pair.Value);
        }
        catch (SqliteException)
        {
            return new Dictionary<int, IReadOnlyList<TmdbMediaMetadata>>();
        }
    }

    /// <summary>
    /// Migration unique exécutée par Fuze Library. Le JSON n'est pas supprimé;
    /// il reste une sauvegarde de compatibilité jusqu'à une future maintenance.
    /// </summary>
    public bool PrepareCatalogFromLegacy(IProgress<string>? progress = null)
    {
        var prepared = WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (IsCatalogReady(connection) && string.Equals(
                    FuzeCatalogDatabase.ReadState(connection, "summary_schema"),
                    "2", StringComparison.Ordinal))
                return true;

            progress?.Report("Migration du catalogue local…");
            var legacy = LoadLegacy();
            using var transaction = connection.BeginTransaction();
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM media_metadata;";
                clear.ExecuteNonQuery();
            }
            UpsertCatalog(connection, transaction, legacy.Values);
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "legacy_metadata_stamp", GetLegacyStamp());
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "summary_schema", "2");
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "cast_index_schema", "1");
            FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            progress?.Report($"Catalogue prêt — {legacy.Count} fiche(s).");
            return true;
        });
        if (prepared)
            FuzeCatalogDatabase.Checkpoint();
        return prepared;
    }

    private IReadOnlyDictionary<string, TmdbMediaMetadata> LoadLegacy()
    {
        try
        {
            if (!File.Exists(_filePath))
                return new Dictionary<string, TmdbMediaMetadata>(StringComparer.OrdinalIgnoreCase);

            // Ne pas matérialiser un JSON de plusieurs centaines de Mio dans
            // une chaîne UTF-16 avant sa désérialisation. Le flux réduit de
            // façon importante le pic mémoire de l'unique migration.
            using var stream = new FileStream(_filePath, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite, 1024 * 1024,
                FileOptions.SequentialScan);
            var cache = JsonSerializer.Deserialize<TmdbMetadataCache>(stream)
                        ?? new TmdbMetadataCache();
            return cache.Entries
                .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath))
                .GroupBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, TmdbMediaMetadata>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool Save(IReadOnlyDictionary<string, TmdbMediaMetadata> entries)
    {
        return WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM media_metadata;";
                clear.ExecuteNonQuery();
            }
            UpsertCatalog(connection, transaction, entries.Values);
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "legacy_metadata_stamp", GetLegacyStamp());
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "summary_schema", "2");
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "cast_index_schema", "1");
            FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        });
    }

    /// <summary>
    /// Restaure exactement un ensemble de chemins dans une seule transaction.
    /// Les fiches qui n'appartiennent pas à cette opération ne sont jamais
    /// effacées : un ancien snapshot UI ne peut donc plus remplacer le
    /// catalogue persistant complet.
    /// </summary>
    public bool RestoreFiles(IEnumerable<string> files,
        IReadOnlyDictionary<string, TmdbMediaMetadata> snapshot)
    {
        var paths = files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.Length == 0)
            return true;

        return WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            DeleteCatalogPaths(connection, transaction, paths);
            var restored = snapshot.Values
                .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath) &&
                                paths.Contains(Path.GetFullPath(entry.FilePath),
                                    StringComparer.OrdinalIgnoreCase))
                .ToArray();
            UpsertCatalog(connection, transaction, restored);
            FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        });
    }

    /// <summary>
    /// Déplace l'association TMDB avec le chemin physique sous une transaction
    /// unique. Le nouveau chemin est publié avant que l'ancien soit retiré;
    /// si l'écriture échoue, l'association d'origine demeure intacte.
    /// </summary>
    public bool MovePaths(IEnumerable<TmdbMetadataPathMove> pathMoves,
        out int moved, IReadOnlyDictionary<string, string?>? expectedIdentities = null,
        int? expectedMetadataCount = null, Action<TmdbMediaMetadata>? remapLocalAssets = null,
        Action? onCommitted = null, IReadOnlyList<RenameDisplacedMedia>? displaced = null, string? renameOperationId = null,
        IReadOnlyList<RenameDisplacedMedia>? restoreDisplaced = null, string? restoreOperationId = null)
    {
        var moves = pathMoves
            .Where(move => !string.IsNullOrWhiteSpace(move.OldPath) &&
                           !string.IsNullOrWhiteSpace(move.NewPath))
            .Select(move => move with
            {
                OldPath = Path.GetFullPath(move.OldPath),
                NewPath = Path.GetFullPath(move.NewPath)
            })
            .Where(move => !string.Equals(move.OldPath, move.NewPath,
                StringComparison.OrdinalIgnoreCase))
            .GroupBy(move => move.OldPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToArray();
        moved = 0;
        if (moves.Length == 0)
            return true;
        // Free catalogue destinations in the same dependency order as files.
        // MoveMediaId must never merge two real identities from this batch.
        moves = RenameDependencyOrder.Order(moves, move => move.OldPath, move => move.NewPath);
        var movingSources = moves.Select(move => move.OldPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var committedMoves = 0;
        var succeeded = WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            string? Identity(string path)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$path";
                command.Parameters.AddWithValue("$path", path);
                return command.ExecuteScalar() as string;
            }
            if (expectedIdentities is not null)
            {
                foreach (var move in moves)
                    if (!expectedIdentities.TryGetValue(move.OldPath, out var expected) ||
                        !string.Equals(Identity(move.OldPath), expected, StringComparison.Ordinal) ||
                        (!movingSources.Contains(move.NewPath) &&
                         (Identity(move.NewPath) is not null || LoadOneCatalog(connection, transaction, move.NewPath) is not null) &&
                         !(displaced?.Any(item => string.Equals(item.OriginalPath, move.NewPath, StringComparison.OrdinalIgnoreCase) &&
                             RenameCatalogueArchive.Matches(connection, transaction, item)) == true)))
                        return false; // No mutation has happened.
            }
            if (expectedMetadataCount is { } expectedCount &&
                moves.Count(move => LoadOneCatalog(connection, transaction, move.OldPath) is not null) != expectedCount)
                return false;
            if (displaced is { Count: > 0 })
            {
                if (expectedIdentities is null || string.IsNullOrWhiteSpace(renameOperationId) ||
                    displaced.Any(item => movingSources.Contains(item.OriginalPath) || !moves.Any(move => string.Equals(move.NewPath, item.OriginalPath, StringComparison.OrdinalIgnoreCase))))
                    throw new IOException("La conservation d’une ancienne fiche ne correspond pas au plan confirmé.");
                RenameCatalogueArchive.Archive(connection, transaction, displaced, renameOperationId);
            }
            var changedLibraryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var move in moves)
            {
                var source = LoadOneCatalog(connection, transaction, move.OldPath);
                FuzeCatalogDatabase.MoveMediaId(connection, transaction,
                    move.OldPath, move.NewPath);
                if (expectedIdentities is not null)
                    foreach (var key in RenameCatalogueArchive.MoveReferences(connection, transaction, move.OldPath, move.NewPath,
                        expectedIdentities.GetValueOrDefault(move.OldPath), includeLibraryFiles: true)) changedLibraryKeys.Add(key);
                if (expectedIdentities?.GetValueOrDefault(move.OldPath) is { } sourceId)
                {
                    // Reuse Merge's retired-path guard against late responses.
                    // Journal Undo reactivates the destination atomically.
                    using var retired = connection.CreateCommand();
                    retired.Transaction = transaction;
                    retired.CommandText = """
                        DELETE FROM catalogue_removed_files WHERE file_path=$new;
                        INSERT INTO catalogue_removed_files(file_path,media_id,confirmed_ticks)
                        VALUES($old,$id,$now) ON CONFLICT(file_path) DO UPDATE SET
                            media_id=excluded.media_id,confirmed_ticks=excluded.confirmed_ticks;
                        """;
                    retired.Parameters.AddWithValue("$new", move.NewPath);
                    retired.Parameters.AddWithValue("$old", move.OldPath);
                    retired.Parameters.AddWithValue("$id", sourceId);
                    retired.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
                    retired.ExecuteNonQuery();
                }
                if (source is null)
                    continue;

                var destination = LoadOneCatalog(connection, transaction, move.NewPath);
                if (destination is null ||
                    source.IsManualAssociation && !destination.IsManualAssociation ||
                    source.IsManualAssociation == destination.IsManualAssociation &&
                    source.MatchedUtc >= destination.MatchedUtc)
                {
                    var relocated = source.CreateSynchronizationSnapshot();
                    remapLocalAssets?.Invoke(relocated);
                    relocated.FilePath = move.NewPath;
                    relocated.FileLastWriteTimeUtc = File.Exists(move.NewPath)
                        ? File.GetLastWriteTimeUtc(move.NewPath)
                        : source.FileLastWriteTimeUtc;
                    if (!string.IsNullOrWhiteSpace(move.AssociationScope))
                        relocated.AssociationScope = move.AssociationScope;
                    UpsertCatalog(connection, transaction, [relocated]);
                }

                DeleteCatalogPaths(connection, transaction, [move.OldPath]);
                committedMoves++;
            }

            if (expectedIdentities is not null)
                foreach (var move in moves)
                    if (expectedIdentities[move.OldPath] is { } expected &&
                        !string.Equals(Identity(move.NewPath), expected, StringComparison.Ordinal))
                        return false; // Dispose rolls the entire transaction back.
            if (restoreDisplaced is { Count: > 0 })
            {
                if (string.IsNullOrWhiteSpace(restoreOperationId)) throw new IOException("Journal d’origine absent pour restaurer les anciennes fiches.");
                RenameCatalogueArchive.Restore(connection, transaction, restoreDisplaced, restoreOperationId);
            }
            RenameCatalogueArchive.RefreshIndexes(connection, transaction, changedLibraryKeys);
            if (committedMoves > 0 || expectedIdentities is { Count: > 0 })
                FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            onCommitted?.Invoke(); // Set before invalidation/notifications can fail.
            return true;
        });
        moved = succeeded ? committedMoves : 0;
        if (succeeded && displaced is { Count: > 0 })
            BackgroundSchedulerTrace.Event("RENAME_STALE_ENTRIES_PRESERVED", $"operation={renameOperationId} count={displaced.Count} merged=false physical_archive_moves=false");
        if (succeeded && restoreDisplaced is { Count: > 0 })
            BackgroundSchedulerTrace.Event("RENAME_STALE_ENTRIES_RESTORED", $"operation={restoreOperationId} count={restoreDisplaced.Count}");
        return succeeded;
    }

    /// <summary>
    /// Fusionne des fiches avec le cache courant sous un verrou partagé entre
    /// Fuze et Fuze Library. Une association manuelle gagne toujours contre
    /// une synchronisation automatique concurrente; entre deux mises à jour
    /// du même type, la plus récente est conservée.
    /// </summary>
    public bool Merge(IEnumerable<TmdbMediaMetadata> entries,
        bool replaceLegacyAutoTitles = false, string? expectedMediaId = null, bool explicitMatch = false)
    {
        var updates = entries
            .Where(entry => entry is not null &&
                            !string.IsNullOrWhiteSpace(entry.FilePath))
            .GroupBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToArray();
        if (updates.Length == 0)
            return true;

        return WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var accepted = new List<TmdbMediaMetadata>(updates.Length);
            foreach (var update in updates)
            {
                using (var reused = connection.CreateCommand())
                {
                    reused.Transaction = transaction;
                    reused.CommandText = "SELECT EXISTS(SELECT 1 FROM rename_displaced_media WHERE original_path=$path AND restored_ticks=0)";
                    reused.Parameters.AddWithValue("$path", update.FilePath);
                    if (Convert.ToInt64(reused.ExecuteScalar()) != 0 && expectedMediaId is null &&
                        (!File.Exists(update.FilePath) || update.FileLastWriteTimeUtc == DateTime.MinValue ||
                         File.GetLastWriteTimeUtc(update.FilePath) != update.FileLastWriteTimeUtc))
                    {
                        BackgroundSchedulerTrace.Event("RENAME_DISPLACED_STALE_RESPONSE_REJECTED", $"path={update.FilePath}");
                        continue;
                    }
                }
                if (update.SeriesTmdbId is > 0 && update.SeasonNumber is >= 0 && update.EpisodeNumber is >= 0 &&
                    LocalEpisodeStructure.TryNumbers(update.FilePath, out var localSeason, out var localEpisode) &&
                    (update.SeasonNumber != localSeason || update.EpisodeNumber != localEpisode))
                {
                    BackgroundSchedulerTrace.Event("EPISODE_STALE_RESPONSE_REJECTED", $"path={update.FilePath} received=S{update.SeasonNumber:00}E{update.EpisodeNumber:00} local=S{localSeason:00}E{localEpisode:00}");
                    continue;
                }
                // A worker started before a confirmed external rename must
                // not resurrect the retired path after reconciliation commits.
                if (!File.Exists(update.FilePath))
                {
                    using var retired = connection.CreateCommand();
                    retired.Transaction = transaction;
                    retired.CommandText = "SELECT EXISTS(SELECT 1 FROM catalogue_removed_files r JOIN media_entities e ON e.media_id=r.media_id WHERE r.file_path=$path AND e.file_path<>r.file_path)";
                    retired.Parameters.AddWithValue("$path", update.FilePath);
                    if (Convert.ToInt64(retired.ExecuteScalar()) != 0) continue;
                }
                var current = LoadOneCatalog(connection, transaction, update.FilePath);
                if (expectedMediaId is not null)
                {
                    // Targeted health synchronization cannot recreate a deleted
                    // entity or overwrite an association changed during HTTP.
                    using var identity = connection.CreateCommand();
                    identity.Transaction = transaction;
                    identity.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$path";
                    identity.Parameters.AddWithValue("$path", update.FilePath);
                    if (!string.Equals(identity.ExecuteScalar() as string, expectedMediaId, StringComparison.Ordinal) ||
                        current is null || current.TmdbId != update.TmdbId || current.SeriesTmdbId != update.SeriesTmdbId ||
                        current.MediaType != update.MediaType || current.SeasonNumber != update.SeasonNumber ||
                        current.EpisodeNumber != update.EpisodeNumber || current.IsManualAssociation != update.IsManualAssociation ||
                        current.MatchedUtc > update.MatchedUtc)
                        return false; // transaction disposed without any commit
                }
                if (current is not null)
                {
                    if (current.IsManualAssociation && !update.IsManualAssociation)
                        continue;
                    // Une synchronisation automatique ne peut pas changer
                    // silencieusement l'identité d'un film déjà associé.
                    // Seule « Modifier l'association TMDB » publie un nouvel
                    // identifiant pour le même fichier physique.
                    if (!update.IsManualAssociation && current.TmdbId > 0 &&
                        update.TmdbId > 0 && current.TmdbId != update.TmdbId &&
                        string.Equals(current.MediaType, "movie",
                            StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(update.MediaType, "movie",
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (current.IsManualAssociation == update.IsManualAssociation &&
                        current.MatchedUtc > update.MatchedUtc)
                        continue;
                }

                accepted.Add(PreserveUserEditedFields(current, update,
                    replaceLegacyAutoTitles));
            }

            // Only the match dialog may undo an opt-out. A delayed sync can
            // itself carry IsManualAssociation from an older catalog snapshot.
            if (explicitMatch)
                foreach (var entry in accepted.Where(entry => entry.IsManualAssociation && entry.TmdbId > 0))
                    AllowTmdbMatch(connection, transaction, entry.FilePath);
            UpsertCatalog(connection, transaction, accepted);
            FuzeCatalogDatabase.WriteState(connection, transaction,
                "legacy_metadata_stamp", GetLegacyStamp());
            FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        });
    }

    /// <summary>
    /// Publie uniquement les noms d'épisodes, sans réécrire une fiche à partir
    /// d'un résumé UI. Les identités sont revérifiées dans la transaction :
    /// une réponse tardive d'une ancienne association ne peut rien écraser.
    /// </summary>
    public bool UpdateEpisodeNames(int seriesId, int seasonNumber,
        IReadOnlyDictionary<int, string> names, IEnumerable<string> files,
        IReadOnlyDictionary<int, string>? stillPaths = null,
        IReadOnlySet<int>? resolvedStillEpisodes = null)
    {
        var paths = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0 || names.Count == 0 &&
            stillPaths is not { Count: > 0 } &&
            resolvedStillEpisodes is not { Count: > 0 })
            return true;
        return WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var updates = new List<TmdbMediaMetadata>();
            foreach (var path in paths)
            {
                var entry = LoadOneCatalog(connection, transaction, path);
                if (entry?.SeriesTmdbId != seriesId ||
                    entry.SeasonNumber != seasonNumber ||
                    entry.EpisodeNumber is not >= 0)
                    continue;
                var changed = false;
                if (names.TryGetValue(entry.EpisodeNumber.Value, out var name) &&
                    !string.IsNullOrWhiteSpace(name) &&
                    entry.SecondaryText != name.Trim())
                {
                    entry.SecondaryText = name.Trim();
                    changed = true;
                }
                if (stillPaths is not null &&
                    stillPaths.TryGetValue(entry.EpisodeNumber.Value, out var stillPath) &&
                    !string.IsNullOrWhiteSpace(stillPath) &&
                    File.Exists(stillPath) &&
                    !string.Equals(entry.EpisodeStillLocalPath, stillPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    entry.EpisodeStillLocalPath = stillPath;
                    changed = true;
                }
                if (resolvedStillEpisodes?.Contains(entry.EpisodeNumber.Value) == true &&
                    !entry.EpisodeStillResolved)
                {
                    entry.EpisodeStillResolved = true;
                    changed = true;
                }
                if (!changed)
                    continue;
                updates.Add(entry);
            }
            if (updates.Count > 0)
            {
                UpsertCatalog(connection, transaction, updates);
                FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            }
            transaction.Commit();
            return true;
        });
    }

    private static TmdbMediaMetadata PreserveUserEditedFields(
        TmdbMediaMetadata? current, TmdbMediaMetadata update,
        bool replaceLegacyAutoTitles)
    {
        if (current is null)
            return update;

        // An older summary/draft for the same movie may not carry the new
        // technical facts. Only a fetched response may clear its membership;
        // never carry it across a different confirmed TMDB association.
        if (HasSameTmdbAssociation(current, update) &&
            string.Equals(update.MediaType, "movie", StringComparison.OrdinalIgnoreCase))
        {
            if (current.MovieCollectionLoaded && !update.MovieCollectionLoaded)
            {
                update.CollectionId = current.CollectionId;
                update.CollectionName = current.CollectionName;
                update.MovieCollectionLoaded = true;
                update.MovieReleaseDate = current.MovieReleaseDate;
            }
            if (string.IsNullOrWhiteSpace(update.OriginalTitle))
                update.OriginalTitle = current.OriginalTitle;
        }

        if (HasSameTmdbAssociation(current, update) &&
            current.SeriesTmdbId is > 0 &&
            current.SeriesTmdbId == update.SeriesTmdbId &&
            current.SeasonNumber == update.SeasonNumber &&
            current.EpisodeNumber == update.EpisodeNumber)
        {
            if (string.IsNullOrWhiteSpace(update.EpisodeStillLocalPath))
                update.EpisodeStillLocalPath = current.EpisodeStillLocalPath;
            update.EpisodeStillResolved |= current.EpisodeStillResolved;
        }

        // Une copie légère de série ne doit jamais effacer le nom déjà
        // synchronisé du même épisode. Ne pas le reporter vers un autre S/E.
        if (current.SeriesTmdbId is > 0 &&
            current.SeriesTmdbId == update.SeriesTmdbId &&
            current.SeasonNumber == update.SeasonNumber &&
            current.EpisodeNumber == update.EpisodeNumber &&
            string.IsNullOrWhiteSpace(update.SecondaryText))
            update.SecondaryText = current.SecondaryText;

        var fields = current.UserEditedFields;
        if (fields == TmdbMediaEditedFields.None &&
            update.UserEditedFields == TmdbMediaEditedFields.None &&
            !current.IsManualAssociation && !update.IsManualAssociation)
        {
            // Ces valeurs héritées ne sont pas des personnalisations : elles
            // appartiennent à l'ancienne fiche TMDB. Si l'association change,
            // conserver son titre ou ses images produit une fiche composite
            // (et une galerie d'images issue du nouvel identifiant).
            if (!HasSameTmdbAssociation(current, update))
                return update;

            // Compatibilité avec les fiches créées avant l'ajout du suivi des
            // modifications utilisateur. Une actualisation automatique ne
            // doit pas réinitialiser une valeur déjà enregistrée; une nouvelle
            // association manuelle (IsManualAssociation=true) reste libre de
            // remplacer les valeurs de l'association précédente.
            if (!replaceLegacyAutoTitles)
            {
                if (!string.IsNullOrWhiteSpace(current.DisplayTitle))
                    update.DisplayTitle = current.DisplayTitle;
                if (!string.IsNullOrWhiteSpace(current.SortTitle))
                    update.SortTitle = current.SortTitle;
            }
            var staleSeriesOverview = string.Equals(current.MediaType, "tv",
                    StringComparison.OrdinalIgnoreCase) &&
                (!current.SeriesOverviewLoaded ||
                 string.IsNullOrWhiteSpace(current.SeriesOverview));
            if (!staleSeriesOverview &&
                !string.IsNullOrWhiteSpace(current.Overview))
                update.Overview = current.Overview;
            if (!string.IsNullOrWhiteSpace(current.ReleaseYear))
                update.ReleaseYear = current.ReleaseYear;
            if (!string.IsNullOrWhiteSpace(current.ContentRating))
                update.ContentRating = current.ContentRating;
            if (!string.IsNullOrWhiteSpace(current.PosterLocalPath) &&
                IsTmdbArtworkCompatible(current, current.PosterLocalPath) &&
                (!IsManagedArtwork(current.PosterLocalPath) ||
                 string.Equals(current.PosterLocalPath, update.PosterLocalPath, StringComparison.OrdinalIgnoreCase) ||
                 !LibraryThumbnailStore.IsImageReadable(update.PosterLocalPath ?? "")))
                update.PosterLocalPath = current.PosterLocalPath;
            if (!string.IsNullOrWhiteSpace(current.BackdropLocalPath) &&
                IsTmdbArtworkCompatible(current, current.BackdropLocalPath) &&
                (!IsManagedArtwork(current.BackdropLocalPath) ||
                 string.Equals(current.BackdropLocalPath, update.BackdropLocalPath, StringComparison.OrdinalIgnoreCase) ||
                 !LibraryThumbnailStore.IsImageReadable(update.BackdropLocalPath ?? "")))
                update.BackdropLocalPath = current.BackdropLocalPath;
            return update;
        }

        if (fields == TmdbMediaEditedFields.None)
            return update;

        if ((fields & TmdbMediaEditedFields.DisplayTitle) != 0)
            update.DisplayTitle = current.DisplayTitle;
        if ((fields & TmdbMediaEditedFields.SortTitle) != 0)
            update.SortTitle = current.SortTitle;
        if ((fields & TmdbMediaEditedFields.Overview) != 0)
            update.Overview = current.Overview;
        if ((fields & TmdbMediaEditedFields.SeriesOverview) != 0)
        {
            update.SeriesOverview = current.SeriesOverview;
            update.SeriesOverviewLoaded = current.SeriesOverviewLoaded;
            if (string.Equals(current.MediaType, "tv",
                    StringComparison.OrdinalIgnoreCase))
                update.Overview = current.SeriesOverview;
        }
        if ((fields & TmdbMediaEditedFields.ReleaseYear) != 0)
            update.ReleaseYear = current.ReleaseYear;
        if ((fields & TmdbMediaEditedFields.ContentRating) != 0)
            update.ContentRating = current.ContentRating;
        if ((fields & TmdbMediaEditedFields.Poster) != 0)
            update.PosterLocalPath = current.PosterLocalPath;
        if ((fields & TmdbMediaEditedFields.Backdrop) != 0)
            update.BackdropLocalPath = current.BackdropLocalPath;

        update.UserEditedFields |= fields;
        return update;
    }

    private static bool HasSameTmdbAssociation(TmdbMediaMetadata current,
        TmdbMediaMetadata update) =>
        string.Equals(current.MediaType, update.MediaType,
            StringComparison.OrdinalIgnoreCase) &&
        current.TmdbId == update.TmdbId &&
        current.SeriesTmdbId == update.SeriesTmdbId;

    private static bool IsTmdbArtworkCompatible(TmdbMediaMetadata metadata,
        string path)
    {
        // Les images TMDB du cache portent leur type et leur ID dans le nom.
        // Un chemin importé par l'utilisateur n'a pas cette convention et
        // reste intact. Les images expressément éditées sont déjà traitées
        // par UserEditedFields avant d'atteindre ce repli historique.
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.StartsWith("backdrop-", StringComparison.OrdinalIgnoreCase))
            name = name["backdrop-".Length..];
        var pieces = name.Split('-', 3);
        if (pieces.Length < 3 || !int.TryParse(pieces[1], out var imageId))
            return true;

        return pieces[0].ToLowerInvariant() switch
        {
            "movie" => string.Equals(metadata.MediaType, "movie",
                           StringComparison.OrdinalIgnoreCase) &&
                       imageId == metadata.TmdbId,
            "tv" => imageId == (metadata.SeriesTmdbId ?? metadata.TmdbId),
            // Les fiches d'épisodes clonées gardent parfois l'ID de la série
            // comme identifiant de cache, tandis que l'image porte celui de
            // l'épisode source. Seul SeriesTmdbId est autoritaire ici.
            "episode" => true,
            _ => true
        };
    }

    private static bool IsManagedArtwork(string path) => System.Text.RegularExpressions.Regex.IsMatch(
        Path.GetFileName(path), @"^(?:backdrop-)?(?:movie|tv|episode)-\d+-", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static HashSet<string> ExcludedMatchPaths()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        return ExcludedMatchPaths(connection, null);
    }

    private static HashSet<string> ExcludedMatchPaths(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT m.file_path FROM tmdb_match_exclusions x
            JOIN media_entities m ON m.media_id=x.media_id;
            """;
        using var reader = command.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    }

    internal static void AllowTmdbMatch(SqliteConnection connection, SqliteTransaction transaction, string path)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM tmdb_match_exclusions
            WHERE media_id=(SELECT media_id FROM media_entities WHERE file_path=$path);
            """;
        command.Parameters.AddWithValue("$path", Path.GetFullPath(path));
        command.ExecuteNonQuery();
    }

    public int Remove(IEnumerable<string> files, bool excludeFromMatching = false)
    {
        var paths = files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
            return 0;

        var removed = 0;
        var succeeded = WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (excludeFromMatching)
            {
                using var exclude = connection.CreateCommand();
                exclude.Transaction = transaction;
                exclude.CommandText = """
                    INSERT OR IGNORE INTO tmdb_match_exclusions(media_id) VALUES ($id);
                    DELETE FROM other_season_associations WHERE media_id=$id;
                    """;
                var id = exclude.Parameters.Add("$id", SqliteType.Text);
                foreach (var path in paths)
                {
                    id.Value = FuzeCatalogDatabase.EnsureMediaId(connection, transaction, path);
                    exclude.ExecuteNonQuery();
                }
            }
            foreach (var batch in paths.Chunk(400))
            {
                using (var remember = connection.CreateCommand())
                {
                    remember.Transaction = transaction;
                    var rememberedNames = new List<string>(batch.Length);
                    for (var index = 0; index < batch.Length; index++)
                    {
                        var name = $"$r{index}";
                        rememberedNames.Add(name);
                        remember.Parameters.AddWithValue(name,
                            Path.GetFullPath(batch[index]));
                    }
                    remember.CommandText = $"""
                        INSERT INTO cache_removed_artwork(image_path,removed_ticks)
                        SELECT image_path,$removed_ticks FROM (
                            SELECT poster_path AS image_path FROM media_metadata
                              WHERE file_path IN ({string.Join(',', rememberedNames)})
                            UNION
                            SELECT backdrop_path FROM media_metadata
                              WHERE file_path IN ({string.Join(',', rememberedNames)})
                            UNION
                            SELECT CASE WHEN json_valid(payload)
                              THEN json_extract(payload,'$.EpisodeStillLocalPath')
                              ELSE NULL END
                              FROM media_metadata
                              WHERE file_path IN ({string.Join(',', rememberedNames)})
                        ) WHERE image_path IS NOT NULL AND image_path <> ''
                        ON CONFLICT(image_path) DO UPDATE SET
                          removed_ticks=excluded.removed_ticks;
                        """;
                    remember.Parameters.AddWithValue("$removed_ticks",
                        DateTime.UtcNow.Ticks);
                    remember.ExecuteNonQuery();
                }
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                var names = new List<string>(batch.Length);
                for (var index = 0; index < batch.Length; index++)
                {
                    var name = $"$p{index}";
                    names.Add(name);
                    command.Parameters.AddWithValue(name, Path.GetFullPath(batch[index]));
                }
                command.CommandText = $"DELETE FROM media_metadata WHERE file_path IN ({string.Join(',', names)});";
                removed += command.ExecuteNonQuery();
            }
            if (removed > 0 || excludeFromMatching)
                FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        });
        if (!succeeded && excludeFromMatching) throw new TimeoutException("TMDB exclusion");
        return succeeded ? removed : 0;
    }

    private static void DeleteCatalogPaths(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyCollection<string> paths)
    {
        foreach (var batch in paths.Chunk(400))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var names = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var name = $"$p{index}";
                names.Add(name);
                command.Parameters.AddWithValue(name,
                    Path.GetFullPath(batch[index]));
            }
            command.CommandText =
                $"DELETE FROM media_metadata WHERE file_path IN ({string.Join(',', names)});";
            command.ExecuteNonQuery();
        }
    }

    private static IReadOnlyDictionary<string, TmdbMediaMetadata> LoadCatalog(
        SqliteConnection connection, IReadOnlyCollection<string>? paths)
    {
        var result = new Dictionary<string, TmdbMediaMetadata>(
            StringComparer.OrdinalIgnoreCase);
        if (paths is null)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload FROM media_metadata;";
            ReadMetadataRows(command, result);
            return result;
        }

        foreach (var batch in paths.Chunk(400))
        {
            using var command = connection.CreateCommand();
            var names = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var name = $"$p{index}";
                names.Add(name);
                command.Parameters.AddWithValue(name, Path.GetFullPath(batch[index]));
            }
            command.CommandText = $"SELECT payload FROM media_metadata WHERE file_path IN ({string.Join(',', names)});";
            ReadMetadataRows(command, result);
        }
        return result;
    }

    public IReadOnlyList<string> LoadCatalogPaths()
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!IsCatalogReady(connection))
                return [];
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT file_path FROM media_metadata ORDER BY file_path;";
            using var reader = command.ExecuteReader();
            var result = new List<string>();
            while (reader.Read())
                result.Add(reader.GetString(0));
            return result;
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    private static void ReadMetadataRows(SqliteCommand command,
        IDictionary<string, TmdbMediaMetadata> destination)
    {
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(
                    reader.GetString(0));
                if (metadata is not null && !string.IsNullOrWhiteSpace(metadata.FilePath))
                    destination[metadata.FilePath] = metadata;
            }
            catch (JsonException)
            {
                // Une seule fiche corrompue ne doit pas invalider le catalogue.
            }
        }
    }

    internal static TmdbMediaMetadata? LoadOneCatalog(SqliteConnection connection,
        SqliteTransaction transaction, string path)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload FROM media_metadata WHERE file_path = $path;";
        command.Parameters.AddWithValue("$path", Path.GetFullPath(path));
        var payload = command.ExecuteScalar()?.ToString();
        if (string.IsNullOrWhiteSpace(payload))
            return null;
        try
        {
            return JsonSerializer.Deserialize<TmdbMediaMetadata>(payload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void UpsertCatalog(SqliteConnection connection,
        SqliteTransaction transaction, IEnumerable<TmdbMediaMetadata> entries)
    {
        var excluded = ExcludedMatchPaths(connection, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO media_metadata(
                file_path, display_title, sort_title, release_year, media_type,
                tmdb_id, series_tmdb_id, season_number, episode_number,
                poster_path, backdrop_path, file_write_ticks, matched_ticks,
                summary_payload, payload)
            VALUES($file_path, $display_title, $sort_title, $release_year, $media_type,
                $tmdb_id, $series_tmdb_id, $season_number, $episode_number,
                $poster_path, $backdrop_path, $file_write_ticks, $matched_ticks,
                $summary_payload, $payload)
            ON CONFLICT(file_path) DO UPDATE SET
                display_title=excluded.display_title,
                sort_title=excluded.sort_title,
                release_year=excluded.release_year,
                media_type=excluded.media_type,
                tmdb_id=excluded.tmdb_id,
                series_tmdb_id=excluded.series_tmdb_id,
                season_number=excluded.season_number,
                episode_number=excluded.episode_number,
                poster_path=excluded.poster_path,
                backdrop_path=excluded.backdrop_path,
                file_write_ticks=excluded.file_write_ticks,
                matched_ticks=excluded.matched_ticks,
                summary_payload=excluded.summary_payload,
                payload=excluded.payload;
            """;
        var filePath = command.Parameters.Add("$file_path", SqliteType.Text);
        var displayTitle = command.Parameters.Add("$display_title", SqliteType.Text);
        var sortTitle = command.Parameters.Add("$sort_title", SqliteType.Text);
        var releaseYear = command.Parameters.Add("$release_year", SqliteType.Text);
        var mediaType = command.Parameters.Add("$media_type", SqliteType.Text);
        var tmdbId = command.Parameters.Add("$tmdb_id", SqliteType.Integer);
        var seriesTmdbId = command.Parameters.Add("$series_tmdb_id", SqliteType.Integer);
        var seasonNumber = command.Parameters.Add("$season_number", SqliteType.Integer);
        var episodeNumber = command.Parameters.Add("$episode_number", SqliteType.Integer);
        var posterPath = command.Parameters.Add("$poster_path", SqliteType.Text);
        var backdropPath = command.Parameters.Add("$backdrop_path", SqliteType.Text);
        var fileWriteTicks = command.Parameters.Add("$file_write_ticks", SqliteType.Integer);
        var matchedTicks = command.Parameters.Add("$matched_ticks", SqliteType.Integer);
        var summaryPayload = command.Parameters.Add("$summary_payload", SqliteType.Text);
        var payload = command.Parameters.Add("$payload", SqliteType.Text);
        using var deleteCast = connection.CreateCommand();
        deleteCast.Transaction = transaction;
        deleteCast.CommandText = "DELETE FROM media_cast WHERE file_path = $path;";
        var deleteCastPath = deleteCast.Parameters.Add("$path", SqliteType.Text);
        using var insertCast = connection.CreateCommand();
        insertCast.Transaction = transaction;
        insertCast.CommandText = """
            INSERT INTO media_cast(file_path, person_id, billing_order)
            VALUES($path, $person, $order);
            """;
        var insertCastPath = insertCast.Parameters.Add("$path", SqliteType.Text);
        var insertCastPerson = insertCast.Parameters.Add("$person", SqliteType.Integer);
        var insertCastOrder = insertCast.Parameters.Add("$order", SqliteType.Integer);

        foreach (var entry in entries.Where(entry => entry is not null &&
                                                       !string.IsNullOrWhiteSpace(entry.FilePath)))
        {
            var normalizedPath = Path.GetFullPath(entry.FilePath);
            if (excluded.Contains(normalizedPath)) continue;
            FuzeCatalogDatabase.EnsureMediaId(connection, transaction,
                normalizedPath);
            filePath.Value = normalizedPath;
            displayTitle.Value = entry.DisplayTitle ?? string.Empty;
            sortTitle.Value = string.IsNullOrWhiteSpace(entry.SortTitle)
                ? entry.DisplayTitle ?? string.Empty : entry.SortTitle;
            releaseYear.Value = entry.ReleaseYear ?? string.Empty;
            mediaType.Value = entry.MediaType ?? string.Empty;
            tmdbId.Value = entry.TmdbId;
            seriesTmdbId.Value = (object?)entry.SeriesTmdbId ?? DBNull.Value;
            seasonNumber.Value = (object?)entry.SeasonNumber ?? DBNull.Value;
            episodeNumber.Value = (object?)entry.EpisodeNumber ?? DBNull.Value;
            posterPath.Value = (object?)entry.PosterLocalPath ?? DBNull.Value;
            backdropPath.Value = (object?)entry.BackdropLocalPath ?? DBNull.Value;
            fileWriteTicks.Value = entry.FileLastWriteTimeUtc.Ticks;
            matchedTicks.Value = entry.MatchedUtc.Ticks;
            summaryPayload.Value = JsonSerializer.Serialize(CreateSummary(entry));
            payload.Value = JsonSerializer.Serialize(entry);
            command.ExecuteNonQuery();

            deleteCastPath.Value = normalizedPath;
            deleteCast.ExecuteNonQuery();
            insertCastPath.Value = normalizedPath;
            var cast = (entry.Cast ?? [])
                .Where(member => member.TmdbId > 0)
                .GroupBy(member => member.TmdbId)
                .Select(group => group.First())
                .ToArray();
            for (var order = 0; order < cast.Length; order++)
            {
                insertCastPerson.Value = cast[order].TmdbId;
                insertCastOrder.Value = order;
                insertCast.ExecuteNonQuery();
            }
        }
    }

    private static TmdbMediaMetadata CreateSummary(TmdbMediaMetadata entry) => new()
    {
        FilePath = entry.FilePath,
        FileLastWriteTimeUtc = entry.FileLastWriteTimeUtc,
        MetadataSchemaVersion = entry.MetadataSchemaVersion,
        SourceData = new(entry.SourceData ?? []),
        MediaType = entry.MediaType,
        TmdbId = entry.TmdbId,
        SeriesTmdbId = entry.SeriesTmdbId,
        SeasonNumber = entry.SeasonNumber,
        EpisodeNumber = entry.EpisodeNumber,
        EpisodeAssociationVersion = entry.EpisodeAssociationVersion,
        EpisodeAirDate = entry.EpisodeAirDate,
        EpisodeStillLocalPath = entry.EpisodeStillLocalPath,
        EpisodeStillResolved = entry.EpisodeStillResolved,
        SpecialEpisodeCount = entry.SpecialEpisodeCount,
        SpecialEpisodeCountLoaded = entry.SpecialEpisodeCountLoaded,
        SeriesStatus = entry.SeriesStatus,
        SeriesStatusLoaded = entry.SeriesStatusLoaded,
        DisplayTitle = entry.DisplayTitle,
        OriginalTitle = entry.OriginalTitle,
        SortTitle = entry.SortTitle,
        MatchedQuery = entry.MatchedQuery,
        AssociationScope = entry.AssociationScope,
        IsManualAssociation = entry.IsManualAssociation,
        UserEditedFields = entry.UserEditedFields,
        SecondaryText = entry.SecondaryText,
        ReleaseYear = entry.ReleaseYear,
        ContentRating = entry.ContentRating,
        CertificationRatingsByCountry = new(entry.CertificationRatingsByCountry,
            StringComparer.OrdinalIgnoreCase),
        Genres = entry.Genres,
        Directors = entry.Directors,
        Writers = entry.Writers,
        Producers = entry.Producers,
        Countries = entry.Countries,
        Studios = entry.Studios,
        CollectionId = entry.CollectionId,
        CollectionName = entry.CollectionName,
        MovieCollectionLoaded = entry.MovieCollectionLoaded,
        MovieReleaseDate = entry.MovieReleaseDate,
        TmdbRating = entry.TmdbRating,
        Overview = entry.Overview,
        SeriesOverview = entry.SeriesOverview,
        SeriesOverviewLoaded = entry.SeriesOverviewLoaded,
        PosterLocalPath = entry.PosterLocalPath,
        BackdropLocalPath = entry.BackdropLocalPath,
        RuntimeMinutes = entry.RuntimeMinutes,
        Budget = entry.Budget,
        Revenue = entry.Revenue,
        TrailerUrl = entry.TrailerUrl,
        CastDataVersion = entry.CastDataVersion,
        MatchedUtc = entry.MatchedUtc,
        // Conserver les identifiants et les noms dans le résumé permet au
        // filtre Acteur de rester rapide. Les chemins d'images de portraits
        // restent exclus; ils ne sont nécessaires que dans la fiche détaillée.
        Cast = (entry.Cast ?? [])
            .Where(member => member is not null && member.TmdbId > 0 &&
                             !string.IsNullOrWhiteSpace(member.Name))
            .Select(member => new TmdbCastMemberMetadata
            {
                TmdbId = member.TmdbId,
                Name = member.Name,
                Character = member.Character
            })
            .ToList()
    };

    private bool IsCatalogReady(SqliteConnection connection) =>
        string.Equals(FuzeCatalogDatabase.ReadState(connection,
                "legacy_metadata_stamp"), GetLegacyStamp(), StringComparison.Ordinal) &&
        string.Equals(FuzeCatalogDatabase.ReadState(connection,
                "summary_schema"), "2", StringComparison.Ordinal);

    private string GetLegacyStamp()
    {
        try
        {
            if (!File.Exists(_filePath))
                return "none";
            var info = new FileInfo(_filePath);
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            return "unavailable";
        }
    }

    private static bool WithMetadataWriteLock(Func<bool> action)
    {
        using var mutex = new Mutex(false, MetadataMutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            return acquired && action();
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }

    public void Clear()
    {
        TryDelete(_filePath);
        TryDelete(_seriesSeasonsFilePath);
        try
        {
            WithMetadataWriteLock(() =>
            {
                using var connection = FuzeCatalogDatabase.OpenConnection();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM media_metadata;";
                command.ExecuteNonQuery();
                FuzeCatalogDatabase.WriteState(connection, transaction,
                    "legacy_metadata_stamp", "none");
                FuzeCatalogDatabase.IncrementRevision(connection, transaction);
                transaction.Commit();
                return true;
            });
        }
        catch (SqliteException)
        {
            // Le cache JSON a déjà été retiré; la base sera réinitialisée plus tard.
        }
        try
        {
            if (Directory.Exists(ImagesDirectory))
                Directory.Delete(ImagesDirectory, true);
            if (Directory.Exists(LibraryThumbnailStore.DirectoryPath))
                Directory.Delete(LibraryThumbnailStore.DirectoryPath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Le cache est non essentiel et sera simplement remplacé au prochain téléchargement.
        }
    }

    /// <summary>
    /// Cache persistant des résumés de saisons. Il est séparé des associations
    /// par fichier : une série ne doit pas refaire la même requête à chaque
    /// ouverture de sa fiche, et les saisons absentes localement ne doivent
    /// jamais devenir des cartes de médiathèque.
    /// </summary>
    private Dictionary<string, List<TmdbSeriesSeasonMetadata>> ReadSeasonSnapshot()
    {
        // Writers replace the complete file. Allow that rename while a reader
        // (including another process) finishes reading the previous snapshot.
        using var input = new FileStream(_seriesSeasonsFilePath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(input);
        return JsonSerializer.Deserialize<Dictionary<string, List<TmdbSeriesSeasonMetadata>>>(
            reader.ReadToEnd()) ?? [];
    }

    public IReadOnlyList<TmdbSeriesSeasonMetadata> LoadSeriesSeasons(
        int seriesId, string? language)
    {
        if (seriesId <= 0)
            return [];

        try
        {
            if (!File.Exists(_seriesSeasonsFilePath))
                return [];

            var cache = ReadSeasonSnapshot();
            if (!cache.TryGetValue(
                    GetSeriesSeasonsKey(seriesId, language), out var seasons))
                return [];

            return seasons
                .Where(season => season is not null &&
                                 season.SeriesTmdbId == seriesId &&
                                 season.SeasonNumber >= 0)
                .OrderBy(season => season.SeasonNumber)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            return [];
        }
    }

    public IReadOnlyDictionary<string, List<TmdbSeriesSeasonMetadata>> LoadSeriesArtworkSnapshot()
    {
        if (!File.Exists(_seriesSeasonsFilePath)) return new Dictionary<string, List<TmdbSeriesSeasonMetadata>>();
        return ReadSeasonSnapshot();
    }

    public void SaveSeriesSeasons(int seriesId, string? language,
        IEnumerable<TmdbSeriesSeasonMetadata> seasons)
    {
        // Re-read/merge/replace under the same cross-process lock used by
        // metadata edits. A worker cannot overwrite a concurrent manual poster.
        var snapshot = seasons.ToArray();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!WithMetadataWriteLock(() => SaveSeriesSeasonsCore(seriesId, language, snapshot)))
                    throw new IOException("Délai d’attente dépassé pour l’écriture du cache des saisons.");
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                BackgroundSchedulerTrace.Event("SEASON_CACHE_WRITE_FAILED",
                    $"series={seriesId} attempt={attempt} code={error.HResult:X8} error={error.Message}");
                // Release the writer mutex between retries; re-read and merge
                // any intervening manual edits before attempting replacement.
                if (attempt >= 4 || (error.HResult & 0xffff) is not (5 or 32 or 33)) throw;
                Thread.Sleep(40 << (attempt - 1));
            }
        }
    }

    private bool SaveSeriesSeasonsCore(int seriesId, string? language,
        IEnumerable<TmdbSeriesSeasonMetadata> seasons)
    {
        if (seriesId <= 0)
            return true;

        var cleanSeasons = seasons
            .Where(season => season is not null &&
                             season.SeriesTmdbId == seriesId &&
                             season.SeasonNumber >= 0)
            .Select(season => season.CreateSnapshot())
            .OrderBy(season => season.SeasonNumber)
            .ToList();
        if (cleanSeasons.Count == 0)
            return true;

        var temporaryPath = _seriesSeasonsFilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_seriesSeasonsFilePath)!);
            Dictionary<string, List<TmdbSeriesSeasonMetadata>> cache;
            try
            {
                cache = File.Exists(_seriesSeasonsFilePath) ? ReadSeasonSnapshot() : [];
            }
            catch (JsonException)
            {
                // Do not destroy other series/manual selections when this
                // derived JSON also contains explicit user choices.
                throw new IOException("Le cache des saisons est illisible ; original conservé.");
            }

            // Une seule entrée par série et langue : la nouvelle réponse
            // remplace l'ancienne au lieu de s'empiler dans le cache.
            var cacheKey = GetSeriesSeasonsKey(seriesId, language);
            if (cache.TryGetValue(cacheKey, out var existingSeasons))
            {
                var editedByNumber = existingSeasons
                    .Where(season => season is not null)
                    .GroupBy(season => season.SeasonNumber)
                    .ToDictionary(group => group.Key, group => group.Last());
                foreach (var season in cleanSeasons)
                {
                    if (editedByNumber.TryGetValue(season.SeasonNumber, out var edited))
                    {
                        if (!season.IsUserEdited && edited.IsUserEdited)
                        {
                            season.Name = edited.Name;
                            season.SortTitle = edited.SortTitle;
                            season.Overview = edited.Overview;
                            season.IsUserEdited = true;
                            season.HasGeneratedName = false;
                        }
                        if (edited.HasManualPoster && (!season.HasManualPoster ||
                            edited.PosterSelectionUtc > season.PosterSelectionUtc))
                        {
                            season.PosterLocalPath = edited.PosterLocalPath;
                            season.PosterSource = SeasonPosterSource.UserSelection;
                            season.IsPosterUserEdited = true;
                            season.PosterSelectionUtc = edited.PosterSelectionUtc;
                        }
                    }
                }
                // A targeted edit/refresh is not deletion of unmentioned seasons.
                cleanSeasons.AddRange(existingSeasons.Where(old => old is not null &&
                    !cleanSeasons.Any(current => current.SeasonNumber == old.SeasonNumber)));
            }

            cache[cacheKey] = cleanSeasons;
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(cache,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, _seriesSeasonsFilePath, true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    internal static string GetSeriesSeasonsKey(int seriesId, string? language) =>
        $"{seriesId}:{language?.Trim().ToLowerInvariant() ?? string.Empty}";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Nettoyage opportuniste uniquement.
        }
    }
}
