using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    internal sealed record MobileWatchItem(string Id, string Path, long Runtime, bool HasProgress,
        long Position, long Duration, bool Watched, long Version);
    internal sealed record MobileWatchSelection(string SessionId, string AccountId, bool Owner, bool CanEdit,
        string LibraryId, string MediaId, int? Season, bool AllSeasons, MobileWatchItem[] Items, long TrackingRevision = 0);

    internal static MobileWatchSelection? ReadMobileWatchSelection(string bearer, string libraryId,
        MediaLibraryData library, string mediaId, int? season, CancellationToken cancellation, bool allSeasons = false)
    {
        if (allSeasons && season is not null) return null;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse)
            ?? throw new UnauthorizedAccessException();
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        using var root = Sql(connection, transaction, """
            SELECT f.file_path FROM library_files f JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            WHERE f.library_key=$key AND e.media_id=$id;
            """, ("$key", libraryId), ("$id", mediaId));
        if (root.ExecuteScalar() is not string path) return null;
        var metadata = TmdbMetadataStore.LoadOneCatalog(connection, transaction, path);
        var anchor = MainWindow.DescribeMobileCatalogueEntry(path, metadata, library);
        var items = new List<MobileWatchItem>();
        if (season is not null || allSeasons)
        {
            if (anchor.Type != "series") return null;
            var (states, descriptions) = ReadMobileSeriesRows(connection, transaction, libraryId, library,
                anchor.SeriesKey ?? "file:" + mediaId, device.IsOwner, device.ProgressAccount, cancellation);
            var episodes = MainWindow.ProjectLocalSeriesEntries(states.Keys, descriptions, library,
                anchor.SeriesKey, readFileStamps: false);
            foreach (var episode in episodes.Where(item => allSeasons || MobileSeriesSeason(item) == season))
            {
                var state = states[episode.Path];
                items.Add(new(state.Id, episode.Path, Math.Max(0, episode.Metadata.RuntimeMinutes ?? 0) * 60000L,
                    state.Version > 0, state.Position, state.Duration, state.Watched, state.Version));
            }
        }
        else
        {
            // Movie badges aggregate versions. Clearing a film clears only
            // its versions inside this explicitly shared library; marking it
            // watched still marks the selected file, as on Windows.
            using var command = Sql(connection, transaction, $"""
                SELECT e.media_id,f.file_path,CASE WHEN m.summary_payload<>'' THEN m.summary_payload ELSE m.payload END,
                       NULL,NULL,{MobileWatchedColumn},{MobilePositionColumn},{MobileDurationColumn},
                       {MobileProgressColumn("updated_ticks", "updated_utc")}
                FROM library_files f JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
                LEFT JOIN media_metadata m ON m.file_path=f.file_path COLLATE NOCASE
                WHERE f.library_key=$key AND (e.media_id=$id OR ($movie AND EXISTS (
                    SELECT 1 FROM movie_versions a JOIN movie_versions b ON a.work_id=b.work_id
                    WHERE a.version_id=$id AND b.version_id=e.media_id))) ORDER BY e.media_id;
                """, ("$key", libraryId), ("$id", mediaId), ("$movie", anchor.Type == "movie"),
                ("$owner", device.IsOwner), ("$account", device.ProgressAccount));
            command.CommandTimeout = 5;
            using var interrupt = cancellation.Register(command.Cancel);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                TryReadCatalogueEntry(reader, library, out _, out var entry);
                items.Add(new(reader.GetString(0), reader.GetString(1),
                    Math.Max(0, entry?.Metadata?.RuntimeMinutes ?? 0) * 60000L, reader.GetInt64(8) > 0,
                    reader.GetInt64(6), reader.GetInt64(7), reader.GetBoolean(5), reader.GetInt64(8)));
            }
        }
        if (items.Count == 0 || items.Count > 5000) return null;
        return new(device.SessionId, device.AccountId, device.IsOwner,
            device.CanTrack, libraryId, mediaId, season, allSeasons,
            items.DistinctBy(item => item.Id).OrderBy(item => item.Id, StringComparer.Ordinal).ToArray(),
            device.TrackingRevision);
    }

    internal static bool AuthorizeMobileWatch(string bearer, MobileWatchSelection selection, bool write)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        return AuthorizeMobileWatch(connection, transaction, bearer, selection, write);
    }
    private static bool AuthorizeMobileWatch(SqliteConnection connection, SqliteTransaction transaction,
        string bearer, MobileWatchSelection selection, bool write)
    {
        var permission = AccountPermission.Browse | (write ? AccountPermission.EditOwnProgress : AccountPermission.None);
        var device = AuthenticateDevice(connection, transaction, bearer, permission);
        if (device is null || device.SessionId != selection.SessionId || device.AccountId != selection.AccountId ||
            device.IsOwner != selection.Owner || (!device.IsOwner &&
                (!device.CanTrack || device.TrackingRevision != selection.TrackingRevision)) ||
            !ReadMobileGrants(connection, transaction, device).Contains(selection.LibraryId))
            return false;
        using var command = Sql(connection, transaction, """
            SELECT COUNT(DISTINCT e.media_id) FROM json_each($targets) t
            JOIN media_entities e ON e.media_id=json_extract(t.value,'$.Id') AND e.file_path=json_extract(t.value,'$.Path') COLLATE NOCASE
            JOIN library_files f ON f.file_path=e.file_path COLLATE NOCASE WHERE f.library_key=$library;
            """, ("$targets", JsonSerializer.Serialize(selection.Items.Select(item => new { item.Id, item.Path }))),
            ("$library", selection.LibraryId));
        return Convert.ToInt64(command.ExecuteScalar()) == selection.Items.Length;
    }

    internal static MobileWatchItem[]? WriteMobileGuestWatch(string bearer, MobileWatchSelection selection,
        MobileWatchItem[] expected, MobileWatchItem[] desired)
    {
        if (selection.Owner) throw new InvalidOperationException("Owner state must use the Windows repository.");
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!AuthorizeMobileWatch(connection, transaction, bearer, selection, true)) throw new UnauthorizedAccessException();
        var after = new List<MobileWatchItem>();
        for (var index = 0; index < expected.Length; index++)
        {
            var before = expected[index]; var target = desired[index];
            using var current = Sql(connection, transaction, """
                SELECT position_ms,duration_ms,watched,updated_utc FROM fuze_account_media_progress
                WHERE account_id=$account AND media_id=$id;
                """, ("$account", selection.AccountId), ("$id", before.Id));
            using (var reader = current.ExecuteReader())
            {
                var exists = reader.Read();
                if (exists != before.HasProgress || exists && (reader.GetInt64(0) != before.Position ||
                    reader.GetInt64(1) != before.Duration || reader.GetBoolean(2) != before.Watched ||
                    reader.GetInt64(3) != before.Version)) return null;
            }
            if (target == before) { after.Add(before); continue; }
            var version = Math.Max(DateTime.UtcNow.Ticks, before.Version + 1);
            using var write = target.HasProgress ? Sql(connection, transaction, """
                INSERT INTO fuze_account_media_progress(account_id,media_id,position_ms,duration_ms,watched,updated_utc)
                VALUES($account,$id,$position,$duration,$watched,$version)
                ON CONFLICT(account_id,media_id) DO UPDATE SET position_ms=excluded.position_ms,
                    duration_ms=excluded.duration_ms,watched=excluded.watched,updated_utc=excluded.updated_utc;
                """, ("$account", selection.AccountId), ("$id", target.Id), ("$position", target.Position),
                ("$duration", target.Duration), ("$watched", target.Watched), ("$version", version))
                : Sql(connection, transaction, "DELETE FROM fuze_account_media_progress WHERE account_id=$account AND media_id=$id;",
                    ("$account", selection.AccountId), ("$id", target.Id));
            write.ExecuteNonQuery();
            after.Add(target with { Version = target.HasProgress ? version : 0 });
        }
        transaction.Commit();
        UiPerformanceTrace.Event("MOBILE_WATCH_COMMIT", $"owner=false count={after.Count}");
        return after.ToArray();
    }
}
