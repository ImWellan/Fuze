using System.IO;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    // One physical name in both UI languages, using the existing local-season identity.
    private const string OtherSeasonFolder = LocalEpisodeStructure.OtherFolder;
    private static readonly int OtherSeasonId = CustomSeasonViewId(OtherSeasonFolder);
    private Dictionary<string, OtherSeasonMatch> _otherMatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingOtherMatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingOtherArtwork = new(StringComparer.OrdinalIgnoreCase);

    private async Task AssociateOtherFileAsync(string path, MediaLibraryData library)
    {
        if (_isClosing || _librarySelectionModeActive || !IsOtherSeasonFile(path) || !_pendingOtherMatches.Add(path)) return;
        using var associationWindow = _healthCenterService.DeferAnalysisForAssociation(refresh: false);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException();
            var stamp = (file.Length, file.LastWriteTimeUtc);
            var current = _otherMatches.GetValueOrDefault(path);
            var search = new TmdbAssociationDialog(_tmdbMetadataService, path,
                current is null ? Path.GetFileNameWithoutExtension(path) : EpisodeTitleResolver.SeriesTitle(current.Title),
                library.Language,
                initialMediaType: current?.Type == "movie" ? "movie" : current is null ? "" : "tv",
                otherFile: true);
            if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(search, this)) != true || _isClosing) return;
            using var association = _healthCenterService.DeferAnalysisForAssociation();
            if (search.DoNotAssociate)
            {
                await ExcludeTmdbMatchAsync(path, stamp, library, ContextMenuContext.Episode);
                return;
            }
            if (search.OtherSelection is not { Id: > 0 } match) return;

            await SaveFileAssociationAsync(path, stamp, match);
        }
        catch (OperationCanceledException) when (_isClosing || ApplicationStartup.Cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            WriteDiagnosticLog($"Other TMDB association: {error.GetType().Name}");
            if (!_isClosing) ShowToast(LocalizationService.GetKey("Association.Other.SaveFailed"));
        }
        finally { _pendingOtherMatches.Remove(path); }
    }

    private async Task ExcludeTmdbMatchAsync(string path, (long Length, DateTime LastWriteTimeUtc) stamp,
        MediaLibraryData library, ContextMenuContext? context)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        // A series card is represented by one file. Only expand that scope
        // for the card itself, never for an episode, a bonus or a diagnostic.
        if (context is ContextMenuContext.Series or ContextMenuContext.Season &&
            GetSeriesFolderGroupKey(path, library) is { Length: > 0 } folder)
        {
            GetLibraryCardSnapshot(library, out var files, out _);
            var hasSeason = TryGetSeriesSeasonNumber(path, out var season);
            foreach (var file in files)
            {
                if (IsOtherSeasonFile(file) || !string.Equals(folder,
                    GetSeriesFolderGroupKey(file, library), StringComparison.OrdinalIgnoreCase)) continue;
                if (context == ContextMenuContext.Season && (!hasSeason ||
                    !TryGetSeriesSeasonNumber(file, out var number) || number != season)) continue;
                paths.Add(file);
            }
        }

        await RunScheduled(() =>
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Length, file.LastWriteTimeUtc) != stamp)
                throw new IOException(LocalizationService.GetKey("Association.Other.SaveFailed"));
            _mediaRepository.Remove(paths, excludeFromMatching: true);
        }, BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        if (_isClosing) return;
        foreach (var file in paths)
        {
            _otherMatches.Remove(file);
            _libraryFullMetadataByFile.Remove(file);
        }
        _localSeriesProjections.Clear();
        ReplaceSynchronizationProblemsForFiles(library, paths, []);
        InvalidateLibraryPresentationCache(library);
        if (ReferenceEquals(_selectedMediaLibrary, library))
        {
            var remaining = new Dictionary<string, TmdbMediaMetadata>(_libraryMetadataByFile,
                StringComparer.OrdinalIgnoreCase);
            foreach (var file in paths) remaining.Remove(file);
            _libraryMetadataByFile = remaining;
            if (_libraryDetailMediaPath is { } detail && paths.Contains(detail))
                _libraryDetailMetadata = null;
            if (_isLibraryHomeVisible && !_isLibraryPlaylistsVisible)
                await LoadSelectedLibraryFilesAsync(library, preserveDetails: true);
        }
        if (_isClosing) return;
        QueueLibraryHomeSectionsRefresh(force: true, source: "tmdb_exclusion");
        ShowToast(LocalizationService.Get("Association automatique TMDB désactivée pour ce média."));
    }

    private async Task SaveFileAssociationAsync(string path, (long Length, DateTime LastWriteTimeUtc) stamp,
        OtherSeasonMatch match)
    {
        await RunScheduled(() =>
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Length, file.LastWriteTimeUtc) != stamp) throw new IOException(
                LocalizationService.GetKey("Association.Other.SaveFailed"));
            _mediaRepository.SaveOtherSeasonMatch(path, match);
        }, BackgroundResource.Sql, BackgroundWorkPriority.UserSynchronization);
        if (_isClosing) return;
        if (_librarySelectedSeasonNumber is int season &&
            _libraryDetailEpisodesBySeason.TryGetValue(season, out var currentCards) &&
            currentCards.Any(card => string.Equals(card.LocalFilePath, path, StringComparison.OrdinalIgnoreCase)))
        {
            var seriesId = GetSeriesTmdbId(_libraryDetailMetadata);
            _otherMatches[path] = match;
            _libraryDetailEpisodesBySeason[season] = BuildCachedOfficialEpisodeCards(seriesId, season);
            BuildLibrarySeriesEpisodeCards(seriesId, season);
            _ = LoadOtherArtworkAsync(path, match, seriesId, season);
        }
        ShowToast(LocalizationService.Get("Association TMDB mise à jour."));
    }

    private async Task LoadOtherArtworkAsync(string path, OtherSeasonMatch match, int seriesId, int season)
    {
        if (_isClosing || string.IsNullOrWhiteSpace(match.ImageReference) || !string.IsNullOrEmpty(match.Artwork)) return;
        var key = $"{path}|{match.Type}|{match.Id}|{match.ImageReference}";
        if (!_pendingOtherArtwork.Add(key)) return;
        try
        {
            var artwork = await _tmdbMetadataService.CacheOtherArtworkAsync(match, ApplicationStartup.Cancellation);
            if (_isClosing || string.IsNullOrWhiteSpace(artwork)) return;
            var updated = match with { Artwork = artwork };
            var saved = await RunScheduled(() => _mediaRepository.TryUpdateOtherArtwork(path, match, updated));
            if (!saved || _isClosing || _librarySelectedSeasonNumber != season ||
                GetSeriesTmdbId(_libraryDetailMetadata) != seriesId ||
                _otherMatches.GetValueOrDefault(path) != match) return;
            _otherMatches[path] = updated;
            _libraryDetailEpisodesBySeason[season] = BuildCachedOfficialEpisodeCards(seriesId, season);
            BuildLibrarySeriesEpisodeCards(seriesId, season);
        }
        catch (Exception error) { WriteDiagnosticLog($"Other TMDB artwork: {error.GetType().Name}"); }
        finally { _pendingOtherArtwork.Remove(key); }
    }

    private static bool IsOtherSeasonFolder(string? name) =>
        string.Equals(name, OtherSeasonFolder, StringComparison.OrdinalIgnoreCase);

    private static bool IsOtherSeasonFile(string path) => LocalEpisodeStructure.IsOtherFile(path);

    // Keep indexing, the association title and the folder command on the same
    // series root. "Autre" is never parsed as a numbered season or specials.
    private static int FindSeriesSeasonDirectory(string[] directories)
    {
        var index = Array.FindIndex(directories, part => TryParseSeriesSeasonDirectoryName(part, out _));
        return index < 0 && directories.Length > 0 && IsOtherSeasonFolder(directories[^1])
            ? directories.Length - 1 : index;
    }

    private static string? GetOtherSeasonDirectory(string anchor, MediaLibraryData? library)
    {
        if (library?.Folders is not { Count: > 0 } || !Path.IsPathFullyQualified(anchor)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchor));
            var root = library.Folders.Where(folder => !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder))
                .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
                .Where(folder => full.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder :
                    folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(folder => folder.Length).FirstOrDefault();
            if (root is null || TryParseSeriesSeasonDirectoryName(Path.GetFileName(root), out _)) return null;

            // Never fall back to a shared library root for loose episode files.
            var directory = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            if (directory is null || directory.Equals(root, StringComparison.OrdinalIgnoreCase)) return null;
            var parts = Path.GetRelativePath(root, directory).Split(Path.DirectorySeparatorChar);
            var series = FindSeriesSeasonDirectory(parts) switch
            {
                0 => root,
                -1 => Path.Combine(root, parts[0]),
                var index => Path.Combine(root, Path.Combine(parts[..index]))
            };
            if (Path.GetFileName(series).Length == 0) return null;
            return Path.Combine(series, OtherSeasonFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task CreateOtherSeasonAsync(string path, MediaLibraryData library)
    {
        var other = GetOtherSeasonDirectory(path, library);
        if (other is null)
        {
            ShowToast(LocalizationService.GetKey("Library.OtherSeason.NoFolder"));
            return;
        }
        try
        {
            var existed = await Task.Run(() =>
            {
                if (!Directory.Exists(Path.GetDirectoryName(other)) || (!File.Exists(path) && !Directory.Exists(path)))
                    throw new DirectoryNotFoundException();
                if (Directory.Exists(other)) return true;
                Directory.CreateDirectory(other);
                return false;
            });
            if (_isClosing) return;
            if (!_librarySeriesEpisodesPageVisible && _libraryDetailMediaPath is { } shown &&
                string.Equals(GetOtherSeasonDirectory(shown, _selectedMediaLibrary), other, StringComparison.OrdinalIgnoreCase))
                BuildLibrarySeriesSeasonCards();
            ShowToast(LocalizationService.GetKey(existed ? "Library.OtherSeason.Exists" : "Library.OtherSeason.Created"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            WriteDiagnosticLog($"Other season: {ex.Message}");
            ShowToast(LocalizationService.GetKey("Library.OtherSeason.Failed"));
        }
    }
}
