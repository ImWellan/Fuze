using System.IO;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record RenameCatalogueValidation(IReadOnlyDictionary<string, string?> Identities,
    IReadOnlyList<RenameDisplacedMedia> Displaced);

public sealed partial class MediaRepository
{
    /// <summary>Read-only preflight. Missing target files may have their old
    /// catalogue identity preserved separately, never merged with the source.</summary>
    internal RenameCatalogueValidation ValidateRenameCatalogue(
        IReadOnlyList<TmdbMetadataPathMove> moves,
        IReadOnlyDictionary<string, string?>? expectedSources = null,
        CancellationToken token = default, string phase = "preflight",
        IReadOnlyList<RenameDisplacedMedia>? knownDisplacements = null, bool allowDisplacement = true,
        IReadOnlyList<RenameDisplacedMedia>? restoreDisplacements = null)
    {
        var sources = moves.Select(move => Path.GetFullPath(move.OldPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var displaced = new List<RenameDisplacedMedia>();
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var query = connection.CreateCommand(); query.Transaction = transaction;
        query.CommandText = """
            SELECT (SELECT media_id FROM media_entities WHERE file_path=$path),
                EXISTS(SELECT 1 FROM media_metadata WHERE file_path=$path),
                EXISTS(SELECT 1 FROM media_cast WHERE file_path=$path);
            """;
        var parameter = query.Parameters.Add("$path", SqliteType.Text);
        (string? Id, bool Metadata) Read(string path)
        {
            parameter.Value = path;
            using var reader = query.ExecuteReader(); reader.Read();
            return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1) != 0 || reader.GetInt64(2) != 0);
        }
        foreach (var move in moves)
        {
            token.ThrowIfCancellationRequested();
            var oldPath = Path.GetFullPath(move.OldPath); var newPath = Path.GetFullPath(move.NewPath);
            if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) || !targets.Add(newPath))
                throw new IOException("Le plan contient une destination de catalogue ambiguë.");
            var source = Read(oldPath); identities.Add(oldPath, source.Id);
            if (expectedSources is not null && expectedSources.TryGetValue(oldPath, out var expected) &&
                !string.Equals(source.Id, expected, StringComparison.Ordinal))
            {
                UiPerformanceTrace.Event("RENAME_CATALOGUE_SOURCE_CHANGED", $"old={oldPath} expected_id={expected} actual_id={source.Id}");
                throw new IOException("L’identité du fichier a changé depuis l’aperçu : " + oldPath);
            }
            if (sources.Contains(newPath)) continue; // Another source really vacates this name in the same batch.
            var target = Read(newPath);
            var known = knownDisplacements?.SingleOrDefault(item => string.Equals(item.OriginalPath, newPath, StringComparison.OrdinalIgnoreCase));
            if (target.Id is null && !target.Metadata)
            {
                if (known is not null) throw new IOException("L’ancienne fiche a changé depuis la préparation du renommage.");
                continue;
            }
            if (!allowDisplacement || phase != "commit" && (File.Exists(newPath) || Directory.Exists(newPath)))
                throw new IOException("Une destination réellement occupée ne peut pas être remplacée : " + newPath);
            if (knownDisplacements is not null && (known is null || target.Id != known.MediaId || target.Metadata != known.HadMetadata))
                throw new IOException("La fiche réservant le nom a changé ; rouvrez l’aperçu : " + newPath);
            var item = known ?? RenameCatalogueArchive.Plan(newPath, target.Id, target.Metadata);
            if (!RenameCatalogueArchive.Valid(item) || File.Exists(item.ArchivePath) || Directory.Exists(item.ArchivePath))
                throw new IOException("L’adresse interne de conservation de la fiche n’est pas disponible.");
            displaced.Add(item);
            UiPerformanceTrace.Event("RENAME_STALE_ENTRY_PLANNED",
                $"old={oldPath} new={newPath} source_id={source.Id} preserved_id={target.Id} archive={item.ArchiveId} phase={phase} read_only=true");
        }
        if (expectedSources is not null && expectedSources.Keys.Any(path => !identities.ContainsKey(path)))
            throw new IOException("Le périmètre du catalogue a changé depuis l’aperçu.");
        if (knownDisplacements is not null && knownDisplacements.Count != displaced.Count)
            throw new IOException("Le périmètre des anciennes fiches a changé depuis la préparation.");
        foreach (var item in restoreDisplacements ?? [])
        {
            if (!RenameCatalogueArchive.Matches(connection, transaction, item, archived: true))
                throw new IOException("La fiche conservée a été réassociée depuis ce renommage ; annulation à vérifier.");
            if (sources.Contains(item.OriginalPath)) continue;
            var destination = Read(item.OriginalPath);
            if (destination.Id is not null || destination.Metadata || File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                throw new IOException("L’ancienne fiche ne peut pas être rétablie sur un chemin occupé.");
        }
        UiPerformanceTrace.Event("RENAME_CATALOGUE_PREFLIGHT_COMPLETE", $"paths={moves.Count} phase={phase} read_only=true");
        return new(identities, displaced);
    }

    internal bool RenameSourceIdentitiesMatch(IReadOnlyDictionary<string, string?> expected)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var query = connection.CreateCommand(); query.Transaction = transaction;
        query.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$path";
        var parameter = query.Parameters.Add("$path", SqliteType.Text);
        foreach (var (path, id) in expected)
        {
            parameter.Value = path;
            if (!string.Equals(query.ExecuteScalar() as string, id, StringComparison.Ordinal)) return false;
        }
        return true;
    }
}
