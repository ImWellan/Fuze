using System.Collections.Concurrent;
using System.Text.Json;
using FusePlayer.Models;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

namespace FuzeLibrary;

/// <summary>
/// Maintient les index de dossiers pendant que l'interface Fuze est fermée.
/// Un index existant est utilisé immédiatement; une exploration complète ne
/// se produit qu'après un changement réel ou lorsqu'aucun index n'existe.
/// </summary>
internal sealed class LibraryCatalogMonitor : IDisposable
{
    private readonly Action? _catalogChanged;
    private readonly string _sessionPath = Path.Combine(
        StorageRootService.Root, "session.json");
    private readonly LibraryIndexStore _indexStore = new();
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, LibraryState> _states =
        new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _sessionWatcher;
    private Timer? _sessionPollTimer;
    private long _knownSessionWriteTicks;
    private int _configurationQueued;

    public LibraryCatalogMonitor(Action? catalogChanged = null)
    {
        _catalogChanged = catalogChanged;
    }

    public void Start()
    {
        var directory = Path.GetDirectoryName(_sessionPath)!;
        Directory.CreateDirectory(directory);
        _sessionWatcher = new FileSystemWatcher(directory, Path.GetFileName(_sessionPath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite |
                           NotifyFilters.CreationTime | NotifyFilters.Size,
            InternalBufferSize = 16 * 1024,
            EnableRaisingEvents = true
        };
        _sessionWatcher.Changed += SessionChanged;
        _sessionWatcher.Created += SessionChanged;
        _sessionWatcher.Renamed += SessionChanged;
        _sessionWatcher.Error += SessionChanged;

        // Le timer récupère aussi une notification FileSystemWatcher perdue,
        // sans relire les dossiers multimédias à chaque passage.
        _sessionPollTimer = new Timer(_ => PollSession(), null,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
        QueueConfigurationRefresh(immediate: true);
    }

    private void SessionChanged(object? sender, FileSystemEventArgs e) =>
        QueueConfigurationRefresh(immediate: false);

    private void SessionChanged(object? sender, ErrorEventArgs e) =>
        QueueConfigurationRefresh(immediate: false);

    private void PollSession()
    {
        try
        {
            var ticks = File.Exists(_sessionPath)
                ? File.GetLastWriteTimeUtc(_sessionPath).Ticks : 0L;
            if (ticks != Interlocked.Read(ref _knownSessionWriteTicks))
                QueueConfigurationRefresh(immediate: false);
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            // La prochaine période réessaiera.
        }
    }

    private void QueueConfigurationRefresh(bool immediate)
    {
        if (_lifetime.IsCancellationRequested ||
            Interlocked.Exchange(ref _configurationQueued, 1) != 0)
            return;

        _ = BackgroundTaskScheduler.Shared.ScheduleAsync(
            "catalog.configuration", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, async token =>
        {
            try
            {
                if (!immediate)
                    await Task.Delay(350, token);
                await RefreshConfigurationAsync(token);
            }
            catch (OperationCanceledException)
            {
                // Arrêt normal du moteur permanent.
            }
            finally
            {
                Interlocked.Exchange(ref _configurationQueued, 0);
            }
        }, cancellationToken: _lifetime.Token);
    }

    private async Task RefreshConfigurationAsync(CancellationToken cancellationToken)
    {
        await _configurationGate.WaitAsync(cancellationToken);
        try
        {
            var session = TryReadSession(_sessionPath) ??
                          TryReadSession(_sessionPath + ".bak");
            if (session is null)
                return;

            Interlocked.Exchange(ref _knownSessionWriteTicks,
                File.Exists(_sessionPath)
                    ? File.GetLastWriteTimeUtc(_sessionPath).Ticks : 0L);

            var nextKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in session.Libraries ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((library.Folders?.Count ?? 0) == 0 &&
                    (library.Files?.Count ?? 0) == 0)
                    continue;

                var key = LibraryIndexStore.GetLibraryKey(library);
                nextKeys.Add(key);
                if (_states.TryGetValue(key, out var existing) &&
                    existing.Matches(library, session.AutoAnalyzeLibraries))
                    continue;

                if (existing is not null && _states.TryRemove(key, out var removed))
                    removed.Dispose();

                var state = new LibraryState(key, Clone(library),
                    session.AutoAnalyzeLibraries);
                if (!_states.TryAdd(key, state))
                {
                    state.Dispose();
                    continue;
                }
                if (state.AutoAnalyzeLibraries)
                    AttachSourceWatchers(state);
                _ = WarmOrValidateIndexAsync(state, cancellationToken);
            }

            foreach (var obsolete in _states.Keys.Where(key => !nextKeys.Contains(key)))
            {
                if (_states.TryRemove(obsolete, out var state))
                    state.Dispose();
            }
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    private async Task WarmOrValidateIndexAsync(LibraryState state,
        CancellationToken cancellationToken)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Library(LibraryIndexStore.GetLibraryKey(state.Library), state.Library.Name));
        var fast = await BackgroundTaskScheduler.Shared.Schedule(
            "catalog.index-fast", BackgroundWorkPriority.Offscreen,
            BackgroundResource.Disk, _ =>
        {
            var loaded = _indexStore.TryLoadFast(state.Library, out var files);
            return (loaded, files);
        }, cancellationToken: cancellationToken);
        if (!IsCurrent(state))
            return;

        state.HasPersistentIndex = fast.loaded;
        state.Files = fast.loaded ? fast.files : [];
        if (!fast.loaded)
        {
            if (state.AutoAnalyzeLibraries)
                QueueIndexRefresh(state, TimeSpan.Zero);
            return;
        }

        if (!state.AutoAnalyzeLibraries)
            return;

        // L'interface peut déjà utiliser l'index. La validation des dates de
        // dossiers arrive ensuite, à faible priorité, et ne bloque jamais le
        // démarrage de Fuze.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        var valid = await BackgroundTaskScheduler.Shared.Schedule(
            "catalog.index-validate", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk,
            ignored => _indexStore.TryLoad(state.Library, out _),
            cancellationToken: cancellationToken);
        if (!valid && IsCurrent(state))
            QueueIndexRefresh(state, TimeSpan.Zero);
    }

