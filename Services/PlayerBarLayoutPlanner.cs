namespace FusePlayer.Services;

public enum PlayerCommandZone { Left, Center, Right }
public readonly record struct PlayerCommandMeasure(string Id, PlayerCommandZone Zone,
    double Width, double Height, bool Flexible = false, double MinimumWidth = 0,
    bool AnchorToCenter = false, bool FillAvailableWidth = false);
public readonly record struct PlayerCommandPlacement(string Id, PlayerCommandZone Zone,
    double X, double Y, double Width, double Height);
public sealed record PlayerBarLayoutPlan(double Width, double Height, string Density,
    double Gap, double CenterX, double CenterWidth, IReadOnlyList<PlayerCommandPlacement> Commands)
{
    public bool HasValidBounds => Commands.All(command =>
        double.IsFinite(command.X + command.Y + command.Width + command.Height) &&
        command.X >= -1e-7 && command.Y >= -1e-7 && command.Width >= 0 && command.Height >= 0 &&
        command.X + command.Width <= Width + 1e-7 && command.Y + command.Height <= Height + 1e-7);
    public bool HasOverlaps => Commands
        .SelectMany((first, index) => Commands.Skip(index + 1).Select(second => (first, second)))
        .Any(pair => pair.first.Width > 0 && pair.second.Width > 0 && pair.first.Height > 0 && pair.second.Height > 0 &&
            pair.first.X < pair.second.X + pair.second.Width - 1e-7 &&
            pair.second.X < pair.first.X + pair.first.Width - 1e-7 &&
            pair.first.Y < pair.second.Y + pair.second.Height - 1e-7 &&
            pair.second.Y < pair.first.Y + pair.first.Height - 1e-7);
}

