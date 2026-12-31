using System.IO;
using System.Numerics;

namespace FusePlayer.Services;

// Destination identity, NOT a timeline visit ID and never a display title.
internal sealed record NavigationDestinationKey(NavigationPage Page, string Owner,
    string Object, int? Season = null, int? Episode = null);

internal sealed record RecentNavigationPage(NavigationDestinationKey Identity,
    Guid Id, LibraryNavigationState State, DateTime VisitedUtc, long Order);

// Kept separately from the row's committed recency: an existing destination
// must not move merely because it was just selected.
internal sealed record RecentNavigationVisit(Guid EntryId, DateTime VisitedUtc, long Order);
internal sealed record NavigationRecentSnapshot(RecentNavigationPage[] Entries, RecentNavigationVisit? PendingVisit);

internal sealed partial class NavigationService
{
    // This is an independent register. Never reconstruct it from _history:
    // removing the Forward branch must not erase recently visited pages.
    private readonly List<RecentNavigationPage> _recentPages = [];
    private readonly Dictionary<string, string> _recentMediaIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly NavigationHistoryStore _recentStore;
    private readonly IReadOnlyList<RecentNavigationPage> _recentView;
    private NavigationDestinationKey? _activeRecentIdentity;
    private RecentNavigationVisit? _pendingRecentVisit;
    private long _recentOrder;
    private bool _recentDirty;
    private bool _recentClosing;
    internal long RecentContentVersion { get; private set; }
    internal IReadOnlyList<RecentNavigationPage> Recent => _recentView;
    internal NavigationDestinationKey? ActiveRecentIdentity => _activeRecentIdentity;
    internal string? StartupRecoveryDescription => _recentStore.RecoveryDescription;

    // Read-only one-shot import for preferences that older releases kept in
    // route snapshots. A pending revisit is newer even before menu reordering.
    internal string? LastKnownLibraryFilterForMigration =>
        _recentPages.Where(page => page.State.Page == NavigationPage.Library)
            .OrderByDescending(page => _pendingRecentVisit is { } visit && visit.EntryId == page.Id
                ? Math.Max(page.Order, visit.Order) : page.Order)
            .FirstOrDefault()?.State.Filter;

    public NavigationService(bool temporary = false, BigInteger? retentionDays = null)
    {
        _recentRetentionDays = BigInteger.Max(BigInteger.Zero, retentionDays ?? BigInteger.One);
        _recentView = _recentPages.AsReadOnly();
        _recentStore = new NavigationHistoryStore(temporary);
        var snapshot = _recentStore.Load();
        var stored = snapshot.Entries;
        foreach (var page in stored) RememberRecentMediaId(page.State);
        // Merge only equal destination identities, keeping the newest state.
        var normalized = stored.Select(page => page with { Identity = RecentIdentity(page.State, page.Id) })
            .GroupBy(page => page.Identity)
            .Select(group => group.OrderByDescending(page => page.Order).ThenByDescending(page => page.VisitedUtc).First())
            .OrderByDescending(page => page.Order).ThenByDescending(page => page.VisitedUtc).ToArray();
        _recentPages.AddRange(normalized);
        if (snapshot.PendingVisit is { } pending &&
            stored.FirstOrDefault(page => page.Id == pending.EntryId) is { } original &&
            normalized.FirstOrDefault(page => page.Identity == RecentIdentity(original.State, original.Id)) is { } destination &&
            pending.Order > destination.Order)
            _pendingRecentVisit = pending with { EntryId = destination.Id };
        _recentOrder = Math.Max(normalized.Select(page => page.Order).DefaultIfEmpty().Max(), _pendingRecentVisit?.Order ?? 0);
        if (normalized.Length > 0) RecentContentVersion++;
        if (!stored.SequenceEqual(normalized) || snapshot.PendingVisit != _pendingRecentVisit) QueueRecentSave();
        PruneExpiredRecentPages();
        UiPerformanceTrace.Event("NAV_RECENT_LOADED", $"pages={_recentPages.Count} retention_days={_recentRetentionDays}");
    }

    private static string Canonical(string? value) => value?.Trim().ToUpperInvariant() ?? "";
    private static string CanonicalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        try { return Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant(); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { return Canonical(value); }
    }