    private void AttachSourceWatchers(LibraryState state)
    {
        var specifications = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Sources(state.Library))
        {
            try
            {
                var fullSource = Path.GetFullPath(source);
                if (Directory.Exists(fullSource))
                {
                    AddWatcher(fullSource, "*", includeSubdirectories: true);
                    // Keep a lightweight parent watch too, so deleting or
                    // renaming the source root itself does not permanently
                    // disconnect its recursive watcher.
                    var parent = Path.GetDirectoryName(fullSource);
                    var rootName = Path.GetFileName(fullSource);
                    if (!string.IsNullOrWhiteSpace(rootName) &&
                        !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                        AddWatcher(parent, rootName, includeSubdirectories: false);
                }
                else
                {
                    // This also watches for a missing source file/folder to be
                    // restored later, provided its parent still exists.
                    var parent = Path.GetDirectoryName(fullSource);
                    var sourceName = Path.GetFileName(fullSource);
                    if (!string.IsNullOrWhiteSpace(sourceName) &&
                        !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                        AddWatcher(parent, sourceName, includeSubdirectories: false);
                }
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException or
                                              ArgumentException or
                                              NotSupportedException)
            {
                // Une source momentanément indisponible conserve son dernier
                // index; la prochaine reconfiguration ou ouverture la reprendra.
            }
        }

        void AddWatcher(string directory, string filter, bool includeSubdirectories)
        {
            if (!Directory.Exists(directory))
                return;
            var specification = $"{Path.GetFullPath(directory)}|{filter}|{includeSubdirectories}";
            if (!specifications.Add(specification))
                return;

            try
            {
                var watcher = new FileSystemWatcher(directory, filter)
                {
                    IncludeSubdirectories = includeSubdirectories,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024
                };
                watcher.Created += (_, _) => QueueIndexRefresh(state);
                watcher.Deleted += (_, _) => QueueIndexRefresh(state);
                watcher.Renamed += (_, _) => QueueIndexRefresh(state);
                watcher.Changed += (_, _) => QueueIndexRefresh(state);
                watcher.Error += (_, _) => QueueIndexRefresh(state);
                watcher.EnableRaisingEvents = true;
                state.Watchers.Add(watcher);
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException or
                                              ArgumentException)
            {
                // Une source momentanément indisponible conserve son dernier
                // index; la prochaine reconfiguration ou ouverture la reprendra.
            }
        }
    }

    private void QueueIndexRefresh(LibraryState state, TimeSpan? delay = null)
    {
        if (!IsCurrent(state) || _lifetime.IsCancellationRequested)
            return;

        lock (state.Gate)
        {
            state.RefreshCancellation?.Cancel();
            state.RefreshCancellation?.Dispose();
            state.RefreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetime.Token);
            var token = state.RefreshCancellation.Token;
            _ = RefreshIndexAfterDelayAsync(state, delay, token);
        }
    }

