using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed partial class FuzeStorageManagerService
{
    private sealed class CacheMoveJournal
    {
        public string OldRoot { get; set; } = "";
        public string NewRoot { get; set; } = "";
        public string Stage { get; set; } = "";
        public string StagingPath { get; set; } = "";
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    }

    private static string MoveJournalPath => Path.Combine(
        FuzeStoragePaths.DataRoot, "cache-move.pending.json");

    internal static string? PendingMoveDescription
    {
        get
        {
            var journal = ReadMoveJournal();
            return journal is null ? null :
                $"Déplacement à finaliser ({journal.Stage}) : " +
                $"{journal.OldRoot} → {journal.NewRoot}. L’ancien cache est conservé.";
        }
    }

    internal async Task RecoverPendingMoveAsync(CancellationToken cancellation = default)
    {
        var operation = scheduler.BeginOperation("storage:cache-move-recovery",
            "storage.cache-move-recovery", "Récupération du déplacement du cache",
            BackgroundWorkPriority.Maintenance,
            element: BackgroundTaskElementResolver.System("cache", "Cache"));
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(BackgroundTaskElementResolver.System("cache", "Cache"));
        try
        {
            operation.Report("Vérification et finalisation");
            await scheduler.Schedule("storage.cache-move-recovery-work",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
            token =>
            {
                var journal = ReadMoveJournal();
                if (journal is null) return;
                token.ThrowIfCancellationRequested();
                var newImages = Path.Combine(journal.NewRoot, "images");
                var newThumbnails = Path.Combine(journal.NewRoot, "thumbnails");
                if (journal.Stage == "Copying")
                {
                    DeleteStagingIfOwned(journal.StagingPath, journal.NewRoot);
                    File.Delete(MoveJournalPath);
                    return;
                }
                if (journal.Stage == "Verified")
                {
                    var stageImages = Path.Combine(journal.StagingPath, "images");
                    var stageThumbnails = Path.Combine(journal.StagingPath, "thumbnails");
                    if ((Directory.Exists(newImages) && Directory.Exists(stageImages)) ||
                        (Directory.Exists(newThumbnails) &&
                         Directory.Exists(stageThumbnails)))
                        throw new IOException("Le dossier cible contient des données " +
                            "concurrentes. L’ancien cache reste préservé.");
                    if (!Directory.Exists(newImages) && Directory.Exists(stageImages))
                        Directory.Move(stageImages, newImages);
                    if (!Directory.Exists(newThumbnails) && Directory.Exists(stageThumbnails))
                        Directory.Move(stageThumbnails, newThumbnails);
                }
                if (!Directory.Exists(newImages) ||
                    !Directory.Exists(newThumbnails))
                    throw new IOException("La copie vérifiée est introuvable. " +
                        "L’ancien cache reste conservé.");
                var oldImages = Path.Combine(journal.OldRoot, "images");
                var oldThumbnails = Path.Combine(journal.OldRoot, "thumbnails");
                // A resumed move may be hours old. Never discard source files
                // that appeared or changed after the verified copy was made.
                VerifyRecoveredCopy(oldImages, oldThumbnails,
                    newImages, newThumbnails);
                RewriteLegacyJsonPaths(oldImages, newImages);
                RewriteCatalogPaths(oldImages, newImages);
                var preferences = FuzeStoragePaths.Current;
                preferences.CacheRoot = journal.NewRoot;
                FuzeStoragePaths.Save(preferences);
                if (CatalogContainsPath(oldImages) ||
                    CatalogContainsPath(oldThumbnails) ||
                    LegacyContainsPath(oldImages))
                    throw new IOException("Des références utilisent encore l’ancien cache. " +
                        "Aucun ancien fichier n’a été supprimé.");
                if (IsWorkerActive())
                    throw new IOException("Le moteur FuzeWorker utilise peut-être encore " +
                        "l’ancien cache. Réessayez après la synchronisation.");
                if (HasExcludedSourceFiles(oldImages, oldThumbnails))
                    throw new IOException("Des fichiers temporaires restent dans " +
                        "l’ancien cache; leur utilisation doit être vérifiée avant suppression.");
                DeleteVerifiedOldDirectory(oldImages, journal.OldRoot);
                DeleteVerifiedOldDirectory(oldThumbnails, journal.OldRoot);
                DeleteStagingIfOwned(journal.StagingPath, journal.NewRoot);
                File.Delete(MoveJournalPath);
                repository.NotifyArtworkCacheRelocated();
                InvalidateAnalysis();
                CacheQuotaService.Invalidate();
            }, cancellationToken: cancellation);
            operation.Complete();
        }
        catch (Exception error)
        {
            operation.Fail(error.Message);
            throw;
        }
    }

    internal async Task MoveCacheAsync(string requestedRoot,
        IProgress<string>? progress = null, CancellationToken cancellation = default)
    {
        var oldRoot = FuzeStoragePaths.CacheRoot;
        var newRoot = Path.GetFullPath(requestedRoot).TrimEnd(
            Path.DirectorySeparatorChar);
        if (StorageRootService.Mode == StorageMode.Portable &&
            !newRoot.StartsWith(StorageRootService.Root.TrimEnd(
                    Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("En mode portable, le cache doit rester dans FuseData.");
        ValidateMoveTarget(oldRoot, newRoot);
        if (File.Exists(MoveJournalPath))
            throw new InvalidOperationException(
                "Un déplacement précédent demande une récupération avant de recommencer.");
        if (FuzeBackupService.IsBusy)
            throw new InvalidOperationException("Une sauvegarde ou restauration est en cours.");
        if (IsWorkerActive())
            throw new InvalidOperationException(
                "Attendez la fin du moteur FuzeWorker avant de déplacer le cache.");
        var active = scheduler.GetTasksSnapshot().Any(task =>
            (task.State is "Running" or "PauseRequested" or "CancelRequested") &&
            task.Kind.StartsWith("tmdb.", StringComparison.Ordinal));
        if (active)
            throw new InvalidOperationException(
                "Attendez la fin de la synchronisation TMDB avant de déplacer le cache.");

        var id = $"storage:cache-move:{Guid.NewGuid():N}";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var operation = scheduler.BeginOperation(id, "storage.cache-move",
            "Déplacement du cache", BackgroundWorkPriority.Maintenance,
            cancel: linked.Cancel, element: BackgroundTaskElementResolver.System("cache", "Cache"));
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(BackgroundTaskElementResolver.System("cache", "Cache"));
        try
        {
            operation.Report("Sauvegarde de sécurité");
            progress?.Report("Sauvegarde de sécurité…");
            await new FuzeBackupService().CreateAsync(FuzeBackupKind.PreOperation,
                "Déplacement du cache", linked.Token);
            await scheduler.Schedule("storage.cache-move-work",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
                token => MoveCore(oldRoot, newRoot, operation, progress,
                    linked.Token, token), cancellationToken: linked.Token);
            repository.NotifyArtworkCacheRelocated();
            InvalidateAnalysis();
            CacheQuotaService.Invalidate();
            operation.Complete();
            UiPerformanceTrace.Event("CACHE_MOVE_COMPLETE",
                $"from={oldRoot} to={newRoot}");
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            operation.Cancelled();
            UiPerformanceTrace.Event("CACHE_MOVE_FAILED", "cancelled");
            throw;
        }
        catch (Exception error)
        {
            operation.Fail(error.Message);
            UiPerformanceTrace.Event("CACHE_MOVE_FAILED", error.ToString());
            throw;
        }
    }

    private static void ValidateMoveTarget(string oldRoot, string newRoot)
    {
        if (string.Equals(oldRoot, newRoot, StringComparison.OrdinalIgnoreCase) ||
            newRoot.StartsWith(oldRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            oldRoot.StartsWith(newRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Choisissez un dossier distinct, ni parent ni enfant du cache actuel.");
        if (string.Equals(newRoot, Path.GetPathRoot(newRoot),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Choisissez un dossier dédié, pas la racine d’un disque.");
        if (Directory.Exists(Path.Combine(newRoot, "images")) ||
            Directory.Exists(Path.Combine(newRoot, "thumbnails")))
            throw new InvalidOperationException(
                "Le dossier cible contient déjà images ou thumbnails. " +
                "Choisissez un dossier vide pour éviter d’écraser un cache existant.");
        if (Directory.Exists(newRoot) &&
            new DirectoryInfo(newRoot).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException(
                "Le dossier cible ne peut pas être un lien symbolique.");
    }

    private void MoveCore(string oldRoot, string newRoot,
        BackgroundTaskScheduler.OperationHandle operation,
        IProgress<string>? progress, CancellationToken userToken,
        CancellationToken schedulerToken)
    {
        void Check()
        {
            userToken.ThrowIfCancellationRequested();
            schedulerToken.ThrowIfCancellationRequested();
        }
        var oldImages = Path.Combine(oldRoot, "images");
        var oldThumbnails = Path.Combine(oldRoot, "thumbnails");
        var newImages = Path.Combine(newRoot, "images");
        var newThumbnails = Path.Combine(newRoot, "thumbnails");
        var stage = Path.Combine(newRoot, $".fuze-cache-move-{Guid.NewGuid():N}");
        var stageImages = Path.Combine(stage, "images");
        var stageThumbnails = Path.Combine(stage, "thumbnails");
        var verified = false;
        var committed = false;
        UiPerformanceTrace.Event("CACHE_MOVE_START", $"from={oldRoot} to={newRoot}");
        try
        {
            Directory.CreateDirectory(newRoot);
            var available = new DriveInfo(Path.GetPathRoot(newRoot)!).AvailableFreeSpace;
            var totalBytes = CountBytes(oldImages) + CountBytes(oldThumbnails);
            if (available < totalBytes + Math.Max(512L * 1024 * 1024,
                    totalBytes / 10))
                throw new IOException("Espace disque insuffisant pour copier et vérifier le cache.");
            WriteMoveJournal(new CacheMoveJournal
            {
                OldRoot = oldRoot, NewRoot = newRoot, Stage = "Copying",
                StagingPath = stage
            });
            Directory.CreateDirectory(stageImages);
            Directory.CreateDirectory(stageThumbnails);
            var sourceFiles = EnumerateCacheFiles(oldImages, oldThumbnails);
            var sourceStamps = new Dictionary<string, (long Length,
                DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            long completed = 0;
            foreach (var source in sourceFiles)
            {
                Check();
                var destination = source.StartsWith(oldImages +
                        Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(stageImages, Path.GetRelativePath(oldImages, source))
                    : Path.Combine(stageThumbnails,
                        Path.GetRelativePath(oldThumbnails, source));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: false);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
                var sourceInfo = new FileInfo(source);
                sourceStamps[source] = (sourceInfo.Length,
                    sourceInfo.LastWriteTimeUtc);
                if (new FileInfo(source).Length != new FileInfo(destination).Length ||
                    !HashEqual(source, destination))
                    throw new IOException($"Copie non vérifiée : {Path.GetFileName(source)}");
                completed++;
                if (completed % 50 == 0 || completed == sourceFiles.Length)
                {
                    operation.Report("Copie et vérification", completed, sourceFiles.Length);
                    progress?.Report($"Copie et vérification : {completed:N0} / " +
                        $"{sourceFiles.Length:N0}");
                }
            }
            Check();
            // Thumbnail keys include the absolute source image path. Rename
            // copied variants so they remain usable after relocation.
            foreach (var source in sourceFiles.Where(path => path.StartsWith(
                         oldImages + Path.DirectorySeparatorChar,
                         StringComparison.OrdinalIgnoreCase)))
            {
                Check();
                var relative = Path.GetRelativePath(oldImages, source);
                var movedSource = Path.Combine(newImages, relative);
                var stagedSource = Path.Combine(stageImages, relative);
                foreach (var width in new[] { 256, 512, 1024, 640, 1280 })
                {
                    var oldName = ThumbnailName(source, width);
                    var oldCopy = Path.Combine(stageThumbnails, oldName);
                    if (!File.Exists(oldCopy)) continue;
                    var newCopy = Path.Combine(stageThumbnails,
                        ThumbnailName(movedSource, width,
                            File.GetLastWriteTimeUtc(stagedSource).Ticks));
                    if (!string.Equals(oldCopy, newCopy,
                            StringComparison.OrdinalIgnoreCase) && !File.Exists(newCopy))
                        File.Move(oldCopy, newCopy);
                }
            }
            Check();
            // No source disappeared or changed while we copied it.
            var currentSources = EnumerateCacheFiles(oldImages, oldThumbnails);
            if (!currentSources.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(sourceFiles))
                throw new IOException("Le cache source a changé pendant le déplacement.");
            foreach (var source in sourceFiles)
                if (!File.Exists(source) ||
                    new FileInfo(source).Length != sourceStamps[source].Length ||
                    File.GetLastWriteTimeUtc(source) !=
                    sourceStamps[source].LastWriteUtc)
                    throw new IOException("Le cache source a changé pendant le déplacement.");
            WriteMoveJournal(new CacheMoveJournal
            {
                OldRoot = oldRoot, NewRoot = newRoot, Stage = "Verified",
                StagingPath = stage
            });
            verified = true;
            operation.Report("Basculement du cache");
            progress?.Report("Basculement du cache…");
            Check();
            if (Directory.Exists(newImages) || Directory.Exists(newThumbnails))
                throw new IOException("Le dossier cible a changé pendant la copie.");
            Directory.Move(stageImages, newImages);
            Directory.Move(stageThumbnails, newThumbnails);
            committed = true;
            WriteMoveJournal(new CacheMoveJournal
            {
                OldRoot = oldRoot, NewRoot = newRoot, Stage = "Promoted",
                StagingPath = stage
            });
            // From this point cancellation is unsafe: complete the catalog
            // remap and configuration before releasing the old cache.
            scheduler.SetOperationCancelable(operation.Id, false);
            RewriteLegacyJsonPaths(oldImages, newImages);
            RewriteCatalogPaths(oldImages, newImages);
            WriteMoveJournal(new CacheMoveJournal
            {
                OldRoot = oldRoot, NewRoot = newRoot, Stage = "DatabaseUpdated",
                StagingPath = stage
            });
            var preferences = FuzeStoragePaths.Current;
            preferences.CacheRoot = newRoot;
            FuzeStoragePaths.Save(preferences);
            WriteMoveJournal(new CacheMoveJournal
            {
                OldRoot = oldRoot, NewRoot = newRoot, Stage = "Configured",
                StagingPath = stage
            });
            // Keep the old cache if any durable reference still points there.
            if (!CatalogContainsPath(oldImages) &&
                !CatalogContainsPath(oldThumbnails) &&
                !LegacyContainsPath(oldImages) &&
                !IsWorkerActive() &&
                EnumerateCacheFiles(oldImages, oldThumbnails)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(sourceFiles) &&
                sourceFiles.All(source => File.Exists(source) &&
                    new FileInfo(source).Length == sourceStamps[source].Length &&
                    File.GetLastWriteTimeUtc(source) ==
                    sourceStamps[source].LastWriteUtc) &&
                !HasExcludedSourceFiles(oldImages, oldThumbnails))
            {
                DeleteVerifiedOldDirectory(oldImages, oldRoot);
                DeleteVerifiedOldDirectory(oldThumbnails, oldRoot);
            }
            if (!Directory.Exists(oldImages) && !Directory.Exists(oldThumbnails))
                File.Delete(MoveJournalPath);
        }
        finally
        {
            if (!verified && !committed && Directory.Exists(stage) &&
                Path.GetFullPath(stage).StartsWith(
                    Path.GetFullPath(newRoot).TrimEnd(Path.DirectorySeparatorChar) +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(stage, recursive: true);
        }
    }

    private static string[] EnumerateCacheFiles(string images, string thumbnails) =>
        new[] { images, thumbnails }.Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*",
                SearchOption.AllDirectories))
            .Where(path => !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                           !path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private static bool HasExcludedSourceFiles(string images, string thumbnails) =>
        new[] { images, thumbnails }.Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*",
                SearchOption.AllDirectories))
            .Any(path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                         path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase));

    private static bool IsWorkerActive()
    {
        try
        {
            var processes = Process.GetProcessesByName("FuzeWorker");
            foreach (var process in processes) process.Dispose();
            return processes.Length > 0;
        }
        catch (Exception error) when (error is InvalidOperationException or
                                      System.ComponentModel.Win32Exception)
        { return true; }
    }

    private static long CountBytes(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
    }

    private static bool HashEqual(string first, string second)
    {
        using var left = File.OpenRead(first);
        using var right = File.OpenRead(second);
        return SHA256.HashData(left).SequenceEqual(SHA256.HashData(right));
    }

    private static void VerifyRecoveredCopy(string oldImages, string oldThumbnails,
        string newImages, string newThumbnails)
    {
        if (Directory.Exists(oldImages))
            foreach (var source in Directory.EnumerateFiles(oldImages, "*",
                         SearchOption.AllDirectories))
            {
                var destination = Path.Combine(newImages,
                    Path.GetRelativePath(oldImages, source));
                if (!File.Exists(destination) || !HashEqual(source, destination))
                    throw new IOException("Le cache source a changé depuis la copie " +
                        "vérifiée. L’ancien cache est conservé : " +
                        Path.GetFileName(source));
            }

        if (!Directory.Exists(oldThumbnails)) return;
        // Thumbnail file names can change because their key contains the
        // absolute source-image path. Match their actual content instead.
        var targetHashes = Directory.EnumerateFiles(newThumbnails, "*",
                SearchOption.AllDirectories)
            .Select(HashFile).ToHashSet(StringComparer.Ordinal);
        foreach (var source in Directory.EnumerateFiles(oldThumbnails, "*",
                     SearchOption.AllDirectories))
            if (!targetHashes.Contains(HashFile(source)))
                throw new IOException("Une miniature source n’existe plus dans " +
                    "le nouveau cache. L’ancien cache est conservé : " +
                    Path.GetFileName(source));
    }

    private static string HashFile(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static string ThumbnailName(string source, int width,
        long? sourceTicks = null)
    {
        var full = Path.GetFullPath(source);
        var ticks = sourceTicks ?? File.GetLastWriteTimeUtc(full).Ticks;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{full.ToUpperInvariant()}|{ticks}|{width}")));
        return $"{hash}-{width}.jpg";
    }

    private static void RewriteCatalogPaths(string oldImages, string newImages)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var encodedOld = JsonSerializer.Serialize(oldImages)[1..^1];
        var encodedNew = JsonSerializer.Serialize(newImages)[1..^1];
        foreach (var (table, columns) in new[]
        {
            ("media_metadata", new[] { "poster_path", "backdrop_path",
                "summary_payload", "payload" }),
            ("person_metadata", new[] { "payload" }),
            ("catalog_state", new[] { "value" }),
            ("custom_playlists", new[] { "payload" })
        })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"UPDATE {table} SET " + string.Join(", ",
                columns.Select(column =>
                    $"{column}=REPLACE(REPLACE({column},$encoded_old,$encoded_new)," +
                    "$old,$new)")) + ";";
            command.Parameters.AddWithValue("$encoded_old", encodedOld);
            command.Parameters.AddWithValue("$encoded_new", encodedNew);
            command.Parameters.AddWithValue("$old", oldImages);
            command.Parameters.AddWithValue("$new", newImages);
            command.ExecuteNonQuery();
        }
        FuzeCatalogDatabase.IncrementRevision(connection, transaction);
        transaction.Commit();
    }

    private static void RewriteLegacyJsonPaths(string oldImages, string newImages)
    {
        var encodedOld = JsonSerializer.Serialize(oldImages)[1..^1];
        var encodedNew = JsonSerializer.Serialize(newImages)[1..^1];
        foreach (var name in new[] { "tmdb-metadata.json", "tmdb-series-seasons.json" })
        {
            var path = Path.Combine(MetadataRoot, name);
            if (!File.Exists(path)) continue;
            var temporary = path + ".cache-move.pending";
            try
            {
                using var input = new StreamReader(path, Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true);
                using (var output = new StreamWriter(temporary, false,
                           new UTF8Encoding(false)))
                {
                    var carry = "";
                    var buffer = new char[64 * 1024];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        var combined = carry + new string(buffer, 0, read);
                        var safeLength = Math.Max(0,
                            combined.Length - encodedOld.Length + 1);
                        var position = 0;
                        while (position < safeLength)
                        {
                            var match = combined.IndexOf(encodedOld, position,
                                StringComparison.OrdinalIgnoreCase);
                            if (match < 0 || match >= safeLength) break;
                            output.Write(combined.AsSpan(position, match - position));
                            output.Write(encodedNew);
                            position = match + encodedOld.Length;
                        }
                        if (position < safeLength)
                        {
                            output.Write(combined.AsSpan(position,
                                safeLength - position));
                            position = safeLength;
                        }
                        carry = combined[position..];
                    }
                    output.Write(carry.Replace(encodedOld, encodedNew,
                        StringComparison.OrdinalIgnoreCase));
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static bool CatalogContainsPath(string prefix)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        foreach (var (table, column) in new[]
        {
            ("media_metadata", "payload"),
            ("media_metadata", "summary_payload"),
            ("media_metadata", "poster_path"),
            ("media_metadata", "backdrop_path"),
            ("person_metadata", "payload")
        })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT 1 FROM {table} WHERE " +
                $"INSTR({column},$raw)>0 OR INSTR({column},$encoded)>0 LIMIT 1;";
            command.Parameters.AddWithValue("$raw", prefix);
            command.Parameters.AddWithValue("$encoded",
                JsonSerializer.Serialize(prefix)[1..^1]);
            if (command.ExecuteScalar() is not null) return true;
        }
        return false;
    }

    private static bool LegacyContainsPath(string prefix)
    {
        var pattern = JsonSerializer.Serialize(prefix)[1..^1];
        foreach (var name in new[] { "tmdb-metadata.json", "tmdb-series-seasons.json" })
        {
            var path = Path.Combine(MetadataRoot, name);
            if (!File.Exists(path)) continue;
            using var input = new StreamReader(path, Encoding.UTF8);
            var buffer = new char[64 * 1024];
            var carry = "";
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                var chunk = carry + new string(buffer, 0, read);
                if (chunk.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    return true;
                carry = chunk.Length > pattern.Length
                    ? chunk[^pattern.Length..] : chunk;
            }
        }
        return false;
    }

    private static void DeleteVerifiedOldDirectory(string directory, string oldRoot)
    {
        if (!Directory.Exists(directory)) return;
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)),
                Path.GetFullPath(oldRoot), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Le chemin de l’ancien cache ne correspond plus.");
        if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("L’ancien cache est un lien; suppression différée.");
        Directory.Delete(directory, recursive: true);
    }

    private static void DeleteStagingIfOwned(string staging, string root)
    {
        if (string.IsNullOrWhiteSpace(staging) || !Directory.Exists(staging)) return;
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var fullStage = Path.GetFullPath(staging);
        if (!fullStage.StartsWith(fullRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(fullStage).StartsWith(".fuze-cache-move-",
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("Le dossier temporaire ne correspond pas au déplacement.");
        Directory.Delete(fullStage, recursive: true);
    }

    private static CacheMoveJournal? ReadMoveJournal()
    {
        try
        {
            return File.Exists(MoveJournalPath)
                ? JsonSerializer.Deserialize<CacheMoveJournal>(
                    File.ReadAllText(MoveJournalPath)) : null;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or JsonException)
        { return null; }
    }

    private static void WriteMoveJournal(CacheMoveJournal value)
    {
        Directory.CreateDirectory(FuzeStoragePaths.DataRoot);
        var temporary = MoveJournalPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, MoveJournalPath, true);
    }
}
