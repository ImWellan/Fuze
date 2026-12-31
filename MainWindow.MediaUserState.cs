using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _homeAllKnownMediaHidden;

    private static bool MatchesDisplayUserState(MediaUserState state,
        string displayFilter)
    {
        if (displayFilter == "Masqués") return state.Hidden;
        if (state.Hidden) return false;
        return displayFilter switch
        {
            "À regarder" => state.Watchlist,
            _ => true
        };
    }

    private string ResolveMediaUserStatePath(string path,
        MediaLibraryData? library, TmdbMediaMetadata? metadata = null,
        LibrarySelectionKind kind = LibrarySelectionKind.Media)
    {
        if (kind == LibrarySelectionKind.Episode)
            return path;
        if (kind == LibrarySelectionKind.Season)
        {
            if (Directory.Exists(path)) return path;
            var parent = Path.GetDirectoryName(path);
            return !string.IsNullOrWhiteSpace(parent) &&
                   TryParseSeriesSeasonDirectoryName(Path.GetFileName(parent), out _)
                ? parent : path;
        }
        if (!IsSeriesMedia(metadata, library))
            return path;
        var identity = GetSeriesFolderIdentityKey(path, library);
        if (identity?.StartsWith("flat:", StringComparison.Ordinal) == true)
            return path; // No stable series directory in a flat library.
        var folder = ResolveSeriesRepresentedLocation(path, library);
        return Directory.Exists(folder) ? folder : path;
    }

    private MediaUserState GetMediaUserState(string path,
        MediaLibraryData? library = null, TmdbMediaMetadata? metadata = null,
        LibrarySelectionKind kind = LibrarySelectionKind.Media) =>
        _mediaRepository.GetUserState(ResolveMediaUserStatePath(path,
            library, metadata, kind));

    private string? GetSeriesSeasonStatePath(string path,
        MediaLibraryData? library, TmdbMediaMetadata? metadata)
    {
        if (!IsSeriesMedia(metadata, library)) return null;
        var parent = Path.GetDirectoryName(path);
        return !string.IsNullOrWhiteSpace(parent) &&
               TryParseSeriesSeasonDirectoryName(Path.GetFileName(parent), out _)
            ? parent : null;
    }

    private MediaUserState GetPresentationUserState(string path,
        MediaLibraryData? library, TmdbMediaMetadata? metadata)
    {
        var series = GetMediaUserState(path, library, metadata);
        if (series.Hidden) return series;
        var seasonPath = GetSeriesSeasonStatePath(path, library, metadata);
        if (seasonPath is not null)
        {
            var season = _mediaRepository.GetUserState(seasonPath);
            if (season.Hidden) return season;
        }
        var direct = _mediaRepository.GetUserState(path);
        return direct.Hidden ? direct : series;
    }

    private bool IsMediaHidden(string path, MediaLibraryData? library,
        TmdbMediaMetadata? metadata = null,
        LibrarySelectionKind kind = LibrarySelectionKind.Media) =>
        kind == LibrarySelectionKind.Media
            ? GetPresentationUserState(path, library, metadata).Hidden
            : GetMediaUserState(path, library, metadata, kind).Hidden;

    private object GetMediaOptionsTag(string path, MediaLibraryData? library,
        TmdbMediaMetadata? metadata, object ordinaryTag)
    {
        if (CurrentLibraryStatusFilterKey() != "Masqués" || library is null ||
            !IsSeriesLibrary(library.Type) ||
            GetMediaUserState(path, library, metadata).Hidden)
            return ordinaryTag;
        var seasonPath = GetSeriesSeasonStatePath(path, library, metadata);
        if (seasonPath is not null &&
            _mediaRepository.GetUserState(seasonPath).Hidden)
            return new LibrarySelectionEntry(path, library, metadata,
                LibrarySelectionKind.Season);
        if (!_mediaRepository.GetUserState(path).Hidden)
            return ordinaryTag;
        // A hidden episode in an otherwise visible series must expose its
        // own undo action, not the parent series folder's Hidden flag.
        return new LibrarySelectionEntry(path, library, metadata,
            LibrarySelectionKind.Episode);
    }

    private string? GetHiddenChildDisplayTitle(string path,
        MediaLibraryData? library, TmdbMediaMetadata? metadata)
    {
        if (CurrentLibraryStatusFilterKey() != "Masqués" || library is null ||
            !IsSeriesLibrary(library.Type) ||
            GetMediaUserState(path, library, metadata).Hidden)
            return null;
        var seriesTitle = GetLibraryCardTitle(path, metadata, library);
        var seasonPath = GetSeriesSeasonStatePath(path, library, metadata);
        if (seasonPath is not null &&
            _mediaRepository.GetUserState(seasonPath).Hidden)
            return $"{seriesTitle} — {Path.GetFileName(seasonPath)}";
        if (!_mediaRepository.GetUserState(path).Hidden)
            return null;
        var episodeNumber = metadata?.EpisodeNumber;
        var episodeTitle = episodeNumber is >= 0
            ? BuildEpisodePlaybackTitle(episodeNumber.Value,
                ResolveLibraryEpisodePlaybackName(path, metadata))
            : Path.GetFileNameWithoutExtension(path);
        return $"{seriesTitle} — {episodeTitle}";
    }

    private MediaUserState GetCustomPlaylistUserState(string path)
    {
        var representative = GetCustomPlaylistRepresentativePath(path);
        if (representative is null) return default;
        var library = FindOwningMediaLibrary(representative, null);
        var metadata = GetLibraryCardMetadata(representative, library);
        var kind = File.Exists(path) && metadata?.EpisodeNumber is >= 0
            ? LibrarySelectionKind.Episode
            : Directory.Exists(path) &&
              TryParseSeriesSeasonDirectoryName(Path.GetFileName(path), out _)
                ? LibrarySelectionKind.Season : LibrarySelectionKind.Media;
        if (File.Exists(path))
            return GetPresentationUserState(path, library, metadata);
        var direct = _mediaRepository.GetUserState(path);
        if (direct.Hidden || kind != LibrarySelectionKind.Season)
            return direct;
        var seriesFolder = Path.GetDirectoryName(path);
        return !string.IsNullOrWhiteSpace(seriesFolder) &&
               _mediaRepository.GetUserState(seriesFolder).Hidden
            ? _mediaRepository.GetUserState(seriesFolder) : direct;
    }

    private IReadOnlyList<LibraryHomeMediaEntry> BuildHomePersonalEntries(
        IEnumerable<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> allEntries, MediaUserStateField field)
    {
        var cards = new List<LibraryHomeMediaEntry>();
        foreach (var group in allEntries.GroupBy(entry =>
                     (entry.Library, entry.GroupKey)))
        {
            var entries = group.ToArray();
            if (!entries.Any(entry => GetMediaUserState(entry.Path,
                    entry.Library, entry.Metadata).ValueOf(field)))
                continue;
            var first = entries[0];
            var source = first.IsSeries
                ? ResolveHomeSeriesCardSource(entries.Select(entry =>
                    (entry.Path, entry.Metadata)))
                : ResolveHomeMovieCardSource(entries.Select(entry =>
                    (entry.Path, entry.Metadata)));
            cards.Add(new LibraryHomeMediaEntry(first.Library, source.Path,
                source.Metadata, DateTime.MinValue));
        }
        return cards.OrderBy(entry => GetHomeMediaTitle(entry.Library,
                entry.Path, entry.Metadata), NaturalTextComparer.Instance)
            .Take(HomeSectionSettingsCatalog.MaxAllowedItems).ToArray();
    }

    private void AddMediaUserStateActions(ContextMenu menu, string path,
        MediaLibraryData? library, TmdbMediaMetadata? metadata,
        LibrarySelectionKind kind)
    {
        var state = GetMediaUserState(path, library, metadata, kind);
        AddConfiguredContextAction(menu, ContextActionIds.WatchlistToggle, state.Watchlist ? "Retirer de À regarder" :
            "Ajouter à À regarder", () => ToggleMediaUserState(path, library,
                metadata, kind, MediaUserStateField.Watchlist), iconActive: state.Watchlist);
        var hiddenPath = ResolveMediaUserStatePath(path, library, metadata,
            kind);
        if (!state.Hidden && IsSeriesMedia(metadata, library))
        {
            var seriesPath = ResolveMediaUserStatePath(path, library, metadata);
            var seasonPath = GetSeriesSeasonStatePath(path, library, metadata);
            if (!string.Equals(seriesPath, hiddenPath,
                    StringComparison.OrdinalIgnoreCase) &&
                _mediaRepository.GetUserState(seriesPath).Hidden)
                hiddenPath = seriesPath;
            else if (seasonPath is not null &&
                     _mediaRepository.GetUserState(seasonPath).Hidden)
                hiddenPath = seasonPath;
        }
        var hidden = _mediaRepository.GetUserState(hiddenPath).Hidden;
        AddConfiguredContextAction(menu, ContextActionIds.HiddenToggle, hidden ? "Afficher de nouveau" : "Masquer",
            () => ToggleMediaUserState(hiddenPath, null, null,
                LibrarySelectionKind.Media, MediaUserStateField.Hidden), iconActive: hidden);
    }

    private void ToggleMediaUserState(string path, MediaLibraryData? library,
        TmdbMediaMetadata? metadata, LibrarySelectionKind kind,
        MediaUserStateField field)
    {
        var statePath = ResolveMediaUserStatePath(path, library, metadata, kind);
        var current = _mediaRepository.GetUserState(statePath);
        var previousValue = current.ValueOf(field);
        var nextValue = !previousValue;
        var before = new FuzeUserStateSnapshot(current.MediaId ?? string.Empty,
            statePath, field, previousValue);
        var after = new FuzeUserStateSnapshot(current.MediaId ?? string.Empty,
            statePath, field, nextValue);
        FuzeJournalEntry? entry = null;
        try
        {
            entry = _operationJournal.Create("MediaUserState",
                $"{field} : {Path.GetFileName(statePath)}",
                current.MediaId, before, after, statePath, undoable: true);
            _operationJournal.Start(entry.Id);
            if (!_mediaRepository.TrySetUserState(statePath, field, nextValue,
                    previousValue, out _, out var committed))
                throw new IOException("La préférence du média n’a pas pu être enregistrée.");
            _operationJournal.UpdateAfter(entry.Id, after with
            {
                MediaId = committed.MediaId
            });
            _operationJournal.Complete(entry.Id, undoable: true);
            ShowLatestOperation(entry.Id);
        }
        catch (Exception error)
        {
            if (entry is not null)
            {
                if (_mediaRepository.GetUserState(statePath).ValueOf(field) ==
                    previousValue)
                    _operationJournal.Fail(entry.Id, error);
                else
                    _operationJournal.RequireRecovery(entry.Id, error.ToString());
            }
            ShowToast(LocalizationService.Format("Impossible de modifier le média : {0}", error.Message));
        }
    }

    private void RefreshMediaUserStatePresentation(MediaRepositoryChange change)
    {
        QueueCardQuickActionRefresh(change.FilePath);
        if (!Enum.TryParse<MediaUserStateField>(change.Kind["user_state:".Length..],
                out var field) || !Enum.IsDefined(field))
            return;
        _smartPlaylistService.InvalidateMedia(change.FilePath, field.ToString(),
            _mediaLibraries, _customPlaylists);
        if (field == MediaUserStateField.Hidden)
        {
            _homeAllKnownMediaHidden = false;
            _libraryAdditionalLookupCache = null;
            RefreshVisibleAdditionalMediaCards();
        }
        if (_isLibraryPlaylistsVisible)
        {
            if (_selectedCustomPlaylist is not null)
                RefreshCustomPlaylistMediaCards([change.FilePath]);
            else
                RefreshLibraryPlaylistsCards();
        }
        else if (_selectedMediaLibrary is not null)
        {
            var affected = _libraryAllFiles.Where(path =>
                string.Equals(path, change.FilePath,
                    StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(change.FilePath.TrimEnd('\\', '/') +
                    Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
            RenderFilteredLibraryItems(affected.Length > 0 ? affected : null,
                preserveScrollPosition: true);
            if (field == MediaUserStateField.Hidden &&
                !string.IsNullOrWhiteSpace(_libraryDetailMediaPath) &&
                IsSeriesMedia(_libraryDetailMetadata, _selectedMediaLibrary))
                BuildLibrarySeriesSeasonCards();
        }
        QueueLibraryHomeSectionsRefresh(source: "media_user_state");
        if (field == MediaUserStateField.Hidden)
            ScheduleGlobalSearchPresentation(forceRequery: true);
    }

    private void RefreshVisibleAdditionalMediaCards()
    {
        if (LibraryDetailOwnedActorMediaPanel is null) return;
        foreach (var section in LibraryDetailOwnedActorMediaPanel.Children
                     .OfType<StackPanel>())
        {
            var row = section.Children.OfType<ScrollViewer>()
                .FirstOrDefault()?.Content as StackPanel;
            if (row is null) continue;
            foreach (var button in row.Children.OfType<Button>())
            {
                if (button.Tag is not LibraryAdditionalMediaCard card ||
                    card.LocalPath is not { } path)
                    continue;
                button.Visibility = IsMediaHidden(path, card.Library,
                    card.Metadata) ? Visibility.Collapsed : Visibility.Visible;
            }
            var categoryEnabled = (section.Tag as string) switch
            {
                "related" => _showRelatedMedia,
                "other" => _showOtherMedia,
                "genre" => _showOtherMediaSameGenre,
                _ => true
            };
            section.Visibility = categoryEnabled &&
                row.Children.OfType<Button>().Any(button =>
                    button.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        LibraryDetailOwnedActorMediaPanel.Visibility =
            LibraryDetailOwnedActorMediaPanel.Children.OfType<StackPanel>()
                .Any(section => section.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
    }
}
