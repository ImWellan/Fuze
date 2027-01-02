using System.IO;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _catalogSeriesQueue;

    private LocalSeriesEntry[] GetRegularSeriesPlaybackEntries(int seriesId, string path, MediaLibraryData? library) =>
        GetLocalSeriesEntries(seriesId, path, library)
            .Where(item => SeriesPlaybackPolicy.IsRegular(item.SeasonNumber, item.CustomSeason) &&
                SeriesPlaybackPolicy.IsRegular(SeriesPlaybackPolicy.Season(item.Path, item.Metadata.SeasonNumber ?? item.SeasonNumber)) && File.Exists(item.Path))
            .OrderBy(item => item.SeasonNumber).ThenBy(item => item.EpisodeNumber)
            .ThenBy(item => item.Path, NaturalPathComparer.Instance).ToArray();

    private static bool IsMainSeriesPlaybackMember(string path, TmdbMediaMetadata? metadata, MediaLibraryData library)
    {
        if (!IsSeriesMedia(metadata, library)) return false;
        if (AdaptedPlaybackSeason(path, metadata, library) is { } adapted)
            return SeriesPlaybackPolicy.IsRegular(adapted);
        var season = SeriesPlaybackPolicy.Season(path, metadata?.SeasonNumber);
        return SeriesPlaybackPolicy.IsRegular(season, IsCustomSeriesPlaybackPath(path, metadata, library));
    }

    private static bool IsCustomSeriesPlaybackPath(string path, TmdbMediaMetadata? metadata, MediaLibraryData library) =>
        IsOtherSeasonFile(path) || !HasSeriesOrganization(path, metadata, library) && !LocalEpisodeStructure.TrySeason(path, out _) && GetCustomLocalSeasonFolder(path, library,
            GetLibrarySeriesDisplayGroupKey(path, metadata, true, library)) is not null;

    private void OpenPrimaryLibraryMedia(string path, MediaLibraryData? library = null, TmdbMediaMetadata? metadata = null)
    {
        var target = ResolveSeriesPlaybackPath(path, metadata, library, ordered: true);
        if (target is null) { NoRegularSeriesEpisode(); return; }
        OpenOrResumeLibraryMedia(target, library, orderAnchor: path);
    }

    private void NoRegularSeriesEpisode()
    {
        _startupPlaybackTraceActive = false;
        ShowToast(LocalizationService.Get("Aucun épisode régulier disponible."));
    }

    private bool HasSeriesAutomaticPlaybackPolicy => _catalogSeriesQueue ||
        (_currentIndex >= 0 && _currentIndex < Playlist.Count && _currentPlaybackContext?.IsEpisode == true &&
         MediaLocationsMatch(_currentPlaybackContext.FilePath, Playlist[_currentIndex].Location));

    private bool SuppressSeriesFolderDiscovery => _activeCustomPlaylist is not null || _catalogSeriesQueue ||
        (HasSeriesAutomaticPlaybackPolicy && !SeriesPlaybackPolicy.IsRegular(SeriesPlaybackPolicy.Season(
            Playlist[_currentIndex].Location, _currentPlaybackContext?.SeasonNumber)));

    // Guards restored queues and enhanced discovery too. Pure in-memory metadata
    // plus path parsing; no SQL/TMDB request, no watch-state or association write.
    private bool CanAutomaticallyAdvanceTo(string path)
    {
        if (!HasSeriesAutomaticPlaybackPolicy) return true;
        if (_episodeOrder is { } plan && (plan.Inserted.ContainsKey(path) || plan.ExtraSeason.Contains(path)))
            return File.Exists(path);
        var item = Playlist.FirstOrDefault(item => MediaLocationsMatch(item.Location, path));
        TryGetKnownPlaybackMetadata(path, out var metadata);
        var library = FindOwningMediaLibrary(path, null);
        if (AdaptedPlaybackSeason(path, metadata, library) is { } adapted)
            return SeriesPlaybackPolicy.IsRegular(adapted);
        if (library is not null && IsSeriesMedia(metadata, library) && IsCustomSeriesPlaybackPath(path, metadata, library))
            return false;
        if (item?.PlaybackContext?.IsEpisode == true)
            return SeriesPlaybackPolicy.IsRegular(SeriesPlaybackPolicy.Season(path, item.SeasonNumber));
        if (LibraryMediaTypePolicy.MetadataKind(metadata) == LibraryMediaKind.Movie) return true;
        var season = metadata?.SeasonNumber == 0 ? 0 : item?.SeasonNumber ?? metadata?.SeasonNumber;
        return SeriesPlaybackPolicy.IsRegular(SeriesPlaybackPolicy.Season(path, season));
    }

    private int NextAllowedSeriesQueueIndex(bool previous = false)
    {
        for (var offset = 1; offset <= Playlist.Count; offset++)
        {
            var index = _currentIndex + (previous ? -offset : offset);
            if (index < 0) index = (index % Playlist.Count + Playlist.Count) % Playlist.Count;
            if (index >= Playlist.Count)
            {
                if (!_repeatPlaylist) return -1;
                index %= Playlist.Count;
            }
            if (index >= 0 && CanAutomaticallyAdvanceTo(Playlist[index].Location)) return index;
        }
        return -1;
    }
}
