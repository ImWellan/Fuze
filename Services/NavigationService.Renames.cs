namespace FusePlayer.Services;

internal sealed partial class NavigationService
{
    // Called on the UI thread only after the rename transaction commits.
    // A rename changes destinations' paths, never visit dates/order or IDs.
    internal void RemapPaths(Func<string, string> map)
    {
        LibraryNavigationState Remap(LibraryNavigationState state) => state with
        {
            DetailPath = state.DetailPath is { } detail ? map(detail) : null,
            FocusedMediaPath = state.FocusedMediaPath is { } focus ? map(focus) : null,
            Selection = state.Selection.Select(item => item with { Path = map(item.Path) }).ToArray()
        };
        for (var index = 0; index < _history.Count; index++)
            _history[index] = _history[index] with { State = Remap(_history[index].State) };
        if (_restoringRecentEntry is { } restoring)
            _restoringRecentEntry = restoring with { State = Remap(restoring.State) };
        var aliases = _recentMediaIds.ToArray();
        _recentMediaIds.Clear();
        foreach (var alias in aliases) _recentMediaIds[CanonicalPath(map(alias.Key))] = alias.Value;
        var changed = false;
        for (var index = 0; index < _recentPages.Count; index++)
        {
            var page = _recentPages[index];
            var state = Remap(page.State);
            var identity = RecentIdentity(state, page.Id);
            if (_activeRecentIdentity == page.Identity) _activeRecentIdentity = identity;
            _recentPages[index] = page with { State = state, Identity = identity };
            changed |= state.DetailPath != page.State.DetailPath || state.FocusedMediaPath != page.State.FocusedMediaPath ||
                !state.Selection.SequenceEqual(page.State.Selection);
        }
        if (!changed) return;
        RecentContentVersion++; QueueRecentSave(); RecentPagesChanged?.Invoke([]);
    }
}