/// <summary>Pure, history-free layout shared by WPF and automated constraint checks.</summary>
public static class PlayerBarLayoutPlanner
{
    public static PlayerBarLayoutPlan Create(double width, IReadOnlyList<PlayerCommandMeasure> commands,
        double requestedGap = PlayerControlMetrics.Gap)
    {
        width = double.IsFinite(width) ? Math.Max(0, width) : 0;
        if (width <= 0 || commands.Count == 0)
            return new(width, 0, "Empty", 0, width / 2, 0, []);
        var gap = Math.Clamp(double.IsFinite(requestedGap) ? requestedGap : PlayerControlMetrics.Gap, 0, 24);
        var compactGap = Math.Min(gap, PlayerControlMetrics.CompactGap);
        var items = commands.Select(command => command with
        {
            Width = Math.Clamp(double.IsFinite(command.Width) ? command.Width : 0, 0, width),
            MinimumWidth = Math.Clamp(double.IsFinite(command.MinimumWidth) ? command.MinimumWidth : 0,
                0, Math.Min(width, double.IsFinite(command.Width) ? Math.Max(0, command.Width) : 0)),
            Height = Math.Max(0, double.IsFinite(command.Height) ? command.Height : 0)
        }).ToArray();
        var left = items.Where(command => command.Zone == PlayerCommandZone.Left).ToArray();
        var center = items.Where(command => command.Zone == PlayerCommandZone.Center).ToArray();
        var right = items.Where(command => command.Zone == PlayerCommandZone.Right).ToArray();
        var leftDock = left.Where(command => command.AnchorToCenter).ToArray();
        var rightDock = right.Where(command => command.AnchorToCenter).ToArray();
        var placements = new List<PlayerCommandPlacement>();
        var centerWidths = Fit(center, width, gap);
        var centerWidth = Extent(centerWidths, gap);
        bool Fits(double candidateGap)
        {
            var naturalCenter = Extent(Fit(center, width, candidateGap), candidateGap);
            var side = (width - naturalCenter) / 2 - candidateGap;
            return naturalCenter <= width && Minimum(left, candidateGap) <= side && Minimum(right, candidateGap) <= side;
        }
        var single = Fits(gap);
        if (!single && Fits(compactGap)) { single = true; gap = compactGap; }
        // Exhaust the logical spacing budget before adding another row.
        // Hitboxes/percentages keep their minimum sizes, even at zero gap.
        if (!single && Fits(PlayerControlMetrics.MinimumGap)) { single = true; gap = PlayerControlMetrics.MinimumGap; }
        if (single)
        {
            centerWidths = Fit(center, width, gap);
            centerWidth = Extent(centerWidths, gap);
            var side = Math.Max(0, (width - centerWidth) / 2 - gap);
            var leftWidths = Fit(left, side, gap, fillAvailable: true);
            var rightWidths = Fit(right, side, gap, fillAvailable: true);
            var height = RowHeight(items);
            PlaceSide(left, leftWidths, (width - centerWidth) / 2 - gap, false, height);
            Place(center, centerWidths, (width - centerWidth) / 2, 0, height, gap);
            PlaceSide(right, rightWidths, (width + centerWidth) / 2 + gap, true, height);
            return new(width, height, gap == requestedGap ? "Normal" : "Compact", gap,
                width / 2, centerWidth, placements);
        }

        // If outer zones need another row, keep the clocks/exit next to the
        // transport whenever they fit. Unequal dock widths never move its center.
        gap = compactGap;
        var y = 0d;
        var maxCenterWidth = 0d;
        centerWidths = Fit(center, width, gap);
        centerWidth = Extent(centerWidths, gap);
        var dockBudget = Math.Max(0, (width - centerWidth) / 2 - gap);
        if (centerWidth <= width && Minimum(leftDock, gap) <= dockBudget &&
            Minimum(rightDock, gap) <= dockBudget && center.Length + leftDock.Length + rightDock.Length > 0)
        {
            var leftWidths = Fit(leftDock, dockBudget, gap);
            var rightWidths = Fit(rightDock, dockBudget, gap);
            var height = RowHeight(leftDock.Concat(center).Concat(rightDock).ToArray());
            Place(leftDock, leftWidths, (width - centerWidth) / 2 - gap - Extent(leftWidths, gap), y, height, gap);
            Place(center, centerWidths, (width - centerWidth) / 2, y, height, gap);
            Place(rightDock, rightWidths, (width + centerWidth) / 2 + gap, y, height, gap);
            maxCenterWidth = centerWidth;
            y += height + PlayerControlMetrics.RowGap;
        }
        else
        {
            foreach (var row in Wrap(center, width, gap))
            {
                var widths = Fit(row, width, gap);
                var extent = Extent(widths, gap);
                maxCenterWidth = Math.Max(maxCenterWidth, extent);
                var height = RowHeight(row);
                Place(row, widths, (width - extent) / 2, y, height, gap);
                y += height + PlayerControlMetrics.RowGap;
            }
            // Extremely narrow viewports cannot hold the whole cluster. Keep
            // the adjacent controls together on centered rows, never at edges.
            foreach (var row in Wrap(leftDock.Concat(rightDock).ToArray(), width, gap))
            {
                var widths = Fit(row, width, gap);
                var height = RowHeight(row);
                Place(row, widths, (width - Extent(widths, gap)) / 2, y, height, gap);
                y += height + PlayerControlMetrics.RowGap;
            }
        }
        left = left.Where(command => !command.AnchorToCenter).ToArray();
        right = right.Where(command => !command.AnchorToCenter).ToArray();
        var sideItems = left.Concat(right).ToArray();
        if (sideItems.Length > 0 && Minimum(sideItems, gap) <= width)
        {
            var widths = Fit(sideItems, width, gap, fillAvailable: true);
            var leftWidths = widths.Take(left.Length).ToArray();
            var rightWidths = widths.Skip(left.Length).ToArray();
            var height = RowHeight(sideItems);
            Place(left, leftWidths, 0, y, height, gap);
            Place(right, rightWidths, width - Extent(rightWidths, gap), y, height, gap);
            y += height + PlayerControlMetrics.RowGap;
        }
        else
            foreach (var zone in new[] { left, right })
                foreach (var row in Wrap(zone, width, gap))
                {
                    var widths = Fit(row, width, gap, fillAvailable: true);
                    var height = RowHeight(row);
                    var x = row[0].Zone == PlayerCommandZone.Right ? width - Extent(widths, gap) : 0;
                    Place(row, widths, x, y, height, gap);
                    y += height + PlayerControlMetrics.RowGap;
                }
        return new(width, Math.Max(0, y - PlayerControlMetrics.RowGap), "Stacked", gap,
            width / 2, maxCenterWidth, placements);

        void PlaceSide(PlayerCommandMeasure[] group, double[] widths, double innerEdge, bool rightSide, double height)
        {
            var measured = group.Zip(widths, (command, size) => (Command: command, Width: size)).ToArray();
            var outer = measured.Where(item => !item.Command.AnchorToCenter).ToArray();
            var dock = measured.Where(item => item.Command.AnchorToCenter).ToArray();
            var outerWidths = outer.Select(item => item.Width).ToArray();
            var dockWidths = dock.Select(item => item.Width).ToArray();
            Place(outer.Select(item => item.Command).ToArray(), outerWidths,
                rightSide ? width - Extent(outerWidths, gap) : 0, 0, height, gap);
            Place(dock.Select(item => item.Command).ToArray(), dockWidths,
                rightSide ? innerEdge : innerEdge - Extent(dockWidths, gap), 0, height, gap);
        }

        void Place(PlayerCommandMeasure[] group, double[] widths, double x, double top, double height, double spacing)
        {
            for (var index = 0; index < group.Length; index++)
            {
                var command = group[index];
                placements.Add(new(command.Id, command.Zone, Math.Max(0, x),
                    top + (height - command.Height) / 2, widths[index], command.Height));
                x += widths[index] + spacing;
            }
        }
    }

