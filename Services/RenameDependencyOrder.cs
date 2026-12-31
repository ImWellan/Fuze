using System.IO;

namespace FusePlayer.Services;

/// <summary>Stable ordering for direct, non-overwriting rename chains. The
/// numbering/preview order is not changed; only the execution order is planned.</summary>
internal static class RenameDependencyOrder
{
    internal static T[] Order<T>(IReadOnlyList<T> items, Func<T, string> source, Func<T, string> destination)
    {
        var sources = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < items.Count; index++)
        {
            if (!sources.TryAdd(Path.GetFullPath(source(items[index])), index) ||
                !targets.Add(Path.GetFullPath(destination(items[index]))))
                throw new IOException("Sources ou destinations en double dans le lot.");
        }
        var dependents = new List<int>[items.Count];
        var pending = new int[items.Count];
        var ready = new SortedSet<int>();
        for (var index = 0; index < items.Count; index++)
        {
            var target = Path.GetFullPath(destination(items[index]));
            if (sources.TryGetValue(target, out var prerequisite) && prerequisite != index)
            {
                pending[index]++;
                (dependents[prerequisite] ??= []).Add(index);
            }
            else ready.Add(index);
        }
        var ordered = new List<T>(items.Count);
        while (ready.Count > 0)
        {
            var next = ready.Min; ready.Remove(next);
            ordered.Add(items[next]);
            if (dependents[next] is not { } children) continue;
            foreach (var child in children) if (--pending[child] == 0) ready.Add(child);
        }
        if (ordered.Count != items.Count)
            throw new IOException("Échange circulaire de noms : séparez ce cycle en plusieurs renommages.");
        return ordered.ToArray();
    }
}
