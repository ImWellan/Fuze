using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace FuzeLibrary;

/// <summary>
/// Moteur permanent de la médiathèque Fuze. Une seule instance vit dans la
/// session Windows; les invocations avec arguments deviennent de petits
/// clients qui lui confient le travail à exécuter dans FuzeWorker.
/// </summary>
internal static class Program
{
    private const string MutexName = "Local\\Fuze.Library.Host.v1";
    private const string InstalledHostPresence = "Local\\Fuze.Library.Host.InstalledStable";
    private const string PipeName = "Fuze.Library.Commands.v1";
    private const string StartupValueName = "Fuze Library";
    private const int ProtocolVersion = 1;
    private static readonly SemaphoreSlim CatalogJobGate = new(1, 1);
    private static readonly SemaphoreSlim MediaPreparationGate = new(2, 2);
    private static readonly ConcurrentDictionary<Guid, Task> ActiveJobs = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static CatalogSnapshot _catalogSnapshot = CatalogSnapshot.Empty;
    private static int _catalogSnapshotRefreshRunning;
    private static int _thumbnailPreparationRunning;
    private static readonly CancellationTokenSource ShutdownRequest = new();
    private static bool IsInstalledStable =>
        File.Exists(Path.Combine(StorageRootService.InstallRoot, "fuze-stable.install"));

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        // FuzeWorker communique avec ce processus en UTF-8, puis ce client
        // retransmet ses lignes au processus WPF par stdout/stderr. Sans
        // encodage explicite ici, Windows peut employer la page de codes de
        // la console et remplacer les accents (par exemple « Vérification »)
        // avant même que Fuze puisse les lire.
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);

        if (args.Length == 1 && string.Equals(args[0], "--register-startup",
                StringComparison.OrdinalIgnoreCase))
            return RegisterStartup() ? 0 : 4;

        if (args.Length == 1 && string.Equals(args[0], "--unregister-startup",
                StringComparison.OrdinalIgnoreCase))
            return UnregisterStartup() ? 0 : 4;

        if (args.Length == 0 || args.Any(argument => string.Equals(argument,
                "--background", StringComparison.OrdinalIgnoreCase)))
            return await RunServerAsync();

        return await RunClientAsync(args);
    }

    private static async Task<int> RunServerAsync()
    {
        using var mutex = new Mutex(true, MutexName, out var ownsMutex);
        if (!ownsMutex)
            return 0;

        // Setup owns the installed channel's Windows startup choices.
        using var installedPresence = IsInstalledStable ? new Mutex(false, InstalledHostPresence) : null;
        if (installedPresence is null)
            RegisterStartup();
        SetCurrentProcessPriority(ProcessPriorityClass.Normal);
        QueueCatalogRefresh();
        using var catalogMonitor = new LibraryCatalogMonitor(
            () =>
            {
                QueueCatalogRefresh();
                QueueThumbnailPreparation();
            });
        catalogMonitor.Start();
        // Le service permanent prépare le cache disque de toutes les affiches
        // avant que l'interface WPF les réclame. Le décodage visible devient
        // alors une lecture locale légère plutôt qu'un travail déclenché par
        // le défilement de la médiathèque.
        QueueThumbnailPreparation();

        try
        {
            while (true)
            {
                var server = new NamedPipeServerStream(PipeName,
                    PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.WriteThrough);
                try
                {
                    await server.WaitForConnectionAsync(ShutdownRequest.Token);
                    var jobId = Guid.NewGuid();
                    var job = HandleClientAsync(server);
                    ActiveJobs[jobId] = job;
                    _ = job.ContinueWith(completedJob =>
                        {
                            ActiveJobs.TryRemove(jobId, out _);
                        },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                catch
                {
                    await server.DisposeAsync();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (ShutdownRequest.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          InvalidOperationException)
        {
            WriteDiagnostic($"Arrêt du serveur : {exception.Message}");
            return 4;
        }
        finally
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Windows a déjà libéré le mutex pendant la fermeture.
            }
        }
    }

    private static async Task HandleClientAsync(NamedPipeServerStream server)
    {
        await using var ownedServer = server;
        try
        {
            using var reader = new StreamReader(server, Encoding.UTF8, false, 4096,
                leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096,
                leaveOpen: true) { AutoFlush = true };
            using var writeGate = new SemaphoreSlim(1, 1);
            var requestLine = await reader.ReadLineAsync();
            var request = string.IsNullOrWhiteSpace(requestLine)
                ? null
                : JsonSerializer.Deserialize<LibraryRequest>(requestLine, JsonOptions);
            if (request is null || request.ProtocolVersion != ProtocolVersion)
            {
                await TryWriteAsync(writer, writeGate,
                    new LibraryResponse("exit", null, 4));
                return;
            }

            if (request.Arguments.Length == 1 && string.Equals(
                request.Arguments[0], "--ping", StringComparison.OrdinalIgnoreCase))
            {
                await TryWriteAsync(writer, writeGate, new LibraryResponse("stdout",
                    $"READY\t{_catalogSnapshot.Revision}\t{_catalogSnapshot.MediaCount}", null));
                await TryWriteAsync(writer, writeGate,
                    new LibraryResponse("exit", null, 0));
                return;
            }

            if (request.Arguments.Length == 1 && string.Equals(
                request.Arguments[0], "--tasks-snapshot", StringComparison.OrdinalIgnoreCase))
            {
                // The host has its own scheduler because it is a separate
                // process. Transport its authoritative snapshot to the UI.
                var snapshot = BackgroundTaskScheduler.Shared.GetTasksSnapshot();
                await TryWriteAsync(writer, writeGate, new LibraryResponse("stdout",
                    JsonSerializer.Serialize(snapshot, JsonOptions), null));
                await TryWriteAsync(writer, writeGate,
                    new LibraryResponse("exit", null, 0));
                return;
            }

            if (request.Arguments.Length == 1 && string.Equals(
                request.Arguments[0], "--shutdown", StringComparison.OrdinalIgnoreCase))
            {
                // A restore may stop the persistent host only when no worker
                // is mutating the catalog. The client checks the exit code.
                var busy = CatalogJobGate.CurrentCount != 1 ||
                           MediaPreparationGate.CurrentCount != 2;
                await TryWriteAsync(writer, writeGate,
                    new LibraryResponse("exit", null, busy ? 5 : 0));
                if (!busy) ShutdownRequest.Cancel();
                return;
            }

            if (ShutdownRequest.IsCancellationRequested)
            {
                await TryWriteAsync(writer, writeGate,
                    new LibraryResponse("exit", null, 5));
                return;
            }

            var mediaPreparation = request.Arguments.Any(argument => string.Equals(argument,
                "--prepare-media", StringComparison.OrdinalIgnoreCase));
            var gate = mediaPreparation ? MediaPreparationGate : CatalogJobGate;
            await gate.WaitAsync();
            var parentIndex = Array.IndexOf(request.Arguments, "--task-parent-id");
            using var taskScope = parentIndex >= 0 && parentIndex + 1 < request.Arguments.Length
                ? BackgroundTaskScheduler.EnterTaskScope(request.Arguments[parentIndex + 1]) : null;
            try
            {
                var exitCode = await BackgroundTaskScheduler.Shared.ScheduleAsync(
                    "library.worker-request",
                    mediaPreparation ? BackgroundWorkPriority.Visible :
                        BackgroundWorkPriority.UserSynchronization,
                    BackgroundResource.Disk,
                    _ => RunWorkerAsync(request, writer, writeGate,
                        mediaPreparation), element: WorkerDisplayElement(request.Arguments));
                if (!mediaPreparation)
                {
                    QueueCatalogRefresh();
                    QueueThumbnailPreparation();
                }
                await TryWriteAsync(writer, writeGate,
                    new LibraryResponse("exit", null, exitCode));
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          InvalidOperationException or
                                          UnauthorizedAccessException)
        {
            WriteDiagnostic($"Client interrompu : {exception.Message}");
        }
    }

    private static async Task<int> RunWorkerAsync(LibraryRequest request, StreamWriter writer,
        SemaphoreSlim writeGate, bool mediaPreparation)
    {
        var arguments = request.Arguments;
        var pipeFiles = arguments.Contains("--files-stdin");
        if (pipeFiles && string.IsNullOrWhiteSpace(request.FilesJson))
            return 4;
        var worker = FindWorker();
        if (worker is null)
        {
            await TryWriteAsync(writer, writeGate, new LibraryResponse("stderr",
                "ERROR\tFuzeWorker.exe est introuvable.", null));
            return 4;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = worker,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = pipeFiles,
            StandardInputEncoding = pipeFiles ? new UTF8Encoding(false) : null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(worker) ?? AppContext.BaseDirectory
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo);
        if (process is null)
            return 4;
        if (mediaPreparation)
            SetProcessPriority(process, ProcessPriorityClass.BelowNormal);

        var output = RelayLinesAsync(process.StandardOutput, writer, writeGate, "stdout");
        var error = RelayLinesAsync(process.StandardError, writer, writeGate, "stderr");
        if (pipeFiles)
        {
            // The worker waits for EOF before indexing the requested files.
            await using var input = process.StandardInput;
            await input.WriteAsync(request.FilesJson);
        }
        await process.WaitForExitAsync();
        await Task.WhenAll(output, error);
        return process.ExitCode;
    }

    private static async Task PrepareCatalogThumbnailsIfNeededAsync()
    {
        if (Interlocked.Exchange(ref _thumbnailPreparationRunning, 1) != 0)
            return;

        try
        {
            await Task.Delay(500);
            FuzeCatalogDatabase.EnsureCreated();
            using (var connection = FuzeCatalogDatabase.OpenConnection())
            {
                var thumbnailsReady = string.Equals(FuzeCatalogDatabase.ReadState(connection,
                    "thumbnail_schema"), "3", StringComparison.Ordinal);
                var castIndexReady = string.Equals(FuzeCatalogDatabase.ReadState(connection,
                    "cast_index_schema"), "1", StringComparison.Ordinal);
                if (thumbnailsReady && castIndexReady)
                    return;
            }

            await CatalogJobGate.WaitAsync();
            try
            {
                var thumbnailsReady = false;
                var castIndexReady = false;
                using (var connection = FuzeCatalogDatabase.OpenConnection())
                {
                    thumbnailsReady = string.Equals(FuzeCatalogDatabase.ReadState(connection,
                        "thumbnail_schema"), "3", StringComparison.Ordinal);
                    castIndexReady = string.Equals(FuzeCatalogDatabase.ReadState(connection,
                        "cast_index_schema"), "1", StringComparison.Ordinal);
                    if (thumbnailsReady && castIndexReady)
                        return;
                }

                var worker = FindWorker();
                if (worker is null)
                    return;

                foreach (var job in new[]
                         {
                             (Needed: !castIndexReady, Argument: "--prepare-cast-index",
                                 Label: "index des acteurs"),
                             (Needed: !thumbnailsReady, Argument: "--prepare-thumbnails",
                                 Label: "miniatures")
                         })
                {
                    if (!job.Needed)
                        continue;
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = worker,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                        WorkingDirectory = Path.GetDirectoryName(worker) ??
                                           AppContext.BaseDirectory
                    };
                    startInfo.ArgumentList.Add(job.Argument);
                    using var process = Process.Start(startInfo);
                    if (process is null)
                        continue;
                    SetProcessPriority(process, ProcessPriorityClass.BelowNormal);
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    await Task.WhenAll(output, error);
                    if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(error.Result))
                        WriteDiagnostic($"Préparation de {job.Label} : {error.Result.Trim()}");
                }
                QueueCatalogRefresh();
            }
            finally
            {
                CatalogJobGate.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          InvalidOperationException or
                                          Microsoft.Data.Sqlite.SqliteException or
                                          System.ComponentModel.Win32Exception)
        {
            WriteDiagnostic($"Préparation du catalogue impossible : {exception.Message}");
        }
        finally
        {
            Volatile.Write(ref _thumbnailPreparationRunning, 0);
        }
    }

    private static async Task RelayLinesAsync(StreamReader reader, StreamWriter writer,
        SemaphoreSlim writeGate, string type)
    {
        DateTime? lastWorkerActivity = null;
        while (await reader.ReadLineAsync() is { } line)
        {
            if (type == "stdout" && line.StartsWith("TASKS\t", StringComparison.Ordinal))
            {
                try
                {
                    var root = JsonSerializer.Deserialize<BackgroundTaskView[]>(line["TASKS\t".Length..])?
                        .FirstOrDefault(task => task.Kind == "tmdb.synchronization");
                    // Do not manufacture activity from the periodic transport.
                    if (root is not null && root.LastActivityUtc != lastWorkerActivity)
                    {
                        lastWorkerActivity = root.LastActivityUtc;
                        if (root.Element is { } element) BackgroundTaskScheduler.Shared.ReportCurrentElement(element);
                        BackgroundTaskScheduler.Shared.ReportCurrentWork(root.Stage,
                            root.Completed, root.Total, root.Unit, root.CurrentItem);
                    }
                }
                catch (JsonException error)
                { WriteDiagnostic($"Snapshot du worker invalide : {error.Message}"); }
            }
            await TryWriteAsync(writer, writeGate,
                new LibraryResponse(type, line, null));
        }
    }

    private static BackgroundTaskElement WorkerDisplayElement(string[] arguments)
        => BackgroundTaskElementResolver.FromArguments(arguments) ?? BackgroundTaskElementResolver.System("catalog", "Catalogue Fuze");

    private static async Task<bool> TryWriteAsync(StreamWriter writer,
        SemaphoreSlim writeGate, LibraryResponse response)
    {
        await writeGate.WaitAsync();
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));
            return true;
        }
        catch (Exception exception) when (exception is IOException or
                                          ObjectDisposedException or
                                          InvalidOperationException)
        {
            return false;
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static async Task<int> RunClientAsync(string[] arguments)
    {
        // Read once before connecting: the persistent host does not inherit
        // this client's stdin, and a connection retry must keep the same list.
        string? filesJson = null;
        if (arguments.Contains("--files-stdin"))
        {
            if (!Console.IsInputRedirected) return 4;
            filesJson = await Console.In.ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(filesJson)) return 4;
        }
        var shutdownOnly = arguments.Length == 1 &&
            string.Equals(arguments[0], "--shutdown",
                StringComparison.OrdinalIgnoreCase);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName,
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.WriteThrough);
                await client.ConnectAsync(attempt == 0 ? 150 : 500);
                using var reader = new StreamReader(client, Encoding.UTF8, false, 4096,
                    leaveOpen: true);
                using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096,
                    leaveOpen: true) { AutoFlush = true };
                var request = new LibraryRequest(ProtocolVersion, arguments, filesJson);
                await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

                while (await reader.ReadLineAsync() is { } responseLine)
                {
                    var response = JsonSerializer.Deserialize<LibraryResponse>(responseLine,
                        JsonOptions);
                    if (response is null)
                        continue;
                    if (string.Equals(response.Type, "stdout", StringComparison.Ordinal))
                        Console.Out.WriteLine(response.Text);
                    else if (string.Equals(response.Type, "stderr", StringComparison.Ordinal))
                        Console.Error.WriteLine(response.Text);
                    else if (string.Equals(response.Type, "exit", StringComparison.Ordinal))
                        return response.ExitCode ?? 4;
                }
                return 4;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException)
            {
                if (shutdownOnly)
                    return 0; // No host to suspend; never create one in recovery.
                if (attempt == 0)
                    StartBackgroundServer();
                if (attempt < 19)
                    await Task.Delay(150);
            }
        }
        Console.Error.WriteLine("ERROR\tFuze Library ne répond pas.");
        return 4;
    }

    private static void StartBackgroundServer()
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
                return;
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add("--background");
            Process.Start(startInfo)?.Dispose();
        }
        catch (Exception exception) when (exception is IOException or
                                          InvalidOperationException or
                                          UnauthorizedAccessException)
        {
            WriteDiagnostic($"Démarrage impossible : {exception.Message}");
        }
    }

    private static string? FindWorker()
    {
        var parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        return new[]
        {
            Path.Combine(parent ?? AppContext.BaseDirectory, "FuzeWorker", "FuzeWorker.exe"),
            Path.Combine(AppContext.BaseDirectory, "FuzeWorker.exe"),
            Path.Combine(parent ?? AppContext.BaseDirectory, "FuzeWorker.exe")
        }.FirstOrDefault(File.Exists);
    }

    private static bool RegisterStartup()
    {
        if (IsInstalledStable) return true;
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
                return false;
            using var key = Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.SetValue(StartupValueName, $"\"{executable}\" --background",
                RegistryValueKind.String);
            return key is not null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or
                                          IOException or System.Security.SecurityException)
        {
            WriteDiagnostic($"Enregistrement du démarrage impossible : {exception.Message}");
            return false;
        }
    }

    private static bool UnregisterStartup()
    {
        if (IsInstalledStable) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue(StartupValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or
                                          IOException or System.Security.SecurityException)
        {
            WriteDiagnostic($"Retrait du démarrage impossible : {exception.Message}");
            return false;
        }
    }

    private static void QueueCatalogRefresh() =>
        _ = BackgroundTaskScheduler.Shared.Schedule("catalog.snapshot",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
            _ => RefreshCatalogSnapshot(), key: "catalog.snapshot");

    private static void QueueThumbnailPreparation() =>
        _ = BackgroundTaskScheduler.Shared.ScheduleAsync("catalog.thumbnails",
            BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
            _ => PrepareCatalogThumbnailsIfNeededAsync(),
            key: "catalog.thumbnails");

    private static void RefreshCatalogSnapshot()
    {
        if (Interlocked.Exchange(ref _catalogSnapshotRefreshRunning, 1) != 0)
            return;
        try
        {
            FuzeCatalogDatabase.EnsureCreated();
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT library_key, ordinal, file_path, display_title,
                       sort_title, release_year, media_type, poster_path
                FROM library_card_catalog
                ORDER BY library_key, ordinal;
                """;
            using var reader = command.ExecuteReader();
            var cards = new List<CatalogCard>();
            while (reader.Read())
            {
                cards.Add(new CatalogCard(reader.GetString(0), reader.GetInt32(1),
                    reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
            _catalogSnapshot = new CatalogSnapshot(
                FuzeCatalogDatabase.ReadRevision(connection), cards.Count, cards.ToArray());
            WriteHeartbeat(_catalogSnapshot);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or
                                          UnauthorizedAccessException or
                                          InvalidOperationException)
        {
            WriteDiagnostic($"Catalogue non préchauffé : {exception.Message}");
        }
        finally
        {
            Volatile.Write(ref _catalogSnapshotRefreshRunning, 0);
        }
    }

    private static void WriteHeartbeat(CatalogSnapshot snapshot)
    {
        try
        {
            var directory = StorageRootService.Root;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, "library-host.json.tmp");
            var target = Path.Combine(directory, "library-host.json");
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                ProcessId = Environment.ProcessId,
                UpdatedUtc = DateTime.UtcNow,
                snapshot.Revision,
                snapshot.MediaCount,
                ProtocolVersion
            }, JsonOptions), new UTF8Encoding(false));
            File.Move(temporary, target, true);
        }
        catch
        {
            // Ce petit état est diagnostique; le serveur reste utilisable.
        }
    }

    private static void WriteDiagnostic(string message)
    {
        try
        {
            var directory = StorageRootService.LogsRoot;
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "library-host.log"),
                $"{DateTime.UtcNow:O} {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
            // Un journal ne doit jamais arrêter le moteur permanent.
        }
    }

    private static void SetCurrentProcessPriority(ProcessPriorityClass priority)
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = priority;
        }
        catch
        {
            // La politique Windows peut interdire ce réglage.
        }
    }

    private static void SetProcessPriority(Process process, ProcessPriorityClass priority)
    {
        try
        {
            process.PriorityClass = priority;
        }
        catch
        {
            // La priorité reste une optimisation facultative.
        }
    }

    private sealed record LibraryRequest(int ProtocolVersion, string[] Arguments, string? FilesJson = null);
    private sealed record LibraryResponse(string Type, string? Text, int? ExitCode);
    private sealed record CatalogCard(string LibraryKey, int Ordinal, string FilePath,
        string DisplayTitle, string SortTitle, string ReleaseYear, string MediaType,
        string? PosterPath);
    private sealed record CatalogSnapshot(long Revision, int MediaCount, CatalogCard[] Cards)
    {
        public static CatalogSnapshot Empty { get; } = new(0, 0, []);
    }
}
