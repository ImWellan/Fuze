using FusePlayer.Services;

namespace FusePlayer;

/// <summary>A bounded, detached presentation of scheduler-owned relationships.
/// Never mutates task state and never derives parentage from display names.</summary>
internal sealed class BackgroundTaskHierarchy(Action<string, string?> trace)
{
    private const int MaximumTasks = 4000;
    private const int MaximumDepth = 16;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    internal HashSet<string> InvalidGroups { get; } = new(StringComparer.Ordinal);

    internal IReadOnlyList<BackgroundTaskView> Capture(IReadOnlyList<BackgroundTaskView>? snapshot)
    {
        InvalidGroups.Clear();
        var nodes = new Dictionary<string, BackgroundTaskView>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<BackgroundTaskView>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(BackgroundTaskView? Task, string? Container, int Depth)>();
        foreach (var task in (snapshot ?? []).Take(200).Reverse()) pending.Push((task, null, 0));
        var visited = 0;
        while (pending.TryPop(out var item))
        {
            if (++visited > MaximumTasks)
            {
                Invalid(item.Container, item.Task?.Id, "snapshot_limit");
                break;
            }
            var task = item.Task;
            if (task is null || string.IsNullOrWhiteSpace(task.Id))
            {
                Invalid(item.Container, task?.Id, "missing_task_id");
                continue;
            }
            if (item.Container is not null && task.ParentTaskId != item.Container)
                Invalid(item.Container, task.Id, "container_parent_mismatch");
            if (nodes.TryGetValue(task.Id, out var previous) && previous.ParentTaskId != task.ParentTaskId)
            {
                Invalid(previous.ParentTaskId, task.Id, "multiple_parents");
                Invalid(task.ParentTaskId, task.Id, "multiple_parents");
                conflicted.Add(task.Id);
            }
            // Records can appear in both a flat remote snapshot and a nested
            // local snapshot. Identity deduplication precedes visual creation.
            nodes[task.Id] = Normalize(task);
            if (!seen.Add(task)) continue;
            if (item.Depth >= MaximumDepth)
            {
                if (task.Children is { Count: > 0 }) Invalid(task.Id, null, "depth_limit");
                continue;
            }
            try
            {
                // GetTasksSnapshot copies under the scheduler lock; host JSON
                // also produces detached arrays. The UI retains only copies.
                var children = (task.Children ?? []).ToArray();
                for (var i = children.Length - 1; i >= 0; i--)
                    pending.Push((children[i], task.Id, item.Depth + 1));
            }
            catch (Exception error)
            {
                Invalid(task.Id, null, "children_snapshot_failed", error);
            }
        }

        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var task in nodes.Values)
        {
            var parent = task.ParentTaskId;
            if (parent == task.Id || conflicted.Contains(task.Id))
            {
                Invalid(task.Id, task.Id, parent == task.Id ? "self_parent" : "conflicting_identity");
                parent = null;
            }
            else if (parent is not null && !nodes.ContainsKey(parent))
            {
                // A parent may have expired since the previous snapshot. Keep
                // the child visible independently, without inventing a parent.
                Invalid(parent, task.Id, "parent_not_in_snapshot", disable: false);
                parent = null;
            }
            parents[task.Id] = parent;
        }

