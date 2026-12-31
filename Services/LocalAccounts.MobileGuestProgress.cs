using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    internal sealed record GuestVideoProgress(long Position, long Duration, bool Watched, long Revision);

    private static (bool Enabled, long Revision) ReadGuestTracking(string? setting)
    {
        // Existing guest pairings did not have a tracking option.
        if (setting is null) return (true, 0);
        if (setting.Length < 3 || setting[1] != ':' ||
            !long.TryParse(setting.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            return (false, -1);
        return (setting[0] == '1', revision);
    }

    private const string GuestTrackingKey = "mobile_guest_tracking:";
    private const string GuestDownloadKey = "mobile_guest_downloads:";
    private static (bool Enabled, long Revision) ReadGuestDownload(string? setting) =>
        setting is null ? (false, 0) : ReadGuestTracking(setting);

    private static void WriteGuestTracking(SqliteConnection connection, SqliteTransaction transaction,
        string account, bool enabled, long revision) =>
        WriteGuestOption(connection, transaction, GuestTrackingKey, account, enabled, revision);

    private static void WriteGuestOption(SqliteConnection connection, SqliteTransaction transaction, string key,
        string account, bool enabled, long revision) =>
        FuzeCatalogDatabase.WriteState(connection, transaction, key + account,
            (enabled ? "1:" : "0:") + revision.ToString(CultureInfo.InvariantCulture));

    internal static IReadOnlyDictionary<string, GuestVideoProgress>? ReadMobileGuestVideoProgress(
        string bearer, string libraryId, long trackingRevision)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer,
            AccountPermission.Browse | AccountPermission.EditOwnProgress);
        if (device is not { IsOwner: false } || device.TrackingRevision != trackingRevision ||
            !ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        var saved = new Dictionary<string, GuestVideoProgress>(StringComparer.OrdinalIgnoreCase);
        using var query = Sql(connection, transaction, """
            SELECT f.file_path,p.position_ms,p.duration_ms,p.watched,p.updated_utc
            FROM fuze_account_media_progress p JOIN media_entities e ON e.media_id=p.media_id
            JOIN library_files f ON f.file_path=e.file_path COLLATE NOCASE
            WHERE p.account_id=$account AND f.library_key=$library;
            """, ("$account", device.AccountId), ("$library", libraryId));
        using var row = query.ExecuteReader();
        while (row.Read()) saved[row.GetString(0)] = new(row.GetInt64(1), row.GetInt64(2), row.GetBoolean(3), row.GetInt64(4));
        return saved;
    }

    internal static int RecordMobileGuestVideoProgress(string bearer, string libraryId, string mediaId, string path,
        FuzeMobileApi.MobileVideoProgressRequest checkpoint, long expectedRevision, long trackingRevision, out long revision)
    {
        revision = expectedRevision;
        if (FuzeBackupService.IsBusy || FuzeBackupService.RestorationAppliedThisProcess) return 423;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: false);
        var device = AuthenticateDevice(connection, transaction, bearer,
            AccountPermission.Browse | AccountPermission.EditOwnProgress);
        if (device is not { IsOwner: false } || device.TrackingRevision != trackingRevision) return 403;
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return 404;
        using var target = Sql(connection, transaction, """
            SELECT COALESCE(p.updated_utc,0),COALESCE(p.watched,0),COALESCE(p.position_ms,0),COALESCE(p.duration_ms,0)
            FROM library_files f JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN fuze_account_media_progress p ON p.account_id=$account AND p.media_id=e.media_id
            WHERE f.library_key=$library AND e.media_id=$media AND e.file_path=$path COLLATE NOCASE;
            """, ("$account", device.AccountId), ("$library", libraryId), ("$media", mediaId), ("$path", path));
        bool alreadyWatched;
        using (var row = target.ExecuteReader())
        {
            if (!row.Read()) return 404;
            if (row.GetInt64(0) != expectedRevision) return 409;
            alreadyWatched = row.GetBoolean(1);
            if (alreadyWatched && !checkpoint.Completed) return 200;
            if (row.GetInt64(2) == checkpoint.PositionMilliseconds && row.GetInt64(3) == checkpoint.DurationMilliseconds &&
                (!checkpoint.Completed || alreadyWatched)) return 200;
        }
        var updated = Math.Max(expectedRevision + 1, DateTime.UtcNow.Ticks);
        using var command = Sql(connection, transaction, """
            INSERT INTO fuze_account_media_progress(account_id,media_id,position_ms,duration_ms,watched,updated_utc)
            VALUES($account,$media,$position,$duration,$watched,$now)
            ON CONFLICT(account_id,media_id) DO UPDATE SET position_ms=excluded.position_ms,
                duration_ms=excluded.duration_ms,watched=excluded.watched,updated_utc=excluded.updated_utc;
            """, ("$account", device.AccountId), ("$media", mediaId), ("$position", checkpoint.PositionMilliseconds),
            ("$duration", checkpoint.DurationMilliseconds), ("$watched", alreadyWatched || checkpoint.Completed), ("$now", updated));
        command.ExecuteNonQuery();
        transaction.Commit();
        revision = updated;
        return 200;
    }
}
