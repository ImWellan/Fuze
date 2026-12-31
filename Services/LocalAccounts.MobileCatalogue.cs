using System.Globalization;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed class MobileCatalogQuery
{
    public string? Search { get; init; } = "";
    public string? SearchField { get; init; }
    public string? Type { get; init; } = "all";
    public string? Genre { get; init; } = "";
    public string? Sort { get; init; } = "title";
    public bool Descending { get; init; }
    public int Offset { get; init; }
    internal bool IsValid => Search is { Length: <= 100 } && Genre is { Length: <= 80 } &&
        Type is "all" or "movie" or "series" or "video" && Sort is "title" or "year" or "saga" &&
        MobileSearchFields.IsValid(SearchField) && Offset is >= 0 and <= 1_000_000;
}

internal static partial class LocalAccounts
{
    internal sealed record MobileCatalogueCard(string Id, string Title, string Year, string Type, bool HasPoster,
        string ArtworkVersion, MobileWatchBadge? WatchBadge);
    internal sealed record MobileCataloguePage(MobileCatalogueCard[] Items, int Total, int Offset, int? NextOffset,
        string[] Genres, string[] Types, bool CanSortSaga)
    {
        public bool SearchByField => true;
    }
    private sealed record CatalogueEntry(string Id, string Path, string Title, string Type,
        TmdbMediaMetadata? Metadata, bool IsCanonical, bool CountsAsEpisode);

    internal sealed record MobileWatchBadge(bool Watched, int? WatchedEpisodes = null, int? TotalEpisodes = null);

    // Windows' owner uses the existing MediaRepository checkpoint; other accounts
    // have their own progress table. Neither branch can borrow another profile's state.
    private static readonly string MobileWatchedColumn = MobileProgressColumn("is_watched", "watched");

    private static string MobileProgressColumn(string ownerColumn, string accountColumn) => $"""
        CASE WHEN $owner THEN COALESCE(
            (SELECT p.{ownerColumn} FROM media_progress p WHERE p.media_id=e.media_id ORDER BY p.updated_ticks DESC,p.entity_key LIMIT 1),
            (SELECT p.{ownerColumn} FROM media_progress p WHERE p.entity_key='location:' || e.file_path), 0)
        ELSE COALESCE((SELECT p.{accountColumn} FROM fuze_account_media_progress p
                       WHERE p.account_id=$account AND p.media_id=e.media_id),0) END
        """;

    private readonly record struct MobileWatchTally(bool Watched, int WatchedEpisodes, int TotalEpisodes)
    {
        public MobileWatchTally Add(CatalogueEntry entry, bool watched) =>
            entry.Type != "series" ? this with { Watched = Watched || watched } :
            entry.CountsAsEpisode ? this with { WatchedEpisodes = WatchedEpisodes + (watched ? 1 : 0),
                TotalEpisodes = TotalEpisodes + 1 } : this;

        public MobileWatchBadge? Badge => TotalEpisodes > 0
            ? new(WatchedEpisodes == TotalEpisodes, WatchedEpisodes, TotalEpisodes)
            : Watched ? new(true) : null;
    }

