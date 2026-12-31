using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Globalization;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private static readonly IReadOnlyList<string> PrimaryTransportOrder = PlayerBarCommandLayout.PrimaryTransport;

    private void ConfigureAdaptivePlayerBar(BottomBarLayoutPresetData preset)
    {
        var panel = BottomBarFreeLayoutCanvas;
        panel.UseAdaptiveLayout = true;
        panel.ReserveCollapsedSlots = !_autoCompactMissingBottomBarItems;
        panel.CommandGap = Math.Clamp(preset.Spacing, 0, 24);
        panel.LayoutCommitted -= AdaptivePlayerBar_OnLayoutCommitted;
        panel.LayoutCommitted += AdaptivePlayerBar_OnLayoutCommitted;
        BottomBarLegacyLayoutGrid.Visibility = Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
        NowPlayingTitleHost.Width = double.NaN;
        // Runtime title space comes from the viewport, not the editor's saved
        // width. The planner reserves the clocks/commands before allocating it.
        NowPlayingTitleHost.MaxWidth = double.PositiveInfinity;
        // Only descriptive text may be trimmed; never clip command hitboxes.
        NowPlayingTitleHost.ClipToBounds = true;
        _effectiveBottomBarTitleWidth = double.NaN;

        var ids = ExpandBottomBarLayoutIds(
                preset.LeftItems.Concat(preset.CenterItems).Concat(preset.RightItems), splitTimeline: true)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var ordered = preset.HorizontalPositions.Count > 0
            ? ids.OrderBy(id => preset.HorizontalPositions.GetValueOrDefault(id,
                id is "elapsed_time" or "duration_time"
                    ? preset.HorizontalPositions.GetValueOrDefault("timeline", .5) : .5)).ToArray()
            : ids;
        var groups = new Dictionary<string, PlayerCommandZone>(StringComparer.OrdinalIgnoreCase);
        if (preset.IsBuiltIn || IsPrimaryClassicBottomBarPreset(preset))
        {
            var leftOrder = PlayerBarCommandLayout.Leading;
            foreach (var id in ids)
                groups[id] = PlayerBarCommandLayout.ZoneForBuiltIn(id);
            ordered = leftOrder.Where(id => ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                .Concat(PrimaryTransportOrder.Where(id => ids.Contains(id, StringComparer.OrdinalIgnoreCase)))
                .Concat(ordered.Where(id => groups[id] == PlayerCommandZone.Right)).ToArray();
        }
        else
        {
            // A custom preset keeps its saved relative order, not stale screen
            // coordinates. Everything between its first/last primary command
            // belongs to the same center zone; persisted positions stay intact.
            var core = ordered.Select((id, index) => (id, index)).Where(item =>
                PrimaryTransportOrder.Contains(item.id, StringComparer.OrdinalIgnoreCase) ||
                string.Equals(item.id, preset.CenterLockedItemId, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var (id, index) in ordered.Select((id, index) => (id, index)))
                groups[id] = core.Length == 0
                    ? preset.CenterItems.Contains(id, StringComparer.OrdinalIgnoreCase) ? PlayerCommandZone.Center :
                        preset.RightItems.Contains(id, StringComparer.OrdinalIgnoreCase) ? PlayerCommandZone.Right : PlayerCommandZone.Left
                    : index < core[0].index ? PlayerCommandZone.Left : index > core[^1].index
                        ? PlayerCommandZone.Right : PlayerCommandZone.Center;
        }
        foreach (var id in ordered)
        {
            if (!_bottomBarLayoutElements.TryGetValue(id, out var element)) continue;
            RemoveBottomBarElementFromParent(element);
            element.Margin = new Thickness(0);
            AdaptivePlayerCommandPanel.SetCommandId(element, id);
            AdaptivePlayerCommandPanel.SetZone(element, groups[id]);
            AdaptivePlayerCommandPanel.SetAnchorToCenter(element, PlayerBarCommandLayout.IsTransportAdjacent(id));
            var flexibleVolume = string.Equals(id, "volume", StringComparison.OrdinalIgnoreCase) && _volumeControlStyle == 3;
            AdaptivePlayerCommandPanel.SetFlexible(element,
                string.Equals(id, "title", StringComparison.OrdinalIgnoreCase) || flexibleVolume);
            AdaptivePlayerCommandPanel.SetMeasureToContent(element,
                string.Equals(id, "title", StringComparison.OrdinalIgnoreCase));
            AdaptivePlayerCommandPanel.SetFillAvailableWidth(element,
                string.Equals(id, "title", StringComparison.OrdinalIgnoreCase));
            AdaptivePlayerCommandPanel.SetMinimumCommandWidth(element, flexibleVolume ? VolumeControlHost.MinWidth :
                element == ElapsedText || element == DurationText ? element.Width : 0);
            panel.Children.Add(element);
        }
    }

    private void AdaptivePlayerBar_OnLayoutCommitted(object? sender, EventArgs e) =>
        QueuePlayerLayoutDiagnostics("adaptive-commands");

    private string? _playerTimeWidthKey;
    private long _playerTimeCapacityMilliseconds;

    private void UpdatePlayerTimeFieldWidths(long elapsed, long duration)
    {
        // Reserve the complete active format, not the changing current text.
        // Two hour digits are always included, so 59:59 -> 1:00:00 is stable.
        _playerTimeCapacityMilliseconds = Math.Max(Math.Max(0, elapsed), Math.Max(0, duration));
        var hours = _playerTimeCapacityMilliseconds / 3600000;
        var digits = Math.Max(_bottomBarLayoutPreviewActive ? 3 : 2,
            hours.ToString(CultureInfo.InvariantCulture).Length);
        var detailed = _showTimelineMilliseconds || _bottomBarLayoutPreviewActive;
        var key = $"{digits}|{detailed}|{PlayerTextFieldMetrics.FontKey(ElapsedText)}|{PlayerTextFieldMetrics.FontKey(DurationText)}";
        if (key == _playerTimeWidthKey) return;
        var widths = PlayerTimeFieldMetrics.Measure(ElapsedText, DurationText, digits, detailed);
        ElapsedText.Width = widths.Elapsed;
        DurationText.Width = widths.Duration;
        // AffectsParentMeasure makes the assigned capacity part of the zone's
        // next plan, not just a TextBlock that grows inside a previously arranged slot.
        AdaptivePlayerCommandPanel.SetMinimumCommandWidth(ElapsedText, widths.Elapsed);
        AdaptivePlayerCommandPanel.SetMinimumCommandWidth(DurationText, widths.Duration);
        BottomBarFreeLayoutCanvas.InvalidateMeasure();
        _playerTimeWidthKey = key;
    }

    private void ApplyPlayerVolumeLayoutWidth(int style)
    {
        // Reserve the widest supported percentage, not the current 0/75/100
        // value. The track/label gap is a separate, shared layout column.
        var labelWidth = PlayerTextFieldMetrics.NumericCapacity(VolumeInlineBarText,
            "888%", PlayerControlMetrics.VolumePercentWidth);
        VolumeInlineBarText.Width = labelWidth;
        var preferred = PlayerControlMetrics.VolumeTrackPreferredWidth + PlayerControlMetrics.VolumeLabelGap + labelWidth;
        var minimum = PlayerControlMetrics.VolumeTrackMinWidth + PlayerControlMetrics.VolumeLabelGap + labelWidth;
        var flexible = style == 3 && !_bottomBarLayoutPreviewActive;
        VolumeControlHost.MinWidth = flexible ? minimum : 0;
        VolumeControlHost.MaxWidth = flexible ? preferred : double.PositiveInfinity;
        VolumeControlHost.Width = flexible ? double.NaN :
            style == 3 ? preferred : PlayerControlMetrics.VolumeTriangleWidth;
        AdaptivePlayerCommandPanel.SetFlexible(VolumeControlHost, style == 3);
        AdaptivePlayerCommandPanel.SetMinimumCommandWidth(VolumeControlHost, style == 3 ? minimum : 0);
    }
}
