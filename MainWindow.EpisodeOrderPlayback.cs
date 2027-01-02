using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private sealed class EpisodeOrderPlan
    {
        internal readonly Dictionary<string, EpisodeLink> Inserted = new(LinkPaths);
        internal readonly Dictionary<string, EpisodeLink> Originals = new(LinkPaths);
        internal readonly HashSet<string> ExtraSeason = new(LinkPaths);
        internal bool Active => Inserted.Count != 0 || Originals.Count != 0;
    }
    private EpisodeOrderPlan? _episodeOrder;

    // Expand only native rows, never the results of another insertion. Even
    // reciprocal links across two shows cannot recursively rebuild a queue.
    private LocalSeriesEntry[] ApplyEpisodeOrder(LocalSeriesEntry[] native, MediaLibraryData? library,
        EpisodeOrderPlan plan, bool sameLibraryOnly = false)
    {
        if (library is null || native.Length == 0 || EpisodeLinkStore.Snapshot.Length == 0) return native;
        var own = native.Select(e => e.Path).ToHashSet(LinkPaths);
        var links = EpisodeLinkStore.Snapshot.Where(l => l.Enabled).ToArray();
        var incoming = links.Where(l => own.Contains(l.After.Path) && OrderLibrary(l.After) == library)
            .ToLookup(l => l.After.Path, LinkPaths);
        var additions = new Dictionary<string, List<LocalSeriesEntry>>(LinkPaths);
        foreach (var item in native)
        {
            foreach (var link in incoming[item.Path])
            foreach (var source in link.Sources)
            {
                if (sameLibraryOnly && OrderLibrary(source) != library ||
                    ResolveOrderEntry(source) is not { } inserted || !plan.Inserted.TryAdd(source.Path, link)) continue;
                if (!additions.TryGetValue(item.Path, out var group)) additions[item.Path] = group = [];
                group.Add(inserted);
            }
        }
        foreach (var link in links.Where(l => l.Policy != OriginalPlayback.Normal))
        {
            if (sameLibraryOnly && OrderLibrary(link.After) != library) continue;
            foreach (var source in link.Sources)
                if (own.Contains(source.Path) && OrderLibrary(source) == library &&
                    !plan.Inserted.ContainsKey(source.Path) && ResolveOrderEntry(link.After) is not null)
                    plan.Originals[source.Path] = link;
        }
        // A regular episode also placed in another season of its own series
        // keeps both cards but only the linked position in this linear queue.
        if (additions.Count == 0) return native;
        var result = new List<LocalSeriesEntry>();
        foreach (var item in native)
        {
            if (!plan.Inserted.ContainsKey(item.Path)) result.Add(item);
            if (additions.TryGetValue(item.Path, out var extra)) result.AddRange(extra);
        }
        return result.DistinctBy(item => item.Path, LinkPaths).ToArray();
    }

    private bool ShouldPassOriginal(EpisodeLink link, string path, bool ask)
    {
        if (!System.IO.File.Exists(link.After.Path) || !EpisodeLinkStore.Snapshot.Contains(link)) return false;
        if (link.Policy == OriginalPlayback.SkipWatched) return IsLibraryMediaWatched(path);
        if (link.Policy == OriginalPlayback.Skip) return true;
        if (!ask || link.Policy != OriginalPlayback.Ask) return false;
        var dialog = new ConfirmCloseDialog(OrderText("Title"), OrderText("Question"),
            OrderText("Prompt", link.Sources[0].Series, string.Join(", ", link.Sources.Select(s => s.Number)),
                link.After.Series, link.After.Number),
            OrderText("Play"), expandForLongDescription: true);
        dialog.DialogCancelButton.Content = OrderText("Pass");
        return ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, DialogOwnerWindow)) != true;
    }

    private LocalSeriesEntry? OrderedStart(LocalSeriesEntry[] episodes, EpisodeOrderPlan plan, bool ask)
    {
        var skipped = new HashSet<Guid>();
        var replay = new List<LocalSeriesEntry>();
        IEnumerable<LocalSeriesEntry> Candidates()
        {
            foreach (var episode in episodes)
                if (IsLibraryMediaWatched(episode.Path)) replay.Add(episode);
                else yield return episode;
            foreach (var episode in replay) yield return episode;
        }
        foreach (var item in Candidates())
        {
            if (plan.Originals.TryGetValue(item.Path, out var link))
            {
                if (skipped.Contains(link.Id)) continue;
                if (ShouldPassOriginal(link, item.Path, ask))
                {
                    if (link.Policy == OriginalPlayback.Ask) skipped.Add(link.Id);
                    continue;
                }
            }
            return item;
        }
        return null;
    }

    private int ApplyOriginalAdvancePolicy(int next)
    {
        if (_episodeOrder is not { Originals.Count: > 0 } plan || next < 0) return next;
        var start = _currentIndex;
        var skipped = new HashSet<Guid>();
        var previous = start >= 0 && start < Playlist.Count ? Playlist[start].Location : null;
        for (int i = 0; i < Playlist.Count && next >= 0 && next < Playlist.Count; i++)
        {
            var path = Playlist[next].Location;
            if (CanAutomaticallyAdvanceTo(path))
            {
                if (!plan.Originals.TryGetValue(path, out var link)) return next;
                if (!skipped.Contains(link.Id))
                {
                    if (link.Policy == OriginalPlayback.Ask && previous is not null &&
                        plan.Originals.GetValueOrDefault(previous) == link) return next;
                    var pass = ShouldPassOriginal(link, path, ask: true);
                    if (_isClosing || start != _currentIndex || next >= Playlist.Count ||
                        !LinkPaths.Equals(path, Playlist[next].Location)) return -1;
                    if (!pass) return next;
                    if (link.Policy == OriginalPlayback.Ask) skipped.Add(link.Id);
                }
            }
            if (++next == Playlist.Count && _repeatPlaylist) next = 0;
            if (next == start) break;
        }
        return -1;
    }
}
