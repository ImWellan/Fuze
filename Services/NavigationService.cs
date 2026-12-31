using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum NavigationPage { Home, Library, Playlists, Playlist, Media, Season, Episode, Person }

// Only identifiers and temporary presentation settings: never media objects,
// MediaLibraryData, WPF controls or authoritative ViewModels.
internal sealed record NavigationSelection(string? MediaId, string Path,
    string LibraryKey, int Kind, int SeriesId, int? Season);

internal sealed record LibraryNavigationState
{
    public NavigationPage Page { get; init; }
    public string? LibraryKey { get; init; }
    public string? MediaId { get; init; }
    public string? DetailPath { get; init; }
    public int SeriesId { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public int PersonId { get; init; }
    public string? PlaylistId { get; init; }
    public string Title { get; init; } = "Accueil";
    public double VerticalOffset { get; init; }
    public double HorizontalOffset { get; init; }
    public string Filter { get; init; } = "Tous";
    public string Sort { get; init; } = "Aucun tri";
    public bool Descending { get; init; }
    public string? FilterValue { get; init; }
    public string? LocalGenre { get; init; }
    public bool GridView { get; init; } = true;
    public int Columns { get; init; } = 5;
    public string PlaylistView { get; init; } = "grid";
    public string PersonFilter { get; init; } = "all";
    public bool BiographyExpanded { get; init; }
    public bool SynopsisExpanded { get; init; }
    public string SelectionScope { get; init; } = "";
    public NavigationSelection[] Selection { get; init; } = [];
    public string[] SelectedPlaylists { get; init; } = [];
    public string? FocusedMediaPath { get; init; }
    public string? FocusedMediaId { get; init; }
}

internal sealed record NavigationHistoryEntry(Guid Id,
    LibraryNavigationState State, DateTime VisitedUtc);

/// <summary>
/// Back/Forward is a session-only timeline. The independent Recent destination
/// register is durable and never pruned when a forward branch is discarded.
/// Reserve a destination first, commit only after its real page is displayed.
/// </summary>
internal sealed partial class NavigationService
{
    private const int Capacity = 160;
    private readonly List<NavigationHistoryEntry> _history = [];
    private int _index = -1;
    private Guid? _restoringId;
    private NavigationHistoryEntry? _restoringRecentEntry;
    public bool IsRestoring => _restoringId.HasValue;
    public bool CanGoBack => _index > 0;
    public bool CanGoForward => _index >= 0 && _index + 1 < _history.Count;
    public NavigationHistoryEntry? Current => _index >= 0 ? _history[_index] : null;

    internal static string EnsureLibraryIdentity(MediaLibraryData library)
    {
        // This fallback survives a crash before the first session save; later
        // renames/source edits retain the assigned ID in session.json.
        if (string.IsNullOrWhiteSpace(library.NavigationId))
            library.NavigationId = "legacy:" + LibraryIndexStore.GetLibraryKey(library);
        return library.NavigationId;
    }

    public string GetLibraryIdentity(MediaLibraryData library) => EnsureLibraryIdentity(library);