    private static double RowHeight(PlayerCommandMeasure[] row) => row.Length == 0 ? 0 :
        Math.Max(PlayerControlMetrics.HitHeight, row.Max(command => command.Height));
    private static double Extent(double[] widths, double gap) => widths.Sum() + Math.Max(0, widths.Length - 1) * gap;
    private static double Minimum(PlayerCommandMeasure[] items, double gap) =>
        items.Sum(command => command.Flexible ? command.MinimumWidth : command.Width) + Math.Max(0, items.Length - 1) * gap;

    private static double[] Fit(PlayerCommandMeasure[] items, double budget, double gap, bool fillAvailable = false)
    {
        var result = items.Select(command => command.Width).ToArray();
        // Only an explicitly filling side item (the title) receives spare
        // width. Fixed clocks and the volume's preferred extent stay intact.
        if (fillAvailable)
        {
            var fills = Enumerable.Range(0, items.Length)
                .Where(index => items[index].Flexible && items[index].FillAvailableWidth).ToArray();
            var remaining = Math.Max(0, budget - Extent(result, gap));
            if (fills.Length > 0 && remaining > 0)
                foreach (var index in fills) result[index] += remaining / fills.Length;
        }
        var flexible = items.Select((command, index) => command.Flexible ? result[index] - command.MinimumWidth : 0).Sum();
        var excess = Math.Max(0, Extent(result, gap) - budget);
        if (flexible > 0)
            for (var index = 0; index < items.Length; index++)
                if (items[index].Flexible) result[index] = items[index].MinimumWidth +
                    (result[index] - items[index].MinimumWidth) * Math.Max(0, 1 - excess / flexible);
        return result;
    }

    private static IEnumerable<PlayerCommandMeasure[]> Wrap(PlayerCommandMeasure[] items, double width, double gap)
    {
        var row = new List<PlayerCommandMeasure>();
        foreach (var command in items)
        {
            if (row.Count > 0 && Minimum(row.Append(command).ToArray(), gap) > width)
            {
                yield return row.ToArray();
                row.Clear();
            }
            row.Add(command);
        }
        if (row.Count > 0) yield return row.ToArray();
    }
}
