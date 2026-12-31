namespace FusePlayer.Services;

/// <summary>A genre is a view of one stable library, not a global preference.
/// The existing product supports one selected genre; no new OR/AND semantics.</summary>
internal sealed record LibraryGenreViewState(string LibraryId, string Genre)
{
    internal static string? FromNavigation(LibraryNavigationState state)
    {
        var value = state.LocalGenre ?? (state.Sort == "Genre" ? state.FilterValue : null);
        return string.IsNullOrWhiteSpace(value) || value.Equals("Tous les genres", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("All genres", StringComparison.OrdinalIgnoreCase) ? null : value.Trim();
    }

    internal string? ForLibrary(string? libraryId) =>
        string.Equals(LibraryId, libraryId, StringComparison.OrdinalIgnoreCase) ? Genre : null;

    internal static bool Matches(string? metadataGenres, string? genre) =>
        string.IsNullOrWhiteSpace(genre) || metadataGenres?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(genre, StringComparer.CurrentCultureIgnoreCase) == true;
}
