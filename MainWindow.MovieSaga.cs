using System.Windows;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly Dictionary<int, MovieSagaFacts> _movieSagaFacts = [];
    private readonly Dictionary<string, string> _movieSagaDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private object? _movieSagaMetadataInput;
    private MediaLibraryData? _movieSagaLibrary;
    private int[] _movieSagaIds = [];
    private CancellationTokenSource? _movieSagaRecovery;
    private DateTime _movieSagaNextCheckUtc;

    private string[] OrderLibraryPathsBySaga(IEnumerable<string> paths, bool descending)
    {
        GetLibraryCardSnapshot(_selectedMediaLibrary, out _, out var snapshot);
        var entries = paths.Select(path =>
        {
            var work = _mediaRepository.GetMovieWork(path);
            // Match the metadata rendered on the movie card, including multiple
            // physical versions. A card keeps the canonical movie's collection.
            var metadata = work?.Canonical is { } canonical &&
                snapshot.TryGetValue(canonical.Path, out var shared) ? shared : snapshot.GetValueOrDefault(path);
            return new MovieSagaSort.Entry(path, GetLibraryRenderedTitle(path),
                work?.Canonical?.MediaId ?? NavigationMediaId(path) ?? path, metadata,
                metadata is not null ? _movieSagaFacts.GetValueOrDefault(metadata.TmdbId) : null);
        }).ToArray();
        if (_selectedMediaLibrary is { } library && MovieSagaSort.AppliesToLibrary(library.Type))
            QueueMovieSagaRecovery(library, entries);
        return MovieSagaSort.Order(entries, descending, UiPerformanceTrace.IsEnabled ? RecordMovieSagaOrder : null);
    }

    private void RecordMovieSagaOrder(MovieSagaSort.Entry entry, string details)
    {
        if (_movieSagaDiagnostics.TryGetValue(entry.MediaId, out var previous) && previous == details) return;
        if (_movieSagaDiagnostics.Count >= 5000) _movieSagaDiagnostics.Clear();
        _movieSagaDiagnostics[entry.MediaId] = details;
        UiPerformanceTrace.Event("MOVIE_SAGA_ORDER", $"media={entry.MediaId} {details}");
    }

    private void QueueMovieSagaRecovery(MediaLibraryData library, MovieSagaSort.Entry[] entries)
    {
        var movies = entries.Select(entry => entry.Metadata)
            .Where(item => item is { TmdbId: > 0 } &&
                LibraryMediaTypePolicy.MetadataKind(item) == LibraryMediaKind.Movie)
            .Select(item => item!).GroupBy(item => item.TmdbId).Select(group => group.First()).ToArray();
        var ids = movies.Select(item => item.TmdbId).Order().ToArray();
        if (ReferenceEquals(library, _movieSagaLibrary) && ids.SequenceEqual(_movieSagaIds) &&
            ReferenceEquals(_libraryMetadataByFile, _movieSagaMetadataInput) &&
            (_movieSagaRecovery is not null || DateTime.UtcNow < _movieSagaNextCheckUtc)) return;
        CancelMovieSagaRecovery();
        _movieSagaNextCheckUtc = default;
        _movieSagaLibrary = library;
        _movieSagaMetadataInput = _libraryMetadataByFile;
        _movieSagaIds = ids;
        if (ids.Length == 0 || _isClosing || _safeMode.IsSafeMode || HasActiveVideoPlayback) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ApplicationStartup.Cancellation);
        _movieSagaRecovery = cancellation;
        var known = movies.ToDictionary(item => item.TmdbId,
            item => (VerifiedUtc: item.MovieCollectionLoaded ? item.MatchedUtc : default, item.CollectionId));
        _ = RecoverMovieSagaForViewAsync(library, ids, known, cancellation);
    }

    private void CancelMovieSagaRecovery()
    {
        var current = _movieSagaRecovery;
        _movieSagaRecovery = null;
        current?.Cancel();
    }

    private async Task RecoverMovieSagaForViewAsync(MediaLibraryData library, int[] ids,
        Dictionary<int, (DateTime VerifiedUtc, int? CollectionId)> persisted, CancellationTokenSource cancellation)
    {
        using (cancellation)
        {
            var token = cancellation.Token;
            bool IsCurrent() => !_isClosing && !token.IsCancellationRequested &&
                ReferenceEquals(_movieSagaRecovery, cancellation) &&
                ReferenceEquals(_selectedMediaLibrary, library) &&
                CurrentLibrarySortKey() == MovieSagaSort.Criterion;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (!IsCurrent()) return;
                var cached = await BackgroundTaskScheduler.Shared.Schedule("movie-saga.read-cache",
                    BackgroundWorkPriority.Visible, BackgroundResource.Disk, ct =>
                    {
                        var result = new List<MovieSagaFacts>();
                        foreach (var id in ids)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (MovieSagaFactsStore.Read(id) is { } facts) result.Add(facts);
                        }
                        return result;
                    }, cancellationToken: token);
                if (!IsCurrent()) return;
                Publish(cached);
                var now = DateTime.UtcNow;
                var available = cached.ToDictionary(item => item.MovieId);
                var pending = ids.Where(id => !available.TryGetValue(id, out var facts) || !facts.IsFresh(now))
                    .Where(id => persisted[id].VerifiedUtc <= now.AddDays(-14)).ToArray();
                if (pending.Length > 0 && await Task.Run(() => _tmdbMetadataService.IsConfigured, token))
                {
                    var changed = new List<MovieSagaFacts>();
                    var batchSize = 16;
                    foreach (var id in pending)
                    {
                        // Never keep an entire catalogue in the scheduler queue.
                        // Re-evaluate the visible view after every movie.
                        if (!IsCurrent() || !_isLibraryHomeVisible ||
                            LibraryMediaDetailsPanel?.Visibility == Visibility.Visible || HasActiveVideoPlayback) return;
                        var facts = await Task.Run(() => _tmdbMetadataService.RecoverMovieSagaFactsAsync(
                            id, library.Language, token), token);
                        if (!IsCurrent()) return;
                        if (facts is not null) changed.Add(facts);
                        if (changed.Count >= batchSize)
                        {
                            Publish(changed);
                            changed.Clear();
                            batchSize = 48;
                        }
                    }
                    Publish(changed);
                }
                _movieSagaNextCheckUtc = now.AddMinutes(15);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("MOVIE_SAGA_VIEW_RECOVERY_FAILED", error.GetType().Name);
                _movieSagaNextCheckUtc = DateTime.UtcNow.AddMinutes(15);
            }
            finally
            {
                if (ReferenceEquals(_movieSagaRecovery, cancellation)) _movieSagaRecovery = null;
            }

            void Publish(IEnumerable<MovieSagaFacts> facts)
            {
                var orderChanged = false;
                foreach (var fact in facts)
                {
                    var previous = _movieSagaFacts.GetValueOrDefault(fact.MovieId);
                    if (previous is not null && previous.ObservedUtc > fact.ObservedUtc) continue;
                    var original = persisted[fact.MovieId];
                    var previousCollection = previous is null ? original.CollectionId : previous.CollectionId;
                    orderChanged |= fact.ObservedUtc >= original.VerifiedUtc &&
                        (previousCollection is > 0 || fact.CollectionId is > 0) &&
                        (previous?.CollectionId != fact.CollectionId || previous?.ReleaseDate != fact.ReleaseDate ||
                         previous?.CollectionName != fact.CollectionName || previous?.OriginalTitle != fact.OriginalTitle);
                    _movieSagaFacts[fact.MovieId] = fact;
                }
                if (!orderChanged) return;
                _libraryRenderedSnapshots.Remove(library);
                if (IsCurrent() && _isLibraryHomeVisible && !HasActiveVideoPlayback &&
                    LibraryMediaDetailsPanel?.Visibility != Visibility.Visible)
                    RenderFilteredLibraryItems(preserveScrollPosition: true);
            }
        }
    }
}
