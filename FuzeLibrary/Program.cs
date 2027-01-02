using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;
using FusePlayer.Services;

// File names and TMDB progress are sent to the WPF host through redirected
// stdout. Explicit UTF-8 prevents accented names from being decoded using the
// machine's legacy console code page.
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var displayElementScope = BackgroundTaskElementResolver.FromArguments(args) is { } commandElement
    ? BackgroundTaskScheduler.EnterElementScope(commandElement) : null;

if (args.Any(argument => string.Equals(argument, "--prepare-catalog", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunCatalogPreparationAsync();
    return;
}

if (args.Any(argument => string.Equals(argument, "--prepare-thumbnails", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunThumbnailPreparationAsync();
    return;
}

if (args.Any(argument => string.Equals(argument, "--prepare-cast-index", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunCastIndexPreparationAsync();
    return;
}

if (args.Any(argument => string.Equals(argument, "--trim-thumbnails", StringComparison.OrdinalIgnoreCase)))
{
    FuzeCatalogDatabase.EnsureCreated();
    FuzeCatalogDatabase.Checkpoint();
    await BackgroundTaskScheduler.Shared.Schedule("worker.thumbnail-trim",
        BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
        _ => LibraryThumbnailStore.TrimToMaximumSize());
    Console.WriteLine("RESULT\tTRIMMED");
    return;
}

if (args.Any(argument => string.Equals(argument, "--sync-tmdb", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunTmdbSynchronizationAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--prepare-media", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunMediaPreparationAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--apply-media-edit", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunMediaEditAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--reassociate-movie", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunMovieReassociationAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--repair-series-artwork", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunSeriesArtworkRepairAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--reassociate-series-folder", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunSeriesFolderReassociationAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--repair-series-backdrops", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunSeriesBackdropsRepairAsync(args);
    return;
}

if (args.Any(argument => string.Equals(argument, "--apply-season-edit", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await RunSeasonEditAsync(args);
    return;
}

var folders = GetFolders(args);
var files = await IndexFoldersAsync(folders, GetFiles(args));
Console.Write(JsonSerializer.Serialize(files));

static async Task<int> RunTmdbSynchronizationAsync(string[] args)
{
    var taskId = GetOption(args, "--task-parent-id") ?? $"worker-sync:{Guid.NewGuid():N}";
    var task = BackgroundTaskScheduler.Shared.BeginOperation(taskId, "tmdb.synchronization",
        "Synchronisation des métadonnées TMDB", BackgroundWorkPriority.UserSynchronization,
        element: BackgroundTaskElementResolver.FromArguments(args) ??
            BackgroundTaskElementResolver.Library(GetOption(args, "--sync-key") ?? "", null));
    using var taskScope = task.EnterScope();
    // This transports the scheduler's state, not an independent task list.
    // No disk log or SQL write per progress event; at most one snapshot/second.
    void SendTasks()
    {
        try { Console.WriteLine("TASKS\t" + JsonSerializer.Serialize(BackgroundTaskScheduler.Shared.GetTasksSnapshot())); }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        { BackgroundSchedulerTrace.Event("BACKGROUND_TASK_SNAPSHOT_FAILED", error.Message); }
    }
    using var taskSnapshotTimer = new Timer(_ => SendTasks(), null, 1000, 1000);
    try
    {
        var folders = GetFolders(args);
        var library = new MediaLibraryData
        {
            Name = "Fuze Library",
            Type = GetOption(args, "--type") ?? "other-video",
            Language = GetOption(args, "--language") ?? "system",
            CertificationCountry = GetOption(args, "--certification-country") ?? "US",
            ArtworkLanguagePreference = GetOption(args, "--artwork-language") ?? "library",
            Folders = [.. folders, .. GetFolders(args, "--scope-root")],
            Files = [.. GetFiles(args)]
        };
        if (args.Contains("--files-stdin"))
        {
            // UTF-8, one JSON array; EOF closes the batch. Do not reinterpret
            // an empty or interrupted transfer as a request for all folders.
            using var input = Console.OpenStandardInput();
            var paths = await JsonSerializer.DeserializeAsync<string[]>(input);
            if (paths is not { Length: > 0 } || paths.Any(path => !Path.IsPathFullyQualified(path)))
                throw new InvalidDataException("Liste de fichiers de synchronisation invalide.");
            library.Files = [.. paths];
        }
        var files = await IndexFoldersAsync(folders, library.Files);
        task.Report("Vérification", files.Length, files.Length);
        var service = new TmdbMetadataService();
        var checkpoint = new TmdbSyncCheckpointStore(
            GetOption(args, "--sync-key") ?? LibraryIndexStore.GetLibraryKey(library),
            library.Name);
        if (args.Any(argument => string.Equals(argument, "--episode-metadata-only",
                StringComparison.OrdinalIgnoreCase)))
        {
            await service.RepairEpisodeMetadataAsync(files, library.Language,
                progress: new Progress<string>(message =>
                    Console.WriteLine($"PROGRESS\t{message}")));
            Console.WriteLine($"RESULT\tEpisode name refresh completed; files inspected={files.Length}.");
            return 0;
        }
        service.PrepareCatalogFromLegacy(new Progress<string>(message =>
            Console.WriteLine($"PROGRESS\t{message}")));
        var progress = new Progress<string>(fileName =>
        {
            task.ReportSynchronization(fileName);
            // Une ligne de progression simple permet à Fuze d'actualiser son
            // état sans avoir à exécuter une seule requête TMDB dans son UI.
            Console.WriteLine($"PROGRESS\t{fileName}");
        });
        var cancellationFile = GetOption(args, "--cancel-file");
        using var synchronizationCancellation = new CancellationTokenSource();
        using var monitorCancellation = new CancellationTokenSource();
        var monitor = MonitorCancellationFileAsync(cancellationFile,
            synchronizationCancellation, monitorCancellation.Token);
        try
        {
            var report = await service.SynchronizeLibraryAsync(
                library, files, progress, synchronizationCancellation.Token,
                // Un lancement manuel porte --force-refresh : il doit
                // rechercher les nouveaux acteurs et crédits TMDB même si
                // les fichiers locaux n'ont pas changé. Les synchronisations
                // automatiques continuent de réutiliser le cache valide.
                forceRefresh: args.Any(argument => string.Equals(
                    argument, "--force-refresh", StringComparison.OrdinalIgnoreCase)),
                synchronizationKey: GetOption(args, "--sync-key"),
                resumeRequested: args.Any(argument => string.Equals(
                    argument, "--resume", StringComparison.OrdinalIgnoreCase)));
            if (report.Failed > 0) task.Warn($"{report.Failed} élément(s) nécessitent une nouvelle tentative.");
            task.Report("Finalisation", 1, 1);
            task.Complete();
            SendTasks();
            Console.WriteLine($"RESULT\t{JsonSerializer.Serialize(report)}");
            return 0;
        }
        catch (OperationCanceledException) when (synchronizationCancellation.IsCancellationRequested)
        {
            try
            {
                checkpoint.Pause("worker_canceled");
            }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or
                                          IOException or UnauthorizedAccessException)
            {
                BackgroundSchedulerTrace.Event("SYNC_CHECKPOINT",
                    $"pause_failed={error.Message}");
            }
            // The service saves its partial cache in its finally block. The
            // host distinguishes this exit code from a real synchronization
            // error and can either keep or roll back those partial results.
            Console.Error.WriteLine("TMDB_CANCELED");
            task.Paused();
            return 5;
        }
        finally
        {
            monitorCancellation.Cancel();
            try
            {
                await monitor;
            }
            catch (OperationCanceledException)
            {
                // The monitor is intentionally stopped when the worker ends.
            }
        }
    }
    catch (TmdbNotConfiguredException)
    {
        task.Fail("Jeton TMDB absent ou invalide.");
        Console.Error.WriteLine("TMDB_NOT_CONFIGURED");
        return 3;
    }
    catch (Exception exception) when (exception is HttpRequestException or
                                      IOException or JsonException or
                                      UnauthorizedAccessException or
                                      Microsoft.Data.Sqlite.SqliteException)
    {
        task.Fail(exception.Message);
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
    finally
    {
        await taskSnapshotTimer.DisposeAsync();
        SendTasks();
    }
}

static async Task<int> RunCatalogPreparationAsync()
{
    try
    {
        var service = new TmdbMetadataService();
        var progress = new Progress<string>(message =>
            Console.WriteLine($"PROGRESS\t{message}"));
        if (!service.PrepareCatalogFromLegacy(progress))
            return 4;

        // Le catalogue transactionnel est utilisable dès la fin de la
        // migration. Prévenir Fuze avant la préparation opportuniste des
        // miniatures lui permet d'afficher immédiatement les cartes.
        Console.WriteLine("CATALOG_READY\t0");
        // Cette étape peut parcourir plusieurs milliers d'images. Elle reste
        // volontairement silencieuse après CATALOG_READY afin de ne pas
        // envoyer des milliers de mises à jour au dispatcher WPF.
        var prepared = await BackgroundTaskScheduler.Shared.Schedule(
            "worker.catalog-thumbnails", BackgroundWorkPriority.Offscreen,
            BackgroundResource.Image, _ => service.PrepareCatalogThumbnails());
        service.MarkCatalogThumbnailsReady();
        Console.WriteLine($"RESULT\tREADY\t{prepared}");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or InvalidOperationException or
                                      Microsoft.Data.Sqlite.SqliteException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}


static async Task<int> RunThumbnailPreparationAsync()
{
    try
    {
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        var service = new TmdbMetadataService();
        if (!service.IsCatalogReady)
            return 4;
        FuzeCatalogDatabase.Checkpoint();
        Console.WriteLine("THUMBNAILS_STARTED");
        var prepared = await BackgroundTaskScheduler.Shared.Schedule(
            "worker.catalog-thumbnails", BackgroundWorkPriority.Offscreen,
            BackgroundResource.Image, _ => service.PrepareCatalogThumbnails());
        service.MarkCatalogThumbnailsReady();
        Console.WriteLine($"RESULT\tREADY\t{prepared}");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or InvalidOperationException or
                                      Microsoft.Data.Sqlite.SqliteException or
                                      System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

static async Task<int> RunCastIndexPreparationAsync()
{
    try
    {
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        var service = new TmdbMetadataService();
        if (!service.IsCatalogReady)
            return 4;
        Console.WriteLine("CAST_INDEX_STARTED");
        var indexed = await BackgroundTaskScheduler.Shared.Schedule(
            "worker.cast-index", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Sql, _ => service.PrepareCatalogCastIndex());
        Console.WriteLine($"RESULT\tREADY\t{indexed}");
        return service.IsCatalogCastIndexReady ? 0 : 4;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or InvalidOperationException or
                                      Microsoft.Data.Sqlite.SqliteException or
                                      System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

/// <summary>
/// Préchauffe de façon optionnelle un média dans le processus auxiliaire. La
/// lecture elle-même reste dans Fuze/mpv; cette passe ne fait qu'amener un
/// petit préfixe du fichier dans le cache du système afin que l'ouverture
/// suivante ne fasse jamais travailler le dispatcher WPF.
/// </summary>
static async Task<int> RunMediaPreparationAsync(string[] args)
{
    const int leadingWarmupBytes = 64 * 1024 * 1024;
    const int trailingWarmupBytes = 16 * 1024 * 1024;

    try
    {
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        // La priorité est une optimisation; la préparation reste sécuritaire
        // si Windows refuse de la modifier.
    }

    foreach (var location in GetFiles(args))
    {
        try
        {
            // ffprobe ouvre le conteneur et son index avant mpv. Son résultat
            // n'est pas nécessaire ici : la passe sert à préparer la détection
            // des pistes et des sous-titres sans bloquer Fuze.
            _ = await MediaDurationProbe.GetSecondsAsync(location);
            await WarmMediaFileAsync(location, leadingWarmupBytes, trailingWarmupBytes);
            await WarmExternalSubtitleFilesAsync(location);
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          ArgumentException)
        {
            // Le préchauffage est facultatif. Un fichier verrouillé ou retiré
            // ne doit jamais être signalé comme une erreur de lecture à Fuze.
        }
    }

    return 0;
}

static async Task WarmMediaFileAsync(string location, int leadingBytes, int trailingBytes)
{
    const int bufferSize = 1024 * 1024;
    await using var stream = new FileStream(location, FileMode.Open,
        FileAccess.Read, FileShare.ReadWrite, bufferSize,
        FileOptions.Asynchronous | FileOptions.SequentialScan);
    var buffer = new byte[bufferSize];
    var leadingTarget = (int)Math.Min(stream.Length, leadingBytes);
    var total = 0;
    while (total < leadingTarget)
    {
        var read = await stream.ReadAsync(buffer.AsMemory(0,
            Math.Min(buffer.Length, leadingTarget - total)));
        if (read <= 0)
            break;
        total += read;
    }

    // Certains MP4/MOV conservent leur index (`moov`) à la fin.
    if (stream.Length <= leadingBytes)
        return;

    var trailingTarget = (int)Math.Min(stream.Length, trailingBytes);
    stream.Seek(-trailingTarget, SeekOrigin.End);
    total = 0;
    while (total < trailingTarget)
    {
        var read = await stream.ReadAsync(buffer.AsMemory(0,
            Math.Min(buffer.Length, trailingTarget - total)));
        if (read <= 0)
            break;
        total += read;
    }
}

static async Task WarmExternalSubtitleFilesAsync(string mediaLocation)
{
    const int maximumSubtitleBytes = 2 * 1024 * 1024;
    var directory = Path.GetDirectoryName(mediaLocation);
    var stem = Path.GetFileNameWithoutExtension(mediaLocation);
    if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(stem) ||
        !Directory.Exists(directory))
        return;

    var subtitleExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub"
    };
    foreach (var subtitle in Directory.EnumerateFiles(directory, stem + ".*",
                 SearchOption.TopDirectoryOnly)
             .Where(path => subtitleExtensions.Contains(Path.GetExtension(path))))
    {
        await WarmMediaFileAsync(subtitle, maximumSubtitleBytes, 0);
    }
}

/// <summary>
/// Persiste une modification de fiche dans le processus auxiliaire. Fuze ne
/// conserve ainsi sur son thread WPF que le rafraîchissement visuel final,
/// même lorsque le cache TMDB contient un très grand nombre d'entrées.
/// </summary>
static async Task<int> RunMediaEditAsync(string[] args)
{
    var requestFile = GetOption(args, "--request-file");
    if (string.IsNullOrWhiteSpace(requestFile) || !File.Exists(requestFile))
    {
        Console.Error.WriteLine("MEDIA_EDIT_REQUEST_MISSING");
        return 4;
    }

    try
    {
        Console.WriteLine("PROGRESS\tModification en cours…");
        var json = await File.ReadAllTextAsync(requestFile);
        var updates = JsonSerializer.Deserialize<List<TmdbMediaMetadata>>(json) ?? [];
        updates = updates
            .Where(metadata => !string.IsNullOrWhiteSpace(metadata.FilePath))
            .GroupBy(metadata => metadata.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToList();
        if (updates.Count == 0)
        {
            Console.Error.WriteLine("MEDIA_EDIT_REQUEST_EMPTY");
            return 4;
        }

        var service = new TmdbMetadataService();
        service.PrepareCatalogFromLegacy(new Progress<string>(message =>
            Console.WriteLine($"PROGRESS\t{message}")));
        // Merge confirme déjà le remplacement atomique du cache. Le relire en
        // entier juste après l'écriture désérialisait encore plusieurs centaines
        // de Mo et doublait inutilement la durée de chaque association.
        if (!service.TrySaveMetadataRange(updates, explicitMatch: args.Contains("--explicit-match")))
        {
            Console.Error.WriteLine("MEDIA_EDIT_NOT_PERSISTED");
            return 4;
        }

        await BackgroundTaskScheduler.Shared.Schedule("worker.update-thumbnails",
            BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
            _ => LibraryThumbnailStore.PrepareMetadata(updates));

        Console.WriteLine("RESULT\tAPPLIED");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

/// <summary>
/// Répare une association identifiée lors d'un audit sans éditer séparément
/// les colonnes SQL, le payload, le cast et les images. Le même moteur TMDB et
/// la même fusion que l'action « Modifier l'association » sont utilisés.
/// </summary>
static async Task<int> RunMovieReassociationAsync(string[] args)
{
    var file = GetOption(args, "--file");
    var expectedId = GetOption(args, "--expected-id");
    var selectedId = GetOption(args, "--tmdb-id");
    if (string.IsNullOrWhiteSpace(file) || !File.Exists(file) ||
        !int.TryParse(expectedId, out var previousId) || previousId <= 0 ||
        !int.TryParse(selectedId, out var newId) || newId <= 0)
    {
        Console.Error.WriteLine("REASSOCIATION_ARGUMENTS_INVALID");
        return 4;
    }

    try
    {
        var service = new TmdbMetadataService();
        var current = service.LoadCachedMetadataForFiles([file]);
        if (!current.TryGetValue(file, out var existing) ||
            !string.Equals(existing.MediaType, "movie",
                StringComparison.OrdinalIgnoreCase) ||
            existing.TmdbId != previousId || existing.IsManualAssociation)
        {
            Console.Error.WriteLine("REASSOCIATION_STATE_CHANGED");
            return 4;
        }

        var replacement = await service.CreateMetadataForSearchResultAsync(
            file, new TmdbMediaSearchResult
            {
                TmdbId = newId,
                MediaType = "movie"
            }, GetOption(args, "--language") ?? "fr-CA");
        if (replacement is null || replacement.TmdbId != newId ||
            !string.Equals(replacement.MediaType, "movie",
                StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("REASSOCIATION_TMDB_DETAILS_INVALID");
            return 4;
        }

        if (args.Any(argument => string.Equals(argument, "--inspect-only",
                StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine($"RESULT\tINSPECTED\t{newId}\t" +
                $"{replacement.DisplayTitle}\t{replacement.ReleaseYear}\t" +
                $"{replacement.RuntimeMinutes}");
            return 0;
        }

        replacement.IsManualAssociation = true;
        if (!service.TrySaveMetadataRange([replacement]))
        {
            Console.Error.WriteLine("REASSOCIATION_NOT_PERSISTED");
            return 4;
        }

        var persisted = service.LoadCachedMetadataForFiles([file]);
        if (!persisted.TryGetValue(file, out var saved) || saved.TmdbId != newId)
        {
            Console.Error.WriteLine("REASSOCIATION_NOT_CONFIRMED");
            return 4;
        }

        await BackgroundTaskScheduler.Shared.Schedule("worker.reassociation-thumbnails",
            BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
            _ => LibraryThumbnailStore.PrepareMetadata([saved]));
        Console.WriteLine($"RESULT\tREASSOCIATED\t{previousId}\t{newId}");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException or HttpRequestException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

/// <summary>
/// Corrige uniquement les références d'images héritées d'une autre série en
/// réutilisant les images déjà validées par les autres fichiers de la série.
/// Les personnalisations explicites et l'association de l'épisode restent
/// inchangées.
/// </summary>
static async Task<int> RunSeriesArtworkRepairAsync(string[] args)
{
    var file = GetOption(args, "--file");
    if (string.IsNullOrWhiteSpace(file) || !File.Exists(file) ||
        !int.TryParse(GetOption(args, "--series-id"), out var seriesId) ||
        seriesId <= 0)
    {
        Console.Error.WriteLine("ARTWORK_REPAIR_ARGUMENTS_INVALID");
        return 4;
    }

    try
    {
        var service = new TmdbMetadataService();
        var current = service.LoadCachedMetadataForFiles([file]);
        if (!current.TryGetValue(file, out var existing) ||
            existing.SeriesTmdbId != seriesId ||
            existing.TmdbId <= 0 || existing.IsManualAssociation ||
            (existing.UserEditedFields & (TmdbMediaEditedFields.Poster |
                TmdbMediaEditedFields.Backdrop)) != 0)
        {
            Console.Error.WriteLine("ARTWORK_REPAIR_STATE_CHANGED");
            return 4;
        }

        string? poster = null;
        string? backdrop = null;
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT poster_path, backdrop_path FROM media_metadata
                WHERE series_tmdb_id = $series AND file_path <> $file;
                """;
            command.Parameters.AddWithValue("$series", seriesId);
            command.Parameters.AddWithValue("$file", file);
            using var reader = command.ExecuteReader();
            while (reader.Read() && (poster is null || backdrop is null))
            {
                if (poster is null && !reader.IsDBNull(0))
                {
                    var candidate = reader.GetString(0);
                    if (Path.GetFileName(candidate).StartsWith(
                            $"episode-{existing.TmdbId}-",
                            StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(candidate))
                        poster = candidate;
                }
                if (backdrop is null && !reader.IsDBNull(1))
                {
                    var candidate = reader.GetString(1);
                    if (Path.GetFileName(candidate).StartsWith(
                            $"backdrop-tv-{seriesId}-",
                            StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(candidate))
                        backdrop = candidate;
                }
            }
        }

        if (poster is null || backdrop is null)
        {
            Console.Error.WriteLine("ARTWORK_REPAIR_CANONICAL_IMAGES_MISSING");
            return 4;
        }

        var repaired = existing.CreateSynchronizationSnapshot();
        repaired.PosterLocalPath = poster;
        repaired.BackdropLocalPath = backdrop;
        repaired.MatchedUtc = DateTime.UtcNow;
        if (!service.TrySaveMetadataRange([repaired]))
        {
            Console.Error.WriteLine("ARTWORK_REPAIR_NOT_PERSISTED");
            return 4;
        }

        var persisted = service.LoadCachedMetadataForFiles([file]);
        if (!persisted.TryGetValue(file, out var saved) ||
            !string.Equals(saved.PosterLocalPath, poster,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(saved.BackdropLocalPath, backdrop,
                StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("ARTWORK_REPAIR_NOT_CONFIRMED");
            return 4;
        }

        await BackgroundTaskScheduler.Shared.Schedule("worker.artwork-repair",
            BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
            _ => LibraryThumbnailStore.PrepareMetadata([saved]));
        Console.WriteLine("RESULT\tARTWORK_REPAIRED");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

/// <summary>
/// Réassocie atomiquement tous les fichiers d'un seul dossier de série après
/// validation du nombre attendu. La fiche TMDB de référence est obtenue par
/// le même service que l'action d'association de l'interface.
/// </summary>
static async Task<int> RunSeriesFolderReassociationAsync(string[] args)
{
    var folder = GetOption(args, "--folder");
    var libraryRoot = GetOption(args, "--library-root");
    var refreshLanguage = args.Any(argument => string.Equals(argument,
        "--refresh-language", StringComparison.OrdinalIgnoreCase));
    if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ||
        string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot) ||
        !int.TryParse(GetOption(args, "--expected-series-id"),
            out var previousId) || previousId <= 0 ||
        !int.TryParse(GetOption(args, "--series-id"), out var selectedId) ||
        selectedId <= 0 || (previousId == selectedId && !refreshLanguage) ||
        !int.TryParse(GetOption(args, "--expected-count"), out var expectedCount) ||
        expectedCount <= 0)
    {
        Console.Error.WriteLine("SERIES_REASSOCIATION_ARGUMENTS_INVALID");
        return 4;
    }

    try
    {
        var fullFolder = Path.GetFullPath(folder).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(libraryRoot).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!fullFolder.StartsWith(fullRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            return 4;

        string[] paths;
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT file_path FROM media_metadata WHERE file_path LIKE $prefix;";
            command.Parameters.AddWithValue("$prefix", fullFolder +
                Path.DirectorySeparatorChar + "%");
            using var reader = command.ExecuteReader();
            var found = new List<string>();
            while (reader.Read())
            {
                var candidate = reader.GetString(0);
                if (Path.GetFullPath(candidate).StartsWith(fullFolder +
                        Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    found.Add(candidate);
            }
            paths = found.ToArray();
        }

        var service = new TmdbMetadataService();
        var cached = service.LoadCachedMetadataForFiles(paths);
        if (paths.Length != expectedCount || cached.Count != expectedCount ||
            cached.Values.Any(entry => entry.SeriesTmdbId != previousId ||
                entry.IsManualAssociation != refreshLanguage ||
                entry.UserEditedFields != TmdbMediaEditedFields.None ||
                !File.Exists(entry.FilePath)))
        {
            Console.Error.WriteLine("SERIES_REASSOCIATION_STATE_CHANGED");
            return 4;
        }

        var representative = cached.Values.FirstOrDefault(entry =>
            entry.SeasonNumber == 1 && entry.EpisodeNumber == 1);
        if (representative is null)
        {
            Console.Error.WriteLine("SERIES_REASSOCIATION_REPRESENTATIVE_MISSING");
            return 4;
        }

        var language = GetOption(args, "--language") ?? "fr-CA";
        var library = new MediaLibraryData
        {
            Type = "tv",
            Language = language,
            Folders = [fullRoot]
        };
        var canonical = await service.CreateMetadataForSearchResultAsync(
            representative.FilePath, new TmdbMediaSearchResult
            {
                TmdbId = selectedId,
                MediaType = "tv"
            }, language, sourceLibrary: library);
        if (canonical is null || canonical.SeriesTmdbId != selectedId ||
            !string.Equals(canonical.MediaType, "episode",
                StringComparison.OrdinalIgnoreCase) ||
            canonical.SeasonNumber != 1 || canonical.EpisodeNumber != 1)
        {
            Console.Error.WriteLine("SERIES_REASSOCIATION_TMDB_DETAILS_INVALID");
            return 4;
        }

        var title = canonical.DisplayTitle;
        var suffix = title.IndexOf(" — S", StringComparison.OrdinalIgnoreCase);
        if (suffix > 0)
            title = title[..suffix];
        var now = DateTime.UtcNow;
        var updates = cached.Values.Select(existing =>
        {
            var copy = canonical.CreateSynchronizationSnapshot();
            var isRepresentative = string.Equals(existing.FilePath,
                representative.FilePath, StringComparison.OrdinalIgnoreCase);
            copy.FilePath = existing.FilePath;
            copy.FileLastWriteTimeUtc = File.GetLastWriteTimeUtc(existing.FilePath);
            copy.SeasonNumber = existing.SeasonNumber;
            copy.EpisodeNumber = existing.EpisodeNumber;
            copy.MediaType = existing.SeasonNumber is >= 0 &&
                             existing.EpisodeNumber is >= 0
                ? "episode" : "tv";
            copy.DisplayTitle = copy.MediaType == "episode"
                ? $"{title} — S{copy.SeasonNumber:00}E{copy.EpisodeNumber:00}"
                : title;
            copy.SecondaryText = isRepresentative
                ? canonical.SecondaryText : string.Empty;
            copy.Overview = isRepresentative
                ? canonical.Overview : string.Empty;
            copy.Cast = isRepresentative ? canonical.Cast : [];
            copy.MatchedQuery = existing.MatchedQuery;
            copy.AssociationScope = existing.AssociationScope;
            copy.IsManualAssociation = true;
            copy.UserEditedFields = existing.UserEditedFields;
            copy.MatchedUtc = now;
            return copy;
        }).ToArray();

        if (!service.TrySaveMetadataRange(updates))
        {
            Console.Error.WriteLine("SERIES_REASSOCIATION_NOT_PERSISTED");
            return 4;
        }
        var persisted = service.LoadCachedMetadataForFiles(paths);
        if (persisted.Count != expectedCount || persisted.Values.Any(entry =>
                entry.SeriesTmdbId != selectedId || !entry.IsManualAssociation))
        {
            Console.Error.WriteLine("SERIES_REASSOCIATION_NOT_CONFIRMED");
            return 4;
        }

        await BackgroundTaskScheduler.Shared.Schedule("worker.series-thumbnails",
            BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
            _ => LibraryThumbnailStore.PrepareMetadata(persisted.Values));
        Console.WriteLine($"RESULT\tSERIES_REASSOCIATED\t{expectedCount}\t" +
            $"{previousId}\t{selectedId}");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException or HttpRequestException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

static async Task<int> RunSeriesBackdropsRepairAsync(string[] args)
{
    var folder = GetOption(args, "--folder");
    if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ||
        !int.TryParse(GetOption(args, "--series-id"), out var seriesId) ||
        seriesId <= 0 ||
        !int.TryParse(GetOption(args, "--expected-count"), out var expectedCount) ||
        expectedCount <= 0)
    {
        Console.Error.WriteLine("BACKDROP_REPAIR_ARGUMENTS_INVALID");
        return 4;
    }

    try
    {
        var fullFolder = Path.GetFullPath(folder).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        var allPaths = new List<string>();
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT file_path FROM media_metadata WHERE series_tmdb_id = $series;";
            command.Parameters.AddWithValue("$series", seriesId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                allPaths.Add(reader.GetString(0));
        }

        var service = new TmdbMetadataService();
        var all = service.LoadCachedMetadataForFiles(allPaths);
        var canonical = all.Values
            .Select(entry => entry.BackdropLocalPath)
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) &&
                Path.GetFileName(path).StartsWith(
                    $"backdrop-tv-{seriesId}-",
                    StringComparison.OrdinalIgnoreCase) && File.Exists(path));
        if (canonical is null)
        {
            Console.Error.WriteLine("BACKDROP_REPAIR_CANONICAL_IMAGE_MISSING");
            return 4;
        }

        var affected = all.Values.Where(entry =>
            Path.GetFullPath(entry.FilePath).StartsWith(fullFolder,
                StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(entry.BackdropLocalPath ?? string.Empty).StartsWith(
                "backdrop-tv-", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(entry.BackdropLocalPath ?? string.Empty).StartsWith(
                $"backdrop-tv-{seriesId}-",
                StringComparison.OrdinalIgnoreCase)).ToArray();
        if (affected.Length != expectedCount || affected.Any(entry =>
                entry.IsManualAssociation ||
                (entry.UserEditedFields & TmdbMediaEditedFields.Backdrop) != 0 ||
                !File.Exists(entry.FilePath)))
        {
            Console.Error.WriteLine("BACKDROP_REPAIR_STATE_CHANGED");
            return 4;
        }

        var now = DateTime.UtcNow;
        var updates = affected.Select(entry =>
        {
            var copy = entry.CreateSynchronizationSnapshot();
            copy.BackdropLocalPath = canonical;
            copy.MatchedUtc = now;
            return copy;
        }).ToArray();
        if (!service.TrySaveMetadataRange(updates))
        {
            Console.Error.WriteLine("BACKDROP_REPAIR_NOT_PERSISTED");
            return 4;
        }

        var persisted = service.LoadCachedMetadataForFiles(
            affected.Select(entry => entry.FilePath));
        if (persisted.Count != expectedCount || persisted.Values.Any(entry =>
                !string.Equals(entry.BackdropLocalPath, canonical,
                    StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("BACKDROP_REPAIR_NOT_CONFIRMED");
            return 4;
        }

        await BackgroundTaskScheduler.Shared.Schedule("worker.backdrop-repair",
            BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
            _ => LibraryThumbnailStore.PrepareMetadata(persisted.Values));
        Console.WriteLine($"RESULT\tBACKDROPS_REPAIRED\t{expectedCount}");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

/// <summary>
/// Persiste la fiche d’une saison dans le même processus auxiliaire que les
/// modifications de médias. Le cache de saisons peut ainsi être réécrit sans
/// bloquer le rendu de l’interface principale.
/// </summary>
static async Task<int> RunSeasonEditAsync(string[] args)
{
    var requestFile = GetOption(args, "--request-file");
    if (string.IsNullOrWhiteSpace(requestFile) || !File.Exists(requestFile))
    {
        Console.Error.WriteLine("SEASON_EDIT_REQUEST_MISSING");
        return 4;
    }

    try
    {
        Console.WriteLine("PROGRESS\tModification en cours…");
        var json = await File.ReadAllTextAsync(requestFile);
        var request = JsonSerializer.Deserialize<TmdbSeasonEditRequest>(json);
        if (request is null || request.SeriesTmdbId <= 0 ||
            request.Seasons.Count == 0)
        {
            Console.Error.WriteLine("SEASON_EDIT_REQUEST_EMPTY");
            return 4;
        }

        var service = new TmdbMetadataService();
        service.SaveSeriesSeasons(request.SeriesTmdbId, request.Language,
            request.Seasons);
        Console.WriteLine("RESULT\tAPPLIED");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or JsonException or
                                       UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine($"ERROR\t{exception.Message}");
        return 4;
    }
}

static string? GetOption(string[] args, string option)
{
    for (var index = 0; index < args.Length - 1; index++)
    {
        if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
            return args[index + 1];
    }

    return null;
}

static async Task MonitorCancellationFileAsync(string? cancellationFile,
    CancellationTokenSource synchronizationCancellation, CancellationToken monitorToken)
{
    if (string.IsNullOrWhiteSpace(cancellationFile))
        return;

    try
    {
        while (!monitorToken.IsCancellationRequested)
        {
            if (File.Exists(cancellationFile))
            {
                synchronizationCancellation.Cancel();
                return;
            }

            await Task.Delay(100, monitorToken);
        }
    }
    catch (OperationCanceledException) when (monitorToken.IsCancellationRequested)
    {
        // Normal shutdown when the worker completes without cancellation.
    }
}

static string[] GetFolders(string[] args, string option = "--folder") => args
    .Select((argument, index) => (argument, index))
    .Where(pair => string.Equals(pair.argument, option, StringComparison.OrdinalIgnoreCase) &&
                   pair.index + 1 < args.Length)
    .Select(pair => args[pair.index + 1])
    .Where(Directory.Exists)
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

static string[] GetFiles(string[] args) => args
    .Select((argument, index) => (argument, index))
    .Where(pair => string.Equals(pair.argument, "--file", StringComparison.OrdinalIgnoreCase) &&
                   pair.index + 1 < args.Length)
    .Select(pair => args[pair.index + 1])
    .Where(File.Exists)
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

static async Task<string[]> IndexFoldersAsync(IReadOnlyCollection<string> folders,
    IReadOnlyCollection<string> directFiles)
{
    var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var folder in folders)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                files.Add(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          DirectoryNotFoundException or ArgumentException)
        {
            // Une bibliothèque peut contenir un sous-dossier inaccessible; les
            // autres chemins restent indexés normalement.
        }
    }

    foreach (var file in directFiles)
        files.Add(file);

    return await Task.FromResult(files
        .OrderBy(path => path, NaturalPathComparer.Instance)
        .ToArray());
}

sealed class NaturalPathComparer : IComparer<string>
{
    public static NaturalPathComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
            return 0;
        if (x is null)
            return -1;
        if (y is null)
            return 1;

        var result = NaturalTextComparer.CompareText(Path.GetFileName(x), Path.GetFileName(y));
        return result != 0
            ? result
            : StringComparer.OrdinalIgnoreCase.Compare(x, y);
    }

}
