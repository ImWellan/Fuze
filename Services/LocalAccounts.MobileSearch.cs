using System.Globalization;
using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed class MobileLibrarySearchQuery
{
    public string? Search { get; init; }
    public string? SearchField { get; init; }
    public int Offset { get; init; }
    internal bool IsValid => Search is { Length: <= 100 } && Search.Trim().Length >= 2 &&
        MobileSearchFields.IsValid(SearchField) && Offset is >= 0 and <= 1_000_000;
}

internal static class MobileSearchFields
{
    internal static bool IsValid(string? field) =>
        field is null or "all" or "title" or "file" or "actor" or "director" or "studio" or "genre" or "year";
}

internal static partial class LocalAccounts
{
    internal sealed record MobileSearchLibrary(string Id, MediaLibraryData Data, string Cover);
    internal sealed record MobileSearchHit(string Id, string Title, string Year, string LibraryId,
        string LibraryName, string Cover, MobileWatchBadge? WatchBadge);
    internal sealed record MobileSearchPage(MobileSearchHit[] Items, int Total, int Offset, int? NextOffset);

    private sealed record MobileSearchMatch(CatalogueEntry Entry, MobileSearchLibrary Library, string Group, int Rank);

    private const string MobileSearchCastColumn =
        "CASE WHEN $cast AND json_valid(m.payload) THEN json_extract(m.payload,'$.Cast') END";

    private sealed class MobileSearchCriteria(string search, string? scope)
    {
        private readonly string fileQuery = scope is "file" or "all" or "title"
            ? string.Join(' ', SearchTokens.From(search)) : "";
        internal bool IncludesCast => search.Length > 0 && scope is ("all" or "actor");
        internal bool FilesOnly => scope == "file" && search.Length > 0;

        internal int Rank(CatalogueEntry entry, SqliteDataReader reader, int castColumn)
        {
            if (search.Length == 0) return 0;
            var metadata = entry.Metadata;
            int RankTitle(string? title)
            {
                if (string.IsNullOrWhiteSpace(title)) return -1;
                const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
                var comparer = CultureInfo.CurrentCulture.CompareInfo;
                return comparer.Compare(title, search, options) == 0 ? 0 :
                    comparer.IsPrefix(title, search, options) ? 1 : Contains(title, search) ? 2 : -1;
            }

            if (scope is null or "all" or "title")
            {
                var rank = new[] { RankTitle(entry.Title), RankTitle(metadata?.OriginalTitle),
                    RankTitle(metadata?.DisplayTitle) }.Where(value => value >= 0).DefaultIfEmpty(-1).Min();
                if (rank >= 0 || scope is null) return rank;
            }
            if (fileQuery.Length > 0)
            {
                var rank = MainWindow.RankGlobalFileName(Path.GetFileNameWithoutExtension(entry.Path),
                    Path.GetExtension(entry.Path), fileQuery);
                if (rank >= 0) return rank;
            }
            if (FilesOnly) return -1;

            if (MainWindow.MatchesGlobalSearchField(scope!, search, entry.Type == "series",
                    entry.Path, metadata, entry.Title))
                return 2;
            if (!IncludesCast || reader.IsDBNull(castColumn)) return -1;

            // Compact catalogue summaries intentionally omit cast, but the
            // original record contains it. Only actor searches and All read it.
            try
            {
                using var cast = JsonDocument.Parse(reader.GetString(castColumn));
                if (cast.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var member in cast.RootElement.EnumerateArray())
                        if (member.ValueKind == JsonValueKind.Object &&
                            member.TryGetProperty("Name", out var name) && name.ValueKind == JsonValueKind.String &&
                            Contains(name.GetString(), search))
                            return 2;
            }
            catch (JsonException) { /* Bad metadata cannot block the catalogue. */ }
            return -1;
        }

