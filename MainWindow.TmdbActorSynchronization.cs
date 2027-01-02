using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly SemaphoreSlim _tmdbActorSyncSlot = new(1, 1);
    private readonly Dictionary<(string Key, string? Language), HashSet<string>> _waitingActorFiles = [];

    private void QueueTmdbActorSynchronization(MediaLibraryData library, string[] files)
    {
        if (_isClosing || files.Length == 0 || CacheProfileService.Current.ActorPreloadDepth == 0)
            return;

        var libraryKey = LibraryIndexStore.GetLibraryKey(library);
        var libraryName = library.Name;
        var libraryLanguage = library.Language;
        var scopeKey = (libraryKey, libraryLanguage);
        var batch = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        var id = "tmdb-actors:" + Guid.NewGuid().ToString("N");
        void Queue(bool retry = false)
        {
            if (ApplicationStartup.Cancellation.IsCancellationRequested) return;
            // A retry already owns a task-center row. Give it its own terminal
            // state even when a newer batch for the same library is waiting.
            if (!retry) lock (_waitingActorFiles)
            {
                if (_waitingActorFiles.TryGetValue(scopeKey, out var waiting))
                {
                    waiting.UnionWith(batch);
                    return;
                }
                _waitingActorFiles.Add(scopeKey, batch);
            }
            // A root task: do not inherit the catalog operation as a parent.
            Task job;
            using (ExecutionContext.SuppressFlow())
                job = Task.Run(RunAsync);
            ApplicationStartup.ObserveDiagnosticTask(job);
        }

        async Task RunAsync()
        {
            try { await RunBatchAsync().ConfigureAwait(false); }
            finally { TakeBatch(); }
        }

        void TakeBatch()
        {
            lock (_waitingActorFiles)
                if (ReferenceEquals(_waitingActorFiles.GetValueOrDefault(scopeKey), batch))
                    _waitingActorFiles.Remove(scopeKey);
        }

        async Task RunBatchAsync()
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ApplicationStartup.Cancellation);
            var token = cancellation.Token;
            if (token.IsCancellationRequested) return;
            using var healthPause = _healthCenterService.DeferAnalysisForAssociation(refresh: false, reserveCatalog: false);
            BackgroundTaskScheduler.OperationHandle task;
            try
            {
                task = _backgroundTaskScheduler.BeginOperation(id, "tmdb.actor-synchronization",
                    LocalizationService.Format("Synchronisation des acteurs — {0}", libraryName),
                    BackgroundWorkPriority.Offscreen, cancel: () =>
                    {
                        try { cancellation.Cancel(); }
                        catch (ObjectDisposedException) { }
                    },
                    retry: () => Queue(retry: true), element: BackgroundTaskElementResolver.Library(libraryKey, libraryName));
            }
            catch (ObjectDisposedException) { return; }
            using var scope = task.EnterScope();
            var slotAcquired = false;

            async Task WaitForCatalogAsync(CancellationToken waitToken)
            {
                while (true)
                {
                    waitToken.ThrowIfCancellationRequested();
                    if (_backgroundTaskScheduler.PlaybackMode == PlaybackPriorityMode.Active)
                        task.SetBudgetWait("WaitingForPlaybackIdle", "Lecture en cours — synchronisation des acteurs en attente");
                    else if (_tmdbSynchronizationInProgress || _backgroundTaskScheduler.HasCatalogWork)
                        task.SetBudgetWait("WaitingForCatalogSync", "La synchronisation de la médiathèque est prioritaire");
                    else
                    {
                        task.SetBudgetWait("", "");
                        return;
                    }
                    await Task.Delay(250, waitToken).ConfigureAwait(false);
                }
            }

            try
            {
                if (!_tmdbActorSyncSlot.Wait(0, token))
                {
                    task.SetBudgetWait("WaitingForConcurrencySlot", "Une autre synchronisation des acteurs est en cours");
                    await _tmdbActorSyncSlot.WaitAsync(token).ConfigureAwait(false);
                }
                slotAcquired = true;
                await WaitForCatalogAsync(token).ConfigureAwait(false);
                TakeBatch();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var completed = await _tmdbMetadataService.SynchronizeActorProfilesAsync(libraryKey,
                    libraryName, libraryLanguage, batch.ToArray(), WaitForCatalogAsync, token).ConfigureAwait(false);
                BackgroundSchedulerTrace.Event("ACTOR_SYNC_TIMING",
                    $"library={libraryKey} files={batch.Count} elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
                token.ThrowIfCancellationRequested();
                if (completed) task.Complete();
                else task.Fail("Certaines fiches d’acteurs restent à synchroniser.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                task.Cancelled();
            }
            catch (Exception error)
            {
                task.Fail("La synchronisation des acteurs n’a pas pu se terminer.");
                BackgroundSchedulerTrace.Event("ACTOR_SYNC_FAILED", $"library={libraryKey} error={error.Message}");
            }
            finally
            {
                if (slotAcquired) _tmdbActorSyncSlot.Release();
            }
        }

        Queue();
    }
}
