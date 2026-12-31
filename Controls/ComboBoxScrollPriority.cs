using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace FusePlayer.Controls;

/// <summary>
/// An open Fuse drop-down owns vertical wheel input in its owner window, even
/// outside its popup or at a scroll boundary. Closed lists keep normal page input.
/// No selection, layout, scrollbar or persistent setting is changed here.
/// </summary>
public static class ComboBoxScrollPriority
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ComboBoxScrollPriority), new PropertyMetadata(false, EnabledChanged));
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);

    private static readonly DependencyProperty RegistrationProperty = DependencyProperty.RegisterAttached(
        "Registration", typeof(Registration), typeof(ComboBoxScrollPriority));
    private static readonly DependencyProperty ScopeProperty = DependencyProperty.RegisterAttached(
        "Scope", typeof(WindowScope), typeof(ComboBoxScrollPriority));
    private static readonly DependencyPropertyKey HasOpenDropDownPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "HasOpenDropDown", typeof(bool), typeof(ComboBoxScrollPriority), new PropertyMetadata(false));
    public static readonly DependencyProperty HasOpenDropDownProperty = HasOpenDropDownPropertyKey.DependencyProperty;
    public static bool GetHasOpenDropDown(DependencyObject target) => (bool)target.GetValue(HasOpenDropDownProperty);
    private static readonly DependencyPropertyKey ActiveDropDownOwnerPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "ActiveDropDownOwner", typeof(ComboBox), typeof(ComboBoxScrollPriority), new PropertyMetadata(null));
    public static readonly DependencyProperty ActiveDropDownOwnerProperty = ActiveDropDownOwnerPropertyKey.DependencyProperty;
    public static ComboBox? GetActiveDropDownOwner(DependencyObject target) => (ComboBox?)target.GetValue(ActiveDropDownOwnerProperty);
    private static readonly DependencyPropertyKey PopupOwnerWindowPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "PopupOwnerWindow", typeof(Window), typeof(ComboBoxScrollPriority), new PropertyMetadata(null));
    public static readonly DependencyProperty PopupOwnerWindowProperty = PopupOwnerWindowPropertyKey.DependencyProperty;
    public static Window? GetPopupOwnerWindow(DependencyObject target) => (Window?)target.GetValue(PopupOwnerWindowProperty);

    // Routed re-dispatch is synchronous on the UI thread. Never redirect the
    // native popup ScrollViewer's bubble a second time through the page.
    [ThreadStatic] private static int _nativePopupWheelDepth;

    private static void EnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ComboBox combo) return;
        if (combo.GetValue(RegistrationProperty) is Registration previous)
        {
            previous.Dispose();
            combo.ClearValue(RegistrationProperty);
        }
        if ((bool)args.NewValue) combo.SetValue(RegistrationProperty, new Registration(combo));
    }

    /// <summary>Called before an existing page wheel forwarder may move its ScrollViewer.</summary>
    public static bool TryHandleMouseWheel(DependencyObject page, MouseWheelEventArgs args)
    {
        var window = page as Window ?? Window.GetWindow(page);
        return window?.GetValue(ScopeProperty) is WindowScope scope && scope.HandleWheel(args);
    }

    private static bool IsWithin(DependencyObject? source, DependencyObject root)
    {
        for (var current = source; current is not null;)
        {
            if (ReferenceEquals(current, root)) return true;
            current = current is Visual or Visual3D ? VisualTreeHelper.GetParent(current)
                : current is FrameworkContentElement content ? content.Parent
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        if (root is not (Visual or Visual3D)) return null;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, index)) is { } found) return found;
        return null;
    }

    private sealed class Registration : IDisposable
    {
        internal ComboBox Combo { get; }
        internal WindowScope? Scope { get; private set; }
        private Popup? _popup;
        private UIElement? _popupRoot;
        private ScrollViewer? _popupViewer;

        internal Registration(ComboBox combo)
        {
            Combo = combo;
            combo.DropDownOpened += Opened;
            combo.DropDownClosed += Closed;
            combo.Loaded += Loaded;
            combo.Unloaded += Unloaded;
            if (combo.IsLoaded && combo.IsDropDownOpen) Open();
        }

        private void Loaded(object sender, RoutedEventArgs args) { if (Combo.IsDropDownOpen) Open(); }
        private void Unloaded(object sender, RoutedEventArgs args) => Close();
        private void Opened(object? sender, EventArgs args) => Open();
        private void Closed(object? sender, EventArgs args) => Close();
        private void PopupOpened(object? sender, EventArgs args) => BindPopupRoot();
        private void PopupClosed(object? sender, EventArgs args) => Close();

        private void Open()
        {
            if (!Combo.IsDropDownOpen || !Combo.IsLoaded || Window.GetWindow(Combo) is not { } owner) return;
            if (Scope?.Window != owner)
            {
                Close();
                Scope = owner.GetValue(ScopeProperty) as WindowScope ?? new WindowScope(owner);
                Scope.Add(this);
                Combo.SetValue(PopupOwnerWindowPropertyKey, owner);
            }
            Combo.ApplyTemplate();
            var popup = Combo.Template?.FindName("PART_Popup", Combo) as Popup;
            if (!ReferenceEquals(_popup, popup))
            {
                UnbindPopup();
                _popup = popup;
                if (_popup is not null)
                {
                    _popup.Opened += PopupOpened;
                    _popup.Closed += PopupClosed;
                }
            }
            BindPopupRoot();
        }

        private void BindPopupRoot()
        {
            var root = _popup?.Child;
            if (ReferenceEquals(_popupRoot, root)) return;
            UnbindPopupRoot();
            _popupRoot = root;
            if (_popupRoot is null) return;
            // A Popup uses a separate presentation source; it may not route
            // through its Window or through the main settings ScrollViewer.
            _popupRoot.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(PopupWheel), true);
            _popupRoot.AddHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler(ConsumePopupBubble), true);
            _popupViewer = FindScrollViewer(_popupRoot);
        }

        internal bool IsActive => Combo.IsLoaded && Combo.IsDropDownOpen &&
            Scope is { } scope && ReferenceEquals(Window.GetWindow(Combo), scope.Window);
        internal bool OwnsSource(DependencyObject? source) => _popupRoot is not null && IsWithin(source, _popupRoot);

        private void PopupWheel(object sender, MouseWheelEventArgs args) => Scope?.HandleWheel(args);
        private void ConsumePopupBubble(object sender, MouseWheelEventArgs args)
        {
            if (IsActive) args.Handled = true; // Also absorbs a non-scrollable list or a list at either end.
        }

        internal void ForwardToPopup(MouseWheelEventArgs args)
        {
            if (_popupViewer is null || args.Delta == 0) return;
            _nativePopupWheelDepth++;
            try
            {
                // Preserve WPF's wheel engine and system preferences, not an
                // arbitrary pixel step. The original preview stays consumed.
                _popupViewer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
                { RoutedEvent = UIElement.MouseWheelEvent, Source = _popupViewer });
            }
            finally { _nativePopupWheelDepth--; }
        }

        private void UnbindPopupRoot()
        {
            if (_popupRoot is not null)
            {
                _popupRoot.RemoveHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(PopupWheel));
                _popupRoot.RemoveHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler(ConsumePopupBubble));
            }
            _popupRoot = null;
            _popupViewer = null;
        }

        private void UnbindPopup()
        {
            UnbindPopupRoot();
            if (_popup is not null)
            {
                _popup.Opened -= PopupOpened;
                _popup.Closed -= PopupClosed;
            }
            _popup = null;
        }

        internal void Close()
        {
            UnbindPopup();
            var scope = Scope;
            Scope = null;
            Combo.SetValue(PopupOwnerWindowPropertyKey, null);
            scope?.Remove(this);
        }

        public void Dispose()
        {
            Close();
            Combo.DropDownOpened -= Opened;
            Combo.DropDownClosed -= Closed;
            Combo.Loaded -= Loaded;
            Combo.Unloaded -= Unloaded;
        }
    }

    private sealed class WindowScope
    {
        internal Window Window { get; }
        private readonly HashSet<Registration> _open = [];

        internal WindowScope(Window window)
        {
            Window = window;
            window.SetValue(ScopeProperty, this);
            window.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(WindowWheel), true);
            window.AddHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler(WindowWheel), true);
            // Precision touchpads delivered as MouseWheel use the same route.
            // Do not allow a touch/stylus pan on the background page either.
            window.AddHandler(UIElement.PreviewTouchMoveEvent, new EventHandler<TouchEventArgs>(BackgroundTouchMove), true);
            window.AddHandler(UIElement.PreviewStylusSystemGestureEvent,
                new StylusSystemGestureEventHandler(BackgroundStylusGesture), true);
            window.Closed += WindowClosed;
        }

        internal void Add(Registration registration) { _open.Add(registration); Publish(); }
        internal void Remove(Registration registration)
        {
            _open.Remove(registration);
            Publish();
            if (_open.Count != 0) return;
            Window.RemoveHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(WindowWheel));
            Window.RemoveHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler(WindowWheel));
            Window.RemoveHandler(UIElement.PreviewTouchMoveEvent, new EventHandler<TouchEventArgs>(BackgroundTouchMove));
            Window.RemoveHandler(UIElement.PreviewStylusSystemGestureEvent,
                new StylusSystemGestureEventHandler(BackgroundStylusGesture));
            Window.Closed -= WindowClosed;
            Window.ClearValue(ScopeProperty);
        }

        private Registration[] Active()
        {
            // Actual IsDropDownOpen remains authoritative; stale/unloaded
            // registrations are removed before any input could be blocked.
            foreach (var registration in _open.ToArray())
                if (!registration.IsActive) registration.Close();
            return _open.ToArray();
        }

        private void Publish()
        {
            Window.SetValue(HasOpenDropDownPropertyKey, _open.Count != 0);
            Window.SetValue(ActiveDropDownOwnerPropertyKey, _open.FirstOrDefault()?.Combo);
        }

        private void WindowWheel(object sender, MouseWheelEventArgs args) => HandleWheel(args);

        internal bool HandleWheel(MouseWheelEventArgs args)
        {
            if (_nativePopupWheelDepth != 0) return false;
            var active = Active();
            if (active.Length == 0) return false;
            if (args.Handled) return true; // Page forwarders must not redispatch consumed input.
            args.Handled = true;
            var popup = active.FirstOrDefault(registration => registration.OwnsSource(args.OriginalSource as DependencyObject));
            popup?.ForwardToPopup(args);
            return true; // Anywhere else in the owner window is absorbed until the last list closes.
        }

        private bool IsBackground(DependencyObject? source)
        {
            var active = Active();
            return active.Length != 0 && !active.Any(registration => registration.OwnsSource(source));
        }

        private void BackgroundTouchMove(object? sender, TouchEventArgs args)
        {
            if (IsBackground(args.OriginalSource as DependencyObject)) args.Handled = true;
        }

        private void BackgroundStylusGesture(object sender, StylusSystemGestureEventArgs args)
        {
            if (args.SystemGesture == SystemGesture.Flick && IsBackground(args.OriginalSource as DependencyObject))
                args.Handled = true;
        }

        private void WindowClosed(object? sender, EventArgs args)
        {
            foreach (var registration in _open.ToArray()) registration.Close();
        }
    }
}
