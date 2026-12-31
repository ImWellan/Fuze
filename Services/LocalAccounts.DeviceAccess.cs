using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    internal sealed class PairingInvitation(Guid id, DateTime expiresUtc)
    {
        internal Guid Id { get; } = id; // Local cancellation handle, never sent to the joining device.
        internal DateTime ExpiresUtc { get; } = expiresUtc;
        public override string ToString() => nameof(PairingInvitation);
    }

    internal sealed class IssuedDeviceSession(string bearer, DateTime? expiresUtc)
    {
        internal string Bearer { get; } = bearer;
        internal DateTime? ExpiresUtc { get; } = expiresUtc;
        public override string ToString() => nameof(IssuedDeviceSession);
    }

    private sealed class PendingPairing(string scope, Guid id, byte[] remoteDigest,
        string[]? guestLibraries, bool guestTracking, bool guestDownloads,
        bool windowsGuest, string? linkedDeviceId)
    {
        internal string Scope { get; } = scope;
        internal Guid Id { get; } = id;
        internal byte[] RemoteDigest { get; } = remoteDigest;
        // Null means an owner invitation; an explicit selection never falls back to owner.
        internal string[]? GuestLibraries { get; } = guestLibraries;
        internal bool GuestTracking { get; } = guestTracking;
        internal bool GuestDownloads { get; } = guestDownloads;
        internal bool WindowsGuest { get; } = windowsGuest;
        internal string? LinkedDeviceId { get; } = linkedDeviceId;
        private long Started { get; } = Stopwatch.GetTimestamp();
        internal bool Expired => Stopwatch.GetElapsedTime(Started) >= PairingLifetime;
    }

    private sealed record AuthenticatedDevice(string SessionId, string AccountId, bool IsOwner, AccountPermission Permissions,
        long TrackingRevision, bool CanDownload, long DownloadRevision, bool WindowsGuest, DevicePolicy? Policy,
        int? TransferMbps, string DeviceName)
    {
        internal bool CanTrack => Permissions.HasFlag(AccountPermission.EditOwnProgress);
        internal string ProgressAccount => CanTrack ? AccountId : "";
    }
    private static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(5);
    private const string AndroidDeviceKeyPrefix = "mobile_android_device:";
    private static readonly object PairingGate = new();
    private static PendingPairing? _pendingPairing;

    /// <summary>Explicit local Windows approval. Never expose via IPC or HTTP.</summary>
    internal static PairingInvitation ApproveDeviceLocally(string scope, byte[] remoteAuthorization,
        string[]? guestLibraries = null, bool guestTracking = true,
        bool guestDownloads = false, bool windowsGuest = false, string? linkedDeviceId = null)
    {
        if (FuzeBackupService.RestorationInProgress || FuzeBackupService.RestorationAppliedThisProcess)
            throw new InvalidOperationException("Redémarrez Fuze après la restauration pour associer un appareil.");
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireOwner(connection, transaction);
        if (FindPhoneScope(connection, transaction) != scope)
            throw new InvalidOperationException("L’autorisation de ce PC n’est plus disponible.");
        if ((windowsGuest && guestLibraries is null && linkedDeviceId is null) ||
            (linkedDeviceId is not null && (!windowsGuest ||
                FindLinkedGuestAccount(connection, transaction, linkedDeviceId) is null)))
            throw new InvalidOperationException(LocalizationService.GetKey("Settings.GuestWindows.InviteInvalid"));
        if (guestLibraries is not null)
        {
            guestLibraries = guestLibraries.Distinct(StringComparer.Ordinal).ToArray();
            if (!CanShareGuestLibraries(connection, transaction, scope, guestLibraries))
                throw new InvalidOperationException(LocalizationService.GetKey("Settings.Phone.Guest.InvalidSelection"));
        }
        transaction.Commit();

        var id = Guid.NewGuid();
        lock (PairingGate)
        {
            ClearPendingPairingLocked();
            _pendingPairing = new(scope, id, SHA256.HashData(remoteAuthorization), guestLibraries,
                guestTracking, guestDownloads, windowsGuest, linkedDeviceId);
            return new(id, DateTime.UtcNow + PairingLifetime);
        }
    }

    internal static void CancelDeviceInvitation(Guid id)
    {
        lock (PairingGate)
            if (_pendingPairing?.Id == id) ClearPendingPairingLocked();
    }

    internal static bool IsDeviceInvitationPending(Guid id)
    {
        lock (PairingGate)
            return _pendingPairing is { Expired: false } invitation && invitation.Id == id;
    }

    internal static IssuedDeviceSession? RedeemRemoteInvitation(string? authorization, string? deviceName,
        bool windowsGuest = false, string? androidDeviceKey = null)
    {
        if (FuzeBackupService.RestorationInProgress || FuzeBackupService.RestorationAppliedThisProcess ||
            authorization is null || !IsHexSecret(authorization, 64))
            return null;
        deviceName = deviceName?.Trim();
        if (deviceName is not { Length: >= 1 and <= 80 } || deviceName.Any(char.IsControl)) return null;
        if (androidDeviceKey is not null && (windowsGuest || !IsHexSecret(androidDeviceKey, 64)))
            return null;
        var digest = SecretDigest(authorization);
        try
        {
            PendingPairing approved;
            lock (PairingGate)
            {
                if (_pendingPairing is { Expired: true }) ClearPendingPairingLocked();
                if (_pendingPairing is not { } candidate || candidate.WindowsGuest != windowsGuest ||
                    !CryptographicOperations.FixedTimeEquals(candidate.RemoteDigest, digest))
                    return null;
                approved = candidate;
            }

            using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
            using var transaction = connection.BeginTransaction(deferred: false);
            if (FuzeBackupService.RestorationInProgress || FuzeBackupService.RestorationAppliedThisProcess ||
                !IsActivated(connection, transaction) || FindPhoneScope(connection, transaction) != approved.Scope)
                return null;
            if (approved.GuestLibraries is { } keys && !CanShareGuestLibraries(connection, transaction, approved.Scope, keys))
                return null;
            var linkedDevice = approved.LinkedDeviceId is { } linked
                ? FindActiveDevice(connection, transaction, linked) : null;
            var linkedAccount = linkedDevice is { Owner: false } ? linkedDevice.Account : null;
            if (approved.LinkedDeviceId is not null && linkedAccount is null) return null;
            if (approved.WindowsGuest && approved.GuestLibraries is null && linkedAccount is null) return null;

            lock (PairingGate)
            {
                if (!ReferenceEquals(approved, _pendingPairing) || approved.Expired) return null;
                ClearPendingPairingLocked();
            }

            var bearer = NewSecret(32);
            var now = DateTime.UtcNow;
            var legacyExpiry = now.AddTicks(PairedDeviceLifetime.LegacyTicks);
            var account = linkedAccount ?? (approved.GuestLibraries is { } libraries
                ? CreateMobileGuestScope(connection, transaction, libraries, now, approved.GuestTracking, approved.GuestDownloads) : approved.Scope);
            var sessionId = Guid.NewGuid().ToString("N");
            using var insert = Sql(connection, transaction, """
                INSERT INTO fuze_device_sessions(id,account_id,device_name,token_hash,created_utc,expires_utc)
                VALUES($id,$scope,$name,$hash,$now,$expires);
                """, ("$id", sessionId), ("$scope", account),
                ("$name", deviceName), ("$hash", SecretDigest(bearer)), ("$now", now.Ticks), ("$expires", legacyExpiry.Ticks));
            insert.ExecuteNonQuery();
            FuzeCatalogDatabase.WriteState(connection, transaction, PairedDeviceLifetime.PermanentPrefix + sessionId, "1");
            if (approved.WindowsGuest)
                FuzeCatalogDatabase.WriteState(connection, transaction, "mobile_guest_windows:" + sessionId, "1");
            else if (androidDeviceKey is not null)
                ReplaceAndroidDeviceSession(connection, transaction, approved.Scope, sessionId, androidDeviceKey, now);
            if (linkedDevice is { Owner: false })
                CopyLinkedDevicePermissions(connection, transaction, linkedDevice, sessionId, now);
            transaction.Commit();
            return new(bearer, null);
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    private static void ReplaceAndroidDeviceSession(SqliteConnection connection, SqliteTransaction transaction,
        string scope, string sessionId, string androidDeviceKey, DateTime now)
    {
        // Identifies an Android pairing for replacement only; the new
        // invitation alone determines the role and permissions.
        using var revoke = Sql(connection, transaction, $$"""
            UPDATE fuze_device_sessions AS s SET revoked_utc=$now
            WHERE s.id<>$id AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}}
              AND s.expires_utc-s.created_utc=$lifetime AND s.id IN (
                SELECT s.id FROM fuze_device_sessions s
                JOIN fuze_accounts a ON a.id=s.account_id
                JOIN catalog_state d ON d.key=$prefix || s.id AND d.value=$key
                WHERE (s.account_id=$scope OR (a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id))
                  AND NOT EXISTS (SELECT 1 FROM catalog_state w WHERE w.key='mobile_guest_windows:' || s.id AND w.value='1')
              );
            """, ("$now", now.Ticks), ("$id", sessionId), ("$lifetime", PairedDeviceLifetime.LegacyTicks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix),
            ("$prefix", AndroidDeviceKeyPrefix), ("$key", androidDeviceKey), ("$scope", scope));
        revoke.ExecuteNonQuery();
        FuzeCatalogDatabase.WriteState(connection, transaction, AndroidDeviceKeyPrefix + sessionId, androidDeviceKey);
    }

    private static string? FindLinkedGuestAccount(SqliteConnection connection, SqliteTransaction transaction, string deviceId)
    {
        using var command = Sql(connection, transaction, $$"""
            SELECT a.id
            FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
            WHERE s.id=$device AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}}
              AND s.expires_utc-s.created_utc=$lifetime
              AND a.enabled=1 AND a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id
              AND (a.permissions & $browse)=$browse;
            """, ("$device", deviceId), ("$now", DateTime.UtcNow.Ticks), ("$lifetime", PairedDeviceLifetime.LegacyTicks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix),
            ("$browse", (long)AccountPermission.Browse));
        return command.ExecuteScalar() as string;
    }

    private static AuthenticatedDevice? AuthenticateDevice(SqliteConnection connection, SqliteTransaction transaction,
        string bearer, AccountPermission permission)
    {
        if (FuzeBackupService.RestorationInProgress || FuzeBackupService.RestorationAppliedThisProcess ||
            permission == AccountPermission.None || (permission & ~AccountPermission.All) != 0 ||
            bearer is null || !IsHexSecret(bearer, 64) || !IsActivated(connection, transaction)) return null;
        using var command = Sql(connection, transaction, $$"""
            SELECT s.id,a.id,a.permissions,a.is_owner,t.value,d.value,w.value,p.value,b.value,s.device_name
            FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
            LEFT JOIN catalog_state t ON a.is_owner=0 AND t.key='mobile_guest_tracking:' || a.id
            LEFT JOIN catalog_state d ON a.is_owner=0 AND d.key='mobile_guest_downloads:' || a.id
            LEFT JOIN catalog_state w ON a.is_owner=0 AND w.key='mobile_guest_windows:' || s.id
            LEFT JOIN catalog_state p ON p.key=$policy || s.id
            LEFT JOIN catalog_state i ON i.key=$android || s.id
            LEFT JOIN catalog_state b ON b.key=$bandwidth || COALESCE(i.value,s.id)
            WHERE s.token_hash=$hash AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}}
              AND s.expires_utc-s.created_utc=$lifetime AND a.enabled=1
              AND ((a.is_owner=1 AND a.role=1) OR
                   (a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id));
            """, ("$hash", SecretDigest(bearer)), ("$now", DateTime.UtcNow.Ticks), ("$lifetime", PairedDeviceLifetime.LegacyTicks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix),
            ("$policy", DevicePolicyPrefix), ("$android", AndroidDeviceKeyPrefix), ("$bandwidth", DeviceTransferRatePrefix));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var owner = reader.GetInt64(3) == 1;
        var (track, revision) = ReadGuestTracking(reader.IsDBNull(4) ? null : reader.GetString(4));
        var (download, downloadRevision) = ReadGuestDownload(reader.IsDBNull(5) ? null : reader.GetString(5));
        var policy = ReadDevicePolicy(reader, 7);
        track = policy?.Tracking ?? track;
        download = policy?.Downloads ?? download;
        var permissions = (AccountPermission)reader.GetInt64(2) & (owner ? AccountPermission.All : AccountPermission.Browse);
        if (!owner && track && permissions.HasFlag(AccountPermission.Browse)) permissions |= AccountPermission.EditOwnProgress;
        return (permissions & permission) != permission ? null :
            new(reader.GetString(0), reader.GetString(1), owner, permissions, owner ? 0 : policy?.TrackingRevision ?? revision,
                owner || download, owner ? 0 : policy?.DownloadRevision ?? downloadRevision,
                !owner && !reader.IsDBNull(6) && reader.GetString(6) == "1", policy, ReadDeviceTransferRate(reader, 8),
                reader.GetString(9));
    }

    internal static void ClearPendingDeviceInvitations()
    {
        lock (PairingGate) ClearPendingPairingLocked();
    }

    private static void ClearPendingPairingLocked()
    {
        if (_pendingPairing is not { } previous) return;
        _pendingPairing = null;
        CryptographicOperations.ZeroMemory(previous.RemoteDigest);
    }

    internal static bool HasExistingAndroidPairing()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        if (!IsActivated(connection, transaction)) return false;
        using var command = Sql(connection, transaction, $$"""
            SELECT 1 FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
            WHERE s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}}
                AND s.expires_utc - s.created_utc = $lifetime AND a.enabled=1
                AND ((a.is_owner=1 AND a.role=1) OR
                    (a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id))
                AND (a.permissions & $browse)=$browse
            LIMIT 1;
            """, ("$now", DateTime.UtcNow.Ticks), ("$lifetime", PairedDeviceLifetime.LegacyTicks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix),
            ("$browse", (long)AccountPermission.Browse));
        return command.ExecuteScalar() is not null;
    }

    internal static void RevokeDeviceSessionsAfterDatabaseReplacement(SqliteConnection connection,
        SqliteTransaction transaction, bool discardOldCheckpoints)
    {
        if (!IsActivated(connection, transaction)) return;
        var now = DateTime.UtcNow.Ticks;
        using var command = Sql(connection, transaction,
            "UPDATE fuze_device_sessions SET revoked_utc=$now WHERE revoked_utc IS NULL;", ("$now", now));
        command.ExecuteNonQuery();
        if (discardOldCheckpoints)
            FuzeCatalogDatabase.WriteState(connection, transaction, "account_watch_restore_cutoff", now.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string NewSecret(int bytes)
    {
        var raw = RandomNumberGenerator.GetBytes(bytes);
        try { return Convert.ToHexString(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static bool IsHexSecret(string value, int length) =>
        value.Length == length && value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F'));

    private static byte[] SecretDigest(string value)
    {
        var raw = Convert.FromHexString(value);
        try { return SHA256.HashData(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    // Field names stay stable for older mobile releases and the remote controls.
    internal sealed record ConnectedAccount(string DisplayName, bool IsOwner, bool CanEditProgress, long TrackingRevision,
        bool CanDownload, long DownloadRevision, string AccountId, bool WindowsGuest, string SessionId, long AccessRevision,
        int? TransferMbps, string DeviceName);

    internal static bool CanCloseWindowsFromAndroid(string bearer)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        return AuthenticateDevice(connection, transaction, bearer, AccountPermission.Administer) is not null;
    }

    internal static ConnectedAccount? ReadConnectedAccount(string bearer)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse);
        return device is null ? null : new("Fuze Windows", device.IsOwner,
            device.CanTrack, device.TrackingRevision, device.CanDownload, device.DownloadRevision, device.AccountId,
            device.WindowsGuest, device.SessionId, device.Policy?.Revision ?? 0, device.TransferMbps, device.DeviceName);
    }

    internal static void SignOutDevice(string bearer)
    {
        if (!IsHexSecret(bearer, 64)) return;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        if (!IsActivated(connection)) return;
        using var command = Sql(connection, null, """
            UPDATE fuze_device_sessions SET revoked_utc=$now
            WHERE token_hash=$hash AND revoked_utc IS NULL AND expires_utc-created_utc=$lifetime;
            """, ("$now", DateTime.UtcNow.Ticks), ("$hash", SecretDigest(bearer)), ("$lifetime", PairedDeviceLifetime.LegacyTicks));
        command.ExecuteNonQuery();
    }
}
