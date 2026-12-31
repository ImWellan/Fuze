using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private BackgroundTaskElement SynchronizationDisplayElement(MediaLibraryData library, IReadOnlyCollection<string>? targets,
        IReadOnlyDictionary<string, TmdbMediaMetadata>? records = null)
    {
        if (targets is { Count: > 0 })
        {
            var path = targets.First();
            try
            {
                records ??= _mediaRepository.LoadForFiles(targets);
                if (targets.Count == 1)
                {
                    var metadata = records.GetValueOrDefault(path);
                    var identity = _mediaRepository.FindMediaIds([path]).GetValueOrDefault(path) ?? path;
                    return TmdbMetadataService.DisplayElement(metadata, path, identity);
                }
                var entries = targets.Select(file => records.GetValueOrDefault(file)).ToArray();
                var first = entries.FirstOrDefault();
                var seriesId = first?.SeriesTmdbId ?? (first?.MediaType == "tv" ? first.TmdbId : 0);
                if (seriesId > 0 && entries.All(item => item is not null &&
                    (item.SeriesTmdbId ?? (item.MediaType == "tv" ? item.TmdbId : 0)) == seriesId))
                    return BackgroundTaskElementResolver.Media($"tmdb:tv:{seriesId}", EpisodeTitleResolver.SeriesTitle(first!.DisplayTitle));
                if (first?.MediaType == "movie" && first.TmdbId > 0 && entries.All(item => item?.MediaType == "movie" && item.TmdbId == first.TmdbId))
                    return BackgroundTaskElementResolver.Media($"tmdb:movie:{first.TmdbId}", first.DisplayTitle);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                UiPerformanceTrace.Event("TASK_ELEMENT_RESOLUTION_FALLBACK", error.Message);
                if (targets.Count == 1) return BackgroundTaskElementResolver.Media(path, null, path);
            }
        }
        return BackgroundTaskElementResolver.Library(LibraryIndexStore.GetLibraryKey(library), library.Name);
    }
}
