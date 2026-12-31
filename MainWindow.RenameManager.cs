using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using FusePlayer.Dialogs;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _mediaRenameBusy;
    private volatile bool _mediaRenameRecoveryPending;
    private int _renameCatalogGeneration;

    private async void OpenRenameManagerForLibrary(MediaLibraryData library)
    {
        try
        {
            if (!_mediaRepository.TryLoadLibraryFast(library, out var paths) ||
                paths.Length == 0)
            {
                ShowToast("Analysez d’abord les fichiers de cette médiathèque.");
                return;
            }
            await OpenRenameManagerAsync(library, paths);
        }
        catch (Exception error)
        {
            ShowToast("Outil de renommage indisponible : " + error.Message);
        }
    }

    private void OpenRenameManagerForFile(string path,
        MediaLibraryData? library)
    {
        if (library is null) return;
        RenameLibraryMediaEntries([new(path, library, null, LibrarySelectionKind.Episode)]);
    }

    private void OpenRenameManagerForSeason(int seriesId, int seasonNumber, MediaLibraryData? library)
    {
        if (library is null) return;
        var anchor = ReferenceEquals(library, _selectedMediaLibrary) ? _libraryDetailMediaPath ?? "" : "";
        RenameLibraryMediaEntries([new(anchor, library, null, LibrarySelectionKind.Season, seriesId, seasonNumber)]);
    }

    private Dictionary<string, LocalSeriesEntry> RenameSeriesPresentation(LibrarySelectionEntry entry, MediaRenameScope scope)
    {
        if (scope == MediaRenameScope.File) return new(StringComparer.OrdinalIgnoreCase);
        var metadata = entry.Metadata ?? GetLibraryCardMetadata(entry.Path, entry.Library);
        var seriesId = entry.SeriesTmdbId > 0 ? entry.SeriesTmdbId : GetSeriesTmdbId(metadata);
        if (seriesId <= 0 && !IsSeriesLibrary(entry.Library.Type)) return new(StringComparer.OrdinalIgnoreCase);
        var shownNames = ReferenceEquals(entry.Library, _selectedMediaLibrary)
            ? _libraryDetailEpisodesBySeason.Values.SelectMany(rows => rows)
                .Where(row => row.SeriesTmdbId == seriesId && row.LocalFilePath is not null)
                .DistinctBy(row => row.LocalFilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(row => row.LocalFilePath!, row => row, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, TmdbSeriesEpisodeMetadata>(StringComparer.OrdinalIgnoreCase);
        return GetLocalSeriesEntries(seriesId, string.IsNullOrWhiteSpace(entry.Path) ? null : entry.Path, entry.Library)
            .Where(item => scope != MediaRenameScope.Episode || string.Equals(item.Path, entry.Path, StringComparison.OrdinalIgnoreCase))
            .Select(item =>
            {
                if (!shownNames.TryGetValue(item.Path, out var row) ||
                    EpisodeTitleResolver.NormalizeName(row.Name, row.EpisodeNumber) is not { } title) return item;
                var display = item.DisplayMetadata.CreateSynchronizationSnapshot();
                display.SecondaryText = title;
                return item with { PresentationMetadata = display };
            })
            .ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
    }

    private static int RenameEpisodeSeason(LocalSeriesEntry item) =>
        item.Adapted ? item.SeasonNumber : item.Metadata.SeasonNumber ?? item.SeasonNumber;

    private async void OpenRenameManagerForFolder(string folder, MediaLibraryData? library)
    {
        if (library is null || _mediaRenameBusy || _mediaRenameRecoveryPending) return;
        var generation = ++_renameCatalogGeneration;
        try
        {
            var roots = library.Folders.ToArray();
            var candidates = await _backgroundTaskScheduler.Schedule("rename.folder.catalog",
                BackgroundWorkPriority.Interaction, BackgroundResource.Sql, _ =>
                {
                    if (!Directory.Exists(folder)) throw new IOException("Dossier local introuvable.");
                    var paths = _mediaRepository.TryLoadLibraryFast(library, out var files)
                        ? files.Where(path => MediaRenameService.IsBelow(path, folder)).ToArray() : [];
                    var result = BuildMediaRenameCandidates(paths, roots).Where(item => !item.IsDirectory).ToList();
                    var source = result.FirstOrDefault() ?? new MediaRenameCandidate(folder, "", "", "directory",
                        "", "", "", "", null, null, null, null, "", "", "", "", "");
                    var root = roots.Where(path => MediaRenameService.IsBelow(folder, Path.GetFullPath(path)) ||
                            string.Equals(Path.GetFullPath(path), folder, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(path => path.Length).FirstOrDefault() ?? folder;
                    result.Add(source with
                    {
                        Path = folder,
                        LibraryRoot = root,
                        Title = Path.GetFileName(folder),
                        IsDirectory = true,
                        MediaType = "directory"
                    });
                    return result;
                });
            if (_isClosing || generation != _renameCatalogGeneration) return;
            var dialog = new RenameManagerDialog(candidates, MediaRenamePreset.Custom, foldersOnly: true);
            dialog.Loaded += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
            if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this)) == true)
                await ApplyMediaRenamePlanAsync(library, dialog.ApprovedRows);
        }
        catch (Exception error) { ShowToast("Outil de renommage indisponible : " + error.Message); }
    }

    private async Task OpenRenameManagerAsync(MediaLibraryData library,
        IReadOnlyList<string> paths)
    {
        if (_mediaRenameBusy || _mediaRenameRecoveryPending)
        {
            ShowToast(_mediaRenameRecoveryPending
                ? "Une opération interrompue doit être récupérée avant un autre renommage."
                : "Un renommage est déjà en cours.");
            return;
        }
        // Build from a snapshot of local, persisted data off the UI thread.
        // Preview never touches the physical files or creates folders.
        var generation = ++_renameCatalogGeneration;
        var folders = library.Folders.ToArray();
        var candidates = await BackgroundTaskScheduler.Shared.ScheduleAsync(
            "rename.catalog", BackgroundWorkPriority.Interaction,
            BackgroundResource.Sql,
            _ => Task.FromResult(BuildMediaRenameCandidates(paths,
                folders)));
        if (_isClosing || generation != _renameCatalogGeneration) return;
        if (candidates.Count == 0)
        {
            ShowToast("Aucun fichier indexé à renommer.");
            return;
        }
        UiPerformanceTrace.Event("RENAME_PLAN_CREATED",
            $"library={library.Name} count={candidates.Count}");
        var preset = string.Equals(library.Type, "anime",
            StringComparison.OrdinalIgnoreCase)
            ? MediaRenamePreset.AnimeSeasons
            : IsSeriesLibrary(library.Type)
                ? MediaRenamePreset.Series : MediaRenamePreset.Movie;
        var dialog = new RenameManagerDialog(candidates, preset);
        dialog.Loaded += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
        dialog.Activated += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
        if (ShowModalDialog(() => FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this)) != true) return;
        await ApplyMediaRenamePlanAsync(library, dialog.ApprovedRows);
    }

    private List<MediaRenameCandidate> BuildMediaRenameCandidates(
        IReadOnlyList<string> paths, IReadOnlyList<string> libraryFolders,
        IReadOnlyDictionary<string, TmdbMediaMetadata>? snapshots = null,
        IReadOnlyDictionary<string, string>? identities = null,
        IReadOnlyDictionary<string, LocalSeriesEntry>? seriesPresentation = null)
    {
        var metadataByFile = snapshots ?? _mediaRepository.LoadForFiles(paths);
        var mediaIds = identities ?? _mediaRepository.FindMediaIds(paths);
        var result = new List<MediaRenameCandidate>(paths.Count);
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var missing = !File.Exists(path);
            var mediaId = mediaIds.GetValueOrDefault(path) ?? "";
            metadataByFile.TryGetValue(path, out var metadata);
            var work = string.Equals(metadata?.MediaType, "movie", StringComparison.OrdinalIgnoreCase)
                ? _mediaRepository.GetMovieWork(path) : null;
            var version = work?.Versions.FirstOrDefault(item =>
                item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (work?.Canonical is { } canonical)
            {
                if (metadataByFile.TryGetValue(canonical.Path, out var common))
                    metadata = common;
                else
                {
                    var shared = _mediaRepository.LoadForFiles([canonical.Path]);
                    if (shared.TryGetValue(canonical.Path, out common))
                        metadata = common;
                }
            }
            var stem = Path.GetFileNameWithoutExtension(path);
            var episodeMatch = Regex.Match(stem,
                @"(?i)S(?<season>\d{1,3})E(?<episode>\d{1,4})(?:-?E(?<end>\d{1,4}))?");
            var projected = seriesPresentation?.GetValueOrDefault(path);
            var isEpisode = !string.Equals(metadata?.MediaType, "movie", StringComparison.OrdinalIgnoreCase) &&
                (projected is not null || string.Equals(metadata?.MediaType, "episode", StringComparison.OrdinalIgnoreCase) || episodeMatch.Success);
            var season = metadata?.SeasonNumber;
            var episode = metadata?.EpisodeNumber;
            int? episodeEnd = null;
            if (episodeMatch.Success)
            {
                season ??= int.Parse(episodeMatch.Groups["season"].Value);
                episode ??= int.Parse(episodeMatch.Groups["episode"].Value);
                if (episodeMatch.Groups["end"].Success)
                    episodeEnd = int.Parse(episodeMatch.Groups["end"].Value);
            }
            if (isEpisode && projected is { Adapted: true })
            {
                season = projected.SeasonNumber;
                episode = projected.EpisodeNumber;
                if (season != metadata?.SeasonNumber || episode != metadata?.EpisodeNumber) episodeEnd = null;
            }
            else if (isEpisode && LocalEpisodeStructure.TryNumbers(path, out var fileSeason, out var fileEpisode))
            {
                season = fileSeason;
                episode = fileEpisode;
            }
            else if (isEpisode && LocalEpisodeStructure.TrySeason(path, out var folderSeason))
            {
                season = folderSeason;
            }
            var baseTitle = metadata?.DisplayTitle?.Trim() ?? "";
            var series = isEpisode
                ? baseTitle.Split(" — ", 2)[0].Trim() : "";
            var title = isEpisode ? series : baseTitle;
            if (string.IsNullOrWhiteSpace(title) && !isEpisode)
                title = CleanRenameSceneTitle(stem);
            var episodeTitle = isEpisode
                ? (projected is { PresentationMetadata: not null }
                    ? EpisodeTitleResolver.ResolveName(projected.DisplayMetadata,
                        projected.Adapted ? projected.EpisodeNumber : projected.Metadata.EpisodeNumber ?? projected.EpisodeNumber)
                    : EpisodeTitleResolver.ResolveName(metadata ?? projected?.Metadata, metadata?.EpisodeNumber ?? episode ?? -1)) ?? ""
                : "";
            var year = metadata?.ReleaseYear?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(year))
            {
                var yearMatch = Regex.Match(stem,
                    @"(?<!\d)(19\d{2}|20\d{2})(?!\d)");
                if (yearMatch.Success) year = yearMatch.Value;
            }
            var absoluteMatch = Regex.Match(stem,
                @"^(?:\[[^]]+\]\s*)?(?<number>\d{1,4})(?:\D|$)");
            var absolute = absoluteMatch.Success &&
                int.TryParse(absoluteMatch.Groups["number"].Value, out var parsed)
                    ? parsed : (int?)null;
            var root = libraryFolders
                .Select(folder =>
                {
                    try { return Path.GetFullPath(folder); }
                    catch (Exception error) when (error is ArgumentException or
                        IOException or NotSupportedException)
                    { return null; }
                })
                .Where(folder => folder is not null && path.StartsWith(
                    folder.TrimEnd(Path.DirectorySeparatorChar) +
                    Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(folder => folder!.Length)
                .FirstOrDefault() ?? Path.GetDirectoryName(path) ?? "";
            string resolution = "";
            string trackLanguage = "";
            if (version is not null)
            {
                try
                {
                    var technical = System.Text.Json.JsonSerializer
                        .Deserialize<MovieVersionTechnicalData>(
                            version.TechnicalJson);
                    resolution = technical?.Height >= 2160 ? "4K" :
                        technical?.Height >= 1080 ? "1080p" :
                        technical?.Height >= 720 ? "720p" : "";
                    trackLanguage = technical?.AudioLanguages?.FirstOrDefault()
                        ?? "";
                }
                catch (System.Text.Json.JsonException) { }
            }
            if (string.IsNullOrWhiteSpace(resolution))
                resolution = Regex.Match(stem,
                    @"(?i)\b(2160p|1080p|720p|4K)\b").Value;
            if (string.IsNullOrWhiteSpace(trackLanguage))
                trackLanguage = Regex.Match(stem,
                    @"(?i)\b(VFQ|VFF|VO|VOSTFR)\b").Value;
            var edition = version?.Edition ?? "";
            if (string.IsNullOrWhiteSpace(edition))
            {
                var editionMatch = Regex.Match(stem,
                    @"(?i)\b(Final[ ._-]?Cut|Director'?s[ ._-]?Cut|Extended[ ._-]?(?:Edition|Cut)?|Theatrical[ ._-]?Cut)\b");
                if (editionMatch.Success)
                    edition = Regex.Replace(editionMatch.Value,
                        @"[._-]+", " ").Trim();
            }
            result.Add(new MediaRenameCandidate(path, mediaId, root,
                isEpisode ? "episode" : metadata?.MediaType ?? "movie",
                title, metadata?.OriginalTitle?.Trim() ?? "", year, series,
                season, episode, episodeEnd,
                absolute, episodeTitle, resolution,
                edition, version?.Label ?? "", trackLanguage, MissingSource: missing));
        }
        // Folder mode is an explicit alternative; do not manufacture seasons
        // or infer episode identities from list positions.
        result.AddRange(result.GroupBy(item => Path.GetDirectoryName(item.Path)!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First() with
            {
                Path = group.Key,
                Title = Path.GetFileName(group.Key),
                MediaType = "directory",
                IsDirectory = true,
                MissingSource = !Directory.Exists(group.Key),
                Episode = null,
                EpisodeEnd = null,
                EpisodeTitle = ""
            }).ToArray());
        return result;
    }

    private static string CleanRenameSceneTitle(string stem)
    {
        var text = Regex.Replace(stem, @"\[[^]]+\]", " ");
        text = Regex.Replace(text, @"[._]+", " ");
        text = Regex.Split(text,
            @"(?i)\b(?:19\d{2}|20\d{2}|2160p|1080p|720p|UHD|BluRay|WEB-DL|REMUX|HEVC|x264|x265)\b")[0];
        return Regex.Replace(text, @"\s+", " ").Trim(' ', '-', '.');
    }

    private IReadOnlyList<PhysicalRenameOperation> _activeRenamePaths = [];

    private async Task ApplyMediaRenamePlanAsync(MediaLibraryData library,
        IReadOnlyList<MediaRenameRow> rows)
    {
        if (_isClosing || _mediaRenameBusy || _mediaRenameRecoveryPending || rows.Count == 0) return;
        var plan = rows.Select(MediaRenameService.CopyRow).ToArray();
        var matches = await _backgroundTaskScheduler.ScheduleAsync("rename.preflight",
            BackgroundWorkPriority.Interaction, BackgroundResource.Disk,
            token => Task.FromResult(MediaRenameService.ApprovedPreviewStillMatches(plan, token)));
        if (!matches || plan.Any(row => row.Included && !row.CanApply && row.Status != "Inchangé"))
        { ShowToast("Les fichiers ou les destinations ont changé. Rouvrez le gestionnaire pour vérifier le nouvel aperçu."); return; }
        var accepted = plan.Where(row => row.Included && row.CanApply).ToArray();
        if (accepted.Length == 0) return;
        var moves = RenameDependencyOrder.Order(accepted.Select(row => new PhysicalRenameOperation(
            Path.GetFullPath(row.CurrentPath), Path.GetFullPath(row.ProposedPath), row.Source.IsDirectory)).ToArray(),
            move => move.OldPath, move => move.NewPath);
        bool AffectsPlayback() => _currentMedia is not null && moves.Any(move =>
            IsPathAffectedByPhysicalRename(_currentMedia.Location, move));
        if (AffectsPlayback()) { ShowToast("Fermez le média en cours de lecture avant de le renommer."); return; }
        // The still-open editor obtains the user's confirmation before it
        // hands over its frozen plan. No acknowledgement is inferred here.
        if (_isClosing || _mediaRenameBusy || _mediaRenameRecoveryPending) return;
        _mediaRenameBusy = true;
        using var cancellation = new CancellationTokenSource();
        BackgroundTaskScheduler.OperationHandle? task = null;
        FuzeJournalEntry? journal = null;
        var physicalPhaseCompleted = false;
        var physicalPhaseStarted = false;
        var catalogueRollbackVerified = false;
        var completed = false;
        var safelyRolledBack = false;
        try
        {
            if (!await RequirePreOperationBackupAsync($"Renommage de {accepted.Length} élément(s)") || _isClosing) return;
            if (AffectsPlayback()) { ShowToast("Fermez le média en cours de lecture avant de le renommer."); return; }
            _activeRenamePaths = moves;
            // Verify IDs/stamps after backup, before the durable journal starts.
            var preflight = await _backgroundTaskScheduler.Schedule("rename.preflight.final",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ =>
                {
                    if (!MediaRenameService.ApprovedPreviewStillMatches(plan) ||
                        accepted.Any(row => !row.Source.IsDirectory && !row.Source.IsAssociated &&
                        !string.Equals(_mediaRepository.FindMediaId(row.CurrentPath), row.Source.MediaId, StringComparison.Ordinal)))
                        throw new IOException("Une source ou son identité a changé depuis l’aperçu.");
                    var stamps = accepted.ToDictionary(row => row.CurrentPath, StringComparer.OrdinalIgnoreCase);
                    return moves.Select(move => new FuzeJournalPathMove(move.OldPath, move.NewPath, move.IsDirectory,
                        move.IsDirectory ? -1 : new FileInfo(move.OldPath).Length,
                        move.IsDirectory ? Directory.GetCreationTimeUtc(move.OldPath).Ticks : File.GetCreationTimeUtc(move.OldPath).Ticks,
                        stamps[move.OldPath].Source.IsAssociated || move.IsDirectory ? null : stamps[move.OldPath].Source.MediaId,
                        stamps[move.OldPath].ExpectedWrittenTicks)).ToArray();
                });
            var snapshot = await PrepareRenameCatalogueAsync(moves, plan);
            if (snapshot.Displaced.Count > 0)
                preflight[0] = preflight[0] with { DisplacedMediaIds = snapshot.Displaced.Where(item => item.MediaId is not null).Select(item => item.MediaId!).ToArray() };
            journal = _operationJournal.Create("FileRename", $"Renommage de {moves.Length} élément(s)",
                "batch:" + Guid.NewGuid().ToString("N"), preflight.Select(move => move.OldPath).ToArray(),
                preflight.Select(move => move.NewPath).ToArray(), preflight, undoable: true, _lastPreOperationBackupId);
            _operationJournal.Start(journal.Id);
            task = _backgroundTaskScheduler.BeginOperation(journal.Id, "rename.batch", $"Renommage — {library.Name}",
                BackgroundWorkPriority.Interaction, cancel: cancellation.Cancel,
                element: BackgroundTaskElementResolver.Library(LibraryIndexStore.GetLibraryKey(library), library.Name));
            using var taskScope = task.EnterScope();
            await _backgroundTaskScheduler.Schedule("rename.catalog.revalidate", BackgroundWorkPriority.Interaction,
                BackgroundResource.Sql, token => _mediaRepository.ValidateRenameCatalogue(snapshot.AtomicMoves, snapshot.Identities, token,
                    knownDisplacements: snapshot.Displaced));
            UiPerformanceTrace.Event("RENAME_BATCH_START", $"operation={journal.Id} total={moves.Length}");
            task.Report("Déplacement des fichiers — annulation possible entre chaque élément", 0, moves.Length);
            physicalPhaseStarted = true;
            await _backgroundTaskScheduler.ScheduleAsync("rename.batch.files",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk,
                token => Task.Run(() =>
                {
                    MovePhysicalRenameFiles(moves, snapshot.Baselines, token,
                        (done, total) => task.Report("Déplacement des fichiers", done, total), plan);
                    return true;
                }, token), cancellationToken: cancellation.Token, awaitCancellationCompletion: true);
            physicalPhaseCompleted = true;
            _backgroundTaskScheduler.SetOperationCancelable(journal.Id, false);
            task.Report("Enregistrement des identités — étape finale", moves.Length, moves.Length);
            await ApplyPhysicalRenameOperationsAsync(moves, physicalMovesAlreadyDone: true, snapshot, plan,
                onRollbackVerified: () => catalogueRollbackVerified = true, renameOperationId: journal.Id);
            _operationJournal.Complete(journal.Id, undoable: true);
            task.Complete(); completed = true;
            UiPerformanceTrace.Event("RENAME_BATCH_COMPLETE", $"operation={journal.Id} count={moves.Length}");
            RefreshLibraryPlaylistsCards(); RefreshLibraryAfterPlaylistChange();
            QueueLibraryHomeSectionsRefresh(force: true); ScheduleGlobalSearchPresentation(forceRequery: true);
            if (_selectedMediaLibrary is not null) RenderFilteredLibraryItems(preserveScrollPosition: true);
            ShowLatestOperation(journal.Id);
        }
        catch (Exception error)
        {
            try
            {
                safelyRolledBack = (!physicalPhaseCompleted || catalogueRollbackVerified) &&
                    await _backgroundTaskScheduler.Schedule("rename.failure.verify", BackgroundWorkPriority.Interaction,
                        BackgroundResource.Disk, _ => MediaRenameService.OriginalPathsIntact(accepted));
            }
            catch (Exception verificationError)
            {
                safelyRolledBack = false; // Unverifiable is not equivalent to restored.
                UiPerformanceTrace.Event("RENAME_FAILURE_VERIFICATION_FAILED", $"operation={journal?.Id} error={verificationError}");
            }
            if (journal is not null)
            {
                if (safelyRolledBack) _operationJournal.Fail(journal.Id, error);
                else
                {
                    _mediaRenameRecoveryPending = true;
                    _operationJournal.RequireRecovery(journal.Id, error.ToString());
                }
            }
            if (error is OperationCanceledException && safelyRolledBack) task?.Cancelled(); else task?.Fail(error.Message);
            UiPerformanceTrace.Event("RENAME_FILE_FAILED", $"operation={journal?.Id} error={error}");
            UiPerformanceTrace.Event("RENAME_FAILURE_STATE", $"operation={journal?.Id} physical_started={physicalPhaseStarted} physical_completed={physicalPhaseCompleted} rollback_verified={catalogueRollbackVerified} originals_intact={safelyRolledBack} recovery_required={journal is not null && !safelyRolledBack}");
            var detail = LocalizationService.Get(error.Message);
            ShowToast(!physicalPhaseStarted
                ? LocalizationService.FormatKey("Library.Rename.NotApplied", detail)
                : safelyRolledBack
                    ? LocalizationService.GetKey("Library.Rename.RolledBack") +
                        (error is OperationCanceledException ? "" : " " + detail)
                    : LocalizationService.FormatKey("Library.Rename.Interrupted", detail));
        }
        finally
        {
            _activeRenamePaths = []; _mediaRenameBusy = false;
            if ((completed || safelyRolledBack || journal is null) && !_playbackStartupBusy)
            {
                var deferred = _deferredLibraryIndexRefreshes.ToArray(); _deferredLibraryIndexRefreshes.Clear();
                foreach (var owner in deferred)
                    if (_libraryFileCache.TryGetValue(owner, out var previous)) QueueLibraryIndexValidation(owner, previous);
            }
        }
    }

    private static void MovePhysicalRenameFiles(
        IReadOnlyList<PhysicalRenameOperation> operations,
        IReadOnlyDictionary<MediaLibraryData, LibraryRecentBaselineEntry[]> libraryRecentBaselineSnapshots,
        CancellationToken cancellationToken, Action<int, int>? progress = null,
        IReadOnlyList<MediaRenameRow>? approvedRows = null)
    {
        if (approvedRows is not null && !MediaRenameService.ApprovedPreviewStillMatches(approvedRows, cancellationToken))
            throw new IOException("Les fichiers ou les destinations ont changé depuis l’aperçu.");
        foreach (var entry in libraryRecentBaselineSnapshots.Values.SelectMany(entries => entries))
        {
            if (string.IsNullOrWhiteSpace(entry.MediaId) || !operations.Any(move =>
                IsPathAffectedByPhysicalRename(entry.FilePath, move))) continue;
            UiPerformanceTrace.Event("MEDIA_ID_BEFORE", $"media_id={entry.MediaId} path={entry.FilePath}");
            UiPerformanceTrace.Event("MEDIA_ID_AFTER", $"media_id={entry.MediaId} path={MapRenamedPath(entry.FilePath, operations)}");
        }
        var stamps = approvedRows?.ToDictionary(row => row.CurrentPath, StringComparer.OrdinalIgnoreCase);
        MediaRenameService.ApplyPhysical(operations.Select(move =>
        {
            var row = stamps?.GetValueOrDefault(move.OldPath);
            return new MediaRenameMove(move.OldPath, move.NewPath, move.IsDirectory,
                row?.ExpectedLength ?? -1, row?.ExpectedWrittenTicks ?? 0);
        }).ToArray(), cancellationToken, progress);
    }

    private static void RemapMetadataAssetPaths(TmdbMediaMetadata metadata, IReadOnlyList<PhysicalRenameOperation> operations)
    {
        string? Map(string? path) => string.IsNullOrWhiteSpace(path) ? path : MapRenamedPath(path, operations);
        metadata.PosterLocalPath = Map(metadata.PosterLocalPath);
        metadata.BackdropLocalPath = Map(metadata.BackdropLocalPath);
        metadata.EpisodeStillLocalPath = Map(metadata.EpisodeStillLocalPath);
        foreach (var actor in metadata.Cast) actor.ProfileLocalPath = Map(actor.ProfileLocalPath);
    }

    private async Task RemapSeasonAssetPathsAsync(IReadOnlyList<PhysicalRenameOperation> operations,
        IReadOnlyList<PhysicalRenameOperation>? localPathMappings = null)
    {
        if (operations.Any(move => move.IsDirectory))
            await _backgroundTaskScheduler.ScheduleAsync("rename.season.assets", BackgroundWorkPriority.Interaction,
            BackgroundResource.Sql, _ =>
            {
                foreach (var pair in _mediaRepository.LoadSeriesArtworkSnapshot())
                {
                    var key = pair.Key.Split(':', 2);
                    if (key.Length != 2 || !int.TryParse(key[0], out var seriesId)) continue;
                    var changed = false;
                    var seasons = pair.Value.Select(season =>
                    {
                        var copy = season.CreateSnapshot();
                        var poster = string.IsNullOrWhiteSpace(copy.PosterLocalPath) ? copy.PosterLocalPath : MapRenamedPath(copy.PosterLocalPath, operations);
                        var synchronized = string.IsNullOrWhiteSpace(copy.SynchronizedPosterLocalPath) ? copy.SynchronizedPosterLocalPath : MapRenamedPath(copy.SynchronizedPosterLocalPath, operations);
                        changed |= poster != copy.PosterLocalPath || synchronized != copy.SynchronizedPosterLocalPath;
                        copy.PosterLocalPath = poster; copy.SynchronizedPosterLocalPath = synchronized;
                        return copy;
                    }).ToArray();
                    if (changed) _mediaRepository.SaveSeriesSeasons(seriesId, key[1], seasons);
                }
                return Task.CompletedTask;
            });
        foreach (var season in _libraryDetailSeasons)
        {
            if (!string.IsNullOrWhiteSpace(season.PosterLocalPath)) season.PosterLocalPath = MapRenamedPath(season.PosterLocalPath, operations);
            if (!string.IsNullOrWhiteSpace(season.SynchronizedPosterLocalPath)) season.SynchronizedPosterLocalPath = MapRenamedPath(season.SynchronizedPosterLocalPath, operations);
        }
        foreach (var episode in _libraryDetailEpisodesBySeason.Values.SelectMany(episodes => episodes))
        {
            if (!string.IsNullOrWhiteSpace(episode.LocalFilePath)) episode.LocalFilePath = MapRenamedPath(episode.LocalFilePath, localPathMappings ?? operations);
            if (!string.IsNullOrWhiteSpace(episode.StillLocalPath)) episode.StillLocalPath = MapRenamedPath(episode.StillLocalPath, operations);
        }
    }
}
