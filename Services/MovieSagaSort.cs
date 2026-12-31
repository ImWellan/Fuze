using System.Globalization;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Local-only release ordering. TMDB collections identify membership, not a
/// narrative sequence; neither titles nor the array position of "parts" do so.
/// </summary>
internal static class MovieSagaSort
{
    internal const string Criterion = "Ordre de saga";

    internal static bool AppliesToLibrary(string? type) =>
        (LibraryMediaTypePolicy.ContentKinds(type) & LibraryContentKinds.Movies) != 0;

    internal sealed record Entry(string Path, string Title, string MediaId,
        TmdbMediaMetadata? Metadata, MovieSagaFacts? Facts = null);

    private sealed record SortEntry(Entry Item, int? CollectionId,
        DateOnly? ReleaseDate, int? Year, string OfficialTitle, string CollectionName, string Source);

    private static (TmdbMediaMetadata? Metadata, MovieSagaFacts? Facts) ResolveMovie(Entry item)
    {
        var metadata = LibraryMediaTypePolicy.MetadataKind(item.Metadata) == LibraryMediaKind.Movie ? item.Metadata : null;
        var facts = metadata is not null && item.Facts is { } cached && cached.MovieId == metadata.TmdbId &&
            (!metadata.MovieCollectionLoaded || cached.ObservedUtc >= metadata.MatchedUtc) ? cached : null;
        return (metadata, facts);
    }

    private static int? ResolveCollection(TmdbMediaMetadata? metadata, MovieSagaFacts? facts)
    {
        var collection = metadata?.TmdbId is > 0 ? facts is not null ? facts.CollectionId : metadata.CollectionId : null;
        return collection is > 0 ? collection : null;
    }

    internal static int? CollectionId(Entry item)
    {
        var (metadata, facts) = ResolveMovie(item);
        return ResolveCollection(metadata, facts);
    }

