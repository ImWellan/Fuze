using System.Diagnostics;
using System.IO;
using FusePlayer.Models;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

namespace FusePlayer;

public partial class MainWindow
{
    // Only the UI dispatcher touches this queue. A rescan during a pass
    // replaces the waiting snapshot rather than starting another disk reader.
    private readonly Dictionary<string, MediaLibraryData> _pendingSampling = new();
    private bool _samplingRunning;

    private async Task<bool> PersistCatalogBaselineAsync(MediaLibraryData library,
        IReadOnlyCollection<LibraryRecentBaselineEntry> entries, BackgroundWorkPriority priority)
    {
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            var saved = await _backgroundTaskScheduler.Schedule("library.baseline-save", priority, BackgroundResource.Disk,
                ct => _mediaRepository.SaveRecentBaseline(library, entries, ct, refreshFingerprints: false),
                cancellationToken: ApplicationStartup.Cancellation, awaitCancellationCompletion: true);
            if (saved) break;
            if (attempt == 3)
            {
                _backgroundTaskScheduler.WarnParentOperation(
                    LocalizationService.Get("Impossible d’enregistrer la liste des fichiers de la médiathèque."));
                return false;
            }
            await Task.Delay(attempt * 150, ApplicationStartup.Cancellation);
        }
        BackgroundSchedulerTrace.Event("CATALOG_BASELINE_SAVED",
            $"files={entries.Count} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
        return true;
    }

    private void QueueBaselineSampling(MediaLibraryData library)
    {
        _pendingSampling[LibraryIndexStore.GetLibraryKey(library)] = CloneMediaLibrary(library);
        if (_samplingRunning) return;
        _samplingRunning = true;
        ApplicationStartup.ObserveDiagnosticTask(DrainBaselineSamplingAsync());
    }

    private async Task DrainBaselineSamplingAsync()
    {
        var token = ApplicationStartup.Cancellation;
        // Do not inherit the current synchronization's parent task or priority.
        using var independent = BackgroundTaskScheduler.EnterIndependentCompletionScope();
        try
        {
            while (!_isClosing && _pendingSampling.Count > 0)
            {
                await Task.Delay(1000, token);
                if (_backgroundTaskScheduler.HasCatalogWork) continue;
                var (key, library) = _pendingSampling.First();
                _pendingSampling.Remove(key);
                try
                {
                    var files = await _backgroundTaskScheduler.Schedule("library.fingerprint-index",
                        BackgroundWorkPriority.Maintenance, BackgroundResource.Sql,
                        _ => _mediaRepository.TryLoadRecentBaseline(library, out var rows) ? rows : Array.Empty<LibraryRecentBaselineEntry>(),
                        cancellationToken: token);
                    var start = Stopwatch.GetTimestamp();
                    var saved = 0;
                    foreach (var batch in files.OrderBy(f => f.Fingerprint is not null).Chunk(32))
                    {
                        if (_pendingSampling.ContainsKey(key)) break;
                        while (_backgroundTaskScheduler.HasCatalogWork)
                            await Task.Delay(500, token);
                        var result = await _backgroundTaskScheduler.Schedule("library.fingerprint-batch",
                            BackgroundWorkPriority.Maintenance, BackgroundResource.Disk,
                            ct => SampleBaselineBatch(batch, ct), cancellationToken: token);
                        saved += result.Saved;
                        if (result.Yielded)
                        {
                            _pendingSampling.TryAdd(key, library);
                            break;
                        }
                    }
                    BackgroundSchedulerTrace.Event("CATALOG_SAMPLING",
                        $"library={key} files={files.Length} sampled={saved} elapsed_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}");
                }
                catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
                {
                    BackgroundSchedulerTrace.Event("CATALOG_SAMPLING_DEFERRED", $"library={key} error={e.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _samplingRunning = false; }
    }

    private (int Saved, bool Yielded) SampleBaselineBatch(LibraryRecentBaselineEntry[] batch, CancellationToken token)
    {
        var captured = new List<(LibraryRecentBaselineEntry File, MediaFileFingerprint Value)>();
        var yielded = false;
        foreach (var entry in batch)
        {
            token.ThrowIfCancellationRequested();
            if (_backgroundTaskScheduler.HasCatalogWork ||
                _backgroundTaskScheduler.PlaybackMode == PlaybackPriorityMode.Active)
            {
                yielded = true;
                break;
            }
            var file = new FileInfo(entry.FilePath);
            if (!file.Exists || string.IsNullOrEmpty(entry.MediaId)) continue;
            if (entry.Fingerprint is { SampleHash.Length: > 0, PhysicalId.Length: > 0 } prior &&
                prior.Size == file.Length && prior.CreatedTicks == file.CreationTimeUtc.Ticks &&
                prior.WriteTicks == file.LastWriteTimeUtc.Ticks) continue;
            if (MediaFileFingerprint.Capture(entry.FilePath, true, token) is { } value)
                captured.Add((entry, value));
        }
        if (captured.Count == 0) return (0, yielded);
        // Never hold a write transaction over disk sampling. A later move,
        // deletion or competing refresh wins over this background snapshot.
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var tx = connection.BeginTransaction();
        using var check = connection.CreateCommand();
        check.Transaction = tx;
        check.CommandText = """
            SELECT 1 FROM media_entities e LEFT JOIN media_file_fingerprints f ON e.media_id=f.media_id
            WHERE e.media_id=$id AND e.file_path=$path AND f.write_ticks IS $written AND f.sample_hash IS $hash
            """;
        var saved = 0;
        foreach (var (file, value) in captured)
        {
            token.ThrowIfCancellationRequested();
            check.Parameters.Clear();
            check.Parameters.AddWithValue("$id", file.MediaId);
            check.Parameters.AddWithValue("$path", file.FilePath);
            check.Parameters.AddWithValue("$written", (object?)file.Fingerprint?.WriteTicks ?? DBNull.Value);
            check.Parameters.AddWithValue("$hash", (object?)file.Fingerprint?.SampleHash ?? DBNull.Value);
            if (check.ExecuteScalar() is null) continue;
            MediaFileFingerprint.Store(connection, tx, file.MediaId, value);
            saved++;
        }
        tx.Commit();
        return (saved, yielded);
    }
}
