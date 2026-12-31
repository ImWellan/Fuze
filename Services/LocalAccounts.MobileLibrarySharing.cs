using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    private const string MobileGrantsSchema = """
        CREATE TABLE IF NOT EXISTS fuze_mobile_library_grants (
            account_id TEXT NOT NULL REFERENCES fuze_accounts(id) ON DELETE CASCADE,
            library_key TEXT NOT NULL,
            PRIMARY KEY (account_id, library_key)
        );
        """;

    // Only Windows publishes this snapshot, on its dispatcher. An old index
    // that is still in SQLite is never sufficient to authorize a library.
    private static IReadOnlyDictionary<string, string[]>? _configuredMobileLibraries;

    internal static void SetConfiguredMobileLibraries(IEnumerable<(string Key, string Identity)> libraries) =>
        Volatile.Write(ref _configuredMobileLibraries, libraries
            .GroupBy(library => library.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(library => library.Identity).ToArray(),
                StringComparer.Ordinal));

    private sealed record MobileLibrarySharing(IReadOnlyDictionary<string, string[]>? Configured,
        HashSet<string> Keys, bool UsesExclusions)
    {
        public bool Contains(string key) => Configured is not null && Configured.TryGetValue(key, out var identities)
            && (UsesExclusions ? !identities.Any(Keys.Contains) : Keys.Contains(key));

        public HashSet<string> GetExcludedIdentities(IReadOnlyDictionary<string, string[]> configured) => UsesExclusions ? Keys
            : configured.Where(library => !Keys.Contains(library.Key))
                .SelectMany(library => library.Value).ToHashSet(StringComparer.Ordinal);
    }

    private static string MobileSharingStateKey(string scope) => "mobile_hidden_libraries:" + scope;
    private static string MobileGuestSharingStateKey(string scope) => "mobile_guest_libraries:" + scope;

    private static MobileLibrarySharing ReadMobileGrants(SqliteConnection connection, SqliteTransaction transaction,
        AuthenticatedDevice device) => ReadMobileGrants(connection, transaction, device.AccountId, device.Policy);

    private static MobileLibrarySharing ReadMobileGrants(SqliteConnection connection, SqliteTransaction transaction, string accountId,
        DevicePolicy? policy = null)
    {
        var owner = FindPhoneScope(connection, transaction);
        if (policy is not null)
        {
            var current = Volatile.Read(ref _configuredMobileLibraries);
            IEnumerable<string> allowed = owner is null ? [] : policy.Libraries.Where(ReadOwnerMobileGrants(connection, transaction, owner).Contains);
            return new(current, allowed.ToHashSet(StringComparer.Ordinal), UsesExclusions: false);
        }
        if (accountId == owner) return ReadOwnerMobileGrants(connection, transaction, accountId);
        // A guest can never inherit the owner's default-on catalogue.
        var configured = Volatile.Read(ref _configuredMobileLibraries);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (owner is null || configured is null) return new(configured, keys, UsesExclusions: false);
        using var state = Sql(connection, transaction, "SELECT value FROM catalog_state WHERE key=$key;",
            ("$key", MobileGuestSharingStateKey(accountId)));
        if (state.ExecuteScalar() is not string json) return new(configured, keys, UsesExclusions: false);
        var share = ReadOwnerMobileGrants(connection, transaction, owner);
        foreach (var key in JsonSerializer.Deserialize<string[]>(json) ?? [])
            if (key is not null && share.Contains(key)) keys.Add(key);
        return new(configured, keys, UsesExclusions: false);
    }

    private static bool CanShareGuestLibraries(SqliteConnection connection, SqliteTransaction transaction,
        string owner, string[] selected) =>
        selected.Length > 0 && selected.All(ReadOwnerMobileGrants(connection, transaction, owner).Contains);

    private static string CreateMobileGuestScope(SqliteConnection connection, SqliteTransaction transaction,
        string[] libraries, DateTime now, bool tracking, bool downloads)
    {
        var id = Guid.NewGuid().ToString("N");
        using var create = Sql(connection, transaction, """
            INSERT INTO fuze_accounts(id,username,display_name,role,permissions,enabled,is_owner,
                created_utc,password_version,password_salt,password_hash)
            VALUES($id,'mobile-guest-' || $id,'',3,$permissions,1,0,$now,$version,randomblob(16),randomblob(32));
            """, ("$id", id), ("$permissions", (long)AccountPermission.Browse),
            ("$now", now.Ticks), ("$version", PasswordVersion));
        create.ExecuteNonQuery();
        FuzeCatalogDatabase.WriteState(connection, transaction, MobileGuestSharingStateKey(id), JsonSerializer.Serialize(libraries));
        WriteGuestTracking(connection, transaction, id, tracking, now.Ticks);
        WriteGuestOption(connection, transaction, GuestDownloadKey, id, downloads, now.Ticks);
        return id;
    }

    private static MobileLibrarySharing ReadOwnerMobileGrants(SqliteConnection connection, SqliteTransaction transaction, string accountId)
    {
        var configured = Volatile.Read(ref _configuredMobileLibraries);
        using (var state = Sql(connection, transaction,
            "SELECT value FROM catalog_state WHERE key=$key;", ("$key", MobileSharingStateKey(accountId))))
        {
            if (state.ExecuteScalar() is string json)
            {
                var exclusions = JsonSerializer.Deserialize<string[]>(json);
                if (exclusions is null || exclusions.Any(string.IsNullOrWhiteSpace))
                    throw new InvalidOperationException("Les préférences de partage mobile sont illisibles.");
                return new(configured, exclusions.ToHashSet(StringComparer.Ordinal), UsesExclusions: true);
            }
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        using var schema = Sql(connection, transaction, "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='fuze_mobile_library_grants';");
        // Previously the table was created only on Save. Its presence, even
        // if the old list is empty, means the existing choices must be kept.
        if (schema.ExecuteScalar() is null) return new(configured, keys, UsesExclusions: true);
        using var command = Sql(connection, transaction,
            "SELECT library_key FROM fuze_mobile_library_grants WHERE account_id=$id;", ("$id", accountId));
        using var reader = command.ExecuteReader();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return new(configured, keys, UsesExclusions: false);
    }

    private static void UpgradeMobileSharing(SqliteConnection connection, SqliteTransaction transaction, string scope)
    {
        var sharing = ReadMobileGrants(connection, transaction, scope);
        if (sharing.Configured is { } configured && !sharing.UsesExclusions)
            FuzeCatalogDatabase.WriteState(connection, transaction, MobileSharingStateKey(scope),
                JsonSerializer.Serialize(sharing.GetExcludedIdentities(configured)));
    }

    internal static HashSet<string> ReadMobileGrants(string accountId, string[] visibleKeys)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var sharing = ReadMobileGrants(connection, transaction, accountId);
        return visibleKeys.Where(sharing.Contains).ToHashSet(StringComparer.Ordinal);
    }

    // Local settings only: remote callers cannot change what is shared.
    internal static void SaveMobileGrants(string accountId, string[] visibleKeys, string[] selectedKeys)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction();
        if (FuzeBackupService.RestorationInProgress || FuzeBackupService.RestorationAppliedThisProcess ||
            !IsActivated(connection, transaction) || FindPhoneScope(connection, transaction) != accountId)
            throw new InvalidOperationException("Le catalogue n’est pas disponible. Réessayez après la restauration.");
        var sharing = ReadMobileGrants(connection, transaction, accountId);
        if (sharing.Configured is not { } configured)
            throw new InvalidOperationException("La liste des médiathèques n’est pas disponible.");
        var selected = selectedKeys.ToHashSet(StringComparer.Ordinal);
        var exclusions = sharing.GetExcludedIdentities(configured);
        foreach (var key in visibleKeys)
        {
            if (!configured.TryGetValue(key, out var identities)) continue;
            if (selected.Contains(key)) exclusions.ExceptWith(identities);
            else exclusions.UnionWith(identities);
        }
        FuzeCatalogDatabase.WriteState(connection, transaction, MobileSharingStateKey(accountId),
            JsonSerializer.Serialize(exclusions));

        // A rollback to the previous app must not undo an explicit exclusion.
        using (var schema = Sql(connection, transaction, MobileGrantsSchema)) schema.ExecuteNonQuery();
        using (var clear = Sql(connection, transaction, "DELETE FROM fuze_mobile_library_grants WHERE account_id=$id;", ("$id", accountId)))
            clear.ExecuteNonQuery();
        foreach (var key in configured.Where(library => !library.Value.Any(exclusions.Contains)).Select(library => library.Key))
        {
            using var add = Sql(connection, transaction,
                "INSERT INTO fuze_mobile_library_grants(account_id,library_key) VALUES($id,$key);", ("$id", accountId), ("$key", key));
            add.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
