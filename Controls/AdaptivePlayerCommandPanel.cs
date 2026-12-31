using System.Windows;
using System.Windows.Controls;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>Runtime zone owner; ordinary Canvas behavior is reserved for the layout editor.</summary>
public sealed class AdaptivePlayerCommandPanel : Canvas
{
    public static readonly DependencyProperty UseAdaptiveLayoutProperty = DependencyProperty.Register(
        nameof(UseAdaptiveLayout), typeof(bool), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ReserveCollapsedSlotsProperty = DependencyProperty.Register(
        nameof(ReserveCollapsedSlots), typeof(bool), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty CommandGapProperty = DependencyProperty.Register(
        nameof(CommandGap), typeof(double), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(PlayerControlMetrics.Gap, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty CommandIdProperty = DependencyProperty.RegisterAttached(
        "CommandId", typeof(string), typeof(AdaptivePlayerCommandPanel), new FrameworkPropertyMetadata(""));
    public static readonly DependencyProperty ZoneProperty = DependencyProperty.RegisterAttached(
        "Zone", typeof(PlayerCommandZone), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(PlayerCommandZone.Left, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static readonly DependencyProperty FlexibleProperty = DependencyProperty.RegisterAttached(
        "Flexible", typeof(bool), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static readonly DependencyProperty MeasureToContentProperty = DependencyProperty.RegisterAttached(
        "MeasureToContent", typeof(bool), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static readonly DependencyProperty AnchorToCenterProperty = DependencyProperty.RegisterAttached(
        "AnchorToCenter", typeof(bool), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static readonly DependencyProperty FillAvailableWidthProperty = DependencyProperty.RegisterAttached(
        "FillAvailableWidth", typeof(bool), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static readonly DependencyProperty MinimumCommandWidthProperty = DependencyProperty.RegisterAttached(
        "MinimumCommandWidth", typeof(double), typeof(AdaptivePlayerCommandPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public bool UseAdaptiveLayout { get => (bool)GetValue(UseAdaptiveLayoutProperty); set => SetValue(UseAdaptiveLayoutProperty, value); }
    public bool ReserveCollapsedSlots { get => (bool)GetValue(ReserveCollapsedSlotsProperty); set => SetValue(ReserveCollapsedSlotsProperty, value); }
    public double CommandGap { get => (double)GetValue(CommandGapProperty); set => SetValue(CommandGapProperty, value); }
    public static void SetCommandId(DependencyObject child, string value) => child.SetValue(CommandIdProperty, value);
    public static string GetCommandId(DependencyObject child) => (string)child.GetValue(CommandIdProperty);
    public static void SetZone(DependencyObject child, PlayerCommandZone value) => child.SetValue(ZoneProperty, value);
    public static PlayerCommandZone GetZone(DependencyObject child) => (PlayerCommandZone)child.GetValue(ZoneProperty);
    public static void SetFlexible(DependencyObject child, bool value) => child.SetValue(FlexibleProperty, value);
    public static bool GetFlexible(DependencyObject child) => (bool)child.GetValue(FlexibleProperty);
    public static void SetMeasureToContent(DependencyObject child, bool value) => child.SetValue(MeasureToContentProperty, value);
    public static bool GetMeasureToContent(DependencyObject child) => (bool)child.GetValue(MeasureToContentProperty);
    public static void SetAnchorToCenter(DependencyObject child, bool value) => child.SetValue(AnchorToCenterProperty, value);
    public static bool GetAnchorToCenter(DependencyObject child) => (bool)child.GetValue(AnchorToCenterProperty);
    public static void SetFillAvailableWidth(DependencyObject child, bool value) => child.SetValue(FillAvailableWidthProperty, value);
    public static bool GetFillAvailableWidth(DependencyObject child) => (bool)child.GetValue(FillAvailableWidthProperty);
    public static void SetMinimumCommandWidth(DependencyObject child, double value) => child.SetValue(MinimumCommandWidthProperty, value);
    public static double GetMinimumCommandWidth(DependencyObject child) => (double)child.GetValue(MinimumCommandWidthProperty);
    public PlayerBarLayoutPlan? CurrentPlan { get; private set; }
    public event EventHandler? LayoutCommitted;
    public bool ConstraintsSatisfied { get; private set; } = true;
    private PlayerCommandMeasure[] _measured = [];
    private double _measuredWidth;
    private string? _lastSignature;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!UseAdaptiveLayout) { CurrentPlan = null; return base.MeasureOverride(availableSize); }
        var measured = new List<PlayerCommandMeasure>();
        foreach (FrameworkElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed && !ReserveCollapsedSlots) continue;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var width = child.DesiredSize.Width;
            var height = child.DesiredSize.Height;
            var minimum = GetMinimumCommandWidth(child);
            if (!GetFlexible(child)) width = Math.Max(width, minimum);
            // Start with the descriptive text's natural WPF measure. The
            // planner can then give a filling title its remaining side budget,
            // without imposing an editor width or moving the docked clocks.
            // Other flexible controls (notably volume) retain their preferred
            // maximum extent before the planner distributes available space.
            if (GetFlexible(child) && !GetMeasureToContent(child) && double.IsFinite(child.MaxWidth))
                width = child.MaxWidth;
            if (child.Visibility == Visibility.Collapsed)
            {
                width = double.IsFinite(child.Width) ? child.Width : Math.Max(child.MinWidth, PlayerControlMetrics.HitWidth);
                height = double.IsFinite(child.Height) ? child.Height : PlayerControlMetrics.HitHeight;
            }
            measured.Add(new(GetCommandId(child), GetZone(child), width, height, GetFlexible(child), minimum,
                GetAnchorToCenter(child), child.Visibility != Visibility.Collapsed && GetFillAvailableWidth(child)));
        }
        _measured = measured.ToArray();
        var widthBudget = double.IsFinite(availableSize.Width) ? availableSize.Width :
            _measured.Sum(command => command.Width) + Math.Max(0, _measured.Length - 1) * CommandGap;
        var plan = PlayerBarLayoutPlanner.Create(widthBudget, _measured, CommandGap);
        // Infinite measurement finds each command's preferred width. Flexible
        // content must then be measured against its assigned slot; otherwise
        // WPF retains its unclipped desired width and renders outside the slot.
        MeasureAllocatedSlots(plan);
        _measuredWidth = widthBudget;
        return new Size(widthBudget, plan.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!UseAdaptiveLayout) return base.ArrangeOverride(finalSize);
        var plan = PlayerBarLayoutPlanner.Create(finalSize.Width, _measured, CommandGap);
        ConstraintsSatisfied = plan.HasValidBounds && !plan.HasOverlaps && finalSize.Height + .001 >= plan.Height;
        if (!ConstraintsSatisfied)
            plan = PlayerBarLayoutPlanner.Create(finalSize.Width, _measured, 0);
        if (Math.Abs(_measuredWidth - finalSize.Width) > .001)
            MeasureAllocatedSlots(plan);
        var byId = plan.Commands.ToDictionary(command => command.Id, StringComparer.OrdinalIgnoreCase);
        var top = Math.Max(0, (finalSize.Height - plan.Height) / 2);
        foreach (FrameworkElement child in InternalChildren)
            if (byId.TryGetValue(GetCommandId(child), out var command))
                child.Arrange(new Rect(command.X, top + command.Y, command.Width, command.Height));
            else child.Arrange(new Rect(0, 0, 0, 0));
        CurrentPlan = plan;
        var signature = $"{finalSize}|{plan.Density}|{plan.CenterWidth}|" +
            string.Join(";", plan.Commands.Select(command => $"{command.Id}:{command.X},{command.Y},{command.Width},{command.Height}"));
        if (_lastSignature != signature)
        {
            _lastSignature = signature;
            LayoutCommitted?.Invoke(this, EventArgs.Empty);
        }
        return finalSize;
    }

    private void MeasureAllocatedSlots(PlayerBarLayoutPlan plan)
    {
        var widths = plan.Commands.ToDictionary(command => command.Id, command => command.Width, StringComparer.OrdinalIgnoreCase);
        foreach (FrameworkElement child in InternalChildren)
            if (widths.TryGetValue(GetCommandId(child), out var width))
                child.Measure(new Size(width, double.PositiveInfinity));
    }
}