        // Iterative identity-based cycle detection, not recursive record
        // equality. Detach only corrupt edges and retain all affected parents.
        var validated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in nodes.Keys)
        {
            var path = new List<string>();
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            string? cursor = id;
            while (cursor is not null && !validated.Contains(cursor))
            {
                if (positions.TryGetValue(cursor, out var start))
                {
                    foreach (var cyclic in path.Skip(start))
                    {
                        Invalid(cyclic, parents[cyclic], "parent_cycle");
                        parents[cyclic] = null;
                    }
                    break;
                }
                positions[cursor] = path.Count;
                path.Add(cursor);
                cursor = parents[cursor];
            }
            validated.UnionWith(path);
        }
        // Apply the existing maintenance detachment only after inspecting the
        // original identities; a completed node must not conceal a raw cycle.
        foreach (var id in parents.Keys.ToArray())
            if (parents[id] is { } parent && nodes[parent].IsFinal &&
                nodes[id].Category is BackgroundTaskCategory.Active or BackgroundTaskCategory.Pending or BackgroundTaskCategory.Paused)
                parents[id] = null;
        var childrenByParent = parents.Where(pair => pair.Value is not null)
            .GroupBy(pair => pair.Value!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.Select(pair => nodes[pair.Key]).OrderBy(child => child.QueuedUtc).ToArray(),
                StringComparer.Ordinal);

        BackgroundTaskView Build(BackgroundTaskView parent, int depth)
        {
            if (!childrenByParent.TryGetValue(parent.Id, out var candidates)) return parent;
            if (depth >= MaximumDepth)
            {
                Invalid(parent.Id, null, "render_depth_limit");
                return parent;
            }
            var children = candidates.Where(child => !parent.IsFinal || child.IsFinal ||
                    child.Category == BackgroundTaskCategory.Error)
                .Select(child => Build(child, depth + 1)).ToArray();
            var active = children.FirstOrDefault(child => child.State == "Running" && child.Name == parent.Stage) ??
                children.FirstOrDefault(child => child.State == "Running" && child.Role == "Required") ??
                children.FirstOrDefault(child => child.State == "Running");
            return parent with { Children = children.Select(child => child with
            {
                IsActiveStep = parent.Category == BackgroundTaskCategory.Active && child.Id == active?.Id &&
                    !child.Children.Any(step => step.Category == BackgroundTaskCategory.Active)
            }).ToArray() };
        }
        return nodes.Values.Where(task => parents[task.Id] is null)
            .Select(task => Build(task, 0)).ToArray();
    }

    private static BackgroundTaskView Normalize(BackgroundTaskView task)
    {
        var queued = task.QueuedUtc == default || task.QueuedUtc > DateTime.UtcNow.AddDays(1)
            ? DateTime.UtcNow : task.QueuedUtc;
        DateTime? started = task.StartedUtc is { } start && start >= queued ? start : null;
        DateTime? finished = task.FinishedUtc is { } end && end >= (started ?? queued) ? end : null;
        var kind = task.Kind ?? string.Empty;
        var total = task.Total is >= 0 ? task.Total : null;
        return task with
        {
            Name = string.IsNullOrWhiteSpace(task.Name) || task.Name == kind
                ? BackgroundTaskScheduler.FriendlyName(kind) : task.Name,
            Kind = kind,
            State = string.IsNullOrWhiteSpace(task.State) ? "Unknown" : task.State,
            Priority = string.IsNullOrWhiteSpace(task.Priority) ? "Priorité inconnue" : task.Priority,
            Stage = task.Stage ?? string.Empty,
            CurrentItem = BackgroundTaskElementResolver.Display(kind, task.Element, task.CurrentItem),
            Completed = total is { } volume ? Math.Clamp(task.Completed ?? 0, 0, volume) : Math.Max(0, task.Completed ?? 0),
            Total = total,
            QueuedUtc = queued, StartedUtc = started, FinishedUtc = finished,
            Error = task.Error ?? string.Empty, WaitReason = task.WaitReason ?? string.Empty,
            Unit = string.IsNullOrWhiteSpace(task.Unit) ? "éléments" : task.Unit,
            Children = []
        };
    }

    private void Invalid(string? parent, string? child, string reason, Exception? error = null, bool disable = true)
    {
        if (disable && parent is not null) InvalidGroups.Add(parent);
        if (!_reported.Add($"{parent}|{child}|{reason}")) return;
        try
        {
            trace("TASK_GROUP_RELATION_INVALID", $"parent={parent} child={child} reason={reason} " +
                $"thread={Environment.CurrentManagedThreadId} exception={error}");
        }
        catch { /* Diagnostics must not make a malformed row fatal. */ }
    }
}
