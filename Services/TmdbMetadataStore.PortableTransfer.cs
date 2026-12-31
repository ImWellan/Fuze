using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class TmdbMetadataStore
{
    internal static IReadOnlyDictionary<string, TmdbMediaMetadata> ReadPortableAssociationRows(string[] paths)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        if (!new TmdbMetadataStore().IsCatalogReady(connection))
            throw new IOException("Le catalogue est en cours de préparation.");
        return LoadCatalog(connection, paths);
    }

    // Insert-only even if a local writer filled a target after the preview.
    // Reuse the existing catalogue upsert/summary writer and stable Media IDs.
    internal sealed record PortableWriteResult(HashSet<string> Inserted, HashSet<string> Available);

    internal static PortableWriteResult InsertPortableAssociations(IEnumerable<TmdbMediaMetadata> candidates,
        CancellationToken token)
    {
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = candidates.DistinctBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase).ToArray();
        if (items.Length == 0) return new(applied, available);
        if (!WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            if (!new TmdbMetadataStore().IsCatalogReady(connection))
                throw new IOException("Le catalogue est en cours de préparation.");
            using var transaction = connection.BeginTransaction();
            var pending = new List<TmdbMediaMetadata>();
            foreach (var entry in items)
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(entry.FilePath) || File.GetLastWriteTimeUtc(entry.FilePath) != entry.FileLastWriteTimeUtc)
                    continue;
                var current = LoadOneCatalog(connection, transaction, entry.FilePath);
                if (current is not null)
                {
                    if (current.TmdbId == entry.TmdbId && current.SeriesTmdbId == entry.SeriesTmdbId &&
                        current.SeasonNumber == entry.SeasonNumber && current.EpisodeNumber == entry.EpisodeNumber &&
                        current.MediaType == entry.MediaType)
                        available.Add(entry.FilePath); // Reuse; do not replace the sheet.
                    continue;
                }
                // A legacy/corrupt payload may not deserialize, but its row
                // still belongs to this PC and cannot be overwritten.
                using var exists = connection.CreateCommand();
                exists.Transaction = transaction;
                exists.CommandText = "SELECT 1 FROM media_metadata WHERE file_path=$path;";
                exists.Parameters.AddWithValue("$path", entry.FilePath);
                if (exists.ExecuteScalar() is not null) continue;
                pending.Add(entry);
            }
            if (pending.Count > 0)
            {
                UpsertCatalog(connection, transaction, pending);
                FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            applied.UnionWith(pending.Select(entry => entry.FilePath));
            available.UnionWith(applied);
            return true;
        }))
            throw new IOException("Le catalogue Fuze est occupé.");
        return new(applied, available);
    }

    internal static int RollBackPortableAssociations(IEnumerable<TmdbMediaMetadata> inserted)
    {
        var removed = 0;
        if (!WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM media_metadata WHERE file_path=$path AND payload=$payload;";
            var path = delete.Parameters.AddWithValue("$path", "");
            var payload = delete.Parameters.AddWithValue("$payload", "");
            foreach (var entry in inserted.DistinctBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                path.Value = entry.FilePath;
                payload.Value = JsonSerializer.Serialize(entry);
                removed += delete.ExecuteNonQuery();
            }
            if (removed > 0) FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        }))
            throw new IOException("Le catalogue a changé. La sauvegarde de sécurité est conservée.");
        return removed;
    }
}
