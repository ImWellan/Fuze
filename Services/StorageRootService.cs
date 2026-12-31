using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal enum StorageMode { AppData, Portable, Custom }

internal sealed class StorageLocation
{
    public int Version { get; set; } = 1;
    public StorageMode Mode { get; set; }
    public string CustomRoot { get; set; } = "";
    public string LastPortableRoot { get; set; } = "";
}

internal sealed class StorageMigrationJournal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceRoot { get; set; } = "";
    public string SourceCacheRoot { get; set; } = "";
    public string TargetRoot { get; set; } = "";
    public string StageRoot { get; set; } = "";
    public string PreviousTargetRoot { get; set; } = "";
    public StorageMode TargetMode { get; set; }
    public string Stage { get; set; } = "Preparing";
    public long FilesCopied { get; set; }
    public long BytesCopied { get; set; }
}

/// <summary>
/// Resolves every durable Fuse path before the database or settings are opened.
/// Only the tiny bootstrap remains in AppData for a custom installation; the
/// portable marker travels beside Fuse.exe and contains no machine-bound root.
/// Data migrations are copy/verify/promote transactions. Sources are never
/// removed automatically.
/// </summary>
internal static class StorageRootService
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName,
        out ulong freeBytesAvailable, out ulong totalBytes,
        out ulong totalFreeBytes);
    private static readonly object Gate = new();
    private static StorageLocation? _location;
    private static string? _root;

    internal static string InstallRoot { get; } = FindInstallRoot();
    internal static string AppDataRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fuze");
    internal static string PortableRoot => Path.Combine(InstallRoot, "FuseData");
    internal static string BootstrapPath => Path.Combine(AppDataRoot, "storage-location.json");
    internal static string PortableMarkerPath => Path.Combine(InstallRoot, "fuse-portable.json");
    // Sibling of the AppData data directory: moving AppData itself must not
    // move the transaction journal out from under the startup resolver.
    internal static string MigrationPath => AppDataRoot + ".storage-migration.pending.json";

    internal static StorageMode Mode { get { EnsureResolved(); return _location!.Mode; } }
    internal static string Root { get { EnsureResolved(); return _root!; } }
    internal static string MetadataRoot => Path.Combine(Root, "metadata");
    internal static string ConfigRoot => Path.Combine(Root, "Config");
    internal static string LogsRoot => Path.Combine(Root, "Logs");
    internal static string BackupsRoot => Path.Combine(Root, "backups");
    internal static string HomeRoot => Path.Combine(Root, "home");
    internal static string HealthRoot => Path.Combine(Root, "health-center");
    internal static string PathInRoot(params string[] parts) =>
        Path.Combine([Root, .. parts]);

    private static string FindInstallRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 6;
             directory = directory.Parent, depth++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Fuze.exe")))
                return directory.FullName;
        }
        return Path.GetFullPath(AppContext.BaseDirectory);
    }

    private static void EnsureResolved()
    {
        if (_root is not null) return;
        lock (Gate)
        {
            if (_root is not null) return;
            var portable = ReadLocation(PortableMarkerPath);
            var location = portable?.Mode == StorageMode.Portable
                ? portable : ReadLocation(BootstrapPath) ?? new StorageLocation();
            var root = Resolve(location);
            if (location.Mode != StorageMode.AppData && !Directory.Exists(root))
                throw new IOException("L’emplacement des données Fuze est indisponible : " + root);
            if (location.Mode != StorageMode.AppData &&
                !File.Exists(Path.Combine(root, "storage-root.json")) &&
                !File.Exists(Path.Combine(root, "session.json")) &&
                !File.Exists(Path.Combine(root, "metadata", "fuze-catalog.db")))
                throw new IOException("Le dossier de données Fuze ne contient pas son catalogue : " + root);
            _location = location;
            _root = root;
        }
        Log("STORAGE_ROOT_DETECTED", $"mode={_location!.Mode} root={_root}");
        if (_location.Mode == StorageMode.Portable)
            Log("PORTABLE_MODE_DETECTED", _root!);
    }

    private static StorageLocation? ReadLocation(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var value = JsonSerializer.Deserialize<StorageLocation>(File.ReadAllText(path));
            return value is { Version: 1 } && Enum.IsDefined(value.Mode)
                ? value : throw new InvalidDataException("Configuration du stockage invalide : " + path);
        }
        catch (Exception error) when (error is JsonException or UnauthorizedAccessException)
        { throw new InvalidDataException("Configuration du stockage illisible : " + path, error); }
    }

    private static string Resolve(StorageLocation location) => location.Mode switch
    {
        StorageMode.AppData => AppDataRoot,
        StorageMode.Portable => PortableRoot,
        StorageMode.Custom when !string.IsNullOrWhiteSpace(location.CustomRoot) &&
            Path.IsPathFullyQualified(location.CustomRoot) =>
            Path.GetFullPath(location.CustomRoot),
        _ => throw new InvalidDataException("Emplacement personnalisé invalide.")
    };

    internal static string ResolveCachePreference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return MetadataRoot;
        return Path.IsPathFullyQualified(value)
            ? Path.GetFullPath(value) : Path.GetFullPath(Path.Combine(Root, value));
    }

    internal static string PersistCachePreference(string absolute)
    {
        var full = Path.GetFullPath(absolute);
        var relative = Path.GetRelativePath(Root, full);
        return relative == "." || (!relative.StartsWith(".." + Path.DirectorySeparatorChar,
                   StringComparison.Ordinal) && relative != ".." &&
                   !Path.IsPathFullyQualified(relative)) ? relative : full;
    }

    internal static string? PendingDescription
    {
        get
        {
            if (!File.Exists(MigrationPath)) return null;
            try
            {
                var journal = ReadJournal();
                return journal is null ? null :
                    $"Migration {journal.Stage} : {journal.SourceRoot} → {journal.TargetRoot}";
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException)
            { return "Journal de migration illisible; l’ancien stockage est conservé."; }
        }
    }

    private static StorageMigrationJournal? ReadJournal()
    {
        if (!File.Exists(MigrationPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<StorageMigrationJournal>(File.ReadAllText(MigrationPath))
                ?? throw new InvalidDataException("Journal de migration du stockage illisible.");
        }
        catch (JsonException error)
        { throw new InvalidDataException("Journal de migration du stockage illisible.", error); }
    }

    private static void SaveJournal(StorageMigrationJournal journal) =>
        WriteAtomic(MigrationPath, JsonSerializer.Serialize(journal));

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            File.WriteAllText(temporary, content, new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async Task PrepareMigrationAsync(StorageMode mode,
        string? requestedCustomRoot, BackgroundTaskScheduler scheduler,
        IProgress<string>? progress, CancellationToken cancellation)
    {
        if (mode == StorageMode.Custom && string.IsNullOrWhiteSpace(requestedCustomRoot))
            throw new ArgumentException("Choisissez un dossier de stockage.");
        var location = new StorageLocation { Mode = mode,
            CustomRoot = requestedCustomRoot ?? "" };
        var target = Resolve(location).TrimEnd(Path.DirectorySeparatorChar);
        var source = Root.TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(Path.Combine(source, "cache-move.pending.json")))
            throw new InvalidOperationException("Finalisez d’abord le déplacement du cache en attente.");
        ValidateDestination(source, target, mode);
        if (File.Exists(MigrationPath))
            throw new InvalidOperationException("Une migration du stockage est déjà en attente.");
        var journal = new StorageMigrationJournal
        {
            SourceRoot = source,
            SourceCacheRoot = FuzeStoragePaths.CacheRoot,
            TargetRoot = target,
            TargetMode = mode,
            StageRoot = target + ".fuze-pending-" + Guid.NewGuid().ToString("N")
        };
        journal.PreviousTargetRoot = target + ".fuze-previous-" + journal.Id;
        Directory.CreateDirectory(journal.StageRoot);
        SaveJournal(journal);
        Log("STORAGE_MIGRATION_START", $"from={source} to={target} mode={mode}");
        var operation = scheduler.BeginOperation("storage:migrate:" + journal.Id,
            "storage.root-migration", "Déplacement des données Fuze",
            BackgroundWorkPriority.UserSynchronization, isCritical: true,
            element: BackgroundTaskElementResolver.System("storage", "Gestion du stockage"));
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(BackgroundTaskElementResolver.System("storage", "Gestion du stockage"));
        try
        {
            progress?.Report("Copie et vérification des données…");
            await scheduler.Schedule("storage.root-migration:" + journal.Id,
                BackgroundWorkPriority.UserSynchronization, BackgroundResource.Disk,
                token => CopyTree(journal, operation, progress, token,
                    finalPass: false),
                cancellationToken: cancellation);
            journal.Stage = "SwitchPending";
            SaveJournal(journal);
            operation.Complete();
            progress?.Report("Copie préparée. Fermez puis relancez Fuze pour finaliser le basculement.");
        }
        catch (OperationCanceledException)
        {
            operation.Cancelled();
            AbortPendingMigration();
            Log("STORAGE_MIGRATION_ROLLBACK", "preparation cancelled; source preserved");
            throw;
        }
        catch (Exception error)
        {
            journal.Stage = "Failed";
            SaveJournal(journal);
            operation.Fail(error.Message);
            Log("STORAGE_MIGRATION_FAILED", error.ToString());
            throw;
        }
    }

    private static void ValidateDestination(string source, string target, StorageMode mode)
    {
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(source + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(target + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(target, Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choisissez un dossier dédié, distinct du stockage actuel.");
        if (mode != StorageMode.AppData && Directory.Exists(target) &&
            Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("Le dossier cible doit être vide pour éviter tout écrasement.");
        if (Directory.Exists(target) &&
            new DirectoryInfo(target).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Le dossier cible ne doit pas être un lien symbolique.");
        var parent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(parent);
        var probe = Path.Combine(parent, ".fuze-write-probe-" + Guid.NewGuid().ToString("N"));
        try { File.WriteAllText(probe, "probe"); }
        finally { if (File.Exists(probe)) File.Delete(probe); }
        if (mode == StorageMode.Portable)
        {
            var markerProbe = PortableMarkerPath + ".probe";
            try { File.WriteAllText(markerProbe, "probe"); }
            finally { if (File.Exists(markerProbe)) File.Delete(markerProbe); }
        }
        var sourceBytes = Directory.Exists(source)
            ? Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length) : 0;
        if (!IsWithin(source, FuzeStoragePaths.CacheRoot) &&
            Directory.Exists(FuzeStoragePaths.CacheRoot))
            sourceBytes += Directory.EnumerateFiles(FuzeStoragePaths.CacheRoot,
                "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
        var free = GetAvailableBytes(parent);
        if (free < sourceBytes + Math.Max(sourceBytes / 10, 256L * 1024 * 1024))
            throw new IOException("Espace libre insuffisant pour copier et valider les données Fuze.");
    }

    private static long GetAvailableBytes(string directory)
    {
        if (!GetDiskFreeSpaceEx(directory, out var available, out _, out _))
            throw new IOException("Impossible de vérifier l’espace libre du dossier cible.");
        return available > long.MaxValue ? long.MaxValue : (long)available;
    }

    private static bool IsWithin(string parent, string child)
    {
        var root = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(child);
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyTree(StorageMigrationJournal journal,
        BackgroundTaskScheduler.OperationHandle? operation,
        IProgress<string>? progress, CancellationToken cancellation,
        bool finalPass)
    {
        RejectReparseDirectories(journal.SourceRoot);
        if (!IsWithin(journal.SourceRoot, journal.SourceCacheRoot))
            RejectReparseDirectories(journal.SourceCacheRoot);
        var files = Directory.Exists(journal.SourceRoot)
            ? Directory.EnumerateFiles(journal.SourceRoot, "*", SearchOption.AllDirectories)
                .Where(path => !IsTransient(path) &&
                    !Path.GetFileName(path).StartsWith("fuze-catalog.db", StringComparison.OrdinalIgnoreCase) &&
                    (finalPass || (!IsWithin(Path.Combine(journal.SourceRoot, "Logs"), path) &&
                        !path.EndsWith(".log", StringComparison.OrdinalIgnoreCase))) &&
                    !string.Equals(path, MigrationPath, StringComparison.OrdinalIgnoreCase))
                .ToArray() : [];
        var externalCacheFiles = !IsWithin(journal.SourceRoot, journal.SourceCacheRoot) &&
                                 Directory.Exists(journal.SourceCacheRoot)
            ? Directory.EnumerateFiles(journal.SourceCacheRoot, "*", SearchOption.AllDirectories)
                .Where(path => !IsTransient(path)).ToArray() : [];
        var totalFiles = files.Length + externalCacheFiles.Length;
        var totalBytes = files.Concat(externalCacheFiles)
            .Sum(path => new FileInfo(path).Length);
        long bytes = 0;
        long copied = 0;
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in files)
        {
            cancellation.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(journal.SourceRoot, source);
            expected.Add(relative);
            try { CopyVerified(source, Path.Combine(journal.StageRoot, relative)); }
            catch (IOException) when (!finalPass)
            { continue; /* The final offline pass recopies this active file. */ }
            copied++;
            bytes += new FileInfo(source).Length;
            if (copied % 50 == 0 || copied == totalFiles)
            {
                operation?.Report("Copie", copied, totalFiles);
                progress?.Report($"Copie : {copied:N0} / {totalFiles:N0} fichiers, " +
                    $"{bytes / 1048576d:N1} / {totalBytes / 1048576d:N1} Mo");
                Log("STORAGE_MIGRATION_PROGRESS", $"files={copied} total={totalFiles} bytes={bytes} remaining={totalBytes - bytes}");
            }
        }
        if (externalCacheFiles.Length > 0)
        {
            foreach (var source in externalCacheFiles)
            {
                cancellation.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(journal.SourceCacheRoot, source);
                expected.Add(Path.Combine("metadata", relative));
                try { CopyVerified(source, Path.Combine(journal.StageRoot, "metadata", relative)); }
                catch (IOException) when (!finalPass)
                { continue; }
                copied++;
                bytes += new FileInfo(source).Length;
                if (copied % 50 == 0 || copied == totalFiles)
                {
                    operation?.Report("Copie", copied, totalFiles);
                    progress?.Report($"Copie : {copied:N0} / {totalFiles:N0} fichiers, " +
                        $"{bytes / 1048576d:N1} / {totalBytes / 1048576d:N1} Mo");
                }
            }
        }
        journal.FilesCopied = copied;
        journal.BytesCopied = bytes;
        // A resumed pre-copy must not resurrect files removed from the source
        // after the first pass. Only our owned staging directory is pruned.
        expected.Add(Path.Combine("metadata", "fuze-catalog.db"));
        foreach (var staged in Directory.EnumerateFiles(journal.StageRoot, "*",
                     SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(journal.StageRoot, staged);
            if (!expected.Contains(relative) && !IsTransient(staged)) File.Delete(staged);
        }
        BackupDatabase(journal.SourceRoot, journal.StageRoot);
        operation?.Report("Validation", copied, copied);
        progress?.Report($"{copied:N0} fichiers vérifiés; base SQL copiée de façon cohérente.");
    }

    private static bool IsTransient(string path) =>
        path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase);

    private static void RejectReparseDirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var directory = queue.Dequeue();
            if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Lien symbolique dans les données Fuze : " + directory);
            foreach (var child in Directory.EnumerateDirectories(directory)) queue.Enqueue(child);
        }
    }

    private static void CopyVerified(string source, string target)
    {
        var info = new FileInfo(source);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Lien symbolique dans les données Fuze : " + source);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target) && new FileInfo(target).Length == info.Length &&
            HashEqual(source, target)) return;
        var temporary = target + ".copy-pending";
        try
        {
            File.Copy(source, temporary, true);
            File.SetLastWriteTimeUtc(temporary, info.LastWriteTimeUtc);
            if (!HashEqual(source, temporary))
                throw new IOException("Copie non vérifiée : " + source);
            File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool HashEqual(string first, string second)
    {
        using var left = File.OpenRead(first);
        using var right = File.OpenRead(second);
        return SHA256.HashData(left).SequenceEqual(SHA256.HashData(right));
    }

    private static void BackupDatabase(string sourceRoot, string stageRoot)
    {
        var source = Path.Combine(sourceRoot, "metadata", "fuze-catalog.db");
        if (!File.Exists(source)) return;
        var target = Path.Combine(stageRoot, "metadata", "fuze-catalog.db");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".copy-pending";
        try
        {
            using var input = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            using var output = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = temporary, Mode = SqliteOpenMode.ReadWriteCreate,
              Pooling = false }.ToString());
            input.Open();
            output.Open();
            input.BackupDatabase(output);
            using var check = output.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("La copie SQL n’a pas passé quick_check.");
            output.Close();
            File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Called by the UI before any catalog, session or worker starts.</summary>
    internal static void CompletePendingMigration()
    {
        var journal = ReadJournal();
        if (journal is null) { EnsureResolved(); RebasePortableIfMoved(); return; }
        if (!IsOwnedStage(journal))
            throw new InvalidDataException("Journal de migration : dossier temporaire invalide.");
        var promotedMarker = Path.Combine(journal.TargetRoot,
            ".fuze-migration-owner.json");
        if (journal.Stage is not ("Promoted" or "Committed") &&
            File.Exists(promotedMarker) &&
            string.Equals(File.ReadAllText(promotedMarker), journal.Id,
                StringComparison.Ordinal))
        {
            journal.Stage = "Promoted";
            SaveJournal(journal);
        }
        EnsureResolved();
        if (!string.Equals(Root, journal.SourceRoot, StringComparison.OrdinalIgnoreCase) &&
            journal.Stage is not ("Promoted" or "Committed"))
            throw new InvalidDataException("La source de migration ne correspond plus au stockage actif.");
        if (journal.Stage is not ("Preparing" or "Copying" or "SwitchPending" or "Failed" or "Validating" or "Promoted" or "Committed"))
            throw new InvalidDataException("Étape de migration inconnue : " + journal.Stage);
        StopLibraryHost();
        if (Process.GetProcessesByName("FuzeWorker").Length > 0)
            throw new IOException("Le moteur de synchronisation est encore actif; migration reportée.");
        // The library host auto-starts with Windows. Hold its own mutex while
        // we take the final consistent copy so it cannot reopen the old SQL.
        using var hostMutex = new Mutex(false, "Local\\Fuze.Library.Host.v1");
        var ownsHostMutex = false;
        try { ownsHostMutex = hostMutex.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { ownsHostMutex = true; }
        if (!ownsHostMutex)
            throw new IOException("Le moteur de bibliothèque s’est relancé; migration reportée.");
        try
        {
            if (journal.Stage is not ("Promoted" or "Committed"))
            {
                journal.Stage = "Copying";
                SaveJournal(journal);
                CopyTree(journal, null, null, CancellationToken.None,
                    finalPass: true);
                journal.Stage = "Validating";
                SaveJournal(journal);
                RebaseFiles(journal.StageRoot, journal.SourceRoot, journal.TargetRoot,
                    journal.SourceCacheRoot);
                WriteAtomic(Path.Combine(journal.StageRoot, "storage-root.json"),
                    JsonSerializer.Serialize(new { Version = 1, journal.Id }));
                ValidateStage(journal.StageRoot, journal.SourceRoot);
                Log("STORAGE_MIGRATION_VALIDATION", $"files={journal.FilesCopied} bytes={journal.BytesCopied}");
                if (Directory.Exists(journal.TargetRoot) &&
                    Directory.EnumerateFileSystemEntries(journal.TargetRoot).Any())
                {
                    if (journal.TargetMode != StorageMode.AppData ||
                        Directory.Exists(journal.PreviousTargetRoot))
                        throw new IOException("Le dossier cible contient des données concurrentes.");
                    Directory.Move(journal.TargetRoot, journal.PreviousTargetRoot);
                }
                else if (Directory.Exists(journal.TargetRoot))
                    Directory.Delete(journal.TargetRoot);
                WriteAtomic(Path.Combine(journal.StageRoot,
                    ".fuze-migration-owner.json"), journal.Id);
                Directory.Move(journal.StageRoot, journal.TargetRoot);
                journal.Stage = "Promoted";
                SaveJournal(journal);
            }
            ValidateStage(journal.TargetRoot, journal.SourceRoot);
            CommitLocation(journal.TargetMode, journal.TargetRoot);
            journal.Stage = "Committed";
            SaveJournal(journal);
            File.Delete(MigrationPath);
            if (File.Exists(promotedMarker)) File.Delete(promotedMarker);
            lock (Gate) { _root = null; _location = null; }
            EnsureResolved();
            Log("STORAGE_MIGRATION_COMMITTED", journal.TargetRoot);
            Log("STORAGE_MODE_CHANGED", journal.TargetMode.ToString());
            Log("STORAGE_OLD_COPY_CLEANUP", "deferred; source preserved=" + journal.SourceRoot);
        }
        catch (Exception error)
        {
            if (journal.Stage is not ("Promoted" or "Committed"))
                journal.Stage = "Failed";
            SaveJournal(journal);
            Log("STORAGE_MIGRATION_FAILED", error.ToString());
            throw;
        }
        finally { hostMutex.ReleaseMutex(); }
        RebasePortableIfMoved();
    }

    private static bool IsOwnedStage(StorageMigrationJournal journal) =>
        journal.StageRoot.StartsWith(journal.TargetRoot + ".fuze-pending-",
            StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetDirectoryName(journal.StageRoot),
            Path.GetDirectoryName(journal.TargetRoot), StringComparison.OrdinalIgnoreCase);

    private static void StopLibraryHost()
    {
        var host = Path.Combine(InstallRoot, "Runtime", "FuzeLibrary", "FuzeLibrary.exe");
        if (!File.Exists(host)) return;
        using var process = Process.Start(new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(host)!,
            ArgumentList = { "--shutdown" }
        });
        if (process is not null && !process.WaitForExit(10000))
            throw new IOException("Le moteur de bibliothèque n’a pas terminé; migration reportée.");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var active = Process.GetProcessesByName("FuzeLibrary");
            try
            {
                if (!active.Any(candidate =>
                    string.Equals(candidate.MainModule?.FileName, host,
                        StringComparison.OrdinalIgnoreCase))) return;
            }
            finally { foreach (var candidate in active) candidate.Dispose(); }
            Thread.Sleep(100);
        }
        throw new IOException("Le moteur de bibliothèque utilise encore les anciennes données.");
    }

    private static void ValidateStage(string stage, string source)
    {
        var sourceDb = Path.Combine(source, "metadata", "fuze-catalog.db");
        var stagedDb = Path.Combine(stage, "metadata", "fuze-catalog.db");
        if (File.Exists(sourceDb) && !File.Exists(stagedDb))
            throw new InvalidDataException("La base SQL manque dans la nouvelle copie.");
        if (File.Exists(stagedDb))
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = stagedDb, Mode = SqliteOpenMode.ReadOnly,
              Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check;";
            if (!string.Equals(command.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("La nouvelle base SQL est illisible.");
        }
        foreach (var critical in new[] { "session.json", "storage-preferences.json",
                     "backup-preferences.json" })
            if (File.Exists(Path.Combine(source, critical)) &&
                !File.Exists(Path.Combine(stage, critical)))
                throw new InvalidDataException("Configuration manquante : " + critical);
        var sourceCount = Directory.Exists(source)
            ? Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Count(path => !IsTransient(path) &&
                    !Path.GetFileName(path).StartsWith("fuze-catalog.db", StringComparison.OrdinalIgnoreCase)) : 0;
        var stageCount = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Count();
        if (stageCount < sourceCount)
            throw new InvalidDataException("La copie contient moins de fichiers que la source.");
    }

    private static void CommitLocation(StorageMode mode, string target)
    {
        var location = new StorageLocation
        {
            Mode = mode,
            CustomRoot = mode == StorageMode.Custom ? target : "",
            LastPortableRoot = mode == StorageMode.Portable ? target : ""
        };
        if (mode == StorageMode.Portable)
        {
            WriteAtomic(PortableMarkerPath, JsonSerializer.Serialize(location));
            if (File.Exists(BootstrapPath)) File.Delete(BootstrapPath);
        }
        else
        {
            if (File.Exists(PortableMarkerPath))
                WriteAtomic(PortableMarkerPath, JsonSerializer.Serialize(location));
            WriteAtomic(BootstrapPath, JsonSerializer.Serialize(location));
            if (File.Exists(PortableMarkerPath)) File.Delete(PortableMarkerPath);
        }
    }

    private static void RebasePortableIfMoved()
    {
        if (Mode != StorageMode.Portable) return;
        var previous = _location!.LastPortableRoot;
        if (string.IsNullOrWhiteSpace(previous) ||
            string.Equals(previous, Root, StringComparison.OrdinalIgnoreCase)) return;
        var database = Path.Combine(Root, "metadata", "fuze-catalog.db");
        var safetyRoot = Path.Combine(Root, ".portable-rebase-safety");
        if (File.Exists(database)) BackupDatabase(Root, safetyRoot);
        var savedJson = new List<(string Source, string Backup)>();
        foreach (var source in Directory.EnumerateFiles(Root, "*.json",
                     SearchOption.AllDirectories).Where(path =>
                         !IsWithin(safetyRoot, path)))
        {
            var backup = Path.Combine(safetyRoot, "json",
                Path.GetRelativePath(Root, source));
            CopyVerified(source, backup);
            savedJson.Add((source, backup));
        }
        try
        {
            RebaseFiles(Root, previous, Root, ReadCachedRoot(Root, previous));
            ValidateStage(Root, Root);
            _location.LastPortableRoot = Root;
            WriteAtomic(PortableMarkerPath, JsonSerializer.Serialize(_location));
            Log("PORTABLE_MODE_DETECTED", $"rebase={previous} -> {Root}");
        }
        catch
        {
            var backup = Path.Combine(safetyRoot, "metadata", "fuze-catalog.db");
            if (File.Exists(backup) && File.Exists(database)) File.Copy(backup, database, true);
            foreach (var (source, saved) in savedJson)
                if (File.Exists(saved)) File.Copy(saved, source, true);
            throw;
        }
        try
        {
            if (Directory.Exists(safetyRoot) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(safetyRoot)),
                    Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(safetyRoot) == ".portable-rebase-safety")
                Directory.Delete(safetyRoot, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Log("STORAGE_OLD_COPY_CLEANUP", "portable safety retained=" + error.Message); }
    }

    private static string ReadCachedRoot(string dataRoot, string previousRoot)
    {
        var path = Path.Combine(dataRoot, "storage-preferences.json");
        if (!File.Exists(path)) return Path.Combine(previousRoot, "metadata");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("CacheRoot", out var property) ||
                property.ValueKind != JsonValueKind.String)
                return Path.Combine(previousRoot, "metadata");
            var value = property.GetString();
            if (string.IsNullOrWhiteSpace(value)) return Path.Combine(previousRoot, "metadata");
            return Path.IsPathFullyQualified(value) ? Path.GetFullPath(value) :
                Path.GetFullPath(Path.Combine(previousRoot, value));
        }
        catch (Exception error) when (error is IOException or JsonException or
                                      ArgumentException or NotSupportedException)
        { return Path.Combine(previousRoot, "metadata"); }
    }

    private static void RebaseFiles(string stageRoot, string oldRoot,
        string newRoot, string oldCacheRoot)
    {
        var replacements = new List<(string Old, string New)>
        {
            (oldRoot, newRoot)
        };
        if (!IsWithin(oldRoot, oldCacheRoot))
            replacements.Add((oldCacheRoot, Path.Combine(newRoot, "metadata")));
        foreach (var file in Directory.EnumerateFiles(stageRoot, "*.json",
                     SearchOption.AllDirectories).Where(path =>
                         !path.Contains(".portable-rebase-safety", StringComparison.OrdinalIgnoreCase)))
        {
            var value = File.ReadAllText(file);
            foreach (var replacement in replacements)
            {
                value = value.Replace(replacement.Old, replacement.New,
                    StringComparison.OrdinalIgnoreCase);
                value = value.Replace(JsonSerializer.Serialize(replacement.Old)[1..^1],
                    JsonSerializer.Serialize(replacement.New)[1..^1],
                    StringComparison.OrdinalIgnoreCase);
            }
            if (Path.GetFileName(file).Equals("storage-preferences.json",
                    StringComparison.OrdinalIgnoreCase))
            {
                var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(value)!;
                var relativeCache = IsWithin(oldRoot, oldCacheRoot)
                    ? Path.GetRelativePath(oldRoot, oldCacheRoot) : "metadata";
                values["CacheRoot"] = JsonSerializer.SerializeToElement(relativeCache);
                value = JsonSerializer.Serialize(values);
            }
            WriteAtomic(file, value);
        }
        var database = Path.Combine(stageRoot, "metadata", "fuze-catalog.db");
        if (File.Exists(database)) RebaseDatabase(database, replacements);
        var cacheRelative = IsWithin(oldRoot, oldCacheRoot)
            ? Path.GetRelativePath(oldRoot, oldCacheRoot) : "metadata";
        RehashThumbnails(Path.Combine(stageRoot, cacheRelative), oldCacheRoot,
            Path.Combine(newRoot, cacheRelative));
    }

    private static void RebaseDatabase(string database,
        IReadOnlyList<(string Old, string New)> replacements)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = database, Mode = SqliteOpenMode.ReadWrite,
          Pooling = false }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var tables = connection.CreateCommand();
        tables.Transaction = transaction;
        tables.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
        var names = new List<string>();
        using (var reader = tables.ExecuteReader())
            while (reader.Read()) names.Add(reader.GetString(0));
        foreach (var table in names)
        {
            using var columns = connection.CreateCommand();
            columns.Transaction = transaction;
            columns.CommandText = "PRAGMA table_info(\"" + table.Replace("\"", "\"\"") + "\");";
            var textColumns = new List<string>();
            using (var reader = columns.ExecuteReader())
                while (reader.Read())
                    if (reader.GetString(2).Contains("TEXT", StringComparison.OrdinalIgnoreCase) &&
                        reader.GetInt32(5) == 0)
                        textColumns.Add(reader.GetString(1));
            foreach (var column in textColumns)
            foreach (var replacement in replacements)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = $"UPDATE \"{table.Replace("\"", "\"\"")}\" SET " +
                    $"\"{column.Replace("\"", "\"\"")}\"=REPLACE(REPLACE(" +
                    $"\"{column.Replace("\"", "\"\"")}\",$escaped_old,$escaped_new),$old,$new) " +
                    $"WHERE INSTR(\"{column.Replace("\"", "\"\"")}\",$old)>0 OR " +
                    $"INSTR(\"{column.Replace("\"", "\"\"")}\",$escaped_old)>0;";
                update.Parameters.AddWithValue("$old", replacement.Old);
                update.Parameters.AddWithValue("$new", replacement.New);
                update.Parameters.AddWithValue("$escaped_old", JsonSerializer.Serialize(replacement.Old)[1..^1]);
                update.Parameters.AddWithValue("$escaped_new", JsonSerializer.Serialize(replacement.New)[1..^1]);
                update.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    private static void RehashThumbnails(string stagedCacheRoot, string oldCacheRoot,
        string newCacheRoot)
    {
        var images = Path.Combine(stagedCacheRoot, "images");
        var thumbnails = Path.Combine(stagedCacheRoot, "thumbnails");
        if (!Directory.Exists(images) || !Directory.Exists(thumbnails)) return;
        foreach (var image in Directory.EnumerateFiles(images, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(images, image);
            var oldPath = Path.Combine(oldCacheRoot, "images", relative);
            var newPath = Path.Combine(newCacheRoot, "images", relative);
            var ticks = File.GetLastWriteTimeUtc(image).Ticks;
            foreach (var width in new[] { 256, 512, 1024, 640, 1280 })
            {
                static string Name(string path, long ticks, int width) =>
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                        $"{Path.GetFullPath(path).ToUpperInvariant()}|{ticks}|{width}"))) +
                    $"-{width}.jpg";
                var previous = Path.Combine(thumbnails, Name(oldPath, ticks, width));
                var next = Path.Combine(thumbnails, Name(newPath, ticks, width));
                if (File.Exists(previous) && !File.Exists(next)) File.Move(previous, next);
            }
        }
    }

    private static void Log(string name, string details)
    {
        try
        {
            Directory.CreateDirectory(LogsRoot);
            File.AppendAllText(Path.Combine(LogsRoot, "storage-migration.log"),
                $"{DateTime.UtcNow:O} {name} {details}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* Diagnostic failure must not overwrite a valid migration. */ }
    }

    internal static void RetryResolution()
    {
        lock (Gate) { _root = null; _location = null; }
        EnsureResolved();
    }

    internal static void AbortPendingMigration()
    {
        StorageMigrationJournal? journal;
        try { journal = ReadJournal(); }
        catch (InvalidDataException)
        {
            EnsureResolved();
            var isolated = MigrationPath + ".invalid." +
                DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            File.Move(MigrationPath, isolated);
            Log("STORAGE_MIGRATION_ROLLBACK", "invalid journal isolated=" + isolated);
            return;
        }
        if (journal is null) return;
        if (journal.Stage is "Promoted" or "Committed")
            throw new InvalidOperationException("Le nouvel emplacement est déjà actif; annulation automatique impossible.");
        if (!IsOwnedStage(journal))
            throw new InvalidDataException("Dossier temporaire de migration inattendu.");
        if (!Directory.Exists(journal.SourceRoot))
            throw new IOException("L’ancien emplacement est indisponible; annulation refusée.");
        // Only the owned, incomplete staging copy is discarded. The old data
        // and any pre-existing target are left untouched.
        if (Directory.Exists(journal.StageRoot))
            Directory.Delete(journal.StageRoot, recursive: true);
        File.Delete(MigrationPath);
        Log("STORAGE_MIGRATION_ROLLBACK", "old root preserved=" + journal.SourceRoot);
    }

    internal static void ReconnectExisting(string selectedRoot)
    {
        var root = Path.GetFullPath(selectedRoot);
        var session = Path.Combine(root, "session.json");
        var database = Path.Combine(root, "metadata", "fuze-catalog.db");
        if (!Directory.Exists(root) ||
            (!File.Exists(session) && !File.Exists(database)))
            throw new InvalidDataException("Le dossier choisi ne contient pas de données Fuze existantes.");
        if (File.Exists(session))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(session));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("La configuration du dossier choisi est invalide.");
        }
        if (File.Exists(database))
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadOnly,
              Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check;";
            if (!string.Equals(command.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("La base du dossier choisi est illisible.");
        }
        if (string.Equals(root, PortableRoot, StringComparison.OrdinalIgnoreCase))
            CommitLocation(StorageMode.Portable, root);
        else
            CommitLocation(StorageMode.Custom, root);
        RetryResolution();
    }
}
