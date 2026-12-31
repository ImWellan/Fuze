using System.IO;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record MobileLibrary(string Id, string Name, string Type, string Cover);

internal static partial class LocalAccounts
{
    internal sealed record MobileMedia(string? Id, string Title, string Year, bool Watched = false, long PositionMilliseconds = 0);
    internal sealed record MobileMediaPage(IReadOnlyList<MobileMedia> Items, int? NextOffset);

    internal sealed record MobileDetailAccess(string Path, TmdbMediaMetadata? Metadata, bool CanPlay,
        bool CanEditProgress = false, bool Guest = false, bool CanDownload = false);

    internal static MobileDetailAccess? ReadMobileDetail(string bearer, string libraryId, string mediaId, bool exactFile = false)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse)
            ?? throw new UnauthorizedAccessException();
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        using var command = Sql(connection, transaction, """
            SELECT f.file_path FROM library_files f
            JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            WHERE f.library_key=$key AND e.media_id=$id LIMIT 1;
            """, ("$key", libraryId), ("$id", mediaId));
        if (command.ExecuteScalar() is not string path) return null;
        var canPlay = device.IsOwner && device.Permissions.HasFlag(AccountPermission.ControlPlayback);
        var canEditProgress = device.Permissions.HasFlag(AccountPermission.EditOwnProgress);
        var canDownload = device.IsOwner ? canPlay : device.CanDownload;
        if (exactFile) return new(path, TmdbMetadataStore.LoadOneCatalog(connection, transaction, path),
            canPlay, canEditProgress, !device.IsOwner, canDownload);
        // A film version uses the same common fiche as Windows, provided
        // its canonical file is also in this explicitly shared library.
        using var canonical = Sql(connection, transaction, """
            SELECT f.file_path FROM movie_versions v
            JOIN movie_works w ON w.work_id=v.work_id
            JOIN media_entities e ON e.media_id=w.canonical_media_id
            JOIN library_files f ON f.file_path=e.file_path COLLATE NOCASE
            WHERE v.version_id=$id AND f.library_key=$key LIMIT 1;
            """, ("$key", libraryId), ("$id", mediaId));
        var canonicalPath = canonical.ExecuteScalar() as string;
        var metadata = canonicalPath is not null
            ? TmdbMetadataStore.LoadOneCatalog(connection, transaction, canonicalPath) : null;
        return new(path, metadata ?? TmdbMetadataStore.LoadOneCatalog(connection, transaction, path),
            canPlay, canEditProgress, !device.IsOwner, canDownload);
    }

    internal static MobileLibrary[] ReadMobileLibraries(string bearer, MobileLibrary[] configured, out bool showRecent)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse) ?? throw new UnauthorizedAccessException();
        var grants = ReadMobileGrants(connection, transaction, device);
        showRecent = ShowsRecent(connection, transaction, device.SessionId);
        return configured.Where(library => grants.Contains(library.Id)).ToArray();
    }

    internal static MobileMediaPage? ReadMobileMedia(string bearer, string libraryId, int offset, bool isConfigured)
    {
        const int pageSize = 25;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse) ?? throw new UnauthorizedAccessException();
        if (!isConfigured || !ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        using var command = Sql(connection, transaction, """
            SELECT e.media_id, COALESCE(NULLIF(m.display_title,''),''), COALESCE(m.release_year,''), f.file_path,
                COALESCE(p.watched,0), COALESCE(p.position_ms,0)
            FROM library_files f
            LEFT JOIN media_entities e ON e.file_path=f.file_path
            LEFT JOIN media_metadata m ON m.file_path=f.file_path
            LEFT JOIN fuze_account_media_progress p ON $account IS NOT NULL
                AND p.account_id=$account AND p.media_id=e.media_id
            WHERE f.library_key=$key
            ORDER BY f.ordinal, f.file_path COLLATE NOCASE
            LIMIT $limit OFFSET $offset;
            """, ("$key", libraryId), ("$limit", pageSize + 1), ("$offset", offset),
            ("$account", device.WindowsGuest && device.CanTrack ? device.AccountId : null));
        using var reader = command.ExecuteReader();
        var items = new List<MobileMedia>(pageSize);
        while (reader.Read())
        {
            if (items.Count == pageSize) return new(items, offset + pageSize);
            var title = reader.GetString(1);
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(reader.GetString(3));
            items.Add(new(reader.IsDBNull(0) ? null : reader.GetString(0),
                title[..Math.Min(title.Length, 260)], reader.GetString(2), reader.GetBoolean(4), reader.GetInt64(5)));
        }
        return new(items, null);
    }

    internal sealed record MobilePlaybackLocation(string LibraryId, string LibraryName, string MediaId);
    internal sealed record MobilePlaybackGrant(bool Current, bool Previous, bool Next, bool IsOwner,
        MobilePlaybackLocation? Location = null, HashSet<string>? NavigationPaths = null);

    internal static MobilePlaybackGrant AuthorizeMobilePlayback(string bearer, string path, string? previous, string? next,
        MobileLibrary[] configured, bool includeLocation = false, string? originLibraryId = null,
        string[]? previousTargets = null, string[]? nextTargets = null, string? navigationLibraryId = null)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse | AccountPermission.ControlPlayback);
        // The Windows player still records to the owner. Other accounts need
        // explicit authority to operate that existing playback.
        if (device is null || (!device.IsOwner && !device.Permissions.HasFlag(AccountPermission.TakeOverPlayback)))
            throw new UnauthorizedAccessException();
        if (path.Length == 0) return new(false, false, false, device.IsOwner);
        var grants = ReadMobileGrants(connection, transaction, device);
        using var command = Sql(connection, transaction,
            "SELECT 1 FROM library_files WHERE library_key=$key AND file_path=$path COLLATE NOCASE;",
            ("$path", path), ("$key", ""));
        MobileLibrary? FindSharedLibrary(string? candidate, string? preferred = null)
        {
            if (string.IsNullOrEmpty(candidate)) return null;
            command.Parameters["$path"].Value = candidate;
            MobileLibrary? match = null;
            foreach (var library in configured)
            {
                if (!grants.Contains(library.Id)) continue;
                command.Parameters["$key"].Value = library.Id;
                if (command.ExecuteScalar() is null) continue;
                if (preferred is null || library.Id == preferred) return library;
                match ??= library;
            }
            return match;
        }
        var ownerLibrary = FindSharedLibrary(path, originLibraryId);
        if (ownerLibrary is null) return new(false, false, false, device.IsOwner);
        MobilePlaybackLocation? location = null;
        if (includeLocation)
        {
            using var identify = Sql(connection, transaction, """
                SELECT e.media_id FROM media_entities e WHERE e.file_path=$path COLLATE NOCASE;
                """, ("$path", path));
            if (identify.ExecuteScalar() is string id && Guid.TryParseExact(id, "N", out _))
                location = new(ownerLibrary.Id, Limit(ownerLibrary.Name, 160), id);
        }
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previousPaths = previousTargets ?? (previous is null ? [] : [previous]);
        var nextPaths = nextTargets ?? (next is null ? [] : [next]);
        if (device.IsOwner && (navigationLibraryId is null || ownerLibrary.Id == navigationLibraryId))
        {
            using var navigation = Sql(connection, transaction, """
                SELECT DISTINCT f.file_path FROM json_each($paths) p
                JOIN library_files f ON f.file_path=p.value COLLATE NOCASE
                JOIN json_each($libraries) k ON f.library_key=k.value;
                """, ("$paths", System.Text.Json.JsonSerializer.Serialize(previousPaths.Concat(nextPaths).Distinct(StringComparer.OrdinalIgnoreCase))),
                ("$libraries", System.Text.Json.JsonSerializer.Serialize(configured.Where(library => grants.Contains(library.Id) &&
                    (navigationLibraryId is null || library.Id == navigationLibraryId)).Select(library => library.Id))));
            navigation.CommandTimeout = 2;
            using var reader = navigation.ExecuteReader();
            while (reader.Read()) allowed.Add(reader.GetString(0));
        }
        return new(true, device.IsOwner && previousPaths.Any(allowed.Contains),
            device.IsOwner && nextPaths.Any(allowed.Contains), device.IsOwner, location, allowed);
    }

    private static AuthenticatedDevice RequireMobileMediaAccess(SqliteConnection connection, SqliteTransaction transaction,
        string bearer, bool streamOnly, long? downloadRevision = null)
    {
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse)
            ?? throw new UnauthorizedAccessException();
        if (device.IsOwner ? !device.Permissions.HasFlag(AccountPermission.ControlPlayback) : !streamOnly)
            throw new UnauthorizedAccessException();
        if (!device.IsOwner && downloadRevision is { } expected &&
            (!device.CanDownload || device.DownloadRevision != expected))
            throw new UnauthorizedAccessException();
        return device;
    }

    internal static string? ResolveMobileLaunch(string bearer, string libraryId, string mediaId, bool streamOnly = false,
        long? downloadRevision = null)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = RequireMobileMediaAccess(connection, transaction, bearer, streamOnly, downloadRevision);
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        using var command = Sql(connection, transaction, """
            SELECT e.file_path FROM media_entities e
            JOIN library_files f ON f.file_path=e.file_path COLLATE NOCASE
            WHERE e.media_id=$id AND f.library_key=$key LIMIT 1;
            """, ("$id", mediaId), ("$key", libraryId));
        return command.ExecuteScalar() as string;
    }

    internal static bool IsMobileLaunchTargetShared(string bearer, string libraryId, string path, bool streamOnly = false,
        long? downloadRevision = null, long? accessRevision = null)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = RequireMobileMediaAccess(connection, transaction, bearer, streamOnly, downloadRevision);
        if (accessRevision is { } revision && revision != (device.Policy?.Revision ?? 0)) return false;
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return false;
        using var command = Sql(connection, transaction,
            "SELECT 1 FROM library_files WHERE library_key=$key AND file_path=$path COLLATE NOCASE;",
            ("$key", libraryId), ("$path", path));
        return command.ExecuteScalar() is not null;
    }

    internal static (string? Previous, string? Next, string? Current) ReadMobileVideoNeighbours(string bearer,
        string libraryId, string? previous, string? next, string? current = null)
    {
        if (previous is null && next is null && current is null) return default;
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = RequireMobileMediaAccess(connection, transaction, bearer, streamOnly: true);
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return default;
        string? Find(string? path)
        {
            if (path is null) return null;
            using var command = Sql(connection, transaction, """
                SELECT e.media_id FROM library_files f
                JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
                WHERE f.library_key=$key AND f.file_path=$path COLLATE NOCASE LIMIT 1;
                """, ("$key", libraryId), ("$path", path));
            return command.ExecuteScalar() as string;
        }
        return (Find(previous), Find(next), Find(current));
    }
}
