using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    // The bearer and its expiry stay unchanged. Device grants are local-owner
    // settings; the underlying guest account still owns shared viewing history.
    private const string DevicePolicyPrefix = "mobile_device_access:";
    private const string DeviceTransferRatePrefix = "mobile_device_transfer_mbps:";
    private sealed record DevicePolicy(string[] Libraries, bool Tracking, bool Downloads, long TrackingRevision,
        long DownloadRevision, long Revision, string? OwnerScope = null, string? PrivateGuestScope = null);

    internal sealed record PairedDeviceAccess(bool Guest, bool CanRestoreOwner, bool Tracking, bool Downloads,
        string[] Libraries, string[] HostLibraries, int? TransferMbps, bool ShowRecent);

    // A display preference is not a library grant. Changing it must not invalidate
    // playback tickets, change progress tracking or freeze default owner grants.
    private const string RecentShelfPrefix = "mobile_device_recent:";
    private static bool ShowsRecent(SqliteConnection connection, SqliteTransaction transaction, string sessionId)
    {
        using var query = Sql(connection, transaction, "SELECT value FROM catalog_state WHERE key=$key;",
            ("$key", RecentShelfPrefix + sessionId));
        return query.ExecuteScalar() is not "0";
    }

    private sealed record ActiveDevice(string Account, bool Owner, bool WindowsGuest, DevicePolicy? Policy,
        bool Tracking, long TrackingRevision, bool Downloads, long DownloadRevision, string TransferKey, int? TransferMbps);

    private static int? ReadDeviceTransferRate(SqliteDataReader row, int index) =>
        !row.IsDBNull(index) && int.TryParse(row.GetString(index), System.Globalization.CultureInfo.InvariantCulture,
            out var rate) && DeviceTransferLimits.ValidRate(rate) ? rate : null;

    private static DevicePolicy? ReadDevicePolicy(SqliteDataReader row, int index)
    {
        if (row.IsDBNull(index)) return null;
        try
        {
            var policy = JsonSerializer.Deserialize<DevicePolicy>(row.GetString(index));
            if (policy is { Libraries: not null, Revision: > 0, TrackingRevision: >= 0, DownloadRevision: >= 0 } &&
                policy.Libraries.All(library => library is not null && IsHexSecret(library, 64))) return policy;
        }
        catch (JsonException) { }
        throw new InvalidOperationException(LocalizationService.GetKey("Settings.Devices.AccessUnavailable"));
    }

    private static ActiveDevice? FindActiveDevice(SqliteConnection connection, SqliteTransaction transaction, string sessionId)
    {
        using var sql = Sql(connection, transaction, $$"""
            SELECT a.id,a.is_owner,p.value,t.value,d.value,w.value,COALESCE(i.value,s.id),b.value
            FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
            LEFT JOIN catalog_state p ON p.key=$policy || s.id
            LEFT JOIN catalog_state t ON a.is_owner=0 AND t.key=$tracking || a.id
            LEFT JOIN catalog_state d ON a.is_owner=0 AND d.key=$downloads || a.id
            LEFT JOIN catalog_state w ON w.key='mobile_guest_windows:' || s.id
            LEFT JOIN catalog_state i ON i.key=$android || s.id
            LEFT JOIN catalog_state b ON b.key=$bandwidth || COALESCE(i.value,s.id)
            WHERE s.id=$id AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}}
                AND s.expires_utc-s.created_utc=$lifetime AND a.enabled=1
                AND (a.permissions & $browse)=$browse
                AND ((a.is_owner=1 AND a.role=1) OR
                     (a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id));
            """, ("$policy", DevicePolicyPrefix), ("$tracking", GuestTrackingKey), ("$downloads", GuestDownloadKey),
            ("$id", sessionId), ("$now", DateTime.UtcNow.Ticks), ("$lifetime", PairedDeviceLifetime.LegacyTicks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix),
            ("$browse", (long)AccountPermission.Browse), ("$android", AndroidDeviceKeyPrefix), ("$bandwidth", DeviceTransferRatePrefix));
        using var row = sql.ExecuteReader();
        if (!row.Read()) return null;
        var owner = row.GetBoolean(1);
        var policy = ReadDevicePolicy(row, 2);
        var (track, trackingRevision) = ReadGuestTracking(row.IsDBNull(3) ? null : row.GetString(3));
        var (downloads, downloadRevision) = ReadGuestDownload(row.IsDBNull(4) ? null : row.GetString(4));
        return new(row.GetString(0), owner, !row.IsDBNull(5) && row.GetString(5) == "1", policy,
            owner || (policy?.Tracking ?? track), owner ? 0 : policy?.TrackingRevision ?? trackingRevision,
            owner || (policy?.Downloads ?? downloads), owner ? 0 : policy?.DownloadRevision ?? downloadRevision,
            row.GetString(6), ReadDeviceTransferRate(row, 7));
    }

    private static bool CanEditDevices(SqliteConnection connection, SqliteTransaction transaction, string owner) =>
        !FuzeBackupService.RestorationInProgress && !FuzeBackupService.RestorationAppliedThisProcess &&
        IsActivated(connection, transaction) && FindPhoneScope(connection, transaction) == owner;

    private static bool CanRestoreDeviceOwner(ActiveDevice device, string owner) =>
        !device.WindowsGuest && (device.Owner || device.Policy?.OwnerScope == owner);

    internal static PairedDeviceAccess? ReadPairedDeviceAccess(string owner, string sessionId, string[] visibleLibraries)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        if (!CanEditDevices(connection, transaction, owner) || FindActiveDevice(connection, transaction, sessionId) is not { } device)
            return null;
        var global = ReadOwnerMobileGrants(connection, transaction, owner);
        if (global.Configured is null) return null;
        var effective = ReadMobileGrants(connection, transaction, device.Account, device.Policy);
        return new(!device.Owner, CanRestoreDeviceOwner(device, owner), device.Tracking, device.Downloads,
            visibleLibraries.Where(effective.Contains).ToArray(), visibleLibraries.Where(global.Contains).ToArray(),
            device.TransferMbps, ShowsRecent(connection, transaction, sessionId));
    }

    internal const int PairedDeviceNameMaxLength = 80;

    internal static string? NormalizePairedDeviceName(string? value) =>
        value?.Trim() is { Length: > 0 and <= PairedDeviceNameMaxLength } name && !name.Any(char.IsControl)
            ? name
            : null;

    internal static bool RenamePairedDevice(string owner, string sessionId, string name)
    {
        if (NormalizePairedDeviceName(name) is not { } label) return false;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!CanEditDevices(connection, transaction, owner) ||
            FindActiveDevice(connection, transaction, sessionId) is null) return false;

        using var update = Sql(connection, transaction,
            "UPDATE fuze_device_sessions SET device_name=$name WHERE id=$id;",
            ("$name", label), ("$id", sessionId));
        if (update.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    internal static bool SavePairedDeviceAccess(string owner, string sessionId, bool guest, bool tracking, bool downloads,
        string[] libraries, int? transferMbps, bool savePermissions, bool? showRecent)
    {
        if (transferMbps is { } rate && !DeviceTransferLimits.ValidRate(rate)) return false;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!CanEditDevices(connection, transaction, owner) || FindActiveDevice(connection, transaction, sessionId) is not { } device ||
            (savePermissions && !guest && !CanRestoreDeviceOwner(device, owner))) return false;
        if (showRecent is bool visible)
            FuzeCatalogDatabase.WriteState(connection, transaction, RecentShelfPrefix + sessionId, visible ? "1" : "0");
        if (transferMbps != device.TransferMbps)
        {
            var key = DeviceTransferRatePrefix + device.TransferKey;
            if (transferMbps is { } limit)
                FuzeCatalogDatabase.WriteState(connection, transaction, key, limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else
            {
                using var remove = Sql(connection, transaction, "DELETE FROM catalog_state WHERE key=$key;", ("$key", key));
                remove.ExecuteNonQuery();
            }
        }
        // A bandwidth-only edit must not invalidate active stream tickets or
        // modify the role, progress or permissions.
        if (!savePermissions)
        {
            transaction.Commit();
            return true;
        }
        var global = ReadOwnerMobileGrants(connection, transaction, owner);
        libraries = libraries.Distinct(StringComparer.Ordinal).ToArray();
        if (global.Configured is null || libraries.Any(library => !global.Contains(library))) return false;
        if (device.Policy is { } previous && guest == !device.Owner &&
            (!guest || (tracking == device.Tracking && downloads == device.Downloads)) &&
            libraries.ToHashSet(StringComparer.Ordinal).SetEquals(previous.Libraries))
        {
            transaction.Commit();
            return true;
        }

        var now = DateTime.UtcNow;
        var revision = Math.Max(now.Ticks, (device.Policy?.Revision ?? 0) + 1);
        var originalOwner = CanRestoreDeviceOwner(device, owner) ? owner : null;
        var privateGuest = device.Policy?.PrivateGuestScope;
        var account = device.Account;
        if (guest && device.Owner)
        {
            // Never migrate owner progress into a guest account.
            if (privateGuest is null || !IsLiveGuestScope(connection, transaction, privateGuest))
                privateGuest = CreateMobileGuestScope(connection, transaction, libraries, now, tracking, downloads);
            account = privateGuest;
        }
        else if (!guest) account = owner;

        if (account != device.Account)
        {
            using var update = Sql(connection, transaction, $$"""
                UPDATE fuze_device_sessions AS s SET account_id=$account WHERE s.id=$id AND s.account_id=$previous
                    AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}};
                """, ("$account", account), ("$id", sessionId), ("$previous", device.Account), ("$now", now.Ticks),
                ("$permanent", PairedDeviceLifetime.PermanentPrefix));
            if (update.ExecuteNonQuery() != 1) return false;
        }
        var trackingRevision = guest && !device.Owner && tracking == device.Tracking ? Math.Max(0, device.TrackingRevision) : revision;
        var downloadRevision = guest && !device.Owner && downloads == device.Downloads ? Math.Max(0, device.DownloadRevision) : revision;
        WriteDevicePolicy(connection, transaction, sessionId,
            new(libraries, tracking, downloads, trackingRevision, downloadRevision, revision, originalOwner, privateGuest));
        transaction.Commit();
        FuzeMobileApi.DiscardPriorDeviceAccess(sessionId, device.Policy?.Revision ?? 0);
        return true;
    }

    private static bool IsLiveGuestScope(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var query = Sql(connection, transaction, """
            SELECT 1 FROM fuze_accounts WHERE id=$id AND is_owner=0 AND enabled=1 AND role=3 AND username='mobile-guest-' || id;
            """, ("$id", id));
        return query.ExecuteScalar() is not null;
    }

    private static void WriteDevicePolicy(SqliteConnection connection, SqliteTransaction transaction, string sessionId, DevicePolicy policy) =>
        FuzeCatalogDatabase.WriteState(connection, transaction, DevicePolicyPrefix + sessionId, JsonSerializer.Serialize(policy));

    private static void CopyLinkedDevicePermissions(SqliteConnection connection, SqliteTransaction transaction,
        ActiveDevice source, string sessionId, DateTime now)
    {
        if (source.Policy is not { } policy) return;
        // Copy effective choices, never the source device's right to restore owner access.
        WriteDevicePolicy(connection, transaction, sessionId,
            new(policy.Libraries, source.Tracking, source.Downloads, now.Ticks, now.Ticks, now.Ticks));
    }
}
