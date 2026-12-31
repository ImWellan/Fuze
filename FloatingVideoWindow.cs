using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using FusePlayer.Controls;
using FusePlayer.Services;
using Shape = System.Windows.Shapes.Shape;
using ShapePath = System.Windows.Shapes.Path;
using ShapeRectangle = System.Windows.Shapes.Rectangle;

namespace FusePlayer;

// The native video owns the whole viewport. A separate layered window puts
// the controls above that HWND without changing its size or geometry.
internal sealed partial class FloatingVideoWindow : Window
{
    private const int ChromeHideDelayMs = 220;
    private readonly VideoHwndHost _video = new();
    private readonly Border _videoInput;
    private readonly Grid _header;
    private readonly Window _chromeOverlay;
    private readonly Button _previous;
    private readonly Button _play;
    private readonly Button _rewind;
    private readonly Button _forward;
    private readonly Button _next;
    private readonly Button _mute;
    private readonly Button _return;
    private readonly TextBlock _title;
    private readonly FloatingVolumeControls _volumeControls;
    private readonly DispatcherTimer _pointerTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private readonly IntPtr _mainHandle;
    private readonly string _placementFile;
    private IntPtr _handle;
    private IntPtr _chromeHandle;
    private long? _lastPointerInside;
    private bool _keyboardChrome;
    private bool _draggingHeader;
    private bool _closingFloatingVideo;
    private int _layoutVolumeMode = -1;

    internal IntPtr VideoHandle => _video.NativeHandle;
    internal IntPtr NativeWindowHandle => _handle;
    internal FrameworkElement VideoInputSurface => _videoInput;
    internal void ShowWheelVolumeNotice() => _volumeControls.ShowNotice(fromWheel: true);

    internal sealed record PlayerChrome(Border Bar, TextBlock MediaTitle, Button Previous, Button Rewind, Button Play,
        Button Forward, Button Next, Button Fullscreen, Action PreviousMedia, Action NextMedia, PlayerVolume Volume,
        PlayerPointer Pointer);

    internal sealed record PlayerPointer(MouseButtonEventHandler LeftDown, MouseButtonEventHandler LeftUp,
        MouseEventHandler Move, MouseButtonEventHandler RightUp, MouseWheelEventHandler Wheel,
        Action CancelClick, Action EndPan);

    internal FloatingVideoWindow(Window main, string storageRoot, PlayerChrome playerChrome)
    {
        ExemptFromDialogPlacement(this);
        _mainHandle = new WindowInteropHelper(main).Handle;
        _placementFile = Path.Combine(storageRoot, "floating-video-placement.json");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 416;
        Height = 274;
        MinWidth = 218;
        MinHeight = 150;
        SetBinding(TitleProperty, new Binding(nameof(TextBlock.Text)) { Source = playerChrome.MediaTitle });
        Background = Brushes.Black;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        _header = new Grid
        {
            UseLayoutRounding = true
        };
        // Follow the actual player surface, including changes to the active theme and alpha.
        _header.SetBinding(Panel.BackgroundProperty, new Binding(nameof(Border.Background)) { Source = playerChrome.Bar });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (e.ClickCount == 2) Close();
            else if (e.ButtonState == MouseButtonState.Pressed)
            {
                _draggingHeader = true;
                try { DragMove(); }
                finally { _draggingHeader = false; }
            }
            e.Handled = true;
        };

