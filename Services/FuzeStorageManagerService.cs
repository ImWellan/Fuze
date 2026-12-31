using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record StorageCategory(string Name, string Path, long Bytes,
    int Count, string Recovery, bool Protected);
internal sealed record StorageReport(IReadOnlyList<StorageCategory> Categories,
    long TotalBytes, long FreeBytes, string CacheRoot);
internal sealed record StorageIssue(string Kind, string Path, string Details);
internal sealed record StorageCleanupPlan(string Name, IReadOnlyList<string> Files,
    long Bytes, string Recovery);

/// <summary>Inspects only known Fuze-owned storage. Never walks user media
/// directories and never mutates the catalog during analysis or cleanup.</summary>
internal sealed partial class FuzeStorageManagerService(
    BackgroundTaskScheduler scheduler, MediaRepository repository)
{
    private static readonly string MetadataRoot = Path.Combine(
        FuzeStoragePaths.DataRoot, "metadata");
    private static readonly object AnalysisGate = new();
    private static StorageReport? _lastAnalysis;
    private static DateTime _lastAnalysisUtc;

    internal Task<StorageReport> AnalyzeAsync(CancellationToken cancellation = default,
        bool force = false)
    {
        lock (AnalysisGate)
            if (!force && _lastAnalysis is { } cached &&
                string.Equals(cached.CacheRoot, FuzeStoragePaths.CacheRoot,
                    StringComparison.OrdinalIgnoreCase) &&
                DateTime.UtcNow - _lastAnalysisUtc < TimeSpan.FromMinutes(2))
                return Task.FromResult(cached);
        return scheduler.Schedule("storage.analysis",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
            token =>
            {
                var result = Analyze(token);
                lock (AnalysisGate)
                {
                    _lastAnalysis = result;
                    _lastAnalysisUtc = DateTime.UtcNow;
                }
                return result;
            }, "storage.analysis", cancellation);
    }

    private static void InvalidateAnalysis()
    {
        lock (AnalysisGate) _lastAnalysis = null;
    }

    private static StorageReport Analyze(CancellationToken token)
    {
        UiPerformanceTrace.Event("STORAGE_ANALYSIS_START", null);
        var groups = new Dictionary<string, (long Bytes, int Count)>(
            StringComparer.OrdinalIgnoreCase);
        void Add(string name, long size)
        {
            var previous = groups.GetValueOrDefault(name);
            groups[name] = (previous.Bytes + size, previous.Count + 1);
        }
        void Walk(string directory, Action<FileInfo> visit)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var path in Directory.EnumerateFiles(directory, "*",
                         SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                try { visit(new FileInfo(path)); }
                catch (Exception error) when (error is IOException or
                                              UnauthorizedAccessException)
                { /* A disappearing file is not a storage category. */ }
            }
        }
        Walk(FuzeStoragePaths.ImagesDirectory, file =>
        {
            var name = file.Name;
            var category = name.StartsWith("person-", StringComparison.OrdinalIgnoreCase)
                ? "Portraits d’acteurs" :
                name.StartsWith("backdrop-", StringComparison.OrdinalIgnoreCase)
                ? "Fonds" :
                name.StartsWith("season-", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("episode-", StringComparison.OrdinalIgnoreCase)
                ? "Saisons et épisodes" :
                name.Contains("trailer", StringComparison.OrdinalIgnoreCase)
                ? "Bandes-annonces téléchargées" : "Affiches";
            Add(category, file.Length);
        });
        Walk(FuzeStoragePaths.ThumbnailsDirectory, file => Add("Miniatures", file.Length));
        Walk(FuzeBackupService.GetDirectory(FuzeBackupService.LoadPreferences()),
            file => Add("Sauvegardes", file.Length));
        Walk(MetadataRoot, file =>
        {
            if (file.FullName.StartsWith(FuzeStoragePaths.ImagesDirectory +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                file.FullName.StartsWith(FuzeStoragePaths.ThumbnailsDirectory +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
            if (file.FullName.StartsWith(Path.Combine(MetadataRoot, "images") +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                file.FullName.StartsWith(Path.Combine(MetadataRoot, "thumbnails") +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Add("Ancien cache", file.Length);
                return;
            }
            if (file.Name.StartsWith("fuze-catalog.db", StringComparison.OrdinalIgnoreCase))
                Add("Base SQL", file.Length);
            else if (file.Extension is ".tmp" or ".pending")
                Add("Fichiers temporaires", file.Length);
            else Add("Métadonnées", file.Length);
        });
        if (Directory.Exists(FuzeStoragePaths.DataRoot))
            foreach (var path in Directory.EnumerateFiles(FuzeStoragePaths.DataRoot))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileInfo(path);
                    if (file.Extension is ".tmp" or ".pending")
                        Add("Fichiers temporaires", file.Length);
                }
                catch (Exception error) when (error is IOException or
                                              UnauthorizedAccessException) { }
            }
        var categories = new[]
        {
            ("Métadonnées", MetadataRoot, "Données persistantes protégées", true),
            ("Affiches", FuzeStoragePaths.ImagesDirectory, "Retéléchargeables depuis TMDB", false),
            ("Fonds", FuzeStoragePaths.ImagesDirectory, "Retéléchargeables depuis TMDB", false),
            ("Portraits d’acteurs", FuzeStoragePaths.ImagesDirectory, "Retéléchargeables depuis TMDB", false),
            ("Miniatures", FuzeStoragePaths.ThumbnailsDirectory, "Reconstructibles localement", false),
            ("Saisons et épisodes", FuzeStoragePaths.ImagesDirectory, "Images retéléchargeables; détails protégés en base", false),
            ("Bandes-annonces téléchargées", FuzeStoragePaths.ImagesDirectory, "Retéléchargeables si présentes", false),
            ("Sauvegardes", FuzeBackupService.GetDirectory(FuzeBackupService.LoadPreferences()), "Sauvegardes à conserver", true),
            ("Base SQL", FuzeCatalogDatabase.DatabasePath, "Identités, associations et état utilisateur protégés", true),
            ("Fichiers temporaires", MetadataRoot, "Suppression seulement après vérification", false),
            ("Ancien cache", MetadataRoot,
                "Conservé jusqu’à validation du déplacement", false)
        }.Select(item =>
        {
            var size = groups.GetValueOrDefault(item.Item1);
            return new StorageCategory(item.Item1, item.Item2, size.Bytes,
                size.Count, item.Item3, item.Item4);
        }).ToArray();
        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(FuzeStoragePaths.CacheRoot)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or ArgumentException or
                                      UnauthorizedAccessException) { }
        var result = new StorageReport(categories, categories.Sum(item => item.Bytes),
            free, FuzeStoragePaths.CacheRoot);
        UiPerformanceTrace.Event("STORAGE_ANALYSIS_COMPLETE",
            $"bytes={result.TotalBytes} categories={categories.Length}");
        return result;
    }

    internal Task<IReadOnlyList<StorageIssue>> CheckIntegrityAsync(
        CancellationToken cancellation = default) => scheduler.Schedule(
            "storage.integrity", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, token => CheckIntegrity(token),
            "storage.integrity", cancellation);

    private static IReadOnlyList<StorageIssue> CheckIntegrity(CancellationToken token)
    {
        UiPerformanceTrace.Event("CACHE_INTEGRITY_CHECK", "start");
        var issues = new List<StorageIssue>();
        var references = ReadReferences(token);
        foreach (var path in references.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                issues.Add(new StorageIssue("Image manquante", path,
                    "Référence persistante sans fichier de cache."));
        }
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in new[] { FuzeStoragePaths.ImagesDirectory,
                     FuzeStoragePaths.ThumbnailsDirectory })
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*",
                         SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length == 0)
                    {
                        issues.Add(new StorageIssue("Fichier vide", path,
                            "Un téléchargement ou une écriture a probablement été interrompu."));
                        continue;
                    }
                    if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new StorageIssue("Fichier temporaire", path,
                            "Vérifier qu’aucune opération n’utilise encore ce fichier."));
                        continue;
                    }
                    if (!LooksLikeCompleteImage(path))
                    {
                        issues.Add(new StorageIssue("Image potentiellement corrompue",
                            path, "Signature ou terminaison du fichier image invalide."));
                        continue;
                    }
                    if (directory == FuzeStoragePaths.ImagesDirectory &&
                        !references.ContainsKey(path))
                    {
                        issues.Add(new StorageIssue("Image sans référence", path,
                            "Aucune référence persistante trouvée; ne pas supprimer sans aperçu."));
                        UiPerformanceTrace.Event("CACHE_ORPHAN_FOUND",
                            $"file={Path.GetFileName(path)}");
                    }
                    // Hash only small files here; a complete content scan is
                    // intentionally cancellable and avoids huge allocations.
                    if (info.Length <= 32 * 1024 * 1024)
                    {
                        using var stream = File.OpenRead(path);
                        var hash = Convert.ToHexString(SHA256.HashData(stream));
                        var key = $"{info.Length}:{hash}";
                        if (hashes.TryGetValue(key, out var first))
                        {
                            issues.Add(new StorageIssue("Doublon identique", path,
                                $"Même contenu que {first}."));
                            UiPerformanceTrace.Event("CACHE_DUPLICATE_FOUND",
                                $"file={Path.GetFileName(path)}");
                        }
                        else hashes[key] = path;
                    }
                }
                catch (Exception error) when (error is IOException or
                                              UnauthorizedAccessException)
                {
                    issues.Add(new StorageIssue("Fichier illisible", path,
                        error.Message));
                }
            }
        }
        UiPerformanceTrace.Event("CACHE_INTEGRITY_CHECK",
            $"complete issues={issues.Count}");
        return issues;
    }

    private static bool LooksLikeCompleteImage(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp"))
            return true;
        using var stream = File.OpenRead(path);
        if (stream.Length < 16) return false;
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header);
        if (extension is ".jpg" or ".jpeg")
        {
            stream.Seek(-2, SeekOrigin.End);
            Span<byte> tail = stackalloc byte[2];
            stream.ReadExactly(tail);
            return header[0] == 0xFF && header[1] == 0xD8 &&
                   tail[0] == 0xFF && tail[1] == 0xD9;
        }
        if (extension == ".png")
        {
            stream.Seek(-8, SeekOrigin.End);
            Span<byte> tail = stackalloc byte[8];
            stream.ReadExactly(tail);
            return header[0] == 0x89 && header[1] == 0x50 &&
                   tail.SequenceEqual(new byte[] { 0x49, 0x45, 0x4E, 0x44,
                       0xAE, 0x42, 0x60, 0x82 });
        }
        return header[0] == (byte)'R' && header[1] == (byte)'I' &&
               header[2] == (byte)'F' && header[3] == (byte)'F' &&
               header[8] == (byte)'W' && header[9] == (byte)'E' &&
               header[10] == (byte)'B' && header[11] == (byte)'P';
    }

    private sealed record ImageReference(bool Active, bool Manual);

    private static Dictionary<string, ImageReference> ReadReferences(
        CancellationToken token, bool requireComplete = false)
    {
        var result = new Dictionary<string, ImageReference>(
            StringComparer.OrdinalIgnoreCase);
        var incomplete = false;
        var imagesRoot = FuzeStoragePaths.ImagesDirectory.TrimEnd(
            Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        void Add(string? path, bool active, bool manual)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !path.StartsWith(imagesRoot, StringComparison.OrdinalIgnoreCase)) return;
            var previous = result.GetValueOrDefault(path);
            result[path] = new ImageReference(active || previous?.Active == true,
                manual || previous?.Manual == true);
        }
        void Visit(JsonElement element, bool active, bool manual)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: Add(element.GetString(), active, manual); break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                        Visit(property.Value, active, manual);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        Visit(item, active, manual);
                    break;
            }
        }
        using var connection = FuzeCatalogDatabase.OpenConnection();
        var indexedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var indexed = connection.CreateCommand())
        {
            indexed.CommandText = "SELECT DISTINCT file_path FROM library_files;";
            using var reader = indexed.ExecuteReader();
            while (reader.Read()) indexedPaths.Add(reader.GetString(0));
        }
        // A playlist can intentionally retain a media item that is no longer
        // in a visible library. Preserve its existing owned-media protection.
        using (var playlist = connection.CreateCommand())
        {
            playlist.CommandText = "SELECT DISTINCT location FROM playlist_media;";
            using var reader = playlist.ExecuteReader();
            while (reader.Read()) indexedPaths.Add(reader.GetString(0));
        }
        var activePeople = new HashSet<int>();
        using (var cast = connection.CreateCommand())
        {
            cast.CommandText = "SELECT file_path,person_id FROM media_cast;";
            using var reader = cast.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                if (indexedPaths.Contains(path) || File.Exists(path))
                    activePeople.Add(reader.GetInt32(1));
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT file_path,payload FROM media_metadata;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var mediaPath = reader.GetString(0);
                var active = File.Exists(mediaPath) || indexedPaths.Contains(mediaPath);
                try
                {
                    using var json = JsonDocument.Parse(reader.GetString(1));
                    var manual = json.RootElement.TryGetProperty("UserEditedFields",
                        out var edited) && edited.ValueKind == JsonValueKind.Number &&
                        edited.TryGetInt32(out var flags) &&
                        (flags & (int)(TmdbMediaEditedFields.Poster |
                                        TmdbMediaEditedFields.Backdrop)) != 0;
                    Visit(json.RootElement, active, manual);
                    // The cast index can lag behind a newly synchronized
                    // media record. Protect its actors' cached portraits from
                    // cleanup as soon as the authoritative metadata exists.
                    if (active && json.RootElement.TryGetProperty("Cast", out var cast) &&
                        cast.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var actor in cast.EnumerateArray())
                            if (actor.ValueKind == JsonValueKind.Object &&
                                actor.TryGetProperty("TmdbId", out var id) &&
                                id.TryGetInt32(out var personId) && personId > 0)
                                activePeople.Add(personId);
                    }
                }
                catch (JsonException) { incomplete = true; }
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT person_id,payload FROM person_metadata;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var json = JsonDocument.Parse(reader.GetString(1));
                    Visit(json.RootElement, activePeople.Contains(reader.GetInt32(0)),
                        false);
                }
                catch (JsonException) { incomplete = true; }
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT payload FROM custom_playlists;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var json = JsonDocument.Parse(reader.GetString(0));
                    Visit(json.RootElement, active: true, manual: true);
                }
                catch (JsonException) { incomplete = true; }
            }
        }
        var seasonsPath = Path.Combine(MetadataRoot, "tmdb-series-seasons.json");
        if (File.Exists(seasonsPath))
        {
            try
            {
                using var file = File.OpenRead(seasonsPath);
                using var json = JsonDocument.Parse(file);
                Visit(json.RootElement, true, false);
            }
            catch (Exception error) when (error is IOException or
                                          UnauthorizedAccessException or JsonException)
            { incomplete = true; }
        }
        if (incomplete && requireComplete)
            throw new InvalidDataException("Des références d’images sont illisibles. " +
                "Le nettoyage est bloqué pour protéger les images potentiellement utiles.");
        return result;
    }

    internal Task<StorageCleanupPlan> PreviewCleanupAsync(string mode,
        CancellationToken cancellation = default) => scheduler.Schedule(
            "storage.cleanup-preview", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, token => PreviewCleanup(mode, token),
            $"storage.cleanup-preview:{mode}", cancellation);

    private static StorageCleanupPlan PreviewCleanup(string mode, CancellationToken token)
    {
        if (IsWorkerActive())
            throw new InvalidOperationException("Le moteur de synchronisation utilise " +
                "peut-être le cache. Réessayez lorsque FuzeWorker est au repos.");
        if (mode == "quota") return PreviewQuotaCleanup(token);
        var candidates = new List<string>();
        var policy = CacheProfileService.Current;
        var removedTimes = mode == "thumbnails"
            ? new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
            : ReadRemovedArtworkTimes();
        bool RetentionElapsed(string path)
        {
            if (!removedTimes.TryGetValue(path, out var removed))
                return false;
            return policy.DeletedMediaRetentionDays >= 0 &&
                DateTime.UtcNow - removed >=
                TimeSpan.FromDays(policy.DeletedMediaRetentionDays);
        }
        if (mode == "thumbnails")
        {
            if (Directory.Exists(FuzeStoragePaths.ThumbnailsDirectory))
                candidates.AddRange(Directory.EnumerateFiles(
                    FuzeStoragePaths.ThumbnailsDirectory, "*.jpg",
                    SearchOption.AllDirectories).Where(path =>
                    System.Text.RegularExpressions.Regex.IsMatch(
                        Path.GetFileName(path), @"^[0-9A-F]{64}-\d+\.jpg$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                        System.Text.RegularExpressions.RegexOptions.CultureInvariant)));
        }
        else if (Directory.Exists(FuzeStoragePaths.ImagesDirectory))
        {
            var references = ReadReferences(token, requireComplete: true);
            var keepOwned = policy.ProtectOwnedMediaData;
            foreach (var path in Directory.EnumerateFiles(
                         FuzeStoragePaths.ImagesDirectory, "*",
                         SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                if (!IsKnownDownloadedImage(path)) continue;
                var reference = references.GetValueOrDefault(path);
                if (reference?.Manual == true || reference?.Active == true) continue;
                if (mode == "unused" && reference is null && !keepOwned &&
                    (!removedTimes.ContainsKey(path) || RetentionElapsed(path)))
                    candidates.Add(path);
                if (mode == "removed" && RetentionElapsed(path))
                    candidates.Add(path);
            }
        }
        long bytes = 0;
        foreach (var path in candidates)
        {
            token.ThrowIfCancellationRequested();
            try { bytes += new FileInfo(path).Length; }
            catch (IOException) { }
        }
        var name = mode switch
        {
            "thumbnails" => "Miniatures",
            "unused" => "Images sans référence",
            _ => "Images de médias supprimés"
        };
        var plan = new StorageCleanupPlan(name, candidates, bytes,
            mode == "thumbnails" ? "Reconstructibles localement" :
                "Retéléchargeables depuis TMDB; aucune donnée SQL supprimée");
        UiPerformanceTrace.Event("CACHE_CLEANUP_PREVIEW",
            $"mode={mode} count={candidates.Count} bytes={bytes}");
        return plan;
    }

    private static StorageCleanupPlan PreviewQuotaCleanup(CancellationToken token)
    {
        var policy = CacheProfileService.Current;
        if (policy.MaxCacheBytes is not { } maximum)
            return new StorageCleanupPlan("Cache excédentaire", [], 0,
                "Aucune limite de cache n’est configurée");
        var used = CountBytes(FuzeStoragePaths.ImagesDirectory) +
            CountBytes(FuzeStoragePaths.ThumbnailsDirectory);
        if (used <= maximum)
            return new StorageCleanupPlan("Cache excédentaire", [], 0,
                "Le cache respecte déjà la limite");

        var references = ReadReferences(token, requireComplete: true);
        var removedTimes = ReadRemovedArtworkTimes();
        var protectedThumbnails = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        if (policy.ProtectOwnedMediaData)
            foreach (var (path, reference) in references)
            {
                token.ThrowIfCancellationRequested();
                if (!(reference.Active || reference.Manual) || !File.Exists(path))
                    continue;
                foreach (var width in new[] { 256, 512, 1024, 640, 1280 })
                    protectedThumbnails.Add(Path.Combine(
                        FuzeStoragePaths.ThumbnailsDirectory,
                        ThumbnailName(path, width)));
            }
        var candidates = new List<(string Path, long Bytes, DateTime Age)>();
        if (Directory.Exists(FuzeStoragePaths.ThumbnailsDirectory))
            foreach (var path in Directory.EnumerateFiles(
                         FuzeStoragePaths.ThumbnailsDirectory, "*.jpg",
                         SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                if (protectedThumbnails.Contains(path)) continue;
                var file = new FileInfo(path);
                candidates.Add((path, file.Length, file.LastWriteTimeUtc));
            }
        if (Directory.Exists(FuzeStoragePaths.ImagesDirectory))
            foreach (var path in Directory.EnumerateFiles(
                         FuzeStoragePaths.ImagesDirectory, "*",
                         SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                if (!IsKnownDownloadedImage(path)) continue;
                var reference = references.GetValueOrDefault(path);
                if (reference is { Active: true } or { Manual: true }) continue;
                if (removedTimes.TryGetValue(path, out var removed))
                {
                    if (policy.DeletedMediaRetentionDays < 0 ||
                        DateTime.UtcNow - removed < TimeSpan.FromDays(
                            policy.DeletedMediaRetentionDays)) continue;
                }
                else if (reference is not null ||
                         policy.ProtectOwnedMediaData) continue;
                var file = new FileInfo(path);
                candidates.Add((path, file.Length, file.LastWriteTimeUtc));
            }
        var target = (long)(maximum * 0.90d);
        var selected = new List<string>();
        long bytes = 0;
        foreach (var item in candidates.OrderBy(item => item.Age))
        {
            if (used - bytes <= target) break;
            selected.Add(item.Path);
            bytes += item.Bytes;
        }
        return new StorageCleanupPlan("Cache excédentaire", selected,
            bytes, "Miniatures reconstructibles et images retéléchargeables; " +
            "données protégées exclues. Aucun fichier média ni donnée SQL supprimé.");
    }

    private static Dictionary<string, DateTime> ReadRemovedArtworkTimes()
    {
        var result = new Dictionary<string, DateTime>(
            StringComparer.OrdinalIgnoreCase);
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT image_path,removed_ticks FROM cache_removed_artwork;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var ticks = reader.GetInt64(1);
            if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                continue;
            result[reader.GetString(0)] = new DateTime(ticks, DateTimeKind.Utc);
        }
        return result;
    }

    private static bool IsKnownDownloadedImage(string path)
    {
        var name = Path.GetFileName(path);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name,
                @"-w\d+\.(jpg|jpeg|png|webp)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return false;
        return name.StartsWith("person-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("movie-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("tv-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("season-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("episode-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("poster-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("backdrop-", StringComparison.OrdinalIgnoreCase);
    }

    internal Task<int> ApplyCleanupAsync(StorageCleanupPlan preview,
        string mode, CancellationToken cancellation = default) =>
        scheduler.Schedule("storage.cleanup", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, token =>
            {
                UiPerformanceTrace.Event("CACHE_CLEANUP_START",
                    $"mode={mode} count={preview.Files.Count}");
                // Re-evaluate authority immediately before deletion. An old
                // preview must never remove an image newly referenced by SQL.
                var fresh = PreviewCleanup(mode, token).Files.ToHashSet(
                    StringComparer.OrdinalIgnoreCase);
                var deleted = 0;
                foreach (var path in preview.Files)
                {
                    token.ThrowIfCancellationRequested();
                    if (!fresh.Contains(path) || !File.Exists(path)) continue;
                    try { File.Delete(path); deleted++; }
                    catch (Exception error) when (error is IOException or
                                                  UnauthorizedAccessException)
                    {
                        UiPerformanceTrace.Event("CACHE_CLEANUP_FAILED",
                            $"file={Path.GetFileName(path)} error={error.Message}");
                    }
                }
                UiPerformanceTrace.Event("CACHE_CLEANUP_COMPLETE",
                    $"mode={mode} deleted={deleted}");
                InvalidateAnalysis();
                CacheQuotaService.Invalidate();
                return deleted;
            }, cancellationToken: cancellation);

    internal async Task RebuildThumbnailsAsync(CancellationToken cancellation = default)
    {
        UiPerformanceTrace.Event("THUMBNAIL_REBUILD_START", null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var operation = scheduler.BeginOperation(
            $"storage:thumbnail-rebuild:{Guid.NewGuid():N}",
            "storage.thumbnail-rebuild", "Reconstruction des miniatures",
            BackgroundWorkPriority.Maintenance, cancel: linked.Cancel,
            element: BackgroundTaskElementResolver.System("thumbnails", "Miniatures"));
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(BackgroundTaskElementResolver.System("thumbnails", "Miniatures"));
        try
        {
            var snapshot = await scheduler.Schedule("storage.thumbnail-sources",
                BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
                token => repository.Load().Values.ToArray(),
                cancellationToken: linked.Token);
            for (var index = 0; index < snapshot.Length; index += 40)
            {
                linked.Token.ThrowIfCancellationRequested();
                var batch = snapshot.Skip(index).Take(40).ToArray();
                await scheduler.Schedule("storage.thumbnail-batch",
                    BackgroundWorkPriority.Maintenance, BackgroundResource.Image,
                    token => LibraryThumbnailStore.PrepareMetadata(batch,
                        cancellationToken: token), cancellationToken: linked.Token);
                operation.Report("Images locales", Math.Min(index + batch.Length,
                    snapshot.Length), snapshot.Length);
            }
            operation.Complete();
            InvalidateAnalysis();
            UiPerformanceTrace.Event("THUMBNAIL_REBUILD_COMPLETE",
                $"media={snapshot.Length}");
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        { operation.Cancelled(); throw; }
        catch (Exception error)
        { operation.Fail(error.Message); throw; }
    }
}
