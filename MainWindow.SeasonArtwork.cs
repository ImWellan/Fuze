using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private static readonly DependencyProperty RenderedSeasonPosterKeyProperty =
        DependencyProperty.RegisterAttached("RenderedSeasonPosterKey", typeof(string), typeof(MainWindow));
    private static readonly DependencyProperty ArtworkRequestVersionProperty =
        DependencyProperty.RegisterAttached("ArtworkRequestVersion", typeof(Guid), typeof(MainWindow));
    private sealed record SeasonArtworkSurface(WeakReference<FrameworkElement> Host,
        TmdbSeriesSeasonMetadata Initial, string? Language, double Width, double Height,
        TmdbMediaMetadata? Metadata = null);
    private readonly List<SeasonArtworkSurface> _seasonArtworkSurfaces = [];
    private readonly Dictionary<string, string> _seasonArtworkFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _seasonArtworkWatcher;
    private int _seasonArtworkQueued, _seasonArtworkGeneration;
    private int _seasonPosterAssetDirty;

    private void InitializeSeasonArtworkUpdates()
    {
        _mediaRepository.SeriesChanged += SeasonArtwork_OnSeriesChanged;
        try
        {
            _seasonArtworkWatcher = new FileSystemWatcher(StorageRootService.MetadataRoot, "tmdb-series-seasons.json")
            { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            _seasonArtworkWatcher.Changed += (_, _) => QueueSeasonArtworkUpdate();
            _seasonArtworkWatcher.Created += (_, _) => QueueSeasonArtworkUpdate();
            _seasonArtworkWatcher.Renamed += (_, _) => QueueSeasonArtworkUpdate();
            _seasonArtworkWatcher.Error += (_, _) => QueueSeasonArtworkUpdate();
            _seasonArtworkWatcher.EnableRaisingEvents = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { UiPerformanceTrace.Event("SEASON_ARTWORK_WATCH_FAILED", error.ToString()); }
        Closed += (_, _) =>
        {
            _mediaRepository.SeriesChanged -= SeasonArtwork_OnSeriesChanged;
            _seasonArtworkWatcher?.Dispose();
        };
    }

    private void SeasonArtwork_OnSeriesChanged(int seriesId) => QueueSeasonArtworkUpdate();
    private void QueueSeasonArtworkUpdate()
    {
        if (_isClosing || Dispatcher.HasShutdownStarted) return;
        Interlocked.Increment(ref _seasonArtworkGeneration);
        if (Interlocked.Exchange(ref _seasonArtworkQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            var generation = Volatile.Read(ref _seasonArtworkGeneration);
            try
            {
                var source = await _backgroundTaskScheduler.Schedule("season.artwork-snapshot",
                    BackgroundWorkPriority.Visible, BackgroundResource.Disk, _ =>
                        _mediaRepository.LoadSeriesArtworkSnapshot().ToDictionary(pair => pair.Key,
                            pair => (Seasons: (IReadOnlyList<TmdbSeriesSeasonMetadata>)pair.Value,
                                Fingerprint: string.Join("\n", pair.Value.Select(season =>
                                    $"{season.SeasonNumber}|{season.PosterLocalPath}|{season.PosterSource}|{season.IsPosterUserEdited}|{season.IsUserEdited}|{season.PosterRemotePath}|{season.PosterSelectionUtc:O}"))),
                            StringComparer.OrdinalIgnoreCase), cancellationToken: ApplicationStartup.Cancellation);
                if (_isClosing || generation != Volatile.Read(ref _seasonArtworkGeneration)) return;
                var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in source)
                {
                    if (_seasonArtworkFingerprints.GetValueOrDefault(key) == value.Fingerprint) continue;
                    _seasonArtworkFingerprints[key] = value.Fingerprint;
                    _librarySeriesSeasonCache[key] = value.Seasons;
                    changed.Add(key);
                }
                _seasonArtworkSurfaces.RemoveAll(surface => !surface.Host.TryGetTarget(out _));
                var assetDirty = Interlocked.Exchange(ref _seasonPosterAssetDirty, 0) != 0;
                foreach (var surface in _seasonArtworkSurfaces)
                    if (assetDirty || changed.Contains(SeasonArtworkKey(surface.Initial.SeriesTmdbId, surface.Language)))
                        RefreshRegisteredSeasonArtwork(surface);
                if (changed.Count > 0)
                    UiPerformanceTrace.Event("SEASON_ARTWORK_COMMIT_OBSERVED", $"keys={string.Join(',', changed)} targets={_seasonArtworkSurfaces.Count}");
            }
            catch (OperationCanceledException) when (ApplicationStartup.Cancellation.IsCancellationRequested) { }
            catch (Exception error)
            { UiPerformanceTrace.Event("SEASON_ARTWORK_REFRESH_FAILED", error.ToString()); }
            finally
            {
                Volatile.Write(ref _seasonArtworkQueued, 0);
                if (!_isClosing && generation != Volatile.Read(ref _seasonArtworkGeneration)) QueueSeasonArtworkUpdate();
            }
        }));
    }

    private static string SeasonArtworkKey(int seriesId, string? language) =>
        $"{seriesId}:{language?.Trim().ToLowerInvariant() ?? string.Empty}";

    private FrameworkElement CreateSeasonPosterSurface(TmdbSeriesSeasonMetadata season, double width, double height)
    {
        var fallback = season.SeasonNumber == OtherSeasonId
            ? GetSeasonPresentationTitle(season, season.SeasonNumber) : $"S{season.SeasonNumber}";
        var surface = (Grid)CreateSeriesImage(ResolveLibrarySeasonPosterPath(season), width, height, fallback);
        RegisterSeasonArtworkSurface(surface, season, _selectedMediaLibrary?.Language, width, height);
        return surface;
    }

    private void RegisterSeasonArtworkSurface(FrameworkElement host, TmdbSeriesSeasonMetadata season,
        string? language, double width, double height, TmdbMediaMetadata? metadata = null)
    {
        if (_seasonArtworkSurfaces.Count >= 64 && _seasonArtworkSurfaces.Count % 64 == 0)
            _seasonArtworkSurfaces.RemoveAll(surface => !surface.Host.TryGetTarget(out _));
        var registration = new SeasonArtworkSurface(new(host), season, language, width, height, metadata);
        _seasonArtworkSurfaces.Add(registration);
        // Also refresh retained/collapsed pages when shown, without rebuilding cards.
        host.IsVisibleChanged += (_, e) => { if (Equals(e.NewValue, true)) RefreshRegisteredSeasonArtwork(registration); };
        host.SetValue(RenderedSeasonPosterKeyProperty, SeasonPosterVersion(season,
            host is Border ? metadata?.PosterLocalPath : ResolveLibrarySeasonPosterPath(season, language)));
        if (host.IsVisible) RefreshRegisteredSeasonArtwork(registration);
    }

    private void RegisterSeasonMetadataPoster(Border host, TmdbMediaMetadata? metadata,
        MediaLibraryData? library, double width, double height, LibraryHomeMediaEntry? home = null)
    {
        var number = home?.SelectionKind == LibrarySelectionKind.Season ? home.SeasonNumber :
            metadata?.EpisodeNumber is null ? metadata?.SeasonNumber : null;
        var seriesId = home?.SeriesTmdbId > 0 ? home.SeriesTmdbId : metadata?.SeriesTmdbId ?? 0;
        if (seriesId <= 0 || number is not >= 0) return;
        var season = new TmdbSeriesSeasonMetadata
        {
            SeriesTmdbId = seriesId,
            SeasonNumber = number.Value,
            PosterLocalPath = metadata?.PosterLocalPath,
            IsPosterUserEdited = false
        };
        RegisterSeasonArtworkSurface(host, season, library?.Language ?? _selectedMediaLibrary?.Language,
            width, height, metadata);
    }

    private void RefreshRegisteredSeasonArtwork(SeasonArtworkSurface surface)
    {
        if (!surface.Host.TryGetTarget(out var host) || !host.IsVisible || _isClosing) return;
        var season = _librarySeriesSeasonCache.GetValueOrDefault(SeasonArtworkKey(surface.Initial.SeriesTmdbId, surface.Language))?
            .FirstOrDefault(item => item.SeasonNumber == surface.Initial.SeasonNumber) ?? surface.Initial;
        RefreshSeasonPosterSurface(host, season, surface.Language, surface.Width, surface.Height);
        if (surface.Metadata is not null)
            surface.Metadata.PosterLocalPath = ResolveLibrarySeasonPosterPath(season, surface.Language);
    }

    private static string SeasonPosterVersion(TmdbSeriesSeasonMetadata season, string? poster)
    {
        long stamp = 0, length = 0;
        try { if (!string.IsNullOrWhiteSpace(poster)) { var file = new FileInfo(poster); if (file.Exists) { stamp = file.LastWriteTimeUtc.Ticks; length = file.Length; } } }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return $"SeasonPoster:{season.SeriesTmdbId}:{season.SeasonNumber}:{poster}:{stamp}:{length}";
    }

    private void RefreshSeasonPosterSurface(FrameworkElement host, TmdbSeriesSeasonMetadata season,
        string? language, double width, double height)
    {
        var poster = ResolveLibrarySeasonPosterPath(season, language);
        var version = SeasonPosterVersion(season, poster);
        if (Equals(host.GetValue(RenderedSeasonPosterKeyProperty), version)) return;
        host.SetValue(RenderedSeasonPosterKeyProperty, version);
        if (!string.IsNullOrWhiteSpace(poster)) _artworkCache.Invalidate(poster);
        if (host is Grid grid)
            QueueLibraryImageLoad(grid, poster, GetAvailableSeriesPosterPath(season.SeriesTmdbId), width, height);
        else if (host is Border border)
            QueueLibraryBorderImageLoad(border, poster, GetLibraryDecodePixelWidth(width), Stretch.UniformToFill, new Thickness(0));
        UiPerformanceTrace.Event("SEASON_POSTER_UI_UPDATED", $"series={season.SeriesTmdbId} season={season.SeasonNumber} source={season.PosterSource} manual={season.HasManualPoster} expected={season.PosterRemotePath} key={version}");
    }
}
