namespace FusePlayer.Services;

internal sealed record LibraryDisplayFilterDefinition(string FilterId, LibraryContentKinds AppliesTo,
    Predicate<LibraryMediaKind> MediaPredicate)
{
    internal bool AppliesToLibrary(string? libraryType) =>
        (AppliesTo & LibraryMediaTypePolicy.ContentKinds(libraryType)) != 0;
}

/// <summary>Stable untranslated IDs, availability and media-type gates. State/collection calculations stay with their existing owners.</summary>
internal static class LibraryDisplayFilterCatalog
{
    internal const string IncompleteCollection = "Collection incomplète";
    private const LibraryContentKinds Common = LibraryContentKinds.Mixed | LibraryContentKinds.Other;
    private static bool AnyMedia(LibraryMediaKind kind) => true;
    private static bool SeriesMedia(LibraryMediaKind kind) => kind == LibraryMediaKind.Series;
    internal static readonly IReadOnlyList<LibraryDisplayFilterDefinition> Definitions = Array.AsReadOnly<LibraryDisplayFilterDefinition>(
    [
        new("Tous", Common, AnyMedia),
        new("Non vus", Common, AnyMedia),
        new("En cours", Common, AnyMedia),
        new("Vus", Common, AnyMedia),
        new("Statut : En cours", LibraryContentKinds.Series, SeriesMedia),
        new("Statut : Terminée", LibraryContentKinds.Series, SeriesMedia),
        new("Statut : Annulée", LibraryContentKinds.Series, SeriesMedia),
        new("Sans correspondance", Common, AnyMedia),
        new(IncompleteCollection, LibraryContentKinds.Series, SeriesMedia),
        new("Doublons", Common, AnyMedia),
        new("À regarder", Common, AnyMedia),
        new("Masqués", Common, AnyMedia),
        new("Playlists", Common, AnyMedia)
    ]);
    private static readonly IReadOnlyDictionary<string, LibraryDisplayFilterDefinition> ById =
        Definitions.ToDictionary(item => item.FilterId, StringComparer.Ordinal);

    internal static string[] AllKeys() => Definitions.Select(item => item.FilterId).ToArray();
    internal static bool IsSeriesOnly(string id) => ById.TryGetValue(id, out var definition) &&
        definition.AppliesTo == LibraryContentKinds.Series;
    internal static string[] AvailableKeys(string? libraryType) => Definitions
        .Where(item => item.AppliesToLibrary(libraryType)).Select(item => item.FilterId).ToArray();
    internal static bool AppliesToLibrary(string id, string? libraryType) =>
        ById.TryGetValue(id, out var definition) && definition.AppliesToLibrary(libraryType);
    internal static bool MatchesMedia(string id, string? libraryType, FusePlayer.Models.TmdbMediaMetadata? metadata) =>
        ById.TryGetValue(id, out var definition) && definition.AppliesToLibrary(libraryType) &&
        definition.MediaPredicate(LibraryMediaTypePolicy.Resolve(libraryType, metadata).Kind);

    internal static string ResolveSelection(string preferred, IReadOnlyList<string> available) =>
        available.Contains(preferred, StringComparer.Ordinal) ? preferred :
        available.Contains("Tous", StringComparer.Ordinal) ? "Tous" : available.FirstOrDefault() ?? "Tous";
}
