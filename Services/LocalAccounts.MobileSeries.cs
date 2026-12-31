using System.IO;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    internal sealed record MobileEpisode(string Id, int Number, string Title, int? RuntimeMinutes,
        long PositionMilliseconds, long DurationMilliseconds, bool HasStill, MobileWatchBadge? WatchBadge);
    internal sealed record MobileSeason(int Id, string Name, MobileWatchBadge WatchBadge);
    internal sealed record MobileEpisodePage(int SeasonId, MobileEpisode[] Items, int? NextOffset, int Offset);
    internal sealed record MobileSeries(MobileSeason[] Seasons, MobileWatchBadge? WatchBadge,
        string? ContinueLabel, MobileEpisodePage? Page);
    private sealed record MobileEpisodeState(string Id, bool Watched, long Position, long Duration, long Version = 0);

    private static readonly string MobilePositionColumn = MobileProgressColumn("position_ms", "position_ms");
    private static readonly string MobileDurationColumn = MobileProgressColumn("duration_ms", "duration_ms");

    internal static MobileSeries? ReadMobileSeries(string bearer, string libraryId, MediaLibraryData library,
        string mediaId, int? seasonId, int offset, CancellationToken cancellation, string? focus = null)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse)
            ?? throw new UnauthorizedAccessException();
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        string? anchorPath;
        using (var command = Sql(connection, transaction, """
            SELECT e.file_path FROM library_files f
            JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            WHERE f.library_key=$key AND e.media_id=$id;
            """, ("$key", libraryId), ("$id", mediaId)))
        {
            anchorPath = command.ExecuteScalar() as string;
        }
        if (anchorPath is null) return null;
        var anchor = TmdbMetadataStore.LoadOneCatalog(connection, transaction, anchorPath);
        var target = MainWindow.DescribeMobileCatalogueEntry(anchorPath, anchor, library);
        if (target.Type != "series") return null;
        var group = target.SeriesKey ?? "file:" + mediaId;
        var (states, metadata) = ReadMobileSeriesRows(connection, transaction, libraryId, library,
            group, device.IsOwner, device.ProgressAccount, cancellation);
        transaction.Commit();
        var episodes = MainWindow.ProjectLocalSeriesEntries(states.Keys,
            metadata, library, target.SeriesKey, readFileStamps: false);
        cancellation.ThrowIfCancellationRequested();
        bool Watched(MainWindow.LocalSeriesEntry item) => states[item.Path].Watched;
        MobileWatchBadge? Count(MainWindow.LocalSeriesEntry[] items)
        {
            if (items.Length == 0) return null;
            var seen = items.Count(Watched);
            return new(seen == items.Length, seen, items.Length);
        }
        bool Regular(MainWindow.LocalSeriesEntry item) => SeriesPlaybackPolicy.IsRegular(item.SeasonNumber, item.CustomSeason) &&
            SeriesPlaybackPolicy.IsRegular(SeriesPlaybackPolicy.Season(item.Path, item.Metadata.SeasonNumber ?? item.SeasonNumber));
        var regular = episodes.Where(Regular).ToArray();
        var recentPartial = !device.IsOwner && device.CanTrack ? regular
            .Where(item => states[item.Path] is { Watched: false, Position: > 0 } state && state.Position < state.Duration)
            .OrderByDescending(item => states[item.Path].Version).FirstOrDefault() : null;
        var nextIndex = SeriesPlaybackPolicy.SelectStartIndex(regular, Watched, replayWhenComplete: true);
        var next = recentPartial ?? (nextIndex >= 0 ? regular[nextIndex] : null);
        int Season(MainWindow.LocalSeriesEntry item) => MobileSeriesSeason(item);
        var groups = episodes.GroupBy(Season).OrderBy(set => set.Key == 0).ToArray();
        var seasons = groups.Select(set => new MobileSeason(set.Key, set.Key == 0 ? "Spéciaux" :
            Limit(set.First().SeasonName, 96), Count(set.ToArray())!)).ToArray();
        var focused = focus is null ? null : episodes.FirstOrDefault(item =>
            string.Equals(states[item.Path].Id, focus, StringComparison.OrdinalIgnoreCase));
        var selectedId = focused is not null ? Season(focused) :
            seasonId ?? (next is not null ? Season(next) : seasons.FirstOrDefault()?.Id);
        var selected = groups.FirstOrDefault(set => set.Key == selectedId)?.ToArray();
        if (seasonId.HasValue && selected is null) return null;
        MobileEpisodePage? page = null;
        if (selected is not null && selectedId is { } id)
        {
            const int size = 30;
            var start = focused is not null ? Array.IndexOf(selected, focused) / size * size :
                Math.Min(offset, selected.Length);
            var items = selected.Skip(start).Take(size).Select(item =>
            {
                var state = states[item.Path];
                var displayMetadata = item.DisplayMetadata;
                var name = EpisodeTitleResolver.ResolveName(displayMetadata,
                    item.Adapted && item.PresentationMetadata is null ? item.Metadata.EpisodeNumber ?? item.EpisodeNumber : item.EpisodeNumber);
                return new MobileEpisode(state.Id, item.EpisodeNumber,
                    Limit(name ?? Path.GetFileNameWithoutExtension(item.Path), 160), displayMetadata.RuntimeMinutes,
                    state.Watched ? 0 : Math.Clamp(state.Position, 0, Math.Max(0, state.Duration)),
                    Math.Max(0, state.Duration), !string.IsNullOrWhiteSpace(displayMetadata.EpisodeStillLocalPath),
                    state.Watched ? new(true) : null);
            }).ToArray();
            page = new(id, items, start + size < selected.Length ? start + size : null, start);
        }
        var label = next is null ? null : $"S{next.SeasonNumber:00} E{next.EpisodeNumber:00}";
        return new(seasons, Count(episodes), label, page);
    }

    private static int MobileSeriesSeason(MainWindow.LocalSeriesEntry item) =>
        item.Metadata.SeasonNumber == 0 || (!item.CustomSeason && SeriesPlaybackPolicy.Season(item.Path,
            item.Metadata.SeasonNumber ?? item.SeasonNumber) == 0) ? 0 : item.SeasonNumber;

    private static (Dictionary<string, MobileEpisodeState> States, Dictionary<string, TmdbMediaMetadata> Metadata)
        ReadMobileSeriesRows(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
            string libraryId, MediaLibraryData library, string group, bool owner, string account, CancellationToken cancellation)
    {
        var states = new Dictionary<string, MobileEpisodeState>(StringComparer.OrdinalIgnoreCase);
        var metadata = new Dictionary<string, TmdbMediaMetadata>(StringComparer.OrdinalIgnoreCase);
        using (var command = Sql(connection, transaction, $"""
            SELECT e.media_id, f.file_path,
                   CASE WHEN m.summary_payload <> '' THEN m.summary_payload ELSE m.payload END,
                   NULL, NULL, {MobileWatchedColumn}, {MobilePositionColumn}, {MobileDurationColumn},
                   {MobileProgressColumn("updated_ticks", "updated_utc")}
            FROM library_files f
            JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN media_metadata m ON m.file_path=f.file_path COLLATE NOCASE
            WHERE f.library_key=$key ORDER BY f.ordinal;
            """, ("$key", libraryId), ("$owner", owner), ("$account", account)))
        {
            command.CommandTimeout = 5;
            using var interrupt = cancellation.Register(command.Cancel);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (!TryReadCatalogueEntry(reader, library, out var key, out var entry) || !entry.CountsAsEpisode ||
                    !string.Equals(key, group, StringComparison.OrdinalIgnoreCase)) continue;
                states[entry.Path] = new(entry.Id, reader.GetBoolean(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8));
                if (entry.Metadata is not null) metadata[entry.Path] = entry.Metadata;
            }
        }
        return (states, metadata);
    }
}