    private void RememberRecentMediaId(LibraryNavigationState state)
    {
        if (!string.IsNullOrWhiteSpace(state.MediaId) && !string.IsNullOrWhiteSpace(state.DetailPath))
            _recentMediaIds[CanonicalPath(state.DetailPath)] = Canonical(state.MediaId);
    }

    private NavigationDestinationKey RecentIdentity(LibraryNavigationState state, Guid fallback)
    {
        var owner = Canonical(state.LibraryKey);
        var path = CanonicalPath(state.DetailPath);
        var media = !string.IsNullOrWhiteSpace(state.MediaId) ? Canonical(state.MediaId)
            : _recentMediaIds.GetValueOrDefault(path);
        var resource = !string.IsNullOrWhiteSpace(media) ? "media:" + media
            : path.Length > 0 ? "path:" + path : "unresolved:" + fallback;
        var genre = LibraryGenreViewState.FromNavigation(state);
        return state.Page switch
        {
            NavigationPage.Home or NavigationPage.Playlists => new(state.Page, "", ""),
            NavigationPage.Playlist when !string.IsNullOrWhiteSpace(state.PlaylistId) => new(state.Page, "", "playlist:" + Canonical(state.PlaylistId)),
            NavigationPage.Person when state.PersonId > 0 => new(state.Page, "", "person:" + state.PersonId),
            NavigationPage.Person or NavigationPage.Playlist => new(state.Page, owner, "unresolved:" + fallback),
            NavigationPage.Library => new(state.Page, owner, owner.Length > 0
                ? genre is null ? "library" : "library:genre:" + Canonical(genre)
                : "unresolved:" + fallback),
            // Series/season pages represent a library's local union, not one
            // particular episode file chosen to open that presentation.
            NavigationPage.Season when state.SeriesId > 0 => new(state.Page, owner, "series:" + state.SeriesId, state.SeasonNumber),
            NavigationPage.Media when state.SeriesId > 0 => new(state.Page, owner, "series:" + state.SeriesId),
            NavigationPage.Media or NavigationPage.Episode => new(state.Page, "", resource),
            _ => new(state.Page, owner, resource, state.SeasonNumber)
        };
    }

