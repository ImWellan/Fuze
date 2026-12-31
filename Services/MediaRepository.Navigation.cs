using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    // Batch only the identities needed for a route/selection. Avoid an N+1
    // connection/query per card when a user leaves a multi-selection page.
    internal IReadOnlyDictionary<string, string?> ReadNavigationMediaIds(IEnumerable<string> requested)
    {
        var paths = requested.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = paths.ToDictionary(path => path, _ => (string?)null,
            StringComparer.OrdinalIgnoreCase);
        if (paths.Length == 0) return result;
        var originalPaths = paths.ToLookup(Path.GetFullPath, StringComparer.OrdinalIgnoreCase);
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var batch in originalPaths.Select(group => group.Key).Chunk(256))
        {
            using var command = connection.CreateCommand();
            var names = batch.Select((path, index) => "$p" + index).ToArray();
            command.CommandText = "SELECT file_path, media_id FROM media_entities WHERE file_path IN (" +
                string.Join(',', names) + ");";
            for (var index = 0; index < batch.Length; index++)
                command.Parameters.AddWithValue(names[index], batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                foreach (var original in originalPaths[reader.GetString(0)])
                    result[original] = reader.GetString(1);
        }
        return result;
    }

    /// <summary>
    /// Read-only index access for navigation. Unlike a scan or the legacy index
    /// importer, revisiting a page never creates identities or migrates rows.
    /// Errors propagate to the navigation fallback; they are not empty success.
    /// </summary>
    internal string[] ReadNavigationLibraryFiles(MediaLibraryData library)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var key = LibraryIndexStore.GetLibraryKey(library);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT file_path FROM library_files WHERE library_key=$key ORDER BY ordinal;";
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        reader.Close();
        if (paths.Count == 0)
        {
            using var legacy = connection.CreateCommand();
            legacy.Transaction = transaction;
            legacy.CommandText = "SELECT files_json FROM library_indexes WHERE library_key=$key;";
            legacy.Parameters.AddWithValue("$key", key);
            if (legacy.ExecuteScalar() is string json)
                paths.AddRange(JsonSerializer.Deserialize<List<string>>(json) ?? []);
            else
                paths.AddRange(library.Files ?? []);
        }
        return paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
