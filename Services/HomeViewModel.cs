namespace FusePlayer.Services;

internal enum HomeRefreshDecision
{
    Apply,
    PreserveDuringPreload,
    PreserveProvisionalState,
    Unchanged
}

/// <summary>
/// Owns the last usable Home snapshot and decides whether a newly prepared
/// snapshot may replace it. WPF card construction remains in MainWindow.
/// </summary>
internal sealed class HomeViewModel
{
    public LibraryHomeSnapshotSection[]? LastRenderedSections { get; set; }
    public bool AwaitingAuthoritativePreload { get; set; }
    public bool FirstRenderReported { get; set; }
    public int ValidStateCount { get; set; }

    private readonly HashSet<string> _pendingWatchPaths =
        new(StringComparer.OrdinalIgnoreCase);
    public bool HasPendingWatchChanges => _pendingWatchPaths.Count > 0;
    public string[] PendingWatchPaths => _pendingWatchPaths.ToArray();

    public void InvalidateWatchState(string path) => _pendingWatchPaths.Add(path);
    public void AcceptWatchState(IEnumerable<string> paths) =>
        _pendingWatchPaths.ExceptWith(paths);

    // Home needs useful checkpoints, not the player's high-frequency clock.
    // Threshold transitions and explicit Vu/Non vu edits always take priority.
    public static bool IsRelevantProgressChange(WatchStateChange change,
        bool previouslyStarted, bool started, bool previouslyNext, bool next) =>
        change.ExplicitEdit || change.PreviouslyWatched != change.IsWatched ||
        previouslyStarted != started || previouslyNext != next ||
        change.PreviousDuration != change.Duration ||
        (change.PreviousPosition == 0) != (change.Position == 0) ||
        change.PreviousPosition / 30_000 != change.Position / 30_000 ||
        ProgressBucket(change.PreviousPosition, change.PreviousDuration) !=
        ProgressBucket(change.Position, change.Duration);

    private static int ProgressBucket(long position, long duration) =>
        duration > 0 ? (int)Math.Clamp(position / (double)duration * 20, 0, 20) : 0;

    public HomeRefreshDecision EvaluateCandidate(bool hadValidState,
        bool preloadInProgress, bool authoritative, bool equivalent,
        int previousSections, int previousCards, int previousImages,
        int candidateSections, int candidateCards, int candidateImages)
    {
        AwaitingAuthoritativePreload = !authoritative;
        var progressiveImprovement = hadValidState &&
            candidateSections >= previousSections &&
            candidateCards >= previousCards &&
            candidateImages >= previousImages &&
            (candidateSections > previousSections ||
             candidateCards > previousCards ||
             candidateImages > previousImages);
        if (hadValidState && preloadInProgress && !progressiveImprovement)
            return HomeRefreshDecision.PreserveDuringPreload;
        if (hadValidState && !authoritative && !progressiveImprovement)
            return HomeRefreshDecision.PreserveProvisionalState;
        return hadValidState && equivalent
            ? HomeRefreshDecision.Unchanged
            : HomeRefreshDecision.Apply;
    }
}
