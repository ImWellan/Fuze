using System.IO;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed record RenameCataloguePlan(
        Dictionary<MediaLibraryData, string[]> Index,
        Dictionary<MediaLibraryData, LibraryRecentBaselineEntry[]> Baselines,
        TmdbMetadataPathMove[] AtomicMoves, int MetadataCount,
        IReadOnlyDictionary<string, string?> Identities, IReadOnlyList<RenameDisplacedMedia> Displaced,
        IReadOnlyList<RenameDisplacedMedia> Restored, string? RestoreOperationId);

    // One preparation shared by normal rename and journal undo. It must run
    // before the first physical move, not after files already changed names.
    private async Task<RenameCataloguePlan> PrepareRenameCatalogueAsync(
        IReadOnlyList<PhysicalRenameOperation> operations,
        IReadOnlyList<MediaRenameRow>? approvedRows = null, string? restoreOperationId = null)
    {
        var owners = _mediaLibraries.ToArray();
        var cachedBaselines = _libraryRecentBaselineCache.ToDictionary(pair => pair.Key, pair => pair.Value);
        var snapshot = await _backgroundTaskScheduler.Schedule("rename.catalog.snapshot",
            BackgroundWorkPriority.Interaction, BackgroundResource.Sql, _ =>
            (
                Metadata: _mediaRepository.Load(),
                Index: owners.ToDictionary(owner => owner, owner => _mediaRepository.TryLoadLibraryFast(owner, out var files) ? files : []),
                Baselines: owners.ToDictionary(owner => owner, owner => cachedBaselines.TryGetValue(owner, out var cached) ? cached :
                    _mediaRepository.TryLoadRecentBaseline(owner, out var persisted) ? persisted : [])
            ));
        var metadataMoves = snapshot.Metadata.Values.Where(item => !string.IsNullOrWhiteSpace(item.FilePath))
            .Select(item => (Metadata: item, NewPath: MapRenamedPath(item.FilePath, operations)))
            .Where(pair => !string.Equals(pair.Metadata.FilePath, pair.NewPath, StringComparison.OrdinalIgnoreCase))
            .Select(pair =>
            {
                var scope = pair.Metadata.AssociationScope;
                var owner = FindOwningMediaLibrary(pair.Metadata.FilePath, pair.Metadata);
                if (owner is not null && IsSeriesLibrary(owner.Type)) scope = GetSeriesFolderIdentityKey(pair.NewPath, owner) ?? scope;
                return new TmdbMetadataPathMove(pair.Metadata.FilePath, pair.NewPath, scope);
            }).ToArray();
        var expected = approvedRows?.Where(row => row.Included && row.CanApply && !row.Source.IsDirectory && !row.Source.IsAssociated)
            .ToDictionary(row => row.CurrentPath, row => (string?)row.Source.MediaId, StringComparer.OrdinalIgnoreCase);
        var paths = snapshot.Baselines.Values.SelectMany(entries => entries.Select(entry => entry.FilePath))
            .Concat(snapshot.Index.Values.SelectMany(paths => paths)).Concat(snapshot.Metadata.Keys)
            .Concat(expected?.Keys.AsEnumerable() ?? [])
            .Concat(operations.Where(move => !move.IsDirectory && EnhancedVideoExtensions.Contains(Path.GetExtension(move.OldPath))).Select(move => move.OldPath))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var scopes = metadataMoves.ToDictionary(move => move.OldPath, StringComparer.OrdinalIgnoreCase);
        var atomicMoves = paths.Select(path => (OldPath: path, NewPath: MapRenamedPath(path, operations)))
            .Where(move => !string.Equals(move.OldPath, move.NewPath, StringComparison.OrdinalIgnoreCase))
            .Select(move => scopes.TryGetValue(move.OldPath, out var metadata) ? metadata : new TmdbMetadataPathMove(move.OldPath, move.NewPath, null)).ToArray();
        var restored = restoreOperationId is null ? [] : await _backgroundTaskScheduler.Schedule("rename.catalog.archives",
            BackgroundWorkPriority.Interaction, BackgroundResource.Sql, _ => RenameCatalogueArchive.Load(restoreOperationId));
        var validation = await _backgroundTaskScheduler.Schedule("rename.catalog.preflight",
            BackgroundWorkPriority.Interaction, BackgroundResource.Sql,
            token => _mediaRepository.ValidateRenameCatalogue(atomicMoves, expected, token,
                allowDisplacement: restoreOperationId is null, restoreDisplacements: restored));
        return new(snapshot.Index, snapshot.Baselines, atomicMoves, metadataMoves.Length, validation.Identities, validation.Displaced, restored, restoreOperationId);
    }
}