    internal static void EnsureDistinctLibraryIdentities(IEnumerable<MediaLibraryData> libraries)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries)
        {
            var root = EnsureLibraryIdentity(library);
            var key = root;
            var suffix = 0;
            while (!used.Add(key)) key = root + ":" + ++suffix;
            library.NavigationId = key;
        }
    }

    public MediaLibraryData? ResolveLibrary(string? id, IEnumerable<MediaLibraryData> current) =>
        string.IsNullOrEmpty(id) ? null : current.FirstOrDefault(library => Equal(GetLibraryIdentity(library), id));

    public void CaptureDisplayed(LibraryNavigationState state)
    {
        if (IsRestoring) return;
        if (Current is { } current && SamePage(current.State, state))
        {
            _history[_index] = current with { State = state };
            RememberRecentPage(_history[_index], navigation: false);
            return;
        }
        if (CanGoForward)
        {
            var removed = _history.Count - _index - 1;
            _history.RemoveRange(_index + 1, removed);
            UiPerformanceTrace.Event("NAV_HISTORY_BRANCH_CLEARED", $"entries={removed}");
        }
        var entry = new NavigationHistoryEntry(Guid.NewGuid(), state, DateTime.UtcNow);
        _history.Add(entry);
        if (_history.Count > Capacity) _history.RemoveAt(0);
        _index = _history.Count - 1;
        RememberRecentPage(entry, navigation: true);
        UiPerformanceTrace.Event("NAV_HISTORY_PUSH", $"entry={entry.Id} page={state.Page}");
    }

    public NavigationHistoryEntry? BeginRestore(int direction, Guid? entryId = null)
    {
        if (IsRestoring) return null;
        var target = entryId.HasValue
            ? _history.FindIndex(entry => entry.Id == entryId.Value) : _index + direction;
        if (target < 0 || target >= _history.Count || target == _index) return null;
        var entry = _history[target];
        _restoringId = entry.Id;
        UiPerformanceTrace.Event(entryId.HasValue ? "NAV_HISTORY_JUMP" :
            direction < 0 ? "NAV_HISTORY_BACK" : "NAV_HISTORY_FORWARD",
            $"entry={entry.Id} page={entry.State.Page}");
        return entry;
    }

    public bool CommitRestore(LibraryNavigationState displayed)
    {
        var target = _history.FindIndex(entry => entry.Id == _restoringId);
        var expected = _restoringRecentEntry?.State ?? (target >= 0 ? _history[target].State : null);
        if (expected is null || !SamePage(expected, displayed)) return false;
        if (target < 0)
        {
            // A durable recent destination need not still exist in this
            // session's timeline. Enter it through the normal navigation path.
            _restoringId = null;
            _restoringRecentEntry = null;
            CaptureDisplayed(displayed);
            return true;
        }
        _index = target;
        _history[target] = _history[target] with
        {
            State = displayed,
            VisitedUtc = DateTime.UtcNow
        };
        _restoringId = null;
        _restoringRecentEntry = null;
        RememberRecentPage(_history[target], navigation: true);
        return true;
    }

    public void RejectRestore(LibraryNavigationState displayed)
    {
        var target = _history.FindIndex(entry => entry.Id == _restoringId);
        if (target >= 0)
        {
            UiPerformanceTrace.Event("NAV_HISTORY_INVALID_ENTRY",
                $"entry={_restoringId} page={_history[target].State.Page}");
            _history.RemoveAt(target);
            if (target <= _index) _index--;
        }
        _restoringId = null;
        _restoringRecentEntry = null;
        var fallback = _history.FindIndex(entry => SamePage(entry.State, displayed));
        if (fallback >= 0)
        {
            _index = fallback;
            _history[fallback] = _history[fallback] with { State = displayed };
            RememberRecentPage(_history[fallback], navigation: true);
        }
        else CaptureDisplayed(displayed);
        // A failed restoration may be temporary (offline disk/SQL). It does
        // not delete this or any unrelated destination from durable recents.
    }

    private static bool SamePage(LibraryNavigationState a, LibraryNavigationState b) =>
        a.Page == b.Page && Equal(a.LibraryKey, b.LibraryKey) &&
        (a.Page != NavigationPage.Library || Equal(LibraryGenreViewState.FromNavigation(a), LibraryGenreViewState.FromNavigation(b))) &&
        (a.Page == NavigationPage.Person ? a.PersonId == b.PersonId :
            !string.IsNullOrEmpty(a.MediaId) && !string.IsNullOrEmpty(b.MediaId)
                ? Equal(a.MediaId, b.MediaId) : Equal(a.DetailPath, b.DetailPath)) &&
        a.SeasonNumber == b.SeasonNumber && a.EpisodeNumber == b.EpisodeNumber &&
        Equal(a.PlaylistId, b.PlaylistId);

    private static bool Equal(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