    internal static MobileCataloguePage? ReadMobileCatalogue(string bearer, string libraryId, MediaLibraryData library,
        MobileCatalogQuery query, CancellationToken cancellation)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var device = AuthenticateDevice(connection, transaction, bearer, AccountPermission.Browse)
            ?? throw new UnauthorizedAccessException();
        if (!ReadMobileGrants(connection, transaction, device).Contains(libraryId)) return null;
        var groups = new Dictionary<string, CatalogueEntry>(StringComparer.OrdinalIgnoreCase);
        var filtered = new Dictionary<string, CatalogueEntry>(StringComparer.OrdinalIgnoreCase);
        var watch = new Dictionary<string, MobileWatchTally>(StringComparer.OrdinalIgnoreCase);
        var groupByMedia = new Dictionary<string, string>(StringComparer.Ordinal);
        var search = query.Search!.Trim();
        var fieldSearch = query.SearchField is not null && search.Length > 0;
        var criteria = new MobileSearchCriteria(search, query.SearchField);
        bool MatchesFacets(CatalogueEntry entry) =>
            (query.Type == "all" || entry.Type == query.Type) &&
            (query.Genre!.Length == 0 || Genres(entry.Metadata?.Genres).Contains(query.Genre, StringComparer.CurrentCultureIgnoreCase));
        using (var command = Sql(connection, transaction, $"""
            SELECT e.media_id, f.file_path,
                   CASE WHEN m.summary_payload <> '' THEN m.summary_payload ELSE m.payload END,
                   w.work_id, w.canonical_media_id, {MobileWatchedColumn}, {MobileSearchCastColumn}
            FROM library_files f
            JOIN media_entities e ON e.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN media_metadata m ON m.file_path=f.file_path COLLATE NOCASE
            LEFT JOIN movie_versions v ON v.version_id=e.media_id
            LEFT JOIN movie_works w ON w.work_id=v.work_id
            WHERE f.library_key=$key
            ORDER BY f.ordinal, e.media_id;
            """, ("$key", libraryId), ("$owner", device.IsOwner), ("$account", device.ProgressAccount),
            ("$cast", criteria.IncludesCast)))
        {
            command.CommandTimeout = 5;
            using var cancelCommand = cancellation.Register(command.Cancel);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (!TryReadCatalogueEntry(reader, library, out var key, out var candidate)) continue;
                watch[key] = watch.GetValueOrDefault(key).Add(candidate, reader.GetBoolean(5));
                if (!groups.TryGetValue(key, out var previous) || Prefer(candidate, previous))
                    groups[key] = candidate;
                if (!fieldSearch || !MatchesFacets(candidate) || criteria.Rank(candidate, reader, 6) < 0)
                    continue;
                var hitKey = criteria.FilesOnly ? candidate.Id : key;
                if (!filtered.TryGetValue(hitKey, out var current) || Prefer(candidate, current))
                {
                    filtered[hitKey] = criteria.Present(candidate);
                    groupByMedia[candidate.Id] = key;
                }
            }
        }
        foreach (var (key, representative) in groups) groupByMedia[representative.Id] = key;
        // Release the read transaction before collation and projection.
        transaction.Commit();
        cancellation.ThrowIfCancellationRequested();
        var all = groups.Values.ToArray();
        var genres = all.SelectMany(entry => Genres(entry.Metadata?.Genres))
            .Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(value => value, NaturalTextComparer.Instance).ToArray();
        var types = all.Select(entry => entry.Type).Distinct().Order(StringComparer.Ordinal).ToArray();
        var matches = fieldSearch ? filtered.Values.ToArray() : all.Where(entry => MatchesFacets(entry) &&
            (search.Length == 0 || Contains(entry.Title, search) || Contains(entry.Metadata?.OriginalTitle, search))).ToArray();
        IEnumerable<CatalogueEntry> sorted;
        var canSaga = MovieSagaSort.AppliesToLibrary(library.Type);
        if (query.Sort == "saga" && canSaga)
        {
            var byPath = matches.ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
            sorted = MovieSagaSort.Order(matches.Select(entry => new MovieSagaSort.Entry(
                entry.Path, entry.Title, entry.Id, entry.Metadata)), query.Descending).Select(path => byPath[path]);
        }
        else if (query.Sort == "year")
        {
            sorted = query.Descending
                ? matches.OrderBy(entry => Year(entry) == 0).ThenByDescending(Year).ThenBy(entry => entry.Title, NaturalTextComparer.Instance).ThenBy(entry => entry.Id, StringComparer.Ordinal)
                : matches.OrderBy(entry => Year(entry) == 0).ThenBy(Year).ThenBy(entry => entry.Title, NaturalTextComparer.Instance).ThenBy(entry => entry.Id, StringComparer.Ordinal);
        }
        else sorted = query.Descending ? matches.OrderByDescending(entry => entry.Title, NaturalTextComparer.Instance).ThenBy(entry => entry.Id, StringComparer.Ordinal)
            : matches.OrderBy(entry => entry.Title, NaturalTextComparer.Instance).ThenBy(entry => entry.Id, StringComparer.Ordinal);
        const int pageSize = 24;
        var offset = matches.Length == 0 ? 0 : Math.Min(query.Offset / pageSize * pageSize, (matches.Length - 1) / pageSize * pageSize);
        var cards = sorted.Skip(offset).Take(pageSize)
            .Select(entry => new MobileCatalogueCard(entry.Id, entry.Title, Limit(entry.Metadata?.ReleaseYear, 16),
                entry.Type, !string.IsNullOrEmpty(entry.Metadata?.PosterLocalPath),
                MobilePosterVersion(entry.Metadata),
                watch[groupByMedia[entry.Id]].Badge)).ToArray();
        cancellation.ThrowIfCancellationRequested();
        return new(cards, matches.Length, offset, offset + pageSize < matches.Length ? offset + pageSize : null,
            genres.Where(genre => genre.Length <= 80).Take(120).ToArray(), types, canSaga);
    }

    private static string MobilePosterVersion(TmdbMediaMetadata? metadata) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            (metadata?.PosterLocalPath ?? "") + "|" + metadata?.MatchedUtc.Ticks)))[..16];

    // Both catalogue routes use the same display title, group and version rules.
    private static bool TryReadCatalogueEntry(SqliteDataReader reader, MediaLibraryData library,
        out string key, out CatalogueEntry entry)
    {
        var id = reader.GetString(0);
        key = "";
        entry = null!;
        if (!Guid.TryParseExact(id, "N", out _)) return false;
        var path = reader.GetString(1);
        TmdbMediaMetadata? metadata = null;
        if (!reader.IsDBNull(2))
        {
            try { metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(reader.GetString(2)); }
            catch (JsonException) { /* Keep the indexed file as a readable, unassociated card. */ }
        }
        var view = MainWindow.DescribeMobileCatalogueEntry(path, metadata, library);
        key = view.Type == "series" ? view.SeriesKey ?? "file:" + id
            : !reader.IsDBNull(3) ? "movie:" + reader.GetString(3) : "file:" + id;
        entry = new(id, path, Limit(view.Title.Trim(), 300), view.Type, metadata,
            !reader.IsDBNull(4) && id == reader.GetString(4), view.CountsAsEpisode);
        return true;
    }

    private static bool Prefer(CatalogueEntry next, CatalogueEntry previous)
    {
        if (next.Type != "series")
            return next.IsCanonical && !previous.IsCanonical;
        // A representative is not an inferred episode identity. This only chooses
        // which established series fiche supplies the artwork and synopsis.
        var a = next.Metadata;
        var b = previous.Metadata;
        var nextRegular = a?.SeasonNumber is > 0;
        var oldRegular = b?.SeasonNumber is > 0;
        if (nextRegular != oldRegular) return nextRegular;
        if ((a?.SeasonNumber ?? int.MaxValue) != (b?.SeasonNumber ?? int.MaxValue))
            return (a?.SeasonNumber ?? int.MaxValue) < (b?.SeasonNumber ?? int.MaxValue);
        return (a?.EpisodeNumber ?? int.MaxValue) < (b?.EpisodeNumber ?? int.MaxValue);
    }
    private static bool Contains(string? value, string text) => CultureInfo.CurrentCulture.CompareInfo.IndexOf(
        value ?? "", text, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
    private static IEnumerable<string> Genres(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static int Year(CatalogueEntry entry) => int.TryParse(entry.Metadata?.ReleaseYear, out var year) ? year : 0;
    private static string Limit(string? text, int max) => text is null ? "" : text[..Math.Min(max, text.Length)];
}
