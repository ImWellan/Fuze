using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private int _collectionUsesKnownDefinitions, _knownCollectionRefreshQueued, _knownCollectionRefreshGeneration;
    private Dictionary<int, string> _knownCollectionFingerprints = [];

    private void QueueKnownCollectionDefinitionsChanged()
    {
        if (_isClosing || Dispatcher.HasShutdownStarted || Volatile.Read(ref _collectionUsesKnownDefinitions) == 0) return;
        Interlocked.Increment(ref _knownCollectionRefreshGeneration);
        if (Interlocked.Exchange(ref _knownCollectionRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            var generation = Volatile.Read(ref _knownCollectionRefreshGeneration);
            try
            {
                var latest = await _backgroundTaskScheduler.Schedule("collection.known-definitions",
                    BackgroundWorkPriority.Offscreen, BackgroundResource.Disk,
                    _ => SeriesCollectionStore.ReadKnownDefinitions().ToDictionary(pair => pair.Key,
                        pair => SeriesCollectionStore.DefinitionFingerprint(pair.Value)),
                    cancellationToken: ApplicationStartup.Cancellation);
                if (_isClosing) return;
                var changed = latest.Keys.Concat(_knownCollectionFingerprints.Keys).Distinct()
                    .Where(id => latest.GetValueOrDefault(id) != _knownCollectionFingerprints.GetValueOrDefault(id)).ToArray();
                _knownCollectionFingerprints = latest;
                foreach (var id in changed) QueueCollectionFactsChanged(id);
            }
            catch (OperationCanceledException) when (ApplicationStartup.Cancellation.IsCancellationRequested) { }
            catch (Exception error) { UiPerformanceTrace.Event("COLLECTION_KNOWN_STRUCTURE_REFRESH_FAILED", error.ToString()); }
            finally
            {
                Volatile.Write(ref _knownCollectionRefreshQueued, 0);
                if (!_isClosing && generation != Volatile.Read(ref _knownCollectionRefreshGeneration))
                    QueueKnownCollectionDefinitionsChanged();
            }
        }));
    }
}
