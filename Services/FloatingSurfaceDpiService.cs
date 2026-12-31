using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FusePlayer.Services;

/// <summary>
/// WPF remains responsible for DIP scaling and HWND DPI awareness. This policy
/// supplies the real placement visual and expires floating HWNDs on a monitor /
/// DPI transition instead of resizing fonts or applying a second scale.
/// </summary>
internal static class FloatingSurfaceDpiService
{
    private static readonly ConditionalWeakTable<Window, WindowLifetime> Windows = new();
    private static readonly ConditionalWeakTable<DependencyObject, object> Attached = new();
    private static readonly Dictionary<DependencyObject, (Window Owner, Action Close)> Open = [];
    private static readonly ConditionalWeakTable<ContextMenu, AnchorLifetime> Anchors = new();
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnLoaded), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is ContextMenu menu)
                    Track(menu, menu.PlacementTarget, menu, () => menu.SetCurrentValue(ContextMenu.IsOpenProperty, false));
            }), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is ContextMenu menu) { Open.Remove(menu); ReleaseAnchor(menu); }
            }), true);
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is ToolTip tip)
                    Track(tip, tip.PlacementTarget, tip, () => tip.SetCurrentValue(ToolTip.IsOpenProperty, false));
            }), true);
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.ClosedEvent,
            new RoutedEventHandler((sender, _) => { if (sender is ToolTip tip) Open.Remove(tip); }), true);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is DispatcherObject element && element.Dispatcher != Application.Current.Dispatcher) return;
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        if (sender is Window window) Watch(window);
        if (sender is ComboBox combo && !Attached.TryGetValue(combo, out _))
        {
            Attached.Add(combo, new object());
            combo.DropDownOpened += (_, _) =>
            {
                var popup = combo.Template?.FindName("PART_Popup", combo) as Popup;
                Track(combo, combo, popup?.Child as Visual ?? combo,
                    () => combo.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false));
            };
            combo.DropDownClosed += (_, _) => Open.Remove(combo);
        }
        // Includes template popups (menus, ComboBox, calendar, color picker)
        // and standalone popups such as technical help/search. PopupRoot is an
        // internal WPF type, but its public logical parent is the owning Popup.
        var popupOwner = sender as Popup;
        if (popupOwner is null && sender is FrameworkElement { Parent: Popup parentPopup })
            popupOwner = parentPopup;
        if (popupOwner is not null) AttachPopup(popupOwner);
    }

    private static void AttachPopup(Popup popup)
    {
        if (!Attached.TryGetValue(popup, out _))
        {
            Attached.Add(popup, new object());
            popup.Opened += (_, _) => TrackPopup(popup);
            popup.Closed += (_, _) => Open.Remove(popup);
        }
        if (popup.IsOpen) TrackPopup(popup);
    }

    private static void TrackPopup(Popup popup)
    {
        if (popup.Child is Visual child)
            Track(popup, popup.PlacementTarget ?? popup, child,
                () => popup.SetCurrentValue(Popup.IsOpenProperty, false));
    }

    private static void Track(DependencyObject surface, DependencyObject? target,
        Visual content, Action close)
    {
        var owner = target is not null ? Window.GetWindow(target) : null;
        // A target can itself live in a floating visual tree. Follow the
        // public Popup placement chain, not an assumed 96-DPI desktop root.
        for (var depth = 0; owner is null && target is Visual visual && depth < 8; depth++)
        {
            var root = PresentationSource.FromVisual(visual)?.RootVisual;
            target = root is not null && LogicalTreeHelper.GetParent(root) is Popup popup
                ? popup.PlacementTarget : null;
            owner = target is not null ? Window.GetWindow(target) : null;
        }
        if (owner is null) return;
        Watch(owner);
        var alreadyTracked = Open.ContainsKey(surface);
        Open[surface] = (owner, close);
        if (alreadyTracked) return;
        var dpi = VisualTreeHelper.GetDpi(content);
        var ownerDpi = VisualTreeHelper.GetDpi(owner);
        var source = PresentationSource.FromVisual(content) as HwndSource;
        var ownerHandle = new WindowInteropHelper(owner).Handle;
        var nativeDpi = source is not null ? GetDpiForWindow(source.Handle) : 0;
        UiPerformanceTrace.Event("FLOATING_SURFACE_DPI",
            $"type={surface.GetType().Name} control={(surface as FrameworkElement)?.Name} owner={owner.GetType().Name} " +
            $"owner_hwnd={ownerHandle} popup_hwnd={source?.Handle} " +
            $"owner_dpi={ownerDpi.PixelsPerInchX:0.##}/{ownerDpi.PixelsPerInchY:0.##} " +
            $"visual_dpi={dpi.PixelsPerInchX:0.##}/{dpi.PixelsPerInchY:0.##} native_dpi={nativeDpi} " +
            $"pixels_per_dip={dpi.PixelsPerDip:0.###} size_dip={(content as UIElement)?.RenderSize}");
    }

    private static void Watch(Window window) => Windows.GetValue(window, value => new WindowLifetime(value));

    internal static bool IsOwnerScaleChange(Window owner, DpiChangedEventArgs e) =>
        ReferenceEquals(e.OriginalSource, owner) &&
        (e.OldDpi.DpiScaleX != e.NewDpi.DpiScaleX ||
         e.OldDpi.DpiScaleY != e.NewDpi.DpiScaleY);

    private static void CloseFor(Window owner, string reason)
    {
        var surfaces = Open.Where(pair => ReferenceEquals(pair.Value.Owner, owner)).ToArray();
        foreach (var pair in surfaces)
        {
            Open.Remove(pair.Key);
            pair.Value.Close(); // Existing Closed handlers retain focus/lifetime policy.
        }
        if (surfaces.Length > 0)
            UiPerformanceTrace.Event("FLOATING_SURFACES_EXPIRED",
                $"owner={owner.GetType().Name} reason={reason} count={surfaces.Length}");
    }

    private sealed class WindowLifetime
    {
        private IntPtr _monitor;
        public WindowLifetime(Window window)
        {
            _monitor = Monitor(window);
            window.DpiChanged += OnDpiChanged;
            window.LocationChanged += OnLocationChanged;
            window.Closed += OnClosed;
        }
        private void OnDpiChanged(object sender, DpiChangedEventArgs e)
        {
            var window = (Window)sender;
            // A routed notification from a child popup is not a change of
            // scale for its owner. Do not close a newly opened picker for it.
            if (!IsOwnerScaleChange(window, e)) return;
            _monitor = Monitor(window);
            CloseFor(window, "dpi_changed");
            // Never handle WM_DPICHANGED / DpiChanged; let WPF scale its root.
        }
        private void OnLocationChanged(object? sender, EventArgs e)
        {
            var window = (Window)sender!;
            var monitor = Monitor(window);
            if (_monitor != IntPtr.Zero && monitor != IntPtr.Zero && monitor != _monitor)
                CloseFor(window, "monitor_changed");
            _monitor = monitor;
        }
        private void OnClosed(object? sender, EventArgs e)
        {
            var window = (Window)sender!;
            CloseFor(window, "owner_closed");
            window.DpiChanged -= OnDpiChanged;
            window.LocationChanged -= OnLocationChanged;
            window.Closed -= OnClosed;
            Windows.Remove(window);
        }
        private static IntPtr Monitor(Window window)
        {
            var handle = new WindowInteropHelper(window).Handle;
            return handle == IntPtr.Zero ? IntPtr.Zero : MonitorFromWindow(handle, 2);
        }
    }

    public static void AnchorAtButton(ContextMenu menu, FrameworkElement button)
    {
        ReleaseAnchor(menu);
        try
        {
            var owner = Window.GetWindow(button);
            if (owner?.Content is UIElement root && AdornerLayer.GetAdornerLayer(root) is { } layer)
            {
                // Keep the original stable-on-enrichment behavior. Unlike using the
                // Window as PlacementTarget, this visual's origin is really at the
                // clicked button, so WPF creates the popup on the correct monitor.
                // Seed the HWND from a point INSIDE the button, not just below it:
                // a button flush with an edge can have another monitor below it.
                var point = button.TranslatePoint(
                    new Point(button.ActualWidth / 2, button.ActualHeight / 2), root);
                var bottomLeft = button.TranslatePoint(new Point(0, button.ActualHeight), root);
                var adorner = new SnapshotAnchor(root, point);
                layer.Add(adorner);
                Anchors.Add(menu, new AnchorLifetime(layer, adorner));
                adorner.Measure(root.RenderSize);
                adorner.Arrange(new Rect(root.RenderSize));
                menu.PlacementTarget = adorner.Anchor;
                menu.Placement = PlacementMode.Relative;
                menu.HorizontalOffset = bottomLeft.X - point.X;
                menu.VerticalOffset = bottomLeft.Y - point.Y;
                return;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // A pending layout can detach/reparent the clicked visual between
            // input and popup placement. Discard the partial anchor and let
            // WPF place against the actual button instead of crashing.
            ReleaseAnchor(menu);
            UiPerformanceTrace.Event("MENU_ANCHOR_FALLBACK", error.ToString());
        }
        menu.PlacementTarget = button; // Real owner visual, never Window(0,0).
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = menu.VerticalOffset = 0;
    }

    public static void ReleaseAnchor(ContextMenu menu)
    {
        if (!Anchors.TryGetValue(menu, out var lifetime)) return;
        lifetime.Layer.Remove(lifetime.Adorner);
        Anchors.Remove(menu);
    }

    private sealed record AnchorLifetime(AdornerLayer Layer, SnapshotAnchor Adorner);
    private sealed class SnapshotAnchor : Adorner
    {
        private readonly VisualCollection _children;
        private readonly Point _point;
        public FrameworkElement Anchor { get; } = new Border { Width = 1, Height = 1,
            Opacity = 0, IsHitTestVisible = false, Focusable = false };
        public SnapshotAnchor(UIElement root, Point point) : base(root)
        {
            _point = point;
            _children = new VisualCollection(this) { Anchor };
            // WPF traverses VisualChildrenCount synchronously when inherited
            // properties change. Initialize the visual tree BEFORE changing
            // IsHitTestVisible (including during a cold first menu opening).
            IsHitTestVisible = false;
        }
        protected override int VisualChildrenCount => _children?.Count ?? 0;
        protected override Visual GetVisualChild(int index) =>
            _children is not null && index >= 0 && index < _children.Count
                ? _children[index] : throw new ArgumentOutOfRangeException(nameof(index));
        protected override Size MeasureOverride(Size constraint)
        {
            Anchor.Measure(new Size(1, 1));
            return new Size();
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            Anchor.Arrange(new Rect(_point, new Size(1, 1)));
            return finalSize;
        }
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
}
