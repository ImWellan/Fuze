using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FusePlayer.Services;

/// <summary>
/// Opt-in placement for data/number tooltips. Prepare runs in ToolTipOpening,
/// before WPF creates its popup; there is no visible-then-move correction.
/// Screen rectangles and WPF's custom placement callback stay in physical
/// pixels. Only WPF measure/MaxWidth/MaxHeight require a conversion to DIPs.
/// A calendar's tooltip uses the actual day button, not its outer Window/Popup.
/// </summary>
public static class StableToolTipPlacementService
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(StableToolTipPlacementService),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetEnabled(DependencyObject value) => (bool)value.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject value, bool enabled) => value.SetValue(EnabledProperty, enabled);
    private static readonly ConditionalWeakTable<ToolTip, PlacementState> States = new();

    /// <summary>Click-open contextual help shares the monitor/DPI/clamp policy,
    /// but not the hover tooltip lifetime or ToolTipService input handling.</summary>
    internal static bool PrepareClickPopup(Popup popup, FrameworkElement owner,
        FrameworkElement content)
    {
        try
        {
            if (!TryGeometry(owner, out var target, out var work, out var dpi)) return false;
            var state = new PlacementState();
            state.Begin(owner, target, work, dpi);
            content.MaxWidth = Math.Max(1, Math.Min(360, work.Width / dpi.DpiScaleX - 12));
            content.MaxHeight = Math.Max(1, work.Height / dpi.DpiScaleY - 12);
            popup.PlacementTarget = owner;
            popup.Placement = PlacementMode.Custom;
            popup.HorizontalOffset = popup.VerticalOffset = 0;
            popup.PlacementRectangle = Rect.Empty;
            popup.CustomPopupPlacementCallback = state.Place;
            content.Measure(new Size(content.MaxWidth, content.MaxHeight));
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            UiPerformanceTrace.Event("TASK_TECHNICAL_HELP_PLACEMENT_FAILED", error.ToString());
            return false;
        }
    }

    internal static void Prepare(FrameworkElement owner)
    {
        if (!GetEnabled(owner) || ToolTipService.GetToolTip(owner) is not { } content ||
            !TryGeometry(owner, out var target, out var work, out var dpi)) return;
        try
        {
            var tip = content as ToolTip;
            if (tip is null)
            {
                tip = new ToolTip { Content = content };
                // Reuse this instance on later hovers; preserve a potential
                // expression on the owner instead of replacing its binding.
                owner.SetCurrentValue(ToolTipService.ToolTipProperty, tip);
            }
            var state = States.GetValue(tip, _ => new PlacementState());
            if (tip.IsOpen) return; // Never recreate/reposition a live hover.
            state.Begin(owner, target, work, dpi);
            tip.SetResourceReference(FrameworkElement.StyleProperty, "FuseStableToolTip");
            if (tip.Content is string && tip.ContentTemplate is null)
                tip.SetResourceReference(ContentControl.ContentTemplateProperty, "FuseToolTipTextTemplate");
            tip.SetCurrentValue(UIElement.IsHitTestVisibleProperty, false);
            tip.SetCurrentValue(ToolTip.StaysOpenProperty, true);
            tip.SetCurrentValue(ToolTip.HasDropShadowProperty, false);
            tip.MaxWidth = Math.Max(1, Math.Min(480, work.Width / dpi.DpiScaleX - 8));
            tip.MaxHeight = Math.Max(1, work.Height / dpi.DpiScaleY - 8);
            // Owner-attached placement has precedence over ToolTip properties
            // in WPF. Set both before the service assigns its internal Owner.
            ToolTipService.SetPlacementTarget(owner, owner);
            ToolTipService.SetPlacement(owner, PlacementMode.Custom);
            ToolTipService.SetHorizontalOffset(owner, 0);
            ToolTipService.SetVerticalOffset(owner, 0);
            ToolTipService.SetPlacementRectangle(owner, Rect.Empty);
            ToolTipService.SetShowDuration(owner, int.MaxValue);
            tip.PlacementTarget = owner;
            tip.Placement = PlacementMode.Custom;
            tip.HorizontalOffset = tip.VerticalOffset = 0;
            tip.CustomPopupPlacementCallback = state.Place;
            tip.ApplyTemplate();
            tip.Measure(new Size(tip.MaxWidth, tip.MaxHeight));
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("TOOLTIP_PLACEMENT_FAILED", error.ToString());
        }
    }

    internal static bool IsManaged(ToolTip tip) => States.TryGetValue(tip, out _);
    internal static void Opened(ToolTip tip)
    {
        if (States.TryGetValue(tip, out var state))
            UiPerformanceTrace.Event("TOOLTIP_OPEN", $"target={state.TargetType} stable=true");
    }
    internal static void Closed(ToolTip tip)
    {
        if (States.TryGetValue(tip, out var state)) state.End();
    }

    internal static bool PointerStillInside(FrameworkElement owner)
    {
        if (!TryGeometry(owner, out var target, out _, out _) || !GetCursorPos(out var pointer)) return false;
        return target.Contains(new Point(pointer.X, pointer.Y));
    }

    private sealed class PlacementState
    {
        private WeakReference<FrameworkElement>? _owner;
        private Rect _target, _work;
        private DpiScale _dpi;
        private Point? _screenPoint;
        private bool _blockedLogged;
        public string TargetType { get; private set; } = "";

        public void Begin(FrameworkElement owner, Rect target, Rect work, DpiScale dpi)
        {
            _owner = new(owner); _target = target; _work = work; _dpi = dpi;
            TargetType = owner.GetType().Name;
            _screenPoint = null; _blockedLogged = false;
        }
        public void End() { _screenPoint = null; _blockedLogged = false; }

        public CustomPopupPlacement[] Place(Size popupSize, Size targetSize, Point offset)
        {
            try
            {
                // WPF may call several times during measure/arrange. Choose
                // once using the measured size, keep the screen point thereafter.
                // Popup.UpdatePosition passes device-transformed childBounds
                // and adds our returned Point directly to the screen target.
                // Multiplying this size/dividing that offset would apply DPI
                // twice and put the tooltip on the wrong side of its owner.
                var size = popupSize;
                if (_screenPoint is null)
                {
                    var gap = 6 * _dpi.DpiScaleY;
                    var candidates = new[]
                    {
                        new Point(_target.Left + (_target.Width - size.Width) / 2, _target.Top - size.Height - gap),
                        new Point(_target.Left + (_target.Width - size.Width) / 2, _target.Bottom + gap),
                        new Point(_target.Left - size.Width - gap, _target.Top + (_target.Height - size.Height) / 2),
                        new Point(_target.Right + gap, _target.Top + (_target.Height - size.Height) / 2)
                    };
                    var chosen = candidates.FirstOrDefault(point => _work.Contains(new Rect(point, size)), candidates[0]);
                    _screenPoint = Clamp(chosen, size);
                    UiPerformanceTrace.Event("TOOLTIP_PLACEMENT",
                        $"target={TargetType} screen={_screenPoint} work={_work} dpi={_dpi.DpiScaleX:0.###}/{_dpi.DpiScaleY:0.###}");
                }
                else if (!_blockedLogged)
                {
                    _blockedLogged = true;
                    UiPerformanceTrace.Event("TOOLTIP_REPOSITION_BLOCKED", $"target={TargetType} same_hover=true");
                }
                // Only a genuine size/desktop change can require a safety clamp.
                // No timers, native window moves, focus changes or repeated opens.
                _screenPoint = Clamp(_screenPoint.Value, size);
                var origin = _target.TopLeft;
                if (_owner?.TryGetTarget(out var owner) == true && PresentationSource.FromVisual(owner) is not null)
                    origin = owner.PointToScreen(new Point());
                var relative = new Point(_screenPoint.Value.X - origin.X, _screenPoint.Value.Y - origin.Y);
                return [new CustomPopupPlacement(relative, PopupPrimaryAxis.None)];
            }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("TOOLTIP_PLACEMENT_FAILED", error.ToString());
                return [new CustomPopupPlacement(new Point(0, -popupSize.Height), PopupPrimaryAxis.None)];
            }
        }

        private Point Clamp(Point point, Size size)
        {
            var result = new Point(Math.Clamp(point.X, _work.Left, Math.Max(_work.Left, _work.Right - size.Width)),
                Math.Clamp(point.Y, _work.Top, Math.Max(_work.Top, _work.Bottom - size.Height)));
            if (result != point)
                UiPerformanceTrace.Event("TOOLTIP_CLAMPED_TO_WORKAREA", $"target={TargetType} work={_work}");
            return result;
        }
    }

    private static bool TryGeometry(FrameworkElement owner, out Rect target, out Rect work, out DpiScale dpi)
    {
        target = work = Rect.Empty; dpi = new DpiScale(1, 1);
        if (PresentationSource.FromVisual(owner) is null || !owner.IsVisible) return false;
        try
        {
            target = new Rect(owner.PointToScreen(new Point()), owner.PointToScreen(new Point(owner.ActualWidth, owner.ActualHeight)));
            var native = new NativeRect { Left = (int)Math.Floor(target.Left), Top = (int)Math.Floor(target.Top),
                Right = (int)Math.Ceiling(target.Right), Bottom = (int)Math.Ceiling(target.Bottom) };
            var monitor = MonitorFromRect(ref native, 2); // nearest, by actual target area
            var information = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref information)) return false;
            work = new Rect(information.Work.Left, information.Work.Top,
                information.Work.Right - information.Work.Left, information.Work.Bottom - information.Work.Top);
            dpi = VisualTreeHelper.GetDpi(owner);
            return work.Width > 0 && work.Height > 0;
        }
        catch (InvalidOperationException) { return false; } // target disconnected during close
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInformation { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rectangle, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInformation information);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint point);
}