        internal CatalogueEntry Present(CatalogueEntry entry) => FilesOnly
            ? entry with { Title = Limit(Path.GetFileNameWithoutExtension(entry.Path), 300) }
            : entry;
    }

    internal static MobileSearchPage SearchMobileLibraries(string bearer, MobileSearchLibrary[] configured,
        MobileLibrarySearchQuery query, CancellationToken cancellation)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse)
            ?? throw new UnauthorizedAccessException();
        var grants = ReadMobileGrants(connection, transaction, device);
        var libraries = configured.Where(library => grants.Contains(library.Id)).ToDictionary(library => library.Id);
        if (libraries.Count == 0) return new([], 0, 0, null);

        var criteria = new MobileSearchCriteria(query.Search!.Trim(), query.SearchField);
        var matches = new Dictionary<string, MobileSearchMatch>(StringComparer.OrdinalIgnoreCase);
        var watch = new Dictionary<string, MobileWatchTally>(StringComparer.OrdinalIgnoreCase);
        using (var command = Sql(connection, transaction, $"""
            SELECT e.media_id, f.file_path,
                   CASE WHEN m.summary_payload <> '' THEN m.summary_payload ELSE m.payload END,
                   w.work_id, w.canonical_media_id, f.library_key, {MobileWatchedColumn}, {MobileSearchCastColumn}
            FROM json_each($keys) k
            JOIN library_files f ON f.library_key=k.value
            JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN media_metadata m ON m.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN movie_versions v ON v.version_id=e.media_id
            LEFT JOIN movie_works w ON w.work_id=v.work_id
            ORDER BY k.key, f.ordinal, e.media_id;
            """, ("$keys", JsonSerializer.Serialize(libraries.Keys)), ("$owner", device.IsOwner),
            ("$account", device.ProgressAccount), ("$cast", criteria.IncludesCast)))
        {
            command.CommandTimeout = 5;
            using var cancelCommand = cancellation.Register(command.Cancel);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                var library = libraries[reader.GetString(5)];
                if (!TryReadCatalogueEntry(reader, library.Data, out var key, out var entry)) continue;
                // A search may match just one title variant, but its badge counts
                // the entire local group in the result's authorized library.
                var group = library.Id + ":" + key;
                watch[group] = watch.GetValueOrDefault(group).Add(entry, reader.GetBoolean(6));
                var rank = criteria.Rank(entry, reader, 7);
                if (rank < 0) continue;
                var resultKey = criteria.FilesOnly ? "file:" + entry.Id : key;
                if (!matches.TryGetValue(resultKey, out var current) || rank < current.Rank ||
                    (rank == current.Rank && Prefer(entry, current.Entry)))
                    matches[resultKey] = new(criteria.Present(entry), library, group, rank);
            }
        }
        transaction.Commit();
        cancellation.ThrowIfCancellationRequested();

        const int pageSize = 24;
        var offset = matches.Count == 0 ? 0 : Math.Min(query.Offset / pageSize * pageSize, (matches.Count - 1) / pageSize * pageSize);
        var hits = matches.Values.OrderBy(hit => hit.Rank)
            .ThenBy(hit => hit.Entry.Title, NaturalTextComparer.Instance)
            .ThenBy(hit => Year(hit.Entry))
            .ThenBy(hit => hit.Entry.Id, StringComparer.Ordinal)
            .ThenBy(hit => hit.Library.Id, StringComparer.Ordinal)
            .Skip(offset).Take(pageSize).Select(hit => new MobileSearchHit(hit.Entry.Id, hit.Entry.Title,
                Limit(hit.Entry.Metadata?.ReleaseYear, 16), hit.Library.Id, Limit(hit.Library.Data.Name, 200),
                Limit(hit.Library.Cover, 32), watch[hit.Group].Badge)).ToArray();
        cancellation.ThrowIfCancellationRequested();
        return new(hits, matches.Count, offset, offset + pageSize < matches.Count ? offset + pageSize : null);
    }
}
