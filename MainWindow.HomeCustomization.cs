using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private void PruneDeletedHomeLibraries()
    {
        var available = _mediaLibraries.Select(GetLibraryHomeKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var section in _homeSections)
            section.LibraryKeys.RemoveAll(key => !available.Contains(key));
    }

    private bool TryMigrateLegacyHomeSnapshot(LibraryHomeSnapshotDocument snapshot)
    {
        // The previous Home had the same card format but no section identifiers.
        // Reuse its validated cards on the first launch after this migration.
        if (!string.Equals(snapshot.LibraryConfigurationFingerprint,
                GetLibraryHomeConfigurationFingerprint(includeSections: false),
                StringComparison.Ordinal) ||
            !string.Equals(JsonSerializer.Serialize(_homeSections),
                JsonSerializer.Serialize(HomeSectionSettingsCatalog.Normalize(null)),
                StringComparison.Ordinal))
            return false;

        var groups = new Dictionary<string, List<LibraryHomeSnapshotEntry>>(
            StringComparer.Ordinal);
        foreach (var section in snapshot.Sections)
        {
            // Retired legacy sections must not be relabelled as Recent.
            if (section.Title is "Favoris" or "Favorites") continue;
            var id = section.Title switch
            {
                "À regarder" => "Watchlist",
                "Continuer à regarder" => "Continue",
                "Récemment vus" => "RecentlyWatched",
                _ => "Recent"
            };
            if (!groups.TryGetValue(id, out var entries))
                groups[id] = entries = [];
            entries.AddRange(section.Entries);
        }
        snapshot.Sections = _homeSections.Where(section => section.Enabled)
            .Where(section => groups.ContainsKey(section.Id))
            .Select(section => new LibraryHomeSnapshotSection
            {
                Id = section.Id,
                Title = HomeSectionSettingsCatalog.Title(section.Id),
                Entries = groups[section.Id]
                    .GroupBy(entry => entry.LibraryKey + "|" + entry.Path,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .OrderByDescending(entry => entry.ActivityUtc)
                    .Take(section.MaxItems).ToList()
            }).ToList();
        snapshot.LibraryConfigurationFingerprint =
            GetLibraryHomeConfigurationFingerprint();
        UiPerformanceTrace.Event("HOME_CACHE_STATE", "legacy_sections_migrated=true");
        return true;
    }

    private IReadOnlyList<LibraryHomeMediaEntry> BuildConfiguredHomeSection(
        HomeSectionSettings settings,
        IReadOnlyList<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> allEntries)
    {
        var source = allEntries.Where(entry => settings.LibraryKeys.Count == 0 ||
                settings.LibraryKeys.Contains(GetLibraryHomeKey(entry.Library),
                    StringComparer.OrdinalIgnoreCase))
            .Where(entry => settings.ContentType switch
            {
                "Films" => !entry.IsSeries,
                "Séries" => entry.IsSeries,
                _ => true
            }).ToArray();

        IReadOnlyList<LibraryHomeMediaEntry> results = settings.Id switch
        {
            "Continue" => BuildHomeContinueEntries(source),
            "RecentlyWatched" => BuildHomeWatchedEntries(source),
            "Recent" => BuildHomeRecentEntries(source).Values.SelectMany(value => value).ToArray(),
            "Watchlist" => BuildHomePersonalEntries(source, MediaUserStateField.Watchlist),
            "SeriesStarted" => BuildHomeContinueEntries(source.Where(item => item.IsSeries)),
            "NextEpisodes" => BuildHomeNextEpisodeEntries(source),
            "Unwatched" => BuildHomeGroupedEntries(source, group =>
                group.All(item => !GetProgressWatched(item.Path))),
            "TopRated" => BuildHomeGroupedEntries(source, group =>
                group.Any(item => item.Metadata?.TmdbRating is > 0)),
            "Playlist" => BuildHomePlaylistEntries(settings, source),
            "Random" => BuildHomeGroupedEntries(source, _ => true),
            "ThisWeek" => BuildHomeRecentEntries(source).Values.SelectMany(value => value)
                .Where(entry => entry.ActivityUtc >= DateTime.UtcNow.AddDays(-7))
                .ToArray(),
            _ => []
        };
        if (settings.HideWatched)
            results = results.Where(entry => !IsHomeCardWatched(entry, source)).ToArray();
        var sorted = SortHomeSectionEntries(results, settings, source);
        return sorted.Take(settings.MaxItems).ToArray();
    }

    private IReadOnlyList<LibraryHomeMediaEntry> BuildHomeGroupedEntries(
        IEnumerable<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> source,
        Func<IReadOnlyList<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)>, bool> predicate)
    {
        var cards = new List<LibraryHomeMediaEntry>();
        foreach (var group in source.GroupBy(item => (item.Library, item.GroupKey)))
        {
            var members = group.ToArray();
            if (!predicate(members)) continue;
            var first = members[0];
            var card = first.IsSeries
                ? ResolveHomeSeriesCardSource(members.Select(item =>
                    (item.Path, item.Metadata)))
                : ResolveHomeMovieCardSource(members.Select(item =>
                    (item.Path, item.Metadata)));
            cards.Add(new LibraryHomeMediaEntry(first.Library, card.Path,
                card.Metadata, members.Max(item => item.ActivityUtc)));
        }
        return cards;
    }

    private IReadOnlyList<LibraryHomeMediaEntry> BuildHomeNextEpisodeEntries(
        IEnumerable<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> source)
    {
        var episodes = new List<LibraryHomeMediaEntry>();
        foreach (var group in source.Where(item => item.IsSeries)
                     .GroupBy(item => (item.Library, item.GroupKey)))
        {
            var members = group.Where(item => IsMainSeriesPlaybackMember(item.Path, item.Metadata, item.Library)).ToArray();
            if (members.Length == 0) continue;
            if (!members.Any(item => GetProgressStarted(item.Path) ||
                                     GetProgressWatched(item.Path))) continue;
            var ordered = members.OrderBy(item => SeriesPlaybackPolicy.Season(item.Path, item.Metadata?.SeasonNumber) ?? int.MaxValue)
                .ThenBy(item => item.Metadata?.EpisodeNumber ?? int.MaxValue)
                .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (HasSeriesOrganization(members[0].Path, members[0].Metadata, members[0].Library))
            {
                var positions = GetLocalSeriesEntries(GetSeriesTmdbId(members[0].Metadata), members[0].Path, members[0].Library)
                    .Select((item, index) => (item.Path, index)).ToDictionary(item => item.Path, item => item.index, StringComparer.OrdinalIgnoreCase);
                ordered = members.OrderBy(item => positions.GetValueOrDefault(item.Path, int.MaxValue)).ToArray();
            }
            var nextIndex = SeriesPlaybackPolicy.SelectStartIndex(ordered,
                item => GetProgressWatched(item.Path), replayWhenComplete: false);
            if (nextIndex < 0) continue;
            var next = ordered[nextIndex];
            if (string.IsNullOrWhiteSpace(next.Path)) continue;
            episodes.Add(new LibraryHomeMediaEntry(next.Library, next.Path,
                next.Metadata, members.Max(item => item.ActivityUtc)));
        }
        return episodes;
    }

    private IReadOnlyList<LibraryHomeMediaEntry> BuildHomePlaylistEntries(
        HomeSectionSettings settings,
        IReadOnlyList<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> source)
    {
        var playlist = _customPlaylists.FirstOrDefault(item => item.Id == settings.PlaylistId);
        if (playlist is null) return [];
        var byPath = source.GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        var result = new List<LibraryHomeMediaEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in GetCustomPlaylistMediaItems(playlist))
        {
            var representative = GetCustomPlaylistRepresentativePath(item.Path);
            if (representative is null ||
                !byPath.TryGetValue(representative, out var match)) continue;
            var identity = GetLibraryHomeKey(match.Library) + "|" + match.GroupKey;
            if (!seen.Add(identity)) continue;
            var members = source.Where(entry => ReferenceEquals(entry.Library,
                    match.Library) && string.Equals(entry.GroupKey, match.GroupKey,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
            var card = match.IsSeries
                ? ResolveHomeSeriesCardSource(members.Select(entry =>
                    (entry.Path, entry.Metadata)))
                : ResolveHomeMovieCardSource(members.Select(entry =>
                    (entry.Path, entry.Metadata)));
            result.Add(new LibraryHomeMediaEntry(match.Library, card.Path,
                card.Metadata, item.AddedUtc));
        }
        return result;
    }

    private bool IsHomeCardWatched(LibraryHomeMediaEntry card,
        IReadOnlyList<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> source)
    {
        var groupKey = GetHomeMediaGroupKey(card.Library, card.Path, card.Metadata);
        var members = source.Where(item => ReferenceEquals(item.Library,
                card.Library) && string.Equals(item.GroupKey, groupKey,
                StringComparison.OrdinalIgnoreCase)).ToArray();
        return members.Length > 0 && members.All(item => GetProgressWatched(item.Path));
    }

    private IEnumerable<LibraryHomeMediaEntry> SortHomeSectionEntries(
        IReadOnlyList<LibraryHomeMediaEntry> entries, HomeSectionSettings settings,
        IReadOnlyList<(MediaLibraryData Library, string Path,
            TmdbMediaMetadata? Metadata, DateTime ActivityUtc, string GroupKey,
            bool IsSeries)> source)
    {
        var criterion = settings.SortCriterion;
        if (settings.Id == "Random")
            return entries.OrderBy(entry => ComputeLibraryHomeFingerprint(
                $"{_homeRandomSeed}|{entry.Path}"), StringComparer.Ordinal);
        if (criterion is "Default" or "Ordre de playlist")
            return settings.SortDescending && criterion == "Ordre de playlist"
                ? entries.Reverse() : entries;
        if (criterion is "Note TMDB" or "Durée")
        {
            var withValues = entries.Select(entry => (Entry: entry,
                    Value: GetLibraryNumericSortValue(entry.Path, criterion,
                        entry.Library, entry.Metadata)))
                .ToArray();
            var sorted = settings.SortDescending
                ? withValues.Where(item => item.Value is not null)
                    .OrderByDescending(item => item.Value)
                : withValues.Where(item => item.Value is not null)
                    .OrderBy(item => item.Value);
            return sorted.Concat(withValues.Where(item => item.Value is null))
                .Select(item => item.Entry);
        }
        if (criterion is "Date d’ajout" or "Dernière lecture")
        {
            // A series/work card can use its first file as navigation identity.
            // Recency belongs to the whole group, not just that first episode.
            var lastActivity = criterion == "Dernière lecture"
                ? source.GroupBy(item => (item.Library, item.GroupKey))
                    .ToDictionary(group => group.Key,
                        group => group.Max(item => item.ActivityUtc))
                : null;
            DateTime Timestamp(LibraryHomeMediaEntry entry) => criterion == "Dernière lecture"
                ? lastActivity!.GetValueOrDefault((entry.Library,
                    GetHomeMediaGroupKey(entry.Library, entry.Path, entry.Metadata)),
                    entry.ActivityUtc)
                : entry.Library.RecentlyAdded?.FirstOrDefault(item =>
                    string.Equals(item.Path, entry.SourcePath ?? entry.Path,
                        StringComparison.OrdinalIgnoreCase))?.AddedUtc ?? entry.ActivityUtc;
            return settings.SortDescending
                ? entries.OrderByDescending(Timestamp)
                : entries.OrderBy(Timestamp);
        }
        string Key(LibraryHomeMediaEntry entry) => criterion == "Alphanumérique"
            ? GetHomeMediaTitle(entry.Library, entry.Path, entry.Metadata)
            : GetLibraryMetadataValues(entry.Path, criterion, entry.Metadata)
                .FirstOrDefault() ?? string.Empty;
        return settings.SortDescending
            ? entries.OrderByDescending(Key, NaturalTextComparer.Instance)
            : entries.OrderBy(Key, NaturalTextComparer.Instance);
    }
}
