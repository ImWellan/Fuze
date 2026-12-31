using System.IO;
using System.Windows;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private Task<bool> ConfirmHealthFilesDeletedAsync(FuzeHealthIssue[] issues) => ConfirmHealthCatalogueRemovalAsync(issues, false);
    private Task<bool> ConfirmHealthEntriesRemovedAsync(FuzeHealthIssue[] issues) => ConfirmHealthCatalogueRemovalAsync(issues, true);

    private async Task<bool> ConfirmHealthMetadataRemovedAsync(FuzeHealthIssue[] issues)
    {
        if (issues.Length == 0 || !issues.All(FuzeHealthCenterService.CanRemoveMetadata)) return false;
        var libraries = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
        var removal = await RunScheduled(() => _mediaRepository.PrepareHealthMetadataRemoval(issues, libraries),
            BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        var previews = await RunScheduled(() =>
        {
            var local = _mediaRepository.LoadSummariesForFiles(removal.Scope.Targets.Select(target => target.Path));
            return issues.DistinctBy(issue => issue.Path, StringComparer.OrdinalIgnoreCase).Select(issue =>
            {
                var metadata = local.GetValueOrDefault(issue.Path);
                var target = removal.Scope.Targets.First(target => target.Path.Equals(issue.Path, StringComparison.OrdinalIgnoreCase));
                var fields = new List<MediaDeletionField>
                {
                    new("Type d’objet", metadata?.EpisodeNumber is not null ? "Épisode" : metadata?.SeasonNumber is not null ? "Saison" :
                        metadata?.MediaType == "tv" ? "Série" : metadata?.MediaType == "movie" ? "Film" : "Référence persistante du catalogue"),
                    new("Médiathèque", issue.LibraryNames is { Count: > 0 } ? string.Join(", ", issue.LibraryNames) : "Aucune médiathèque actuelle"),
                    new("Association", issue.Association.Length > 0 ? issue.Association : issue.DisplayEntity),
                    new("Chemin connu", issue.Path),
                    new("Données retirées", "Entrée et métadonnées de ce chemin uniquement, relations devenues invalides, ancien index et progression associée. L’historique de visionnement et les données partagées sont conservés. Les relations vers un média valide ailleurs sont préservées."),
                    new("Détails techniques", "Media ID de l’objet actuel : " + (target.MediaId.Length > 0 ? target.MediaId : "aucune identité actuelle") +
                        "\nID du diagnostic : " + issue.EntityId + (metadata?.TmdbId is > 0 ? "\nTMDB : " + metadata.TmdbId : "") +
                        "\n" + issue.TechnicalDetails)
                };
                if (metadata?.SeasonNumber is { } season) fields.Insert(3, new("Saison", season.ToString()));
                if (metadata?.EpisodeNumber is { } episode) fields.Insert(4, new("Épisode", episode.ToString()));
                return new MediaDeletionPreview(issue.DisplayEntity, fields);
            }).ToArray();
        }, BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        var preview = new ConfirmMediaDeletionDialog(previews, metadataRemoval: true);
        if (SecondaryWindowService.ShowDialog(preview, _healthCenterDialog ?? (Window)this) != true || !preview.Confirmed) return false;
        if (!await RequirePreOperationBackupAsync("Nettoyage ciblé de métadonnées — confirmation utilisateur")) return false;
        libraries = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
        var id = await RunScheduled(() => _mediaRepository.RemoveHealthMetadata(issues, libraries,
                removal, _lastPreOperationBackupId), BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        _healthCenterService.RecordResolvedIssues(issues);
        ShowLatestOperation(id);
        return true;
    }

    private async Task<bool> ConfirmHealthCatalogueRemovalAsync(FuzeHealthIssue[] issues, bool removeOldEntries)
    {
        if (issues.Length == 0 || !issues.All(issue => removeOldEntries
                ? FuzeHealthCenterService.IsObsoleteFileEntryIssue(issue) : FuzeHealthCenterService.IsMissingFileIssue(issue))) return false;
        var targets = issues.Select(i => new CatalogueFileTarget(i.EntityId, i.Path))
            .DistinctBy(t => t.MediaId, StringComparer.OrdinalIgnoreCase).ToArray();
        var previewItems = await RunScheduled(() =>
        {
            var paths = targets.Select(target => target.Path).ToArray();
            var metadata = _mediaRepository.LoadSummariesForFiles(paths);
            var contexts = _mediaRepository.LoadPlaybackContexts(paths, EpisodeDisplayFormat);
            return issues.DistinctBy(issue => issue.EntityId, StringComparer.OrdinalIgnoreCase).Select(issue =>
            {
                metadata.TryGetValue(issue.Path, out var local);
                contexts.TryGetValue(issue.Path, out var context);
                var title = !string.IsNullOrWhiteSpace(context?.DisplayTitle) ? context.DisplayTitle : issue.DisplayEntity;
                var fields = new List<MediaDeletionField>();
                void Add(string label, string? value)
                {
                    if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(label, value));
                }
                Add("Médiathèque", string.Join(", ", issue.LibraryNames ?? []));
                Add("Association", !string.IsNullOrWhiteSpace(issue.Association) ? issue.Association :
                    local is not null ? (context?.IsEpisode == true ? "Épisode — " : local.MediaType == "movie" ? "Film — " : "Média — ") + title : null);
                if (context?.IsEpisode == true)
                {
                    Add("Série", context.SeriesTitle);
                    Add("Saison", context.SeasonNumber?.ToString());
                    Add("Épisode", context.EpisodeNumber?.ToString());
                }
                Add("Ancien chemin", issue.Path);
                var technical = $"Media ID Fuze : {issue.EntityId}";
                if (local?.TmdbId is > 0) technical += $"\nTMDB : {local.TmdbId}";
                if (context?.SeriesId is > 0) technical += $"\nTMDB série : {context.SeriesId}";
                if (!string.IsNullOrWhiteSpace(issue.TechnicalDetails)) technical += "\n" + issue.TechnicalDetails;
                Add("Détails techniques", technical);
                return new MediaDeletionPreview(title, fields.ToArray());
            }).ToArray();
        }, BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        var preview = new ConfirmMediaDeletionDialog(previewItems, removeOldEntries);
        if (SecondaryWindowService.ShowDialog(preview, _healthCenterDialog ?? (Window)this) != true || !preview.Confirmed) return false;
        await ValidateHealthFileTargetsAsync(targets);
        if (!await RequirePreOperationBackupAsync(removeOldEntries ? "Anciennes entrées retirées — confirmation utilisateur" :
                "Fichiers réellement supprimés — confirmation utilisateur")) return false;
        await ValidateHealthFileTargetsAsync(targets);
        var id = await RunScheduled(() => _mediaRepository.ChangeCatalogueFiles(targets, true, _lastPreOperationBackupId, discardObsoleteEntry: removeOldEntries),
            BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        _healthCenterService.RemoveResolvedFileIssues(targets.Select(t => t.MediaId));
        ShowLatestOperation(id);
        return true;
    }

    private async Task<bool> ConfirmHealthFileRelocationAsync(FuzeHealthIssue issue, string path)
    {
        if (!FuzeHealthCenterService.IsRelocationIssue(issue) || issue.RelocationCandidates?.Any(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) != true) return false;
        var target = new CatalogueFileTarget(issue.EntityId, issue.Path, path,
            issue.RelocationCandidates.First(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Fingerprint);
        var preview = new ConfirmCloseDialog("Confirmer la relocalisation", "Il s’agit bien du même média ?",
            $"{issue.DisplayEntity}\n{issue.Association}\nMédiathèque(s) : {string.Join(", ", issue.LibraryNames ?? [])}\n\nAncien chemin : {issue.Path}\nNouveau chemin : {path}\n\nConservés : Media ID {issue.EntityId}, TMDB, progression, historique, playlists, états personnels et images. Aucun fichier physique ne sera déplacé ou renommé.\n\nEn présence de données concurrentes, la modification est bloquée et doit être examinée dans l’Assistant de doublons.",
            "Confirmer", expandForLongDescription: true);
        if (SecondaryWindowService.ShowDialog(preview, _healthCenterDialog ?? (Window)this) != true || !preview.Confirmed) return false;
        await ValidateHealthFileTargetsAsync([target]);
        if (!await RequirePreOperationBackupAsync("Relocalisation confirmée d’un fichier")) return false;
        await ValidateHealthFileTargetsAsync([target]);
        var id = await RunScheduled(() => _mediaRepository.ChangeCatalogueFiles([target], false, _lastPreOperationBackupId),
            BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        _healthCenterService.RemoveResolvedFileIssues([issue.EntityId]); ShowLatestOperation(id); return true;
    }

    private async Task ValidateHealthFileTargetsAsync(CatalogueFileTarget[] targets)
    {
        var libraries = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
        await RunScheduled(() =>
        {
            var snapshot = HealthLibraryScope.Build(_mediaRepository.CaptureHealthSnapshot(false, CancellationToken.None), libraries, CancellationToken.None).Data;
            foreach (var t in targets)
            {
                if (!snapshot.Entities.Any(e => e.MediaId == t.MediaId && e.Path.Equals(t.Path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Le média n’appartient plus à une médiathèque actuelle. Relancez l’analyse.");
                var libraryKeys = snapshot.LibraryFiles.Where(f => f.Path.Equals(t.Path, StringComparison.OrdinalIgnoreCase)).Select(f => f.LibraryKey).ToHashSet();
                var allowed = libraries.Where(l => libraryKeys.Contains(LibraryIndexStore.GetLibraryKey(l))).ToArray();
                if (t.NewPath.Length > 0 && !allowed.Any(l => FuzeHealthCenterService.WithinLibrary(t.NewPath, l)))
                    throw new InvalidOperationException("Le candidat n’est pas dans la même médiathèque actuelle.");
                if (!allowed.Any(l => l.Folders.Any(Directory.Exists) || l.Files.Any(p => p.Equals(t.Path, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.GetPathRoot(p)))))
                    throw new IOException("La source ou le disque est indisponible. Aucun retrait ne sera effectué.");
            }
        });
    }

    private void ApplyCatalogueFileChange(MediaRepositoryChange change)
    {
        var selectedPlaylistId = _selectedCustomPlaylist?.Id;
        if (change.Kind == "catalogue_files_relocated" && change.PathMoves is { Count: > 0 } moves)
        {
            var mappings = moves.Select(m => new PhysicalRenameOperation(m.OldPath, m.NewPath, false)).ToArray();
            // These are pure context remappers: never the physical rename routine.
            RemapSessionPaths(mappings); RemapInMemoryLibraryCaches(mappings);
            foreach (var library in _mediaLibraries) RemapMediaLibraryPaths(library, mappings);
            RefreshMobileLibraryConfiguration();
        }
        if (change.Kind == "catalogue_files_removed")
        {
            var removed = (change.Paths ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _libraryAllFiles = _libraryAllFiles.Where(p => !removed.Contains(p)).ToArray();
            foreach (var path in removed) { _libraryFullMetadataByFile.Remove(path); _libraryStableDetailMetadataByPath.Remove(path); }
            _recentMedia.RemoveAll(removed.Contains);
            foreach (var library in _mediaLibraries)
            {
                // Keep configured roots/files unchanged: changing them changes
                // the library identity and would invalidate targeted Undo.
                library.SynchronizedFiles.RemoveAll(removed.Contains);
                library.RecentlyAdded?.RemoveAll(p => removed.Contains(p.Path));
            }
        }
        _mediaRepository.ReloadFileSessionState(change.Kind == "catalogue_files_removed"
            ? (change.Paths ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase) : null, change.PathMoves);
        _selectedCustomPlaylist = _customPlaylists.FirstOrDefault(p => p.Id == selectedPlaylistId);
        _libraryWatchedMedia.Clear();
        foreach (var p in _libraryMediaProgress.Where(p => p.Value.IsWatched)) _libraryWatchedMedia.Add(p.Key);
        foreach (var library in _mediaLibraries)
        {
            _libraryFileCache.Remove(library); _libraryRecentBaselineCache.Remove(library);
            InvalidateLibraryPresentationCache(library);
        }
        _smartPlaylistService.InvalidateCatalog();
        if (_selectedMediaLibrary is { } selected && _mediaRepository.TryLoadLibraryFast(selected, out var paths))
            _libraryAllFiles = paths;
        if (_selectedMediaLibrary is not null) RenderFilteredLibraryItems(preserveScrollPosition: true);
        PersistSession();
    }
}
