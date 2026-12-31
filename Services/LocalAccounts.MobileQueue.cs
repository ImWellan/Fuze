using System.Text.Json;

namespace FusePlayer.Services;

internal static partial class LocalAccounts
{
    internal sealed record MobileQueueAccess(HashSet<string> Paths, bool CanSelect);

    internal static MobileQueueAccess AuthorizeMobileQueue(string bearer, MainWindow.MobileQueueSnapshot snapshot)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse | AccountPermission.ControlPlayback);
        // Preserve Windows player ownership; do not expose its personal queue to a secondary profile.
        if (device is not { IsOwner: true }) throw new UnauthorizedAccessException();
        var grants = ReadMobileGrants(connection, transaction, device);
        var libraries = snapshot.Libraries.Where(library => grants.Contains(library.Id)).Select(library => library.Id).ToArray();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = Sql(connection, transaction, """
            SELECT DISTINCT f.file_path FROM json_each($paths) p
            JOIN library_files f ON f.file_path=p.value COLLATE NOCASE
            JOIN json_each($libraries) l ON l.value=f.library_key;
            """, ("$paths", JsonSerializer.Serialize(snapshot.Items.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase))),
            ("$libraries", JsonSerializer.Serialize(libraries)));
        command.CommandTimeout = 2;
        using var reader = command.ExecuteReader();
        while (reader.Read()) paths.Add(reader.GetString(0));
        var current = snapshot.Items.FirstOrDefault(item => item.Id == snapshot.CurrentId);
        return new(paths, current is null || paths.Contains(current.Path));
    }
}