    private async Task RefreshIndexAfterDelayAsync(LibraryState state,
        TimeSpan? delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay ?? TimeSpan.FromMilliseconds(900), token);
            await RefreshIndexAsync(state, token);
        }
        catch (OperationCanceledException)
        {
            // Several nearby filesystem events produce one index pass.
        }
    }

    private async Task RefreshIndexAsync(LibraryState state,
        CancellationToken cancellationToken)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Library(LibraryIndexStore.GetLibraryKey(state.Library), state.Library.Name));
        await _indexGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrent(state))
                return;
            var files = await BackgroundTaskScheduler.Shared.Schedule(
                "catalog.index-scan", BackgroundWorkPriority.Maintenance,
                BackgroundResource.Disk,
                token => IndexSources(state.Library, token),
                cancellationToken: cancellationToken);
            if (!IsCurrent(state))
                return;

            var changed = !state.HasPersistentIndex ||
                !files.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(state.Files);
            if (!changed)
                return;

            await BackgroundTaskScheduler.Shared.Schedule(
                "catalog.index-save", BackgroundWorkPriority.Maintenance,
                BackgroundResource.Sql,
                _ => _indexStore.Save(state.Library, files),
                cancellationToken: cancellationToken);
            state.Files = files;
            state.HasPersistentIndex = true;
            AppendLibraryChange(state.Key, files.Length);
            _catalogChanged?.Invoke();
        }
        finally
        {
            _indexGate.Release();
        }
    }

    private static string[] IndexSources(MediaLibraryData library,
        CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in library.Folders ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*",
                             SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    files.Add(Path.GetFullPath(file));
                }
            }
            catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException or
                                              DirectoryNotFoundException or
                                              ArgumentException)
            {
                // Les autres sources restent indexées.
            }
        }

        foreach (var file in library.Files ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(file))
                files.Add(Path.GetFullPath(file));
        }
        return files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void AppendLibraryChange(string libraryKey, int fileCount)
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            FuzeCatalogDatabase.WriteState(connection, transaction,
                $"library_revision:{libraryKey}", DateTime.UtcNow.Ticks.ToString());
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO catalog_changes(scope_key, entity_key, change_kind,
                                            changed_ticks)
                VALUES($scope, $entity, 'library-index', $ticks);
                """;
            command.Parameters.AddWithValue("$scope", libraryKey);
            command.Parameters.AddWithValue("$entity", fileCount.ToString());
            command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception exception) when (exception is SqliteException or IOException or
                                          UnauthorizedAccessException)
        {
            // L'index principal est déjà publié; le journal delta est un bonus.
        }
    }

    private bool IsCurrent(LibraryState state) =>
        _states.TryGetValue(state.Key, out var current) &&
        ReferenceEquals(current, state);

    private static IEnumerable<string> Sources(MediaLibraryData library) =>
        (library.Folders ?? []).Concat(library.Files ?? [])
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Distinct(StringComparer.OrdinalIgnoreCase);

    private static HostSession? TryReadSession(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<HostSession>(stream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception exception) when (exception is IOException or JsonException or
                                          UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static MediaLibraryData Clone(MediaLibraryData source) => new()
    {
        Name = source.Name,
        Type = source.Type,
        Cover = source.Cover,
        Language = source.Language,
        Visibility = source.Visibility,
        CertificationCountry = source.CertificationCountry,
        UseOriginalTitles = source.UseOriginalTitles,
        ArtworkLanguagePreference = source.ArtworkLanguagePreference,
        HideSingleSeason = source.HideSingleSeason,
        AutoSynchronize = source.AutoSynchronize,
        IsSynchronized = source.IsSynchronized,
        SynchronizedElementCount = source.SynchronizedElementCount,
        SynchronizedFiles = [.. source.SynchronizedFiles ?? []],
        Folders = [.. source.Folders ?? []],
        Files = [.. source.Files ?? []]
    };

    public void Dispose()
    {
        _lifetime.Cancel();
        _sessionPollTimer?.Dispose();
        _sessionWatcher?.Dispose();
        foreach (var state in _states.Values)
            state.Dispose();
        _states.Clear();
        _configurationGate.Dispose();
        _indexGate.Dispose();
        _lifetime.Dispose();
    }

    private sealed class HostSession
    {
        public List<MediaLibraryData> Libraries { get; set; } = [];
        public bool AutoAnalyzeLibraries { get; set; } = true;
    }

    private sealed class LibraryState(string key, MediaLibraryData library,
        bool autoAnalyzeLibraries) : IDisposable
    {
        public string Key { get; } = key;
        public MediaLibraryData Library { get; } = library;
        public bool AutoAnalyzeLibraries { get; } = autoAnalyzeLibraries;
        public object Gate { get; } = new();
        public List<FileSystemWatcher> Watchers { get; } = [];
        public CancellationTokenSource? RefreshCancellation { get; set; }
        public string[] Files { get; set; } = [];
        public bool HasPersistentIndex { get; set; }

        public bool Matches(MediaLibraryData other, bool autoAnalyzeLibraries) =>
            AutoAnalyzeLibraries == autoAnalyzeLibraries &&
            string.Equals(Library.Name, other.Name, StringComparison.Ordinal) &&
            string.Equals(Library.Type, other.Type, StringComparison.Ordinal) &&
            Sources(Library).SequenceEqual(Sources(other),
                StringComparer.OrdinalIgnoreCase);

        public void Dispose()
        {
            lock (Gate)
            {
                RefreshCancellation?.Cancel();
                RefreshCancellation?.Dispose();
                RefreshCancellation = null;
            }
            foreach (var watcher in Watchers)
                watcher.Dispose();
            Watchers.Clear();
        }
    }
}
