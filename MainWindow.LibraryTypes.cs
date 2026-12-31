using System.Collections.Concurrent;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly ConcurrentDictionary<string, byte> _loggedMediaTypeMismatches = new(StringComparer.Ordinal);

    private void RefreshLibraryTypeContext(MediaLibraryData library)
    {
        // Type is part of every derived presentation, not of the persisted
        // TMDB association. Invalidate projections without rewriting metadata.
        InvalidateLibraryPresentationCache(library);
        _librarySeriesEpisodeIndexes.Remove(library);
        _libraryAdditionalLookupCache = null;
        _collectionGroups.Remove(library);
        _collectionRevision++;
        if (ReferenceEquals(_selectedMediaLibrary, library))
        {
            ++_libraryRefreshGeneration;
            ++_libraryRenderGeneration;
            ++_collectionGeneration;
            _collectionCancellation?.Cancel();
            _collectionFilesInput = null;
            _collectionLibraryTypeInput = null;
            _incompleteCollectionGroups = new(StringComparer.OrdinalIgnoreCase);
            // Guarded programmatic selection: never persists the fallback.
            ApplyGlobalLibraryFilterControls();
            RenderFilteredLibraryItems(preserveScrollPosition: true);
        }
        UiPerformanceTrace.Event("LIBRARY_TYPE_CONTEXT_CHANGED",
            $"library_id={library.NavigationId} type={library.Type} source=configured-library");
    }

    // Called only by the scheduled metadata-read path, never per ComboBox
    // construction/card or from a predicate. IDs are batched and read-only.
    private void AuditLibraryMediaTypes(MediaLibraryData library,
        IReadOnlyDictionary<string, TmdbMediaMetadata> metadata)
    {
        if (_loggedMediaTypeMismatches.Count > 4096) _loggedMediaTypeMismatches.Clear();
        var conflicts = metadata.Where(pair => LibraryMediaTypePolicy.Resolve(library.Type, pair.Value).Mismatch)
            .Where(pair => _loggedMediaTypeMismatches.TryAdd(string.Join('|', library.NavigationId,
                library.Type, pair.Key, pair.Value.MediaType, pair.Value.SeriesTmdbId), 0)).ToArray();
        if (conflicts.Length == 0) return;
        try
        {
            var ids = _mediaRepository.FindMediaIds(conflicts.Select(pair => pair.Key));
            foreach (var (path, item) in conflicts)
            {
                var resolution = LibraryMediaTypePolicy.Resolve(library.Type, item);
                UiPerformanceTrace.Event("MediaTypeConsistencyMismatch",
                    $"library_id={library.NavigationId} library={library.Name} media_id={ids.GetValueOrDefault(path) ?? "unindexed"} " +
                    $"title={item.DisplayTitle} library_type={library.Type} media_type={resolution.Kind} tmdb_type={item.MediaType} " +
                    $"tmdb_id={item.TmdbId} series_id={item.SeriesTmdbId} type_origin={resolution.Origin} " +
                    $"resolution=read-only-projection association_unchanged=true path={path}");
            }
        }
        catch (Exception error)
        {
            // Diagnostic enrichment must not make a valid cached library fail.
            UiPerformanceTrace.Event("MediaTypeConsistencyMismatch",
                $"library_id={library.NavigationId} library_type={library.Type} conflicts={conflicts.Length} id_lookup_failed={error}");
        }
    }
}
