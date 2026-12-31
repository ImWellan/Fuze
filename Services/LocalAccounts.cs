using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

[Flags]
internal enum AccountPermission : long
{
    None = 0,
    Browse = 1 << 0, ControlPlayback = 1 << 1, EditMetadata = 1 << 2,
    Synchronize = 1 << 3, EditAssociations = 1 << 4, EditOwnProgress = 1 << 5,
    ManageUsers = 1 << 6, ManageDevices = 1 << 7, Administer = 1 << 8,
    TakeOverPlayback = 1 << 9,
    All = (1 << 10) - 1
}

internal sealed record PairedPhone(string Id, string Name, DateTime CreatedUtc, DateTime? ExpiresUtc, DateTime? RevokedUtc,
    bool Guest, bool Windows, string? ClientVersion);

/// <summary>
/// PC-scoped device authorization. Legacy table names are retained for the
/// relay's power bridge and for previously saved catalogue history.
/// </summary>
internal static partial class LocalAccounts
{
    internal const string LegacyQrCompatibilityLabel = "fuze-pc";
    private const string PhoneScopeMigration = "phone_pairing_without_accounts_v1";
    private const int PasswordVersion = 1;

    internal static void RetireLegacyProfilesIfPresent()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        if (IsActivated(connection) && FuzeCatalogDatabase.ReadState(connection, PhoneScopeMigration) != "1")
            PreparePhonePairing();
    }

    internal static string PreparePhonePairing()
    {
        if (FuzeBackupService.RestorationInProgress || FuzeBackupService.RestorationAppliedThisProcess)
            throw new InvalidOperationException("Redémarrez Fuze après la restauration pour associer un appareil.");

        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using (var secure = Sql(connection, null, "PRAGMA secure_delete=ON;")) secure.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!IsActivated(connection, transaction))
        {
            using var schema = Sql(connection, transaction, Schema);
            schema.ExecuteNonQuery();
        }

        var scope = FindPhoneScope(connection, transaction);
        using var migrated = Sql(connection, transaction,
            "SELECT 1 FROM catalog_state WHERE key=$key AND value='1';", ("$key", PhoneScopeMigration));
        if (scope is not null && migrated.ExecuteScalar() is not null)
        {
            UpgradeMobileSharing(connection, transaction, scope);
            PreserveActivePairings(connection, transaction, scope);
            transaction.Commit();
            return scope;
        }

        // Old secondary authorizations must not become owner authorizations.
        // Keep their archive keys/history, but remove credentials and names.
        using (var revoke = Sql(connection, transaction, """
            UPDATE fuze_device_sessions SET revoked_utc=$now
            WHERE revoked_utc IS NULL AND account_id IN (SELECT id FROM fuze_accounts WHERE is_owner=0);
            """, ("$now", DateTime.UtcNow.Ticks)))
            revoke.ExecuteNonQuery();

        var emailColumn = HasEmailColumn(connection, transaction) ? ",email=NULL" : "";
        using (var redact = Sql(connection, transaction, $"""
            UPDATE fuze_accounts SET username='retired-profile-' || id,display_name='',
                enabled=0,password_salt=randomblob(16),password_hash=randomblob(32),last_login_utc=NULL{emailColumn}
            WHERE is_owner=0;
            """))
            redact.ExecuteNonQuery();

        if (scope is null)
        {
            scope = Guid.NewGuid().ToString("N");
            using var create = Sql(connection, transaction, """
                INSERT INTO fuze_accounts(id,username,display_name,role,permissions,enabled,is_owner,
                    created_utc,password_version,password_salt,password_hash)
                VALUES($id,$label,'Fuze Windows',1,$permissions,1,1,$now,$version,randomblob(16),randomblob(32));
                """, ("$id", scope), ("$label", LegacyQrCompatibilityLabel),
                ("$permissions", (long)AccountPermission.All), ("$now", DateTime.UtcNow.Ticks), ("$version", PasswordVersion));
            create.ExecuteNonQuery();
            // A fresh PC scope has never made a sharing choice, regardless of old profiles.
            FuzeCatalogDatabase.WriteState(connection, transaction, MobileSharingStateKey(scope), "[]");
        }
        else
        {
            using var redact = Sql(connection, transaction, $"""
                UPDATE fuze_accounts SET username=$label,display_name='Fuze Windows',
                    password_salt=randomblob(16),password_hash=randomblob(32),last_login_utc=NULL{emailColumn}
                WHERE id=$id AND is_owner=1;
                """, ("$label", LegacyQrCompatibilityLabel), ("$id", scope));
            redact.ExecuteNonQuery();
            UpgradeMobileSharing(connection, transaction, scope);
        }

        FuzeCatalogDatabase.WriteState(connection, transaction, PhoneScopeMigration, "1");
        PreserveActivePairings(connection, transaction, scope);
        transaction.Commit();
        return scope;
    }

    private static void PreserveActivePairings(SqliteConnection connection, SqliteTransaction transaction, string scope)
    {
        using var command = Sql(connection, transaction, """
            INSERT INTO catalog_state(key,value)
            SELECT $permanent || s.id,'1'
            FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
            WHERE s.revoked_utc IS NULL AND s.expires_utc>$now AND s.expires_utc-s.created_utc=$lifetime
                AND a.enabled=1 AND (s.account_id=$scope OR (a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id))
            ON CONFLICT(key) DO NOTHING;
            """, ("$permanent", PairedDeviceLifetime.PermanentPrefix), ("$now", DateTime.UtcNow.Ticks),
            ("$lifetime", PairedDeviceLifetime.LegacyTicks), ("$scope", scope));
        command.ExecuteNonQuery();
    }

    internal static IReadOnlyList<PairedPhone> LoadPairedPhones(string scope)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        if (!IsActivated(connection)) return [];
        using var command = Sql(connection, null, $$"""
            SELECT s.id,s.device_name,s.created_utc,
                CASE WHEN {{PairedDeviceLifetime.PermanentSql}} THEN NULL ELSE s.expires_utc END,
                s.revoked_utc,a.is_owner=0,w.value,v.value
            FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
            LEFT JOIN catalog_state w ON w.key='mobile_guest_windows:' || s.id
            LEFT JOIN catalog_state v ON v.key='mobile_client_version:' || s.id
            WHERE (s.account_id=$scope OR (a.is_owner=0 AND a.role=3 AND a.username='mobile-guest-' || a.id))
                AND s.expires_utc-s.created_utc=$lifetime
            ORDER BY s.created_utc DESC,s.rowid DESC;
            """, ("$scope", scope), ("$lifetime", PairedDeviceLifetime.LegacyTicks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix));
        using var reader = command.ExecuteReader();
        var phones = new List<PairedPhone>();
        while (reader.Read())
            phones.Add(new(reader.GetString(0), reader.GetString(1), AsUtc(reader.GetInt64(2)),
                reader.IsDBNull(3) ? null : AsUtc(reader.GetInt64(3)),
                reader.IsDBNull(4) ? null : AsUtc(reader.GetInt64(4)),
                reader.GetBoolean(5), !reader.IsDBNull(6) && reader.GetString(6) == "1",
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        return phones;
    }

    internal static void RememberClientVersion(string id, string version)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var command = Sql(connection, null, $$"""
            INSERT INTO catalog_state(key,value)
            SELECT $key,$version WHERE EXISTS (
                SELECT 1 FROM fuze_device_sessions s WHERE s.id=$id AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}})
            ON CONFLICT(key) DO UPDATE SET value=excluded.value WHERE value<>excluded.value;
            """, ("$key", "mobile_client_version:" + id), ("$version", version), ("$id", id), ("$now", DateTime.UtcNow.Ticks),
            ("$permanent", PairedDeviceLifetime.PermanentPrefix));
        command.ExecuteNonQuery();
    }

    internal static void RevokePairedPhone(string scope, string sessionId)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: false);
        if (FindPhoneScope(connection, transaction) != scope)
            throw new InvalidOperationException("L’autorisation de ce PC n’est plus disponible.");
        using var command = Sql(connection, transaction, """
            UPDATE fuze_device_sessions SET revoked_utc=$now
            WHERE id=$id AND revoked_utc IS NULL AND expires_utc-created_utc=$lifetime
                AND (account_id=$scope OR account_id IN (
                    SELECT id FROM fuze_accounts WHERE is_owner=0 AND role=3 AND username='mobile-guest-' || id));
            """, ("$id", sessionId), ("$scope", scope), ("$now", DateTime.UtcNow.Ticks),
            ("$lifetime", PairedDeviceLifetime.LegacyTicks));
        command.ExecuteNonQuery();
        transaction.Commit();
        FuzeMobileApi.ForgetDeviceCloseActivity(sessionId);
    }

    private static bool IsActivated(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Sql(connection, transaction, "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='fuze_accounts';");
        return command.ExecuteScalar() is not null;
    }

    private static bool HasEmailColumn(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Sql(connection, transaction,
            "SELECT 1 FROM pragma_table_info('fuze_accounts') WHERE name='email';");
        return command.ExecuteScalar() is not null;
    }

    private static string? FindPhoneScope(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Sql(connection, transaction, "SELECT id FROM fuze_accounts WHERE is_owner=1 AND enabled=1 AND role=1;");
        return command.ExecuteScalar() as string;
    }

    private static void RequireOwner(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (!IsActivated(connection, transaction) || FindPhoneScope(connection, transaction) is null)
            throw new InvalidOperationException("Ouvrez les paramètres de connexion du téléphone dans Fuze Windows.");
    }

    private static DateTime AsUtc(long ticks) => new(ticks, DateTimeKind.Utc);
    private static SqliteCommand Sql(SqliteConnection connection, SqliteTransaction? transaction, string text,
        params (string Name, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        foreach (var arg in args) command.Parameters.AddWithValue(arg.Name, arg.Value ?? DBNull.Value);
        return command;
    }

    private const string Schema = """
        CREATE TABLE fuze_accounts (
            id TEXT PRIMARY KEY NOT NULL, username TEXT NOT NULL COLLATE NOCASE UNIQUE,
            display_name TEXT NOT NULL, email TEXT, role INTEGER NOT NULL CHECK(role IN (1,2,3)),
            permissions INTEGER NOT NULL CHECK(permissions BETWEEN 0 AND 1023),
            enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
            is_owner INTEGER NOT NULL CHECK(is_owner IN (0,1)),
            created_utc INTEGER NOT NULL, last_login_utc INTEGER,
            password_version INTEGER NOT NULL, password_salt BLOB NOT NULL CHECK(length(password_salt)=16),
            password_hash BLOB NOT NULL CHECK(length(password_hash)=32),
            CHECK(is_owner=0 OR (enabled=1 AND role=1))
        );
        CREATE UNIQUE INDEX fuze_one_local_owner ON fuze_accounts(is_owner) WHERE is_owner=1;
        CREATE TABLE fuze_device_sessions (
            id TEXT PRIMARY KEY NOT NULL, account_id TEXT NOT NULL REFERENCES fuze_accounts(id),
            device_name TEXT NOT NULL, token_hash BLOB UNIQUE NOT NULL CHECK(length(token_hash)=32),
            created_utc INTEGER NOT NULL, expires_utc INTEGER NOT NULL CHECK(expires_utc>created_utc),
            revoked_utc INTEGER
        );
        CREATE INDEX fuze_sessions_by_account ON fuze_device_sessions(account_id);
        CREATE TABLE fuze_account_media_progress (
            account_id TEXT NOT NULL REFERENCES fuze_accounts(id),
            media_id TEXT NOT NULL,
            position_ms INTEGER NOT NULL CHECK(position_ms>=0),
            duration_ms INTEGER NOT NULL CHECK(duration_ms>=0),
            watched INTEGER NOT NULL CHECK(watched IN (0,1)),
            updated_utc INTEGER NOT NULL, PRIMARY KEY(account_id,media_id)
        );
        -- Keep measured history even when a catalogue entry is removed or
        -- reconciled to an alias, as with the existing owner history.
        CREATE TABLE fuze_account_watch_intervals (
            account_id TEXT NOT NULL REFERENCES fuze_accounts(id),
            interval_id TEXT NOT NULL, session_id TEXT NOT NULL, group_id TEXT NOT NULL,
            media_id TEXT NOT NULL, started_ticks INTEGER NOT NULL, ended_ticks INTEGER NOT NULL,
            local_day TEXT NOT NULL, played_ms INTEGER NOT NULL CHECK(played_ms>=0),
            from_ms INTEGER NOT NULL, to_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL,
            reached_watched INTEGER NOT NULL DEFAULT 0, maximum_position_ms INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(account_id,interval_id)
        );
        CREATE INDEX fuze_account_history ON fuze_account_watch_intervals(account_id,started_ticks,interval_id);
        """;
}
