using System.Globalization;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    internal sealed record MobileHomeLibrary(string Id, MediaLibraryData Data);
    internal sealed record MobileHomeSource(IReadOnlyDictionary<string, MobileHomeLibrary> Libraries,
        HomeSectionSettings[] Enabled, LibraryHomeSnapshotSection[]? Sections,
        LibraryHomeSnapshotStore Store, string? CurrentConfiguration);
    internal sealed record MobileHomePage(bool OwnerHome, MobileHomeSection[] Sections, bool Cached = false,
        bool GuestHome = false, bool GuestTracking = false);
    internal sealed record MobileHomeSection(string Id, string Title, MobileHomeCard[] Items);
    internal sealed record MobileHomeCard(string Id, string LibraryId, string LibraryName, string Title, string Year,
        bool HasPoster, string ArtworkVersion, MobileWatchBadge? WatchBadge, double? ProgressPercent, string? Episode, string? FocusEpisodeId);

    internal static MobileHomePage? ReadMobileGuestHome(string bearer, MobileSearchLibrary[] configured, CancellationToken cancellation)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse);
        if (device is not { IsOwner: false }) return null;
        if (!device.CanTrack) return new(false, [], GuestHome: true);
        var grants = ReadMobileGrants(connection, transaction, device);
        var libraries = configured.Where(item => grants.Contains(item.Id)).ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (libraries.Count == 0) return new(false, [], GuestHome: true, GuestTracking: true);
        var sections = new List<MobileHomeSection>(2);
        foreach (bool watched in new[] { false, true })
        {
            using var query = Sql(connection, transaction, """
                WITH shared AS (SELECT value AS id FROM json_each($keys)), personal AS (
                    SELECT e.media_id,e.file_path,p.position_ms,p.duration_ms,p.updated_utc,
                        (SELECT MIN(f.library_key) FROM library_files f JOIN shared s ON s.id=f.library_key
                         WHERE f.file_path=e.file_path COLLATE NOCASE) AS library_id
                    FROM fuze_account_media_progress p JOIN media_entities e ON e.media_id=p.media_id
                    WHERE p.account_id=$account AND p.watched=$watched
                        AND ($watched=1 OR (p.position_ms>0 AND p.position_ms<p.duration_ms))
                )
                SELECT media_id,file_path,position_ms,duration_ms,library_id FROM personal
                WHERE library_id IS NOT NULL ORDER BY updated_utc DESC,media_id LIMIT 20;
                """, ("$keys", JsonSerializer.Serialize(libraries.Keys)), ("$account", device.AccountId), ("$watched", watched));
            query.CommandTimeout = 3;
            var rows = new List<(string Id, string Path, long Position, long Duration, string Library)>();
            using (cancellation.Register(query.Cancel))
            using (var reader = query.ExecuteReader())
                while (reader.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4)));
                }
            var cards = new List<MobileHomeCard>(rows.Count);
            foreach (var row in rows)
            {
                cancellation.ThrowIfCancellationRequested();
                var library = libraries[row.Library];
                var metadata = TmdbMetadataStore.LoadOneCatalog(connection, transaction, row.Path);
                var (title, type, _, _) = MainWindow.DescribeMobileCatalogueEntry(row.Path, metadata, library.Data);
                var season = type == "series" ? SeriesPlaybackPolicy.Season(row.Path, metadata?.SeasonNumber) : null;
                var episode = metadata?.EpisodeNumber;
                if (type == "series" && episode is null && LocalEpisodeStructure.TryNumbers(row.Path, out _, out var parsed))
                    episode = parsed;
                cards.Add(new(row.Id, row.Library, Limit(library.Data.Name, 120), Limit(title, 180),
                    Limit(metadata?.ReleaseYear, 16), !string.IsNullOrEmpty(metadata?.PosterLocalPath),
                    MobilePosterVersion(metadata), watched ? new(true) : null,
                    !watched && row.Duration > 0 ? Math.Clamp(100.0 * row.Position / row.Duration, 0, 100) : null,
                    season is { } s && episode is { } ep ? $"S{s:00} E{ep:00}" : null,
                    type == "series" ? row.Id : null));
            }
            if (cards.Count > 0)
                sections.Add(new(watched ? "RecentlyWatched" : "Continue",
                    watched ? "Récemment vus" : "Continuer à regarder", cards.ToArray()));
        }
        return new(false, sections.ToArray(), GuestHome: true, GuestTracking: true);
    }

    internal static MobileHomePage? ReadMobileHome(string bearer, MobileHomeSource source, CancellationToken cancellation,
        out bool preparing)
    {
        preparing = false;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse);
        if (device is null) return null;
        if (!device.IsOwner) return new(false, []);
        var grants = ReadMobileGrants(connection, transaction, device);
        if (source.Enabled.Length == 0 || !source.Libraries.Values.Any(library => grants.Contains(library.Id)))
            return new(true, []);
        var sectionsSource = source.Sections;
        var cached = sectionsSource is null;
        var configurationChanged = false;
        if (cached)
        {
            // The desktop may resume playback or start in minimal Home mode
            // without rendering its WPF shelves. Read only its saved projection.
            if (!source.Store.TryLoad(out var disk) || disk is null || disk.SavedUtc == default)
            {
                preparing = true;
                return null;
            }
            sectionsSource = disk.Sections.ToArray();
            configurationChanged = !string.Equals(disk.LibraryConfigurationFingerprint,
                source.CurrentConfiguration, StringComparison.Ordinal);
        }
        using var identify = Sql(connection, transaction, """
            SELECT e.media_id FROM media_entities e
            JOIN library_files f ON f.file_path=e.file_path COLLATE NOCASE
            WHERE f.library_key=$library AND f.file_path=$path COLLATE NOCASE LIMIT 1;
            """, ("$library", ""), ("$path", ""));
        identify.CommandTimeout = 2;
        string? Identify(string path, string library)
        {
            identify.Parameters["$library"].Value = library;
            identify.Parameters["$path"].Value = path;
            return identify.ExecuteScalar() is string id && Guid.TryParseExact(id, "N", out _) ? id : null;
        }

        var sections = new List<MobileHomeSection>();
        foreach (var settings in source.Enabled)
        {
            var key = settings.Id;
            // A changed configuration may point the playlist section to an
            // entirely different playlist; never reuse that old selection.
            if (configurationChanged && key == "Playlist") continue;
            var section = sectionsSource?.FirstOrDefault(value => value.Id == key);
            if (section is null) continue;
            var cards = new List<MobileHomeCard>();
            foreach (var entry in section.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!source.Libraries.TryGetValue(entry.LibraryKey, out var library) ||
                    !grants.Contains(library.Id) || string.IsNullOrWhiteSpace(entry.Path) ||
                    settings.LibraryKeys.Count > 0 && !settings.LibraryKeys.Contains(entry.LibraryKey, StringComparer.OrdinalIgnoreCase))
                    continue;
                var (title, type, _, _) = MainWindow.DescribeMobileCatalogueEntry(entry.Path, entry.Metadata, library.Data);
                var state = entry.CardState;
                var badge = HomeWatchBadge(state?.ViewedBadgeText);
                if ((settings.ContentType == "Films" && type == "series") ||
                    (settings.ContentType == "Séries" && type != "series") ||
                    (settings.HideWatched && badge?.Watched == true) || Identify(entry.Path, library.Id) is not { } id)
                    continue;
                var focus = type == "series" && (entry.SourcePath is not null || key == "NextEpisodes")
                    ? Identify(entry.SourcePath ?? entry.Path, library.Id) : null;
                var progress = state?.ProgressPercent;
                cards.Add(new(id, library.Id, Limit(library.Data.Name, 120), Limit(title, 180),
                    Limit(entry.Metadata?.ReleaseYear, 16), !string.IsNullOrEmpty(entry.Metadata?.PosterLocalPath),
                    MobilePosterVersion(entry.Metadata), badge,
                    progress is { } percent && double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : null,
                    focus is null ? null : Limit(state?.EpisodeLabel, 70), focus));
                if (cards.Count == Math.Min(20, settings.MaxItems)) break;
            }
            if (cards.Count != 0) sections.Add(new(section.Id, section.Title, cards.ToArray()));
        }
        if (cached)
            UiPerformanceTrace.Event("MOBILE_HOME_SNAPSHOT", $"source=disk sections={sections.Count} cards={sections.Sum(section => section.Items.Length)}");
        return new(true, sections.ToArray(), cached);
    }

    private static MobileWatchBadge? HomeWatchBadge(string? label)
    {
        if (string.Equals(label, "Vu", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(label, "Watched", StringComparison.OrdinalIgnoreCase)) return new(true);
        var parts = label?.Split('/');
        return parts is { Length: 2 } &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var watched) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total) &&
            total > 0 && watched >= 0 && watched <= total
            ? new(watched == total, watched, total) : null;
    }
}
