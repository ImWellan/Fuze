using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed record LibraryRecentBaselineEntry(
    string FilePath,
    long FileLength,
    long CreationUtcTicks,
    long AddedUtcTicks = 0,
    string MediaId = "",
    MediaFileFingerprint? Fingerprint = null)
{
    public bool HasStableIdentity => FileLength >= 0 && CreationUtcTicks > 0;

    public string StableIdentity => $"{FileLength}:{CreationUtcTicks}";

    public string PersistentMediaId => string.IsNullOrWhiteSpace(MediaId)
        ? Guid.NewGuid().ToString("N")
        : MediaId;
}

/// <summary>
/// Petit index persistant des chemins locaux. Il ne contient ni copie ni
/// métadonnée TMDB : uniquement les raccourcis vers les fichiers découverts
/// dans chaque médiathèque. Cela permet à Fuse d'afficher l'arborescence dès
/// le démarrage, puis de la rafraîchir explicitement lors d'une synchronisation.
/// </summary>
public sealed class LibraryIndexStore
{
    private readonly string _filePath;
    private readonly object _gate = new();

    public LibraryIndexStore()
    {
        var directory = StorageRootService.MetadataRoot;
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "library-index.json");
    }

    public bool TryLoad(MediaLibraryData library, out string[] files)
    {
        if (TryLoadCatalog(library, validateSignature: true, out files))
            return true;

        files = [];
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_filePath))
                    return false;
                var document = JsonSerializer.Deserialize<Dictionary<string,
                    LibraryIndexEntry>>(File.ReadAllText(_filePath));
                if (document is null || !document.TryGetValue(GetLibraryKey(library), out var entry))
                    return false;
                if (!string.Equals(entry.SourceSignature, BuildSourceSignature(library),
                        StringComparison.Ordinal))
                    return false;

                files = (entry.Files ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                SaveCatalog(library, files, entry.SourceSignature, entry.UpdatedUtc);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Charge l'index sans recalculer la signature récursive des dossiers.
    /// La signature peut parcourir une arborescence très volumineuse; elle est
    /// donc réservée à la validation opportuniste en arrière-plan. Le contenu
    /// du dernier index reste la source persistante affichable immédiatement.
    /// </summary>
    public bool TryLoadFast(MediaLibraryData library, out string[] files)
    {
        if (TryLoadCatalog(library, validateSignature: false, out files))
            return true;

        files = [];
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_filePath))
                    return false;
                var document = JsonSerializer.Deserialize<Dictionary<string,
                    LibraryIndexEntry>>(File.ReadAllText(_filePath));
                if (document is null || !document.TryGetValue(GetLibraryKey(library), out var entry))
                    return false;

                files = (entry.Files ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                SaveCatalog(library, files, entry.SourceSignature, entry.UpdatedUtc);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool TryLoadStale(MediaLibraryData library, out string[] files)
    {
        if (TryLoadCatalog(library, validateSignature: false, out files))
            return true;

        files = [];
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_filePath))
                    return false;
                var document = JsonSerializer.Deserialize<Dictionary<string,
                    LibraryIndexEntry>>(File.ReadAllText(_filePath));
                if (document is null || !document.TryGetValue(GetLibraryKey(library), out var entry))
                    return false;
                files = (entry.Files ?? [])
                    .Where(File.Exists)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                SaveCatalog(library, files, entry.SourceSignature, entry.UpdatedUtc);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Save(MediaLibraryData library, IReadOnlyCollection<string> files)
    {
        if (SaveCatalog(library, files, BuildSourceSignature(library), DateTime.UtcNow))
            return;

        try
        {
            lock (_gate)
            {
                var document = File.Exists(_filePath)
                    ? JsonSerializer.Deserialize<Dictionary<string, LibraryIndexEntry>>(
                        File.ReadAllText(_filePath)) ?? []
                    : new Dictionary<string, LibraryIndexEntry>(
                        StringComparer.OrdinalIgnoreCase);
                document[GetLibraryKey(library)] = new LibraryIndexEntry
                {
                    SourceSignature = BuildSourceSignature(library),
                    Files = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    UpdatedUtc = DateTime.UtcNow
                };
                var temporary = _filePath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(document,
                    new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, _filePath, true);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            // L'index est un accélérateur facultatif; l'énumération directe
            // reste toujours la source de vérité.
        }
    }

    public long ReadUpdatedTicks(MediaLibraryData library)
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT updated_ticks FROM library_indexes
                WHERE library_key = $key;
                """;
            command.Parameters.AddWithValue("$key", GetLibraryKey(library));
            return long.TryParse(command.ExecuteScalar()?.ToString(), out var ticks)
                ? ticks : 0L;
        }
        catch (Exception exception) when (exception is SqliteException or
                                          IOException or UnauthorizedAccessException)
        {
            return 0L;
        }
    }

    public bool TryLoadRecentBaseline(MediaLibraryData library,
        out LibraryRecentBaselineEntry[] files)
    {
        files = [];
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT b.file_path,b.file_length,b.creation_ticks,b.added_ticks,b.media_id,
                    f.size,f.created_ticks,f.write_ticks,f.physical_id,f.sample_hash,f.version
                FROM library_recent_baseline b LEFT JOIN media_file_fingerprints f ON f.media_id=b.media_id
                WHERE b.library_key = $key ORDER BY b.ordinal;
                """;
            command.Parameters.AddWithValue("$key", GetLibraryKey(library));
            using var reader = command.ExecuteReader();
            var loaded = new List<LibraryRecentBaselineEntry>();
            var baselineExists = false;
            while (reader.Read())
            {
                baselineExists = true;
                var path = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    loaded.Add(new LibraryRecentBaselineEntry(
                        path, reader.GetInt64(1), reader.GetInt64(2),
                        reader.GetInt64(3), reader.GetString(4), reader.IsDBNull(5) ? null :
                            new MediaFileFingerprint(reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7),
                                reader.GetString(8), reader.GetString(9), reader.GetInt32(10))));
                }
            }
            files = loaded
                .DistinctBy(entry => entry.FilePath,
                    StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return baselineExists;
        }
        catch (Exception exception) when (exception is SqliteException or
                                          IOException or UnauthorizedAccessException)
        {
            files = [];
            return false;
        }
    }

    public bool SaveRecentBaseline(MediaLibraryData library,
        IReadOnlyCollection<LibraryRecentBaselineEntry> files, CancellationToken cancellation = default,
        bool refreshFingerprints = true, bool refreshKnownFingerprints = true)
    {
        try
        {
            // Capture bounded portions only for first indexing/changed files,
            // outside the write transaction. Never remove old fingerprints
            // merely because the new filesystem baseline no longer has a path.
            var fingerprints = new Dictionary<string, MediaFileFingerprint>(StringComparer.OrdinalIgnoreCase);
            // Recency-only updates preserve existing fingerprint rows. They
            // must not reopen thousands of unchanged/offline videos just to
            // persist AddedUtcTicks. Actual scans retain full verification.
            if (refreshFingerprints)
            {
                var priorFingerprints = MediaFileFingerprint.Load();
                foreach (var file in files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    // Physical fingerprint phase precedes the SQL transaction.
                    BackgroundTaskScheduler.Shared.YieldToPlayback(cancellation);
                    var prior = priorFingerprints.GetValueOrDefault(file.MediaId);
                    // Bootstrap maintenance trusts the persisted snapshot for
                    // unchanged known entries. Actual scans keep the default
                    // physical revalidation. New/changed identities still hash.
                    if (!refreshKnownFingerprints && prior is { SampleHash.Length: > 0 } &&
                        file.FileLength == prior.Size && file.CreationUtcTicks == prior.CreatedTicks &&
                        file.Fingerprint is { } snapshot && prior.MatchesSnapshot(snapshot)) continue;
                    if (!File.Exists(file.FilePath)) continue;
                    var quick = MediaFileFingerprint.Capture(file.FilePath, hash: false, cancellation);
                    if (quick is null) continue;
                    if (prior is not null && prior.Size == quick.Size && prior.WriteTicks == quick.WriteTicks &&
                        prior.PhysicalId == quick.PhysicalId && prior.SampleHash.Length > 0) continue;
                    if (MediaFileFingerprint.Capture(file.FilePath, hash: true, cancellation) is { } captured)
                        fingerprints[file.FilePath] = captured;
                }
            }
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var key = GetLibraryKey(library);
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM library_recent_baseline WHERE library_key = $key;";
                clear.Parameters.AddWithValue("$key", key);
                clear.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO library_recent_baseline(
                    library_key, ordinal, file_path, media_id, file_length,
                    creation_ticks, added_ticks)
                VALUES($key, $ordinal, $path, $mediaId, $length, $created, $added);
                """;
            insert.Parameters.AddWithValue("$key", key);
            var ordinal = insert.Parameters.Add("$ordinal", SqliteType.Integer);
            var path = insert.Parameters.Add("$path", SqliteType.Text);
            var mediaId = insert.Parameters.Add("$mediaId", SqliteType.Text);
            var length = insert.Parameters.Add("$length", SqliteType.Integer);
            var created = insert.Parameters.Add("$created", SqliteType.Integer);
            var added = insert.Parameters.Add("$added", SqliteType.Integer);
            var index = 0;
            foreach (var file in files.DistinctBy(entry => entry.FilePath,
                         StringComparer.OrdinalIgnoreCase))
            {
                cancellation.ThrowIfCancellationRequested();
                ordinal.Value = index++;
                path.Value = Path.GetFullPath(file.FilePath);
                mediaId.Value = FuzeCatalogDatabase.EnsureMediaId(connection,
                    transaction, file.FilePath, file.MediaId);
                length.Value = file.FileLength;
                created.Value = file.CreationUtcTicks;
                added.Value = file.AddedUtcTicks;
                insert.ExecuteNonQuery();
                if (fingerprints.TryGetValue(file.FilePath, out var fingerprint))
                    MediaFileFingerprint.Store(connection, transaction, (string)mediaId.Value, fingerprint);
            }
            if (index == 0)
            {
                // Conserver un marqueur pour distinguer un baseline réellement
                // vide d'un baseline qui n'a jamais été créé.
                ordinal.Value = 0;
                path.Value = string.Empty;
                mediaId.Value = string.Empty;
                length.Value = -1;
                created.Value = 0;
                added.Value = 0;
                insert.ExecuteNonQuery();
            }
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or
                                          IOException or UnauthorizedAccessException)
        {
            BackgroundSchedulerTrace.Event("CATALOG_BASELINE_WRITE_FAILED", exception.Message);
            return false;
        }
    }

    public static LibraryRecentBaselineEntry CreateRecentBaselineEntry(
        string path) => MediaIdentityService.Shared.CreateBaselineEntry(path);

    private static bool TryLoadCatalog(MediaLibraryData library,
        bool validateSignature, out string[] files)
    {
        files = [];
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT source_signature, files_json
                FROM library_indexes WHERE library_key = $key;
                """;
            var libraryKey = GetLibraryKey(library);
            command.Parameters.AddWithValue("$key", libraryKey);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return false;

            var signature = reader.GetString(0);
            var legacyFilesJson = reader.GetString(1);
            if (validateSignature && !string.Equals(signature,
                    BuildSourceSignature(library), StringComparison.Ordinal))
                return false;
            reader.Close();

            using var filesCommand = connection.CreateCommand();
            filesCommand.CommandText = """
                SELECT file_path FROM library_files
                WHERE library_key = $key ORDER BY ordinal;
                """;
            filesCommand.Parameters.AddWithValue("$key", libraryKey);
            using var filesReader = filesCommand.ExecuteReader();
            var normalized = new List<string>();
            while (filesReader.Read())
                normalized.Add(filesReader.GetString(0));
            filesReader.Close();

            var decoded = normalized.Count > 0
                ? normalized
                : JsonSerializer.Deserialize<List<string>>(legacyFilesJson) ?? [];
            files = (validateSignature ? decoded.Where(File.Exists) : decoded)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (normalized.Count == 0 && decoded.Count > 0)
                SaveCatalog(library, files, signature, DateTime.UtcNow);
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or
                                          IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            files = [];
            return false;
        }
    }

    private static bool SaveCatalog(MediaLibraryData library,
        IReadOnlyCollection<string> files, string signature, DateTime updatedUtc)
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO library_indexes(
                    library_key, source_signature, updated_ticks, files_json)
                VALUES($key, $signature, $updated, $files)
                ON CONFLICT(library_key) DO UPDATE SET
                    source_signature=excluded.source_signature,
                    updated_ticks=excluded.updated_ticks,
                    files_json=excluded.files_json;
                """;
            var libraryKey = GetLibraryKey(library);
            command.Parameters.AddWithValue("$key", libraryKey);
            command.Parameters.AddWithValue("$signature", signature);
            command.Parameters.AddWithValue("$updated", updatedUtc.Ticks);
            // Le champ historique reste pour compatibilité de schéma, mais la
            // liste active est normalisée dans library_files.
            command.Parameters.AddWithValue("$files", "[]");
            command.ExecuteNonQuery();

            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM library_files WHERE library_key = $key;";
                clear.Parameters.AddWithValue("$key", libraryKey);
                clear.ExecuteNonQuery();
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO library_files(library_key, ordinal, file_path)
                    VALUES($key, $ordinal, $path);
                    """;
                insert.Parameters.AddWithValue("$key", libraryKey);
                var ordinal = insert.Parameters.Add("$ordinal", SqliteType.Integer);
                var path = insert.Parameters.Add("$path", SqliteType.Text);
                var index = 0;
                foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    ordinal.Value = index++;
                    path.Value = Path.GetFullPath(file);
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or
                                          IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string GetLibraryKey(MediaLibraryData library)
    {
        var raw = string.Join("\n", new[] { library.Name, library.Type }
            .Concat(library.Folders ?? [])
            .Concat(library.Files ?? []));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    private static string BuildSourceSignature(MediaLibraryData library)
    {
        var signatures = new List<string>();
        foreach (var source in (library.Folders ?? []).Concat(library.Files ?? [])
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var full = Path.GetFullPath(source);
                if (Directory.Exists(full))
                {
                    // Une modification dans un sous-dossier ne change pas
                    // nécessairement la date du dossier racine. Inclure les
                    // dates des sous-dossiers permet de détecter l'ajout
                    // d'une nouvelle saison ou d'un nouvel épisode tout en
                    // évitant de parcourir les 500 000 fichiers au démarrage.
                    AddDirectorySignature(signatures, full);
                    foreach (var child in Directory.EnumerateDirectories(
                                 full, "*", SearchOption.AllDirectories))
                    {
                        AddDirectorySignature(signatures, child);
                    }
                }
                else
                {
                    var ticks = File.Exists(full)
                        ? File.GetLastWriteTimeUtc(full).Ticks
                        : 0;
                    signatures.Add($"F|{full.ToUpperInvariant()}|{ticks}");
                }
            }
            catch (Exception exception) when (exception is ArgumentException or
                                              IOException or
                                              UnauthorizedAccessException or
                                              DirectoryNotFoundException)
            {
                signatures.Add($"P|{source.Trim().ToUpperInvariant()}|0");
            }
        }

        return string.Join("\n", signatures.OrderBy(value => value,
            StringComparer.OrdinalIgnoreCase));
    }

    private static void AddDirectorySignature(ICollection<string> signatures,
        string path)
    {
        try
        {
            signatures.Add($"D|{Path.GetFullPath(path).ToUpperInvariant()}|" +
                           $"{Directory.GetLastWriteTimeUtc(path).Ticks}");
        }
        catch (Exception exception) when (exception is ArgumentException or
                                          IOException or
                                          UnauthorizedAccessException or
                                          DirectoryNotFoundException)
        {
            signatures.Add($"D|{path.Trim().ToUpperInvariant()}|0");
        }
    }

    private sealed class LibraryIndexEntry
    {
        public string SourceSignature { get; set; } = string.Empty;
        public List<string> Files { get; set; } = [];
        public DateTime UpdatedUtc { get; set; }
    }
}