        _title = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 4, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed
        };
        _title.SetBinding(TextBlock.TextProperty, new Binding(nameof(TextBlock.Text)) { Source = playerChrome.MediaTitle });
        _title.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(TextBlock.Foreground)) { Source = playerChrome.MediaTitle });
        _title.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = playerChrome.MediaTitle });
        _mute = CreatePlayerAction(playerChrome.Volume.Mute, "Muet");
        _volumeControls = new FloatingVolumeControls(playerChrome.Volume, _mute);
        _header.Children.Add(_title);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetColumn(actions, 1);
        _previous = CreatePlayerAction(playerChrome.Previous, "Média précédent", playerChrome.PreviousMedia);
        _rewind = CreatePlayerAction(playerChrome.Rewind, "Reculer", usePlayerTooltip: true);
        _play = CreatePlayerAction(playerChrome.Play, "Lecture / pause");
        _forward = CreatePlayerAction(playerChrome.Forward, "Avancer", usePlayerTooltip: true);
        _next = CreatePlayerAction(playerChrome.Next, "Média suivant", playerChrome.NextMedia);
        actions.Children.Add(_previous);
        actions.Children.Add(_rewind);
        actions.Children.Add(_play);
        actions.Children.Add(_forward);
        actions.Children.Add(_next);
        _header.Children.Add(actions);

        _return = CreatePlayerAction(playerChrome.Fullscreen, "Revenir au lecteur", Close);
        var right = new DockPanel { LastChildFill = false, ClipToBounds = true };
        DockPanel.SetDock(_return, Dock.Right);
        right.Children.Add(_return);
        right.Children.Add(_volumeControls.Strip);
        Grid.SetColumn(right, 2);
        _header.Children.Add(right);

        // A zero-alpha layered window passes mouse input to the underlying
        // video HWND. Keep this input area present even when the toolbar hides.
        _videoInput = new Border { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
        _videoInput.PreviewMouseLeftButtonDown += playerChrome.Pointer.LeftDown;
        _videoInput.PreviewMouseLeftButtonUp += playerChrome.Pointer.LeftUp;
        _videoInput.PreviewMouseMove += playerChrome.Pointer.Move;
        _videoInput.MouseRightButtonUp += playerChrome.Pointer.RightUp;
        _videoInput.PreviewMouseWheel += playerChrome.Pointer.Wheel;
        _videoInput.LostMouseCapture += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, _videoInput)) playerChrome.Pointer.EndPan();
        };
        var chrome = new Grid { Children = { _videoInput, _header, _volumeControls.Notice } };
        chrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        chrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        chrome.RowDefinitions.Add(new RowDefinition());
        Grid.SetRowSpan(_videoInput, 3);
        Grid.SetRow(_volumeControls.Notice, 1);
        KeyboardNavigation.SetTabNavigation(chrome, KeyboardNavigationMode.Cycle);
        _chromeOverlay = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = Brushes.Transparent,
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = chrome
        };
        ExemptFromDialogPlacement(_chromeOverlay);
        // Unlike the header, the video host always fills the same layout.
        Content = new Grid { Margin = new Thickness(1), Children = { _video } };
        ApplyResponsiveChrome(Width);
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) ApplyResponsiveChrome(e.NewSize.Width);
            if (_chromeOverlay.IsVisible) AlignChromeOverlay();
        };
        LocationChanged += (_, _) =>
        {
            if (_chromeOverlay.IsVisible) AlignChromeOverlay();
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_chromeOverlay.IsVisible) AlignChromeOverlay();
        }));

        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            _chromeOverlay.Owner = this;
            RestorePlacement();
        };
        _chromeOverlay.SourceInitialized += (_, _) =>
        {
            _chromeHandle = new WindowInteropHelper(_chromeOverlay).Handle;
            HwndSource.FromHwnd(_chromeHandle)?.AddHook(ChromeWindowProcedure);
        };
        _chromeOverlay.Closing += (_, e) =>
        {
            if (_closingFloatingVideo) return;
            // Alt+F4 can target the layer after a keyboard or button interaction.
            // Return through the floating player's normal path instead of disposing the layer alone.
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!_closingFloatingVideo && IsVisible) Close();
            }));
        };
        _chromeOverlay.Closed += (_, _) => _chromeHandle = IntPtr.Zero;
        Loaded += (_, _) => RefreshChrome();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _pointerTimer.Start();
                RefreshChrome();
            }
            else
            {
                _pointerTimer.Stop();
                _lastPointerInside = null;
                _keyboardChrome = false;
                SetChromeVisible(false);
            }
        };
        _pointerTimer.Tick += (_, _) => RefreshChrome();
        PreviewMouseDown += (_, _) => _keyboardChrome = false;
        _chromeOverlay.PreviewMouseDown += (_, e) =>
        {
            _keyboardChrome = false;
            if (e.ChangedButton == MouseButton.Left && !ReferenceEquals(e.OriginalSource, _videoInput))
                playerChrome.Pointer.CancelClick();
        };
        PreviewKeyDown += ChromePreviewKeyDown;
        _chromeOverlay.PreviewKeyDown += ChromePreviewKeyDown;
        Closed += (_, _) =>
        {
            _pointerTimer.Stop();
            _video.Dispose();
        };
    }

    internal void ShowForPlayback()
    {
        // WPF cannot show a maximized window without activating it. The cached
        // window can retain a maximize/snap state after it has been hidden.
        if (WindowState != WindowState.Normal)
            WindowState = WindowState.Normal;
        Show();
        UpdateLayout();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        // A normal return cancels closing and retains both native surfaces for reuse.
        _closingFloatingVideo = !e.Cancel;
    }

    internal void SavePlacement()
    {
        if (WindowState != WindowState.Normal || _handle == IntPtr.Zero || !GetWindowRect(_handle, out var rect))
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_placementFile)!);
            File.WriteAllText(_placementFile, JsonSerializer.Serialize(
                new[] { rect.Left, rect.Top, rect.Right, rect.Bottom }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void ExemptFromDialogPlacement(Window window)
    {
#if !FUZE_LITE_PLAYER
        // Neither technical surface is a dialog. The placement service would
        // otherwise reparent it to the main HWND and reposition it at Loaded.
        SecondaryWindowService.SetExempt(window, true);
        SecondaryWindowService.SetManaged(window, false);
#endif
    }

    private static Button CreatePlayerAction(Button source, string label, Action? action = null, bool usePlayerTooltip = false)
    {
        var button = new Button
        {
            Margin = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        button.SetBinding(StyleProperty, new Binding(nameof(Button.Style)) { Source = source });
        button.SetBinding(Control.ForegroundProperty, new Binding(nameof(Button.Foreground)) { Source = source });
        button.SetBinding(Control.FontFamilyProperty, new Binding(nameof(Button.FontFamily)) { Source = source });
        SetLabel(button, label);
        if (usePlayerTooltip)
        {
            button.SetBinding(ToolTipProperty, new Binding(nameof(Button.ToolTip)) { Source = source });
            button.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(Button.ToolTip)) { Source = source });
        }
        if (source.Content is FrameworkElement content && MirrorPlayerGlyph(content) is { } glyph)
            button.Content = new Viewbox { Child = glyph, Stretch = Stretch.Uniform, IsHitTestVisible = false };
        else if (source.Content is not UIElement)
            button.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Button.Content)) { Source = source });

        button.Click += (_, e) =>
        {
            e.Handled = true;
            if (action is not null) action();
            else InvokePlayerButton(source);
        };
        return button;
    }

    private static FrameworkElement? MirrorPlayerGlyph(FrameworkElement source)
    {
        // Keep the real player geometry and live state. A WPF visual cannot
        // belong to both windows, so only its small vector tree is mirrored.
        FrameworkElement mirror;
        switch (source)
        {
            case ShapePath path:
                mirror = new ShapePath { Data = path.Data };
                break;
            case ShapeRectangle rectangle:
                mirror = new ShapeRectangle { RadiusX = rectangle.RadiusX, RadiusY = rectangle.RadiusY };
                break;
            case Grid grid:
                var group = new Grid();
                foreach (var child in grid.Children.OfType<FrameworkElement>())
                    if (MirrorPlayerGlyph(child) is { } shape) group.Children.Add(shape);
                if (group.Children.Count == 0) return null;
                mirror = group;
                break;
            case Canvas canvas:
                var drawing = new Canvas();
                foreach (var child in canvas.Children.OfType<FrameworkElement>())
                    if (MirrorPlayerGlyph(child) is { } vector)
                    {
                        Canvas.SetLeft(vector, Canvas.GetLeft(child));
                        Canvas.SetTop(vector, Canvas.GetTop(child));
                        drawing.Children.Add(vector);
                    }
                if (drawing.Children.Count == 0) return null;
                mirror = drawing;
                break;
            case Viewbox view when view.Child is FrameworkElement viewChild && MirrorPlayerGlyph(viewChild) is { } scaledGlyph:
                mirror = new Viewbox { Child = scaledGlyph, Stretch = view.Stretch, StretchDirection = view.StretchDirection };
                break;
            default:
                return null;
        }
        mirror.Width = source.Width;
        mirror.Height = source.Height;
        mirror.Margin = source.Margin;
        mirror.HorizontalAlignment = source.HorizontalAlignment;
        mirror.VerticalAlignment = source.VerticalAlignment;
        mirror.IsHitTestVisible = false;
        mirror.SetBinding(VisibilityProperty, new Binding(nameof(FrameworkElement.Visibility)) { Source = source });
        if (source is Shape original && mirror is Shape copy)
        {
            copy.Stretch = original.Stretch;
            copy.StrokeThickness = original.StrokeThickness;
            copy.StrokeStartLineCap = original.StrokeStartLineCap;
            copy.StrokeEndLineCap = original.StrokeEndLineCap;
            copy.StrokeLineJoin = original.StrokeLineJoin;
            copy.SetBinding(Shape.FillProperty, new Binding(nameof(Shape.Fill)) { Source = source });
            copy.SetBinding(Shape.StrokeProperty, new Binding(nameof(Shape.Stroke)) { Source = source });
        }
        return mirror;
    }

    private static void InvokePlayerButton(Button source)
    {
        if (source.IsEnabled)
            source.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, source));
    }

    private void ApplyResponsiveChrome(double width)
    {
        _layoutVolumeMode = _volumeControls.Mode;
        // Change hit sizes below the first media-button breakpoint, so making
        // the window larger cannot make an optional group disappear again.
        var compact = width < 250;
        _header.Height = compact ? 33 : 39;
        SetSize(_previous);
        SetSize(_rewind);
        SetSize(_play);
        SetSize(_forward);
        SetSize(_next);
        SetSize(_mute);
        SetSize(_return);
        _return.Margin = new Thickness(2, 0, compact ? 5 : 8, 0);

        static double Footprint(Button button) => button.Width + button.Margin.Left + button.Margin.Right;
        var usable = Math.Max(0, width - 2); // The video and overlay share the same inner 1 DIP inset.
        var playWidth = Footprint(_play);
        var jumpWidth = Footprint(_rewind) + Footprint(_forward);
        var mediaWidth = Footprint(_previous) + Footprint(_next);
        var returnWidth = Footprint(_return);
        var showJumps = usable >= playWidth + jumpWidth + 2 * (returnWidth + 5);
        var showMedia = showJumps && usable >= playWidth + jumpWidth + mediaWidth + 2 * (returnWidth + 16);
        var centered = playWidth + (showJumps ? jumpWidth : 0) + (showMedia ? mediaWidth : 0);
        var roomOnEitherSide = (usable - centered) / 2;
        var freeInline = roomOnEitherSide - returnWidth - Footprint(_mute) - 4;
        var showVolume = showMedia && roomOnEitherSide >= returnWidth + 28 && freeInline >= _volumeControls.MinimumInlineWidth;
        _volumeControls.ApplyLayout(showVolume, freeInline);
        _previous.Visibility = _next.Visibility = showMedia ? Visibility.Visible : Visibility.Collapsed;
        _rewind.Visibility = _forward.Visibility = showJumps ? Visibility.Visible : Visibility.Collapsed;
        _title.Visibility = roomOnEitherSide >= 58 ? Visibility.Visible : Visibility.Collapsed;

        void SetSize(Button button)
        {
            button.Width = ReferenceEquals(button, _play) ? (compact ? 32 : 36) : (compact ? 28 : 32);
            button.Height = compact ? 28 : 34;
            button.FontSize = compact ? 14 : 16;
            if (button.Content is Viewbox glyph)
                glyph.Width = glyph.Height = compact ? 18 : ReferenceEquals(button, _play) ? 22 : 21;
        }
    }

    private static void SetLabel(Button button, string label)
    {
        var message = LocalizationService.Get(label);
        button.ToolTip = message;
        AutomationProperties.SetName(button, message);
    }

    private void RefreshChrome()
    {
        if (_layoutVolumeMode != _volumeControls.Mode)
            ApplyResponsiveChrome(ActualWidth > 0 ? ActualWidth : Width);
        var pointerInside = GetWindowRect(_handle, out var bounds) && GetCursorPos(out var point) &&
                            point.X >= bounds.Left && point.X < bounds.Right &&
                            point.Y >= bounds.Top && point.Y < bounds.Bottom;
        // Observe the native video area as well as the WPF header; no
        // activation/focus is required just to make the controls appear.
        var now = Environment.TickCount64;
        _volumeControls.Refresh(now);
        if (pointerInside) _lastPointerInside = now;
        if (!IsActive && !_chromeOverlay.IsActive) _keyboardChrome = false;
        var show = pointerInside || _draggingHeader || _keyboardChrome || _header.IsMouseCaptureWithin || _volumeControls.Notice.IsMouseCaptureWithin ||
                   _lastPointerInside is { } seen && now - seen < ChromeHideDelayMs;
        SetChromeVisible(show);
    }

    private void ChromePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab)
        {
            _keyboardChrome = true;
            if (ReferenceEquals(sender, this))
            {
                SetChromeVisible(true);
                if (_chromeOverlay.IsVisible)
                {
                    _chromeOverlay.Activate();
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _return.Focus();
                    else _play.Focus();
                    e.Handled = true;
                }
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void SetChromeVisible(bool visible)
    {
        _header.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) _volumeControls.HideNotice();
        if (_closingFloatingVideo || !IsVisible || _handle == IntPtr.Zero || WindowState == WindowState.Minimized)
        {
            if (_chromeOverlay.IsVisible) _chromeOverlay.Hide();
            _volumeControls.HideNotice();
            return;
        }
        if (_chromeOverlay.IsVisible) return;

        // Size the new native layer before its first visible composition.
        _chromeOverlay.Opacity = 0;
        new WindowInteropHelper(_chromeOverlay).EnsureHandle();
        AlignChromeOverlay();
        _chromeOverlay.Show();
        AlignChromeOverlay();
        _chromeOverlay.Opacity = 1;
    }

    private void AlignChromeOverlay()
    {
        if (_chromeHandle == IntPtr.Zero || _handle == IntPtr.Zero || !GetClientRect(_handle, out var client))
            return;
        var origin = new PointNative();
        if (!ClientToScreen(_handle, ref origin)) return;
        var dpi = GetDpiForWindow(_handle);
        var scale = dpi == 0 ? 1d : dpi / 96d;
        var inset = Math.Max(1, (int)Math.Round(scale)); // Matches the video's 1 DIP margin.
        var width = client.Right - client.Left - 2 * inset;
        var height = client.Bottom - client.Top - 2 * inset;
        if (width < 1 || height < 1) return;
        var x = origin.X + inset;
        var y = origin.Y + inset;
        if (!GetWindowRect(_chromeHandle, out var current) ||
            current.Left != x || current.Top != y || current.Right - current.Left != width || current.Bottom - current.Top != height)
            SetWindowPos(_chromeHandle, IntPtr.Zero, x, y, width, height, 0x0014); // NOACTIVATE | NOZORDER
    }

    private IntPtr ChromeWindowProcedure(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Preserve the parent's top and side resize borders when the toolbar is visible.
        const int WmNcHitTest = 0x0084;
        if (message != WmNcHitTest || WindowState != WindowState.Normal ||
            !GetWindowRect(_handle, out var bounds) || !GetCursorPos(out var point))
            return IntPtr.Zero;
        var grip = Math.Max(6, (int)Math.Ceiling(6 * GetDpiForWindow(_handle) / 96d));
        if (point.Y >= bounds.Top + grip && point.Y < bounds.Bottom - grip &&
            point.X >= bounds.Left + grip && point.X < bounds.Right - grip)
            return IntPtr.Zero;
        handled = true;
        return new IntPtr(-1); // HTTRANSPARENT: let the underlying floating window handle resizing.
    }

    private void RestorePlacement()
    {
        var monitor = MonitorFromWindow(_mainHandle, 2);
        if (monitor == IntPtr.Zero) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var work = info.Work;
        var dpi = Math.Max(96u, GetDpiForWindow(_mainHandle));
        var width = Math.Min(work.Right - work.Left, (int)Math.Round(416 * dpi / 96d));
        var height = Math.Min(work.Bottom - work.Top, (int)Math.Round(274 * dpi / 96d));
        var left = work.Right - width - 20;
        var top = work.Bottom - height - 20;
        try
        {
            if (File.Exists(_placementFile) && new FileInfo(_placementFile).Length < 1024 &&
                JsonSerializer.Deserialize<int[]>(File.ReadAllText(_placementFile)) is { Length: 4 } saved &&
                saved.All(value => value is >= -100000 and <= 100000) &&
                saved[2] - saved[0] >= 218 && saved[3] - saved[1] >= 150)
            {
                var rect = new Bounds { Left = saved[0], Top = saved[1], Right = saved[2], Bottom = saved[3] };
                var savedMonitor = MonitorFromRect(ref rect, 0);
                if (savedMonitor != IntPtr.Zero && GetMonitorInfo(savedMonitor, ref info))
                {
                    work = info.Work;
                    left = rect.Left;
                    top = rect.Top;
                    width = Math.Min(work.Right - work.Left, rect.Right - rect.Left);
                    height = Math.Min(work.Bottom - work.Top, rect.Bottom - rect.Top);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }

        SetWindowPos(_handle, IntPtr.Zero, Math.Clamp(left, work.Left, work.Right - width),
            Math.Clamp(top, work.Top, work.Bottom - height), width, height, 0x0014); // NOACTIVATE | NOZORDER
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Bounds Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr handle, ref PointNative point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointNative point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Bounds rect, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after,
        int x, int y, int cx, int cy, uint flags);
}