    private static SortEntry SortKey(Entry item)
    {
        var (metadata, facts) = ResolveMovie(item);
        var collection = ResolveCollection(metadata, facts);
        var date = DateOnly.TryParseExact(facts?.ReleaseDate ?? metadata?.MovieReleaseDate, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : (DateOnly?)null;
        var year = date?.Year ?? (metadata?.UserEditedFields.HasFlag(TmdbMediaEditedFields.ReleaseYear) != true &&
            int.TryParse(metadata?.ReleaseYear, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
            value is > 0 and <= 9999 ? value : (int?)null);
        var source = collection is null
            ? metadata is null ? "NotMovie" : facts is not null || metadata.MovieCollectionLoaded
                ? "NoTmdbCollection" : "CollectionUnverified"
            : date is not null ? facts?.DateSource ?? "PersistedTmdbReleaseDate"
            : year is not null ? "OfficialYearFallback" : "NoDateStableFallback";
        return new(item, collection, date, year, facts?.OriginalTitle ?? metadata?.OriginalTitle ?? "",
            facts?.CollectionName ?? metadata?.CollectionName ?? "", source);
    }

    internal static (string? Previous, string? Next) PlaybackNeighbours(Entry current, IEnumerable<Entry> candidates)
    {
        if (CollectionId(current) is not { } id || current.Metadata is not { TmdbId: > 0 } movie) return default;
        var films = candidates.Prepend(current).Select(SortKey)
            .Where(entry => entry.CollectionId == id && entry.Item.Metadata?.TmdbId > 0)
            .DistinctBy(entry => entry.Item.Metadata!.TmdbId)
            .OrderBy(entry => entry, ReleaseComparer.Instance)
            .ToArray();
        var index = Array.FindIndex(films, entry => entry.Item.Metadata?.TmdbId == movie.TmdbId);
        return (index > 0 ? films[index - 1].Item.Path : null,
            index >= 0 && index + 1 < films.Length ? films[index + 1].Item.Path : null);
    }

    internal static string[] Order(IEnumerable<Entry> items, bool descending, Action<Entry, string>? diagnostic = null)
    {
        // Materialize the keys once, never access the repository, disk or
        // network from a comparer. TV media stay independent alphabetical items.
        var entries = items.Select(SortKey).ToArray();

        // A stable ID, never a name, defines group membership. Distinct
        // collections with the same translated name cannot merge.
        var groups = entries.GroupBy(entry => entry.CollectionId is { } id
                ? $"collection:{id.ToString(CultureInfo.InvariantCulture)}"
                : $"file:{entry.Item.Path}", StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var ordered = group.OrderBy(entry => entry, ReleaseComparer.Instance).ToArray();
                var first = ordered[0];
                // Membership is independent of presentation. A collection
                // with just one visible film (even with several copies) must
                // sort like that film, not under a possibly untranslated
                // collection name. Only distinct TMDB movies form a saga here.
                if (first.CollectionId is not { } collectionId ||
                    !ordered.Skip(1).Any(entry => entry.Item.Metadata?.TmdbId != first.Item.Metadata?.TmdbId))
                    return (Key: group.Key, Name: first.Item.Title, Entries: ordered, Anchor: "VisibleTitle");

                var name = ordered.Select(entry => entry.CollectionName.Trim())
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .OrderBy(name => name, NaturalTextComparer.Instance).FirstOrDefault();
                var firstOfficialTitle = ordered.Select(entry => entry.OfficialTitle)
                    .FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));
                return (Key: group.Key, Name: name ?? firstOfficialTitle ??
                        $"Collection {collectionId.ToString(CultureInfo.InvariantCulture)}",
                    Entries: ordered, Anchor: name is not null ? "CollectionName" :
                        firstOfficialTitle is not null ? "OriginalTitle" : "CollectionId");
            }).ToArray();
        var sortedGroups = descending
            ? groups.OrderByDescending(group => group.Name, NaturalTextComparer.Instance)
                .ThenByDescending(group => group.Key, StringComparer.Ordinal)
            : groups.OrderBy(group => group.Name, NaturalTextComparer.Instance)
                .ThenBy(group => group.Key, StringComparer.Ordinal);
        var output = new List<string>(entries.Length);
        foreach (var group in sortedGroups)
        {
            var positionInGroup = 0;
            foreach (var entry in descending ? group.Entries.Reverse() : group.Entries)
            {
                output.Add(entry.Item.Path);
                ++positionInGroup;
                if (diagnostic is not null && entry.Item.Metadata?.TmdbId is > 0 && entry.Source != "NotMovie")
                    diagnostic(entry.Item, $"title={entry.Item.Title} tmdb_title={entry.OfficialTitle} movie={entry.Item.Metadata.TmdbId} " +
                        $"collection={entry.CollectionId} collection_name={entry.CollectionName} release_date={entry.ReleaseDate:yyyy-MM-dd} " +
                        $"year={entry.Year} source={entry.Source} position={output.Count} local_collection_position={positionInGroup} " +
                        $"descending={descending} sort_anchor={group.Name} anchor_source={group.Anchor}");
            }
        }
        return output.ToArray();
    }

    private sealed class ReleaseComparer : IComparer<SortEntry>
    {
        internal static readonly ReleaseComparer Instance = new();

        public int Compare(SortEntry? left, SortEntry? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            // Year-only entries follow the dated films of that year. No
            // fabricated day, local-added date, or editable title is used.
            var result = (left.Year ?? int.MaxValue).CompareTo(right.Year ?? int.MaxValue);
            if (result == 0) result = (left.ReleaseDate ?? DateOnly.MaxValue).CompareTo(right.ReleaseDate ?? DateOnly.MaxValue);
            if (result == 0) result = NaturalTextComparer.Instance.Compare(left.OfficialTitle, right.OfficialTitle);
            if (result == 0) result = (left.Item.Metadata?.TmdbId ?? 0).CompareTo(right.Item.Metadata?.TmdbId ?? 0);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.Item.MediaId, right.Item.MediaId);
            if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(left.Item.Path, right.Item.Path);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.Item.Path, right.Item.Path);
            return result;
        }
    }
}
