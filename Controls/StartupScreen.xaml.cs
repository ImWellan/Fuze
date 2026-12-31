using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FusePlayer.Services;
using FusePlayer.Models;

namespace FusePlayer.Controls;

public partial class StartupScreen : UserControl
{
    private sealed class AccentPresentation(Color color)
    {
        public SolidColorBrush Brush { get; } = new(color);
        private Color _target = color;

        public void Apply(Color next, bool animate)
        {
            if (_target == next && animate) return;
            var previous = Brush.Color;
            _target = next;
            Brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            Brush.Color = next;
            if (animate && previous != next)
                Brush.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(previous, next, TimeSpan.FromMilliseconds(240))
                    {
                        FillBehavior = FillBehavior.Stop,
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                    });
        }
    }

    private AccentPresentation? _accent;
    private TaskCompletionSource? _transition;
    private bool _loaded, _finishing;
    private bool? _motion;
    private bool _layoutReady;
    private bool _hostGeometryReady;
    private int _layoutGeneration;
    private Window? _owner;
    private TaskCompletionSource _brandingReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StartupVisualPalette _palette;

    internal StartupScreen(StartupVisualPalette palette)
    {
        _palette = palette;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("/Fuze;component/Themes/StartupChrome.xaml", UriKind.Relative) });
        ApplyPaletteResources();
        InitializeComponent();
        LocalizationService.ApplyToElement(this);
        Loaded += (_, _) =>
        {
            _loaded = true;
            if (DataContext is StartupCoordinator coordinator)
                coordinator.PropertyChanged += OnStateChanged;
            SystemParameters.StaticPropertyChanged += OnSystemSettingsChanged;
            _owner = Window.GetWindow(this);
            if (_owner is not null) _owner.DpiChanged += OnOwnerDpiChanged;
            QueueStablePresentation();
            UpdatePresentation();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            if (DataContext is StartupCoordinator coordinator)
                coordinator.PropertyChanged -= OnStateChanged;
            SystemParameters.StaticPropertyChanged -= OnSystemSettingsChanged;
            if (_owner is not null) _owner.DpiChanged -= OnOwnerDpiChanged;
            _owner = null;
            _layoutGeneration++;
            StopMotion();
            _motion = null;
            _transition?.TrySetResult();
            _brandingReady.TrySetCanceled();
        };
        SizeChanged += (_, _) => QueueStablePresentation();
    }

    private void ApplyPaletteResources()
    {
        static SolidColorBrush Frozen(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
        Resources["VideoSurface"] = Frozen(_palette.Background);
        Resources["TextOnImage"] = Frozen(_palette.Foreground);
        Resources["IconAccentBrush"] = Frozen(_palette.Accent);
        Resources["MenuItemHoverBackground"] = Frozen(_palette.Hover);
        Resources["StartupHoverForeground"] = Frozen(_palette.HoverForeground);
        Resources["ButtonDangerBackground"] = Frozen(_palette.Danger);
        Resources["StartupDangerForeground"] = Frozen(_palette.DangerForeground);
        Resources["FuseWindowTitleBarMinHeight"] = _palette.CaptionHeight;
        Resources["CornerShape003"] = _palette.Corner;
    }

    internal void UpdatePalette(StartupVisualPalette palette)
    {
        Dispatcher.VerifyAccess();
        _palette = palette;
        ApplyPaletteResources();
        UpdatePresentation();
    }

    private void OnOwnerDpiChanged(object sender, DpiChangedEventArgs e) => QueueStablePresentation();
    internal void AllowInitialLogoPresentation()
    {
        Dispatcher.VerifyAccess();
        _hostGeometryReady = true;
        QueueStablePresentation();
    }
    private void QueueStablePresentation()
    {
        if (!_loaded || Dispatcher.HasShutdownStarted) return;
        if (!_layoutReady) BrandLogo.Visibility = Visibility.Hidden;
        if (_brandingReady.Task.IsCompleted)
            _brandingReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = ++_layoutGeneration;
        // Measure/Arrange (including initial window state and per-monitor DPI)
        // finishes before the first significant logo frame. No physical offsets.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_loaded || generation != _layoutGeneration || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (!_loaded || generation != _layoutGeneration ||
                    !_hostGeometryReady ||
                    DataContext is not StartupCoordinator { VisualsReady: true, IsClosing: false } state ||
                    ActualWidth <= 0 || ActualHeight <= 0 || BrandLogo.ActualWidth <= 0) return;
                _layoutReady = true;
                BrandLogo.Visibility = Visibility.Visible;
                UpdatePresentation();
                _brandingReady.TrySetResult();
                var dpi = VisualTreeHelper.GetDpi(this);
                var center = BrandLogo.TranslatePoint(new Point(BrandLogo.ActualWidth / 2, BrandLogo.ActualHeight / 2), this);
                state.Diagnostic("STARTUP_BRAND_GEOMETRY_READY",
                    $"width={ActualWidth:F2} height={ActualHeight:F2} center={center} dpi_x={dpi.DpiScaleX:F2} dpi_y={dpi.DpiScaleY:F2}");
            }));
        }));
    }

    private bool MotionAllowed => SystemParameters.ClientAreaAnimation &&
        !SystemParameters.HighContrast && !_palette.ReducedMotion;
    private void OnSystemSettingsChanged(object? sender, PropertyChangedEventArgs e) =>
        Dispatcher.InvokeAsync(UpdatePresentation);
    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => OnStateChanged(sender, e)));
            return;
        }
        if (e.PropertyName == nameof(StartupCoordinator.IsClosing))
        {
            AcknowledgeClose();
            return;
        }
        if (e.PropertyName == nameof(StartupCoordinator.VisualsReady)) QueueStablePresentation();
        if (e.PropertyName is nameof(StartupCoordinator.HasFailed) or nameof(StartupCoordinator.IsSlow))
            UpdatePresentation();
    }
    internal void AcknowledgeClose()
    {
        Dispatcher.VerifyAccess();
        CloseButton.IsEnabled = false;
        StartupMessage.Text = LocalizationService.Get("Fermeture de Fuze…");
        StartupMessage.Visibility = Visibility.Visible;
        StopMotion();
        _transition?.TrySetResult();
        _brandingReady.TrySetCanceled();
    }
    private void StopMotion()
    {
        EnergySweep.BeginAnimation(TranslateTransform.XProperty, null);
        OfficialLogo.BeginAnimation(FuseLogo.ArrowOpacityProperty, null);
        BrandLogo.BeginAnimation(OpacityProperty, null);
        LogoAccent.BeginAnimation(OpacityProperty, null);
        LogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        LogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        BrandContent.BeginAnimation(OpacityProperty, null);
    }
    private void UpdatePresentation()
    {
        if (!_loaded) return;
        var state = DataContext as StartupCoordinator;
        var failed = state?.HasFailed == true;
        // In an error state the controls, not the decorative logo, own the
        // available height. Keep every recovery action reachable at small DPI
        // independent window sizes using the existing scrollable action area.
        var recovery = failed || state?.IsSlow == true;
        BrandLogo.Width = BrandLogo.Height = recovery ? 96 : 216;
        BrandContent.RowDefinitions[0].Height = recovery ? new GridLength(16) : new GridLength(1, GridUnitType.Star);
        FailureActions.Visibility = recovery ? Visibility.Visible : Visibility.Collapsed;
        StartupMessage.Visibility = failed || state?.IsSlow == true ? Visibility.Visible : Visibility.Hidden;
        if (!_layoutReady || state?.VisualsReady != true || state.IsClosing) return;
        OpaqueSurface.SetResourceReference(Panel.BackgroundProperty, "VideoSurface");
        StartupMessage.SetResourceReference(ForegroundProperty, "TextOnImage");
        var color = _palette.Accent;
        _accent ??= new AccentPresentation(color);
        _accent.Apply(color, MotionAllowed && !failed);
        OfficialLogo.ArrowBrush = _accent.Brush;
        LogoAccent.Background = EnergyColor.Background = _accent.Brush;
        if (failed)
        {
            StopMotion();
            BrandLogo.Opacity = OfficialLogo.ArrowOpacity = BrandContent.Opacity = 1;
            _transition?.TrySetResult();
            CloseButton.Focus();
            return;
        }
        var motion = MotionAllowed;
        BrandLogo.SetCurrentValue(OpacityProperty, 1d);
        if (_motion == motion) return; // Theme/accent changes never restart the loop.
        _motion = motion;
        StopMotion();
        BrandLogo.Opacity = 1;
        if (motion && !_finishing)
        {
            if ((state?.Elapsed.TotalMilliseconds ?? 0) < 280)
                BrandLogo.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)));
            StartLoop(EnergySweep, TranslateTransform.XProperty,
                new DoubleAnimation(-1.1, 1.15, TimeSpan.FromSeconds(2.6))
                { RepeatBehavior = RepeatBehavior.Forever }, 2.6);
            StartLoop(OfficialLogo, FuseLogo.ArrowOpacityProperty,
                new DoubleAnimation(0.42, 0.53, TimeSpan.FromSeconds(2.6))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }, 5.2);
        }
        else
        {
            OfficialLogo.ArrowOpacity = 0.8;
            EnergySweep.X = 2; // Static identity, no spinner in reduced motion.
            _transition?.TrySetResult();
        }
    }

    private void StartLoop(DependencyObject target, DependencyProperty property,
        DoubleAnimation animation, double cycleSeconds)
    {
        var clock = animation.CreateClock();
        if (target is Animatable animatable) animatable.ApplyAnimationClock(property, clock);
        else if (target is UIElement element) element.ApplyAnimationClock(property, clock);
        // Size/DPI/theme changes resume the same traversal, without a reset.
        var elapsed = (DataContext as StartupCoordinator)?.Elapsed.TotalSeconds ?? 0;
        clock.Controller?.SeekAlignedToLastTick(TimeSpan.FromSeconds(elapsed % cycleSeconds), TimeSeekOrigin.BeginTime);
    }

    private async Task AnimateAsync(DependencyObject target, DependencyProperty property,
        double from, double to, int milliseconds)
    {
        if (!_loaded || (DataContext as StartupCoordinator) is { HasFailed: true } or { IsClosing: true }) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _transition = done;
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } };
        animation.Completed += (_, _) => done.TrySetResult();
        if (target is Animatable animatable) animatable.BeginAnimation(property, animation);
        else if (target is UIElement element) element.BeginAnimation(property, animation);
        await done.Task;
        _transition = null;
    }

    internal async Task FinishAsync(Func<Task>? prepareReveal = null)
    {
        if (_finishing || DataContext is not StartupCoordinator state || state.IsClosing) return;
        await _brandingReady.Task.WaitAsync(state.Cancellation);
        if (!MotionAllowed || state.IsClosing)
        {
            if (prepareReveal is not null) await prepareReveal();
            return;
        }
        _finishing = true;
        // Finish the current traversal from its actual position, without
        // waiting for another multi-second loop or resetting the light.
        var sweep = EnergySweep.X;
        OfficialLogo.BeginAnimation(FuseLogo.ArrowOpacityProperty,
            new DoubleAnimation(OfficialLogo.ArrowOpacity, 1, TimeSpan.FromMilliseconds(180)));
        LogoAccent.BeginAnimation(OpacityProperty,
            new DoubleAnimation(LogoAccent.Opacity, 0.38, TimeSpan.FromMilliseconds(180)));
        await AnimateAsync(EnergySweep, TranslateTransform.XProperty, sweep, 1.15, 180);
        if (!_loaded || state.HasFailed || state.IsClosing) return;
        // Keep the illuminated logo visible while the owner confirms the real
        // final frame. Never do potentially asynchronous layout work after fade.
        if (prepareReveal is not null) await prepareReveal();
        state.Cancellation.ThrowIfCancellationRequested();
        if (!MotionAllowed) return;
        LogoScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, 0.985, TimeSpan.FromMilliseconds(140)));
        LogoScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, 0.985, TimeSpan.FromMilliseconds(140)));
        // The opaque background is NEVER animated or made transparent.
        await AnimateAsync(BrandContent, OpacityProperty, 1, 0, 140);
    }
    private void Close_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Window.GetWindow(this)?.Close();
    }
    private void Retry_OnClick(object sender, RoutedEventArgs e) => ((App)Application.Current).RestartStartup(safeMode: false);
    private void SafeMode_OnClick(object sender, RoutedEventArgs e) => ((App)Application.Current).RestartStartup(safeMode: true);
    private async void OpenDiagnostic_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is StartupCoordinator coordinator && await StartupRecoveryActions.OpenDiagnosticAsync(coordinator) is { } message)
            StartupMessage.Text = LocalizationService.Get(message);
    }
    private async void CopyDiagnostic_OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is StartupCoordinator coordinator && await StartupRecoveryActions.CopyDiagnosticAsync(coordinator) is { } message)
            StartupMessage.Text = LocalizationService.Get(message);
    }
}