    private void RememberRecentPage(NavigationHistoryEntry entry, bool navigation)
    {
        if (_recentClosing) return;
        RememberRecentMediaId(entry.State);
        var key = RecentIdentity(entry.State, entry.Id);
        // Also recognize a path-only key after its stable Media ID became
        // known. Never merge by title or by page type alone.
        var matches = _recentPages.Where(page => page.Identity == key ||
            RecentIdentity(page.State, page.Id) == key || IsRecentIdentityEnrichment(page.State, entry.State)).ToArray();
        var previous = matches.FirstOrDefault(page => page.Id == _pendingRecentVisit?.EntryId)
            ?? matches.OrderByDescending(page => page.Order).FirstOrDefault();
        // Capturing scroll/filter state is not a new visit. In particular it
        // must not resurrect the current destination after retention removed it.
        if (!navigation && previous is null) return;
        var sameActiveDestination = _activeRecentIdentity == key || matches.Any(page => page.Identity == _activeRecentIdentity);
        var visiting = navigation && !sameActiveDestination;
        // Departure is the ONLY finalization boundary. Opening/closing the
        // popup, selection and repeated captures of this page are not one.
        var finalized = visiting && FinalizeRecentVisit(previous?.Id);
        var next = new RecentNavigationPage(key, previous?.Id ?? Guid.NewGuid(), entry.State,
            previous?.VisitedUtc ?? DateTime.UtcNow, previous?.Order ?? ++_recentOrder);
        var contentChanged = previous is null || matches.Length > 1 || previous.Identity != key ||
            previous.State.Title != next.State.Title || finalized;
        if (previous is not null)
        {
            var index = _recentPages.IndexOf(previous);
            _recentPages[index] = next; // Stable destination entry, updated in place.
            foreach (var duplicate in matches.Where(page => !ReferenceEquals(page, previous)))
                _recentPages.Remove(duplicate);
        }
        else _recentPages.Add(next);
        if (visiting && previous is not null)
        {
            _pendingRecentVisit = new(next.Id, DateTime.UtcNow, ++_recentOrder);
            UiPerformanceTrace.Event("NAV_RECENT_VISIT_DEFERRED", $"entry={next.Id} sequence={_pendingRecentVisit.Order}");
        }
        if (finalized || previous is null)
            _recentPages.Sort((a, b) => b.Order.CompareTo(a.Order));
        _activeRecentIdentity = key;
        _recentDirty = true; // State/pending visit are also checkpointed at close.
        if (contentChanged) RecentContentVersion++;
        if (contentChanged || visiting)
        {
            // Persist the pending visit WITHOUT changing the row's committed
            // timestamp/order or the UI content version for a mere selection.
            QueueRecentSave();
            if (previous is null)
                UiPerformanceTrace.Event("NAV_RECENT_VISITED", $"entry={next.Id} sequence={next.Order} pages={_recentPages.Count}");
        }
        // Bound aliases by durable destinations, not by the Forward stack.
        var paths = _recentPages.Select(page => CanonicalPath(page.State.DetailPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _recentMediaIds.Keys.Where(path => !paths.Contains(path)).ToArray()) _recentMediaIds.Remove(path);
        // Record a real revisit before evaluating retention: its pending UTC
        // timestamp already counts, without committing/reordering its menu row.
        if (PruneExpiredRecentPages() == 0 && (contentChanged || visiting))
            RecentPagesChanged?.Invoke([]);
    }

    internal NavigationHistoryEntry? BeginRestoreRecent(NavigationDestinationKey identity)
    {
        PruneExpiredRecentPages();
        if (_recentClosing || IsRestoring || identity == _activeRecentIdentity) return null;
        var page = _recentPages.FirstOrDefault(page => page.Identity == identity);
        if (page is null) return null;
        // Reuse a timeline step when possible; destinations outside the stack
        // are appended only AFTER successful navigation.
        var existing = _history.LastOrDefault(entry => RecentIdentity(entry.State, entry.Id) == identity);
        var target = new NavigationHistoryEntry(existing?.Id ?? Guid.NewGuid(), page.State, page.VisitedUtc);
        _restoringRecentEntry = target;
        _restoringId = target.Id;
        UiPerformanceTrace.Event("NAV_HISTORY_JUMP", $"entry={target.Id} page={target.State.Page} durable=true");
        return target;
    }

    private void QueueRecentSave()
    {
        _recentStore.QueueSave(new(_recentPages.ToArray(), _pendingRecentVisit));
        _recentDirty = false;
    }

    internal async Task FlushRecentAsync()
    {
        // Await the single writer: an older save cannot win after this snapshot.
        _recentClosing = true;
        if (_recentDirty) QueueRecentSave();
        await _recentStore.FlushAsync();
    }

    private bool FinalizeRecentVisit(Guid? nextEntryId)
    {
        if (_pendingRecentVisit is not { } visit || visit.EntryId == nextEntryId) return false;
        _pendingRecentVisit = null;
        var index = _recentPages.FindIndex(page => page.Id == visit.EntryId);
        if (index < 0) return false;
        var page = _recentPages[index];
        if (visit.Order <= page.Order) return false; // Idempotent after recovery.
        _recentPages[index] = page with { VisitedUtc = visit.VisitedUtc, Order = visit.Order };
        UiPerformanceTrace.Event("NAV_RECENT_VISIT_FINALIZED", $"entry={page.Id} sequence={visit.Order}");
        return true;
    }

    private static bool IsRecentIdentityEnrichment(LibraryNavigationState old, LibraryNavigationState current)
    {
        // A freshly associated series can acquire its Series ID after the
        // first local-only display. Promote exactly that file's entry, never
        // every page of the same type or a different Media ID at the same path.
        if (old.Page != current.Page || current.Page is not (NavigationPage.Media or NavigationPage.Season) ||
            old.SeriesId > 0 || current.SeriesId <= 0 || old.SeasonNumber != current.SeasonNumber ||
            !Equal(old.LibraryKey, current.LibraryKey)) return false;
        return !string.IsNullOrWhiteSpace(old.MediaId) && !string.IsNullOrWhiteSpace(current.MediaId)
            ? Equal(old.MediaId, current.MediaId)
            : !string.IsNullOrWhiteSpace(old.DetailPath) && CanonicalPath(old.DetailPath) == CanonicalPath(current.DetailPath);
    }
}
