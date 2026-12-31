using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private const int StartupBarrierLayer = 10;
    private const int WindowCaptionLayer = 20;
    private readonly WindowClientArea ChromeClientArea;
    private readonly Grid StartupRoot;
    private readonly RowDefinition TitleRow;
    private readonly WindowTopBar TitleBar;
    private Button MaximizeButton => TitleBar.MaximizeButton;
    private Button WindowCloseCaption => TitleBar.WindowCloseCaption;
    private Button WindowMinimizeCaption => TitleBar.WindowMinimizeCaption;
    private StackPanel WindowCaptionButtons => TitleBar.WindowCaptionButtons;
    private FuseLogo WindowBrandLogo => TitleBar.WindowBrandLogo;
    private TextBlock WindowTitleText => TitleBar.WindowTitleText;
    private StartupScreen? _startupScreen;
    private UIElement? _startupRecoveryContent;
    private bool _loadingApplicationView;
    private object? _deferredWindowContent;

    static MainWindow()
    {
        // Keep the live outer tree while compiled XAML constructs its one
        // deferred application tree. No detach/reload of the intro or chrome.
        ContentProperty.OverrideMetadata(typeof(MainWindow),
            new FrameworkPropertyMetadata(null, null, CoerceBootstrapContent));
    }

    private static object CoerceBootstrapContent(DependencyObject owner, object proposed)
    {
        var main = (MainWindow)owner;
        if (!main._loadingApplicationView) return proposed;
        main._deferredWindowContent = proposed;
        return main.ChromeClientArea;
    }

    internal MainWindow(StartupVisualPalette palette)
    {
        ApplicationStartup.Diagnostic("MAIN_WINDOW_CTOR_BEGIN", "single_window=true minimal_shell=true");
        Title = "Fuze";
        Width = 1280; Height = 748; MinWidth = 640; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ShowActivated = true;
        Icon = palette.Icon;
        FontFamily = new FontFamily("Segoe UI");
        UseLayoutRounding = SnapsToDevicePixels = AllowDrop = true;
        SetResourceReference(BackgroundProperty, "BackgroundPrimaryShade006");
        SetResourceReference(ForegroundProperty, "TextPrimaryShade014");
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            NonClientFrameEdges = NonClientFrameEdges.None,
            UseAeroCaptionButtons = false
        });
        TitleBar = new WindowTopBar();
        TitleRow = new RowDefinition { Height = GridLength.Auto };
        StartupRoot = new Grid { Background = new SolidColorBrush(palette.Background) };
        StartupRoot.RowDefinitions.Add(TitleRow);
        StartupRoot.RowDefinitions.Add(new RowDefinition());
        StartupRoot.Children.Add(TitleBar);
        Panel.SetZIndex(TitleBar, WindowCaptionLayer);
        ChromeClientArea = new WindowClientArea { Child = StartupRoot };
        Content = ChromeClientArea;
        SecondaryWindowService.SetExempt(this, true);
        TitleBar.Loaded += TitleBar_OnLoaded;
        TitleBar.SizeChanged += TitleBar_OnSizeChanged;
        TitleBar.MouseLeftButtonDown += TitleBar_OnMouseLeftButtonDown;
        WindowMinimizeCaption.Click += MinimizeButton_OnClick;
        MaximizeButton.Click += MaximizeButton_OnClick;
        WindowCloseCaption.Click += CloseButton_OnClick;
        PreviewKeyDown += Window_OnPreviewKeyDown;
        DragOver += Window_OnDragOver; Drop += Window_OnDrop;
        SizeChanged += Window_OnSizeChanged; LocationChanged += Window_OnLocationChanged;
        StateChanged += Window_OnStateChanged; DpiChanged += Window_OnDpiChanged;
        Closing += Window_OnClosing;
        SourceInitialized += (_, _) =>
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            ApplyNativeWindowAppearance();
            ApplicationStartup.Diagnostic("STARTUP_FIRST_WINDOW_CREATED", $"hwnd={_windowHandle} instances=1 close_connected=true");
        };
        Loaded += (_, _) => _startupShellLoaded.TrySetResult();
        ContentRendered += (_, _) =>
        {
            _firstContentFrame.TrySetResult();
            ApplicationStartup.Diagnostic("STARTUP_SPLASH_CONTENT_RENDERED",
                $"hwnd={_windowHandle} same_window=true opaque=true legacy_loader=false");
        };
        ApplicationStartup.Diagnostic("MAIN_WINDOW_CTOR_END", "single_window=true application_xaml_deferred=true");
    }

    internal bool HasStartupPresentation => _startupScreen is not null &&
        ReferenceEquals(_startupScreen.Parent, StartupRoot);

    internal void PrepareStartupAnimation(StartupVisualPalette palette)
    {
        if (_startupScreen is not null) throw new InvalidOperationException("Introduction déjà préparée.");
        _startupScreen = new StartupScreen(palette) { DataContext = ApplicationStartup };
        Grid.SetRowSpan(_startupScreen, 2);
        Panel.SetZIndex(_startupScreen, StartupBarrierLayer);
        StartupRoot.Children.Add(_startupScreen);
        ApplicationStartup.Diagnostic("STARTUP_PRESENTATION_CREATED", "owner=MainWindow layer=StartupScreen instances=1");
    }

    internal async Task ShowStartupAsync()
    {
        ApplicationStartup.Cancellation.ThrowIfCancellationRequested();
        MainWindowReady = true; // Shell/chrome ready, not application Ready.
        ApplicationStartup.Diagnostic("STARTUP_FIRST_SHOW", $"hwnd={_windowHandle} state={WindowState} close_connected=true");
        Show();
        await _firstContentFrame.Task.WaitAsync(ApplicationStartup.Cancellation);
        await WaitForStartupHomeGeometryAsync(false, false, ApplicationStartup.Cancellation);
        _startupScreen!.AllowInitialLogoPresentation();
        _startupScreen.Focus();
    }

    internal void InitializeStartupView(SafeModeService safeMode, PlayerSession session, NavigationService navigation)
    {
        VerifyAccess();
        ApplicationStartup.Cancellation.ThrowIfCancellationRequested();
        _safeMode = safeMode; _navigationService = navigation;
        // Storage migration precedes this phase. Do not pin stores/paths to
        // the pre-migration root when constructing the early shell.
        _sessionStore = new SessionStore();
        _libraryHomeSnapshotStore = new LibraryHomeSnapshotStore();
        _themeSettings = (session.Theme ?? new ThemeSettings()).ValidatedCopy();
        _statisticsViewSettings = (session.StatisticsView ?? new()).ValidatedCopy();
        _textDisclosureSettings = session.TextDisclosure ?? new();
        _mediaRepository = MediaRepository.Shared;
        _backgroundTaskScheduler = BackgroundTaskScheduler.Shared;
        _playlistService = new(_mediaRepository);
        _smartPlaylistService = new(_mediaRepository, _backgroundTaskScheduler);
        _watchStateService = new(_mediaRepository);
        _mediaIdentityService = MediaIdentityService.Shared;
        _tmdbMetadataService = new(repository: _mediaRepository);
        DataContext = this;
        var started = System.Diagnostics.Stopwatch.StartNew();
        _loadingApplicationView = true;
        try { InitializeComponent(); }
        finally
        {
            _loadingApplicationView = false;
            // Replace the base DP value too: later coercion cannot expose the
            // application tree in place of the permanent window content.
            SetCurrentValue(ContentProperty, ChromeClientArea);
        }
        if (!ReferenceEquals(_deferredWindowContent, AppShell) || !ReferenceEquals(Content, ChromeClientArea))
            throw new InvalidOperationException("Le contenu différé n’a pas été attaché au shell unique.");
        _deferredWindowContent = null;
        Grid.SetRow(AppShell, 1);
        KeyboardNavigation.SetTabNavigation(AppShell, KeyboardNavigationMode.None);
        KeyboardNavigation.SetControlTabNavigation(AppShell, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(AppShell, KeyboardNavigationMode.None);
        AppShell.PreviewGotKeyboardFocus += (_, args) =>
        {
            if (_applicationStartupReady) return;
            args.Handled = true;
            _startupScreen?.Focus();
        };
        StartupRoot.Children.Insert(0, AppShell);
        ApplicationStartup.Diagnostic("STARTUP_APPLICATION_XAML_READY",
            $"duration_ms={started.ElapsedMilliseconds} hwnd={_windowHandle} root_preserved=true chrome_preserved=true");
    }

    internal void UpdateStartupPalette(StartupVisualPalette palette)
    {
        _startupScreen?.UpdatePalette(palette);
        Icon = palette.Icon;
    }

    internal async Task WaitUntilStartupRestoredAsync(CancellationToken cancellation)
    {
        if (WindowState != WindowState.Minimized) return;
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler changed = (_, _) => { if (WindowState != WindowState.Minimized) restored.TrySetResult(); };
        StateChanged += changed;
        try
        {
            changed(this, EventArgs.Empty);
            await restored.Task.WaitAsync(cancellation);
        }
        finally { StateChanged -= changed; }
    }

    internal async Task FinishStartupAsync(Func<Task> prepareReveal)
    {
        if (_startupScreen is not { } screen) throw new InvalidOperationException("Introduction intégrée indisponible.");
        await screen.FinishAsync(prepareReveal);
        ApplicationStartup.Cancellation.ThrowIfCancellationRequested();
        CommitStartupHomeInput();
        StartupRoot.Children.Remove(screen);
        _startupScreen = null;
        Keyboard.ClearFocus();
        ApplicationStartup.Diagnostic("STARTUP_SPLASH_REMOVED", $"hwnd={_windowHandle} same_window=true input_enabled=true");
    }

    internal void ShowStartupRecovery(UIElement content)
    {
        if (_startupRecoveryContent is not null) StartupRoot.Children.Remove(_startupRecoveryContent);
        if (AppShell is not null) { StartupRoot.Children.Remove(AppShell); AppShell = null!; }
        if (_startupScreen is not null) StartupRoot.Children.Remove(_startupScreen);
        _startupScreen = null;
        Grid.SetRow(content, 1);
        StartupRoot.Children.Add(content);
        _startupRecoveryContent = content;
        ApplicationStartup.Diagnostic("STARTUP_RECOVERY_IN_SHELL", $"hwnd={_windowHandle} same_window=true");
    }
}
