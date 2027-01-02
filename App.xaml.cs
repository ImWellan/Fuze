using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FusePlayer.Services;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace FusePlayer;

public partial class App : Application
{
    public static bool ToolTipsEnabled { get; set; } = true;
    public static bool ApplicationToolTipsEnabled { get; set; } = true;
    public static bool PlayerToolTipsEnabled { get; set; } = true;

    // Une association de fichier démarre souvent un nouveau processus même
    // lorsque Fuze est déjà ouvert. Le mutex et le canal nommé redirigent alors
    // la demande vers la fenêtre existante, y compris lorsqu'elle est réduite.
    private const string SingleInstanceMutexName = "Local\\FuzePlayer.Followed.SingleInstance";
    private const string OpenRequestPipeName = "FuzePlayer.Followed.OpenRequest";
    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _openRequestCancellation;
    private Task? _openRequestServerTask;
    private ToolTip? _activeToolTip;
    private SafeModeService _safeMode = null!;
    private string? _restartArgument;

    internal void RelaunchAfterLanguageChange() => _restartArgument = string.Empty;

    internal SafeModeService SafeMode => _safeMode;

    internal void RestartNormally()
    {
        if (new SessionStore().HasUnreadableCurrentConfiguration())
        {
            FusePlayer.Services.SecondaryWindowService.ShowMessage("La configuration actuelle est illisible. " +
                            "Restaurez une sauvegarde ou enregistrez des paramètres valides avant de redémarrer normalement.",
                "Récupération de Fuze", MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }
        _safeMode.RequestNormalRestart();
        _restartArgument = "--normal-recovery";
        Shutdown();
    }

    private void RestartSafely()
    {
        _restartArgument = "--safe-mode";
        Shutdown();
    }

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    internal StartupCoordinator StartupCoordinator { get; } = new();

    private MainWindow? _startingMainWindow;
    private bool _startupCloseHandled;
    private bool _interactiveWindowRevealed;
    private int _startupShutdownQueued;
    private bool _startupRestartRequested;

    internal async void RestartStartup(bool safeMode)
    {
        if (_startupRestartRequested || StartupCoordinator.IsClosing) return;
        _startupRestartRequested = true;
        try
        {
            await StartupCoordinator.DiagnosticTask;
            if (!safeMode && _safeMode is not null) await Task.Run(_safeMode.RequestNormalRestart);
            _restartArgument = safeMode ? "--safe-mode" : "--normal-recovery";
            RequestStartupClose();
        }
        catch (Exception error)
        {
            _startupRestartRequested = false;
            StartupCoordinator.Diagnostic("STARTUP_RESTART_REQUEST_FAILED", error.ToString());
        }
    }

    internal void RequestStartupClose()
    {
        StartupCoordinator.RequestClose("startup_window");
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _startupShutdownQueued, 1) != 0) return;
        // Always post, including when already on UI: never call Close twice
        // from inside Window.Closing or re-enter its native destruction path.
        Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (_startupCloseHandled) return;
            _startupCloseHandled = true;
            StartupCoordinator.ShutdownStarted();
            Shutdown();
        }));
    }

    internal async Task CommitStartupRevealAsync(MainWindow main)
    {
        StartupCoordinator.Cancellation.ThrowIfCancellationRequested();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        await ValidateHomeRevealGeometryAsync(main);
        await main.FinishStartupAsync(async () =>
        {
            await ValidateHomeRevealGeometryAsync(main);
            await main.PrepareStartupFullscreenAsync(StartupCoordinator.Cancellation);
            await main.ConfirmActivatedStartupFrameAsync(StartupCoordinator.Cancellation);
        });
        _interactiveWindowRevealed = true;
        StartupCoordinator.Diagnostic("HOME_VISIBLE",
            $"WindowState={main.WindowState} fullscreen={main.IsApplicationFullscreen} maximization_fallback={_startupMaximizationFallback} same_window=true frame_ready=true input_enabled=true");
        _startingMainWindow = null;
        var mobileStartupCancellation = StartupCoordinator.Cancellation;
        _ = Task.Run(() => FuzeMobileApi.RestoreAccessAsync(mobileStartupCancellation), mobileStartupCancellation);
    }

    private void ScrollBarContextMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            LocalizationService.ApplyToMenuHierarchy(menu);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
#if FUZE_WINDOWS_SETUP
        if (SetupTaskbarPin.Configure(e.Args)) return;
#endif
        if (!TryAcquireSingleInstance(e.Args)) { Shutdown(); return; }
        TextEditingMenuAppearance.Initialize();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        InstallStartupExceptionSafetyNet();
        var startup = StartupCoordinator;
        var token = startup.Cancellation;
        try
        {
            // One dispatcher owns ALL WPF resources; IO/SQL run off-thread.
            var early = await startup.RunPhaseAsync(StartupPhaseCatalog.Preferences,
                ct => Task.Run(() => new SessionStore().LoadStartupThemeAsync(ct), ct),
                (error, ct) => Task.FromResult((new ThemeSettings(), "unavailable_defaults", (string?)null)));
            LocalizationService.SetLanguage(early.Item3);
            await startup.RunPhaseAsync(StartupPhaseCatalog.Theme, ct =>
            {
                ThemeService.Apply(early.Item1, diagnostics: false);
                FuseBrandingService.Initialize();
                return Task.CompletedTask;
            }, (error, ct) => { ThemeService.Apply(new ThemeSettings(), diagnostics: false); return Task.CompletedTask; });
            startup.SetContext("theme.accent", ThemeService.Current.Effective.Accent);
            startup.SetContext("theme.preference_source", early.Item2);
            startup.SetContext("theme.state", "ready");
            startup.PrepareVisuals(early.Item2);
            var initialWindow = await startup.RunPhaseAsync(StartupPhaseCatalog.Placement,
                ct => Task.Run(InitialWindowPlacement.Load, ct),
                (error, ct) => Task.FromResult<InitialWindowState?>(null));
            SecondaryWindowService.Initialize();
            FloatingSurfaceDpiService.Initialize();
            InputFocusService.Initialize();
            EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent,
                new ToolTipEventHandler(ToolTip_OnOpening), true);
            EventManager.RegisterClassHandler(typeof(Button), UIElement.MouseLeaveEvent,
                new MouseEventHandler(ToolTipOwner_OnMouseLeave), true);
            var mainWindow = await startup.RunPhaseAsync(StartupPhaseCatalog.Shell,
                ct => Task.FromResult(new MainWindow(StartupVisualPalette.Capture())));
            _startingMainWindow = mainWindow;
            MainWindow = mainWindow;
            mainWindow.Closed += (_, _) => { if (startup.IsClosing) Shutdown(); };
            await startup.RunPhaseAsync(StartupPhaseCatalog.Bounds, ct =>
            {
                InitialWindowPlacement.Restore(mainWindow, initialWindow);
                return Task.CompletedTask;
            });
            await startup.RunPhaseAsync(StartupPhaseCatalog.Chrome, ct =>
            {
                FuseBrandingService.Apply(mainWindow);
                return Task.CompletedTask;
            });
            await startup.RunPhaseAsync(StartupPhaseCatalog.Splash, ct =>
            {
                mainWindow.PrepareStartupAnimation(StartupVisualPalette.Capture());
                return Task.CompletedTask;
            });
            await startup.RunPhaseAsync(StartupPhaseCatalog.Show, ct => mainWindow.ShowStartupAsync());

            var explicitSafe = e.Args.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase);
            if (explicitSafe) startup.SkipPhase(StartupPhaseCatalog.Storage, "Mode sécurisé : aucune migration de stockage.");
            else await startup.RunPhaseAsync(StartupPhaseCatalog.Storage,
                ct => Task.Run(StorageRootService.CompletePendingMigration, ct).WaitAsync(ct));
            startup.EnableDiagnostics();
            startup.BeginFinalValidation(Dispatcher);
            startup.Phase(ApplicationStartupState.LoadingCriticalServices, "Préparation des services essentiels…");
            _safeMode = await startup.RunPhaseAsync(StartupPhaseCatalog.RecoveryState, async ct =>
            {
                var service = new SafeModeService();
                var checks = explicitSafe ? null : await Task.Run(() =>
                    FuzeCatalogDatabase.HasInterruptedMigration() ? "Migration du catalogue interrompue." :
                    SafeModeService.FindInterruptedCriticalOperation(), ct).WaitAsync(ct);
                await Task.Run(() => service.BeginStartup(explicitSafe, checks,
                    requestedNormal: e.Args.Contains("--normal-recovery", StringComparer.OrdinalIgnoreCase)), ct);
                return service;
            }, (error, ct) =>
            {
                var service = new SafeModeService();
                service.BeginEphemeralSafeMode("L’état local du démarrage est indisponible. " + error.Message);
                return Task.FromResult(service);
            });
            startup.SetContext("recovery.safe_mode", _safeMode.IsSafeMode);
            startup.SetContext("recovery.previous_failures", _safeMode.ConsecutiveFailures);
            if (_safeMode.IsSafeMode) { await ShowSafeStartupAsync(_safeMode.Reason); return; }
            await CaptureStartupFileContextAsync(token);
            FuzeCatalogDatabase.SkipDataBackfillForRecovery = false;
            var preparedSession = await startup.RunPhaseAsync<PlayerSession?>(StartupPhaseCatalog.Session,
                async ct => await Task.Run(() => new SessionStore().LoadForStartup(), ct),
                (error, ct) => Task.FromResult<PlayerSession?>(null));
            if (preparedSession is null)
            {
                _safeMode.EnterSafeModeAfterPreferenceReadFailure("Les préférences ne sont pas lisibles. Leur original est conservé.");
                await ShowSafeStartupAsync(_safeMode.Reason);
                return;
            }
            startup.SetContext("preferences.state", "validated");
            await startup.RunPhaseAsync(StartupPhaseCatalog.Database, ct => Task.Run(() =>
            {
                using var connection = FuzeCatalogDatabase.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                if (Convert.ToInt64(command.ExecuteScalar()) != 1) throw new InvalidDataException("Le catalogue Fuze ne répond pas.");
                command.CommandText = "PRAGMA user_version";
                startup.SetContext("db.schema", command.ExecuteScalar());
                startup.SetContext("db.schema_backup", FuzeCatalogDatabase.LastSchemaBackupPath ?? "not required");
                startup.SetContext("db.state", "open; SELECT 1 OK; WAL enabled");
                startup.SetContext("db.thread", Environment.CurrentManagedThreadId);
            }, ct).WaitAsync(ct));
            startup.Phase(ApplicationStartupState.LoadingUserData, "Chargement des préférences et de la navigation…");
            var navigation = await startup.RunPhaseAsync(StartupPhaseCatalog.Navigation,
                ct => Task.Run(() => new NavigationService(retentionDays: preparedSession.NavigationHistoryRetentionDays), ct),
                (error, ct) => Task.Run(() => new NavigationService(temporary: true,
                    retentionDays: preparedSession.NavigationHistoryRetentionDays), ct));
            if (navigation.StartupRecoveryDescription is { } navRecovery)
                await startup.RecordRecoveryAsync(StartupPhaseCatalog.Get(StartupPhaseCatalog.Navigation),
                    new InvalidDataException(navRecovery), "Historique restauré depuis sa sauvegarde ou temporairement en lecture seule ; sources préservées.");
            startup.SetContext("navigation.state", navigation.StartupRecoveryDescription is null ? "ready" : "recovered");
            var host = startup.RunPhaseAsync(StartupPhaseCatalog.Host,
                async ct => { if (!await LibraryHostStartupClient.EnsureAsync(ct)) throw new IOException("Le moteur de médiathèque local est indisponible ; le catalogue local reste accessible."); },
                (error, ct) => Task.CompletedTask);
            var display = startup.RunPhaseAsync(StartupPhaseCatalog.Display,
                ct => DisplayRefreshService.Shared.RecoverAsync().WaitAsync(ct),
                (error, ct) => Task.CompletedTask);
            var repository = startup.RunPhaseAsync(StartupPhaseCatalog.Repository, ct => Task.Run(() =>
            {
                MediaRepository.Shared.LoadSessionMediaState(preparedSession, allowMigration: true, failOnError: true);
                SeriesOrganizationStore.Load();
                EpisodeLinkStore.Load();
                SeriesOrganizationDetailsStore.Load();
                startup.SetContext("repository.state", "loaded");
                startup.SetContext("watch_state.state", "loaded");
            }, ct).WaitAsync(ct));
            await Task.WhenAll(host, display, repository);
            token.ThrowIfCancellationRequested();
            startup.CriticalDataReady = true;
            ThemeService.Apply(preparedSession.Theme ?? new ThemeSettings());
            mainWindow.UpdateStartupPalette(StartupVisualPalette.Capture());
            // The same window is already visible and responsive. No second
            // Window, HWND, Show, placement restoration or native cloak.
            await startup.RunPhaseAsync(StartupPhaseCatalog.Content, ct =>
            {
                mainWindow.InitializeStartupView(_safeMode, preparedSession, navigation);
                mainWindow.InitializeStartupContent(preparedSession);
                mainWindow.PrepareShellForInteraction();
                return Task.CompletedTask;
            });
            StartOpenRequestServer(mainWindow);
            await mainWindow.StartupShellLoaded.WaitAsync(token);
            await PrepareMaximizedHomeAsync(mainWindow, requireHome: false);
            await mainWindow.InitializeApplicationAsync();
            if (!startup.IsClosing) FuzeGuestOfflineSync.Start();
        }
        catch (OperationCanceledException) when (startup.IsClosing || startup.HasFailed) { }
        catch (Exception error)
        {
            if (Dispatcher.HasShutdownStarted || startup.IsClosing) return;
            _safeMode?.MarkFailure(error);
            startup.Fail(error);
            EnsureStartupFailureSurface(error);
        }
    }

    private void InstallStartupExceptionSafetyNet()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            if (StartupCoordinator.IsInteractive || StartupCoordinator.IsClosing) return;
            args.Handled = true;
            _safeMode?.MarkFailure(args.Exception);
            StartupCoordinator.Fail(args.Exception);
            EnsureStartupFailureSurface(args.Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            if (StartupCoordinator.IsInteractive || StartupCoordinator.IsClosing) return;
            args.SetObserved();
            if (StartupCoordinator.HasFailed)
            { StartupCoordinator.Diagnostic("STARTUP_FAILURE_TASK_OBSERVED", args.Exception.ToString()); return; }
            var task = StartupCoordinator.RecordRecoveryAsync(StartupPhaseCatalog.Get(StartupPhaseCatalog.Secondary),
                args.Exception, "Tâche secondaire interrompue ; initialisation critique indépendante.");
            StartupCoordinator.ObserveDiagnosticTask(task);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error && !StartupCoordinator.IsInteractive)
            {
                _safeMode?.MarkFailure(error);
                StartupCoordinator.SaveTerminatingDiagnostic(error);
            }
        };
    }

    private Task CaptureStartupFileContextAsync(CancellationToken cancellation) => Task.Run(() =>
    {
        foreach (var (key, path) in new[]
        {
            ("storage", StorageRootService.Root), ("db", FuzeCatalogDatabase.DatabasePath),
            ("preferences", Path.Combine(StorageRootService.Root, "session.json")),
            ("navigation", Path.Combine(StorageRootService.Root, "navigation-history.json"))
        })
        {
            StartupCoordinator.SetContext(key + ".path", path);
            try
            {
                var file = new FileInfo(path);
                StartupCoordinator.SetContext(key + ".file", file.Exists
                    ? $"exists=true bytes={file.Length} modified_utc={file.LastWriteTimeUtc:O} attributes={file.Attributes}" : "absent or directory");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { StartupCoordinator.SetContext(key + ".permissions", error.ToString()); }
        }
    }, cancellation);

    private async Task ShowSafeStartupAsync(string reason)
    {
        foreach (var phase in new[] { StartupPhaseCatalog.Database, StartupPhaseCatalog.Repository,
            StartupPhaseCatalog.Navigation, StartupPhaseCatalog.Host, StartupPhaseCatalog.Display,
            StartupPhaseCatalog.Content,
            StartupPhaseCatalog.HomeWindow,
            StartupPhaseCatalog.Menus, StartupPhaseCatalog.Home, StartupPhaseCatalog.Services, StartupPhaseCatalog.Frame })
            StartupCoordinator.SkipPhase(phase, "Démarrage sécurisé : module volontairement suspendu.");
        if (_startingMainWindow is not { } shell)
            throw new InvalidOperationException("Shell minimal de récupération indisponible.");
        shell.ShowStartupRecovery(new StartupRecoveryView(StartupCoordinator, reason));
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        StartupCoordinator.Phase(ApplicationStartupState.Ready, "Fuze est prêt en mode sécurisé.");
        StartupCoordinator.Release(recoveryOnly: true);
        await StartupCoordinator.CompleteTelemetryAsync(safeMode: true);
        await Task.Run(() => _safeMode.MarkValidated());
    }

    private void EnsureStartupFailureSurface(Exception error)
    {
        if (_startingMainWindow is { IsVisible: true, HasStartupPresentation: true }) return;
        try
        {
            if (_startingMainWindow is not { } shell) throw new InvalidOperationException("Shell indisponible.");
            shell.ShowStartupRecovery(new StartupRecoveryView(StartupCoordinator,
                StartupCoordinator.FailureSummary + "\n" + StartupCoordinator.DiagnosticId));
            if (!shell.IsVisible) shell.Show();
        }
        catch (Exception recoveryError)
        {
            StartupCoordinator.Diagnostic("STARTUP_SHELL_RECOVERY_FAILED", recoveryError.ToString());
            ShowEmergencyRecoveryWindow(error);
        }
    }

    private void ShowEmergencyRecoveryWindow(Exception error)
    {
        // No repository, backup service, scheduler or migration dependency.
        try
        {
            var window = new StartupRecoveryWindow(StartupCoordinator,
                StartupCoordinator.FailureSummary + "\n" + StartupCoordinator.DiagnosticId);
            MainWindow = window;
            window.Show();
        }
        catch (Exception recoveryError) when (recoveryError is not OutOfMemoryException)
        {
            // A missing secondary style/logo must not also break the last
            // escape route. Native caption/X; no Fuse XAML/theme resources.
            StartupCoordinator.Diagnostic("STARTUP_MINIMAL_SHELL", $"original={error} recovery={recoveryError}");
            var panel = new StackPanel { Margin = new Thickness(24) };
            panel.Children.Add(new TextBlock
            {
                Style = new Style(typeof(TextBlock)),
                TextWrapping = TextWrapping.Wrap,
                Text = LocalizationService.Get("Fuze n’a pas pu terminer son démarrage.") + "\n" + LocalizationService.Get(StartupCoordinator.FailurePhaseLabel) +
                    "\n" + LocalizationService.Format("Diagnostic : {0}", StartupCoordinator.DiagnosticId) + "\n" + LocalizationService.Get("Vos données sont conservées.")
            });
            var diagnostic = new Button { Style = new Style(typeof(Button)), Content = LocalizationService.Get("Ouvrir le diagnostic"), Margin = new Thickness(0, 16, 0, 8) };
            diagnostic.Click += async (_, _) =>
            {
                try { await StartupRecoveryActions.OpenDiagnosticAsync(StartupCoordinator); }
                catch (Exception openError) { StartupCoordinator.Diagnostic("STARTUP_DIAGNOSTIC_OPEN_FAILED", openError.ToString()); }
            };
            panel.Children.Add(diagnostic);
            var close = new Button { Style = new Style(typeof(Button)), Content = LocalizationService.Get("Fermer Fuze") };
            close.Click += (_, _) => RequestStartupClose();
            panel.Children.Add(close);
            var minimal = new Window
            {
                Style = new Style(typeof(Window)),
                Title = LocalizationService.Get("Fuze — Diagnostic de démarrage"),
                Width = 640,
                Height = 360,
                MinWidth = 320,
                MinHeight = 240,
                Background = SystemColors.WindowBrush,
                Foreground = SystemColors.WindowTextBrush,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
            };
            minimal.Closing += (_, _) => RequestStartupClose();
            SecondaryWindowService.SetExempt(minimal, true);
            MainWindow = minimal;
            minimal.Show();
        }
    }

    private bool TryAcquireSingleInstance(string[] arguments)
    {
        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName,
                out var createdNew);
            if (createdNew)
                return true;

            ForwardOpenRequest(arguments);
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Si Windows refuse le mutex (profil itinérant ou politique
            // restrictive), il vaut mieux laisser Fuze démarrer que bloquer
            // complètement l'ouverture d'un média.
            return true;
        }
    }

    private static void ForwardOpenRequest(IEnumerable<string> arguments)
    {
        var payload = JsonSerializer.Serialize(arguments.ToArray());

        // L'instance principale peut encore construire sa fenêtre lorsque
        // l'Explorateur lance rapidement une seconde association de fichier.
        // Un seul délai de 1,5 s faisait alors disparaître silencieusement la
        // demande. Plusieurs tentatives courtes laissent le serveur apparaître
        // sans bloquer durablement le processus secondaire.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", OpenRequestPipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                client.Connect(1200);
                using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };
                writer.Write(payload);
                return;
            }
            catch (IOException)
            {
                // Le serveur peut être en train de se créer ou de recréer son
                // canal après une ouverture précédente.
            }
            catch (TimeoutException)
            {
                // Retenter plutôt que perdre l'ouverture demandée.
            }

            if (attempt < 7)
                Thread.Sleep(250);
        }
    }

    private void StartOpenRequestServer(MainWindow mainWindow)
    {
        _openRequestCancellation = new CancellationTokenSource();
        var cancellationToken = _openRequestCancellation.Token;
        _openRequestServerTask = RunOpenRequestServerAsync(mainWindow,
            cancellationToken);
    }

    // The pipe listener is an asynchronous wait, not a resource-intensive job:
    // keeping it outside the worker queue avoids occupying a slot forever.
    private static async Task RunOpenRequestServerAsync(MainWindow mainWindow,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    OpenRequestPipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, false,
                    1024, leaveOpen: true);
                var payload = await reader.ReadToEndAsync(cancellationToken)
                    .ConfigureAwait(false);
                var locations = JsonSerializer.Deserialize<string[]>(payload) ?? [];
                await mainWindow.Dispatcher.InvokeAsync(
                    () => mainWindow.HandleExternalOpenRequest(locations),
                    DispatcherPriority.Normal,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                // Recreate the listener after a disconnected client.
            }
            catch (JsonException)
            {
                // A malformed request cannot stop the primary instance.
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StartupCoordinator.RequestClose("application_exit");
        FuzeGuestOfflineSync.Stop();
        DeviceTransferHistory.FlushOnExit();

        StartupCoordinator.Dispose();
        InputFocusService.Shutdown();
        // Application.Shutdown can bypass cancellation of Window.Closing.
        // Give an in-flight restoration a bounded opportunity to finish;
        // its durable record remains available if the driver does not answer.
        try
        {
            // No playback can start before Ready. An early exit leaves an
            // interrupted display recovery's durable record for next launch;
            // it must not block the UI waiting for nonessential startup work.
            if (_interactiveWindowRevealed && !_startupCloseHandled)
                DisplayRefreshService.Shared.ShutdownAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception error) { UiPerformanceTrace.Event("DISPLAY_REFRESH_RESTORE_FAILED", error.Message); }
        if (_safeMode is not null)
            _safeMode.MarkGracefulExit();
        _openRequestCancellation?.Cancel();
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Le mutex peut déjà avoir été libéré après une fermeture forcée.
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        StartupCoordinator.CloseCompleted();
        base.OnExit(e);
        if (_restartArgument is { } argument &&
            Environment.ProcessPath is { } executable)
        {
            try
            {
                var info = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                if (argument.Length > 0)
                    info.ArgumentList.Add(argument);
                Process.Start(info)?.Dispose();
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or
                                          InvalidOperationException or
                                          UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("APP_RESTART_FAILED",
                    error.ToString());
            }
        }
    }

    private static void ToolTip_OnOpening(object sender, ToolTipEventArgs e)
    {
        var owner = e.OriginalSource as FrameworkElement;
        if (!IsToolTipAllowed(sender as ToolTip, owner))
        {
            e.Handled = true;
            return;
        }
        // This event bubbles through several registered FrameworkElements.
        // Prepare only the original owner, before WPF constructs the popup.
        if (!e.Handled && owner is not null && ReferenceEquals(sender, owner))
            StableToolTipPlacementService.Prepare(owner);
    }

    private void ToolTip_OnOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ToolTip toolTip)
            return;

        // WPF peut conserver momentanément la popup précédente lorsque le
        // pointeur passe très vite d'un bouton à l'autre. Fermer explicitement
        // l'ancienne instance garantit que son texte ne reste jamais affiché
        // au-dessus du nouveau bouton.
        if (_activeToolTip is not null &&
            !ReferenceEquals(_activeToolTip, toolTip))
        {
            var previousToolTip = _activeToolTip;
            _activeToolTip = null;
            previousToolTip.IsOpen = false;
        }

        _activeToolTip = toolTip;
        if (!IsToolTipAllowed(toolTip))
        {
            toolTip.IsOpen = false;
            return;
        }

        if (StableToolTipPlacementService.IsManaged(toolTip))
        {
            StableToolTipPlacementService.Opened(toolTip);
            return; // Not player chrome: no global topmost/auto-hide side effects.
        }

        // Les contrôles de lecture vivent dans une fenêtre overlay au-dessus
        // du HWND vidéo. Le popup WPF d'une info-bulle doit être replacé dans
        // le même ordre Z pour ne pas passer derrière l'image.
        foreach (var window in Windows.OfType<MainWindow>())
            window.SetToolTipVisibilityState(true);
        RaiseToolTipWindow(toolTip, 0);
    }

    private static bool IsToolTipAllowed(ToolTip? toolTip, DependencyObject? owner = null)
    {
        if (!ToolTipsEnabled)
            return false;

        var target = owner ?? toolTip?.PlacementTarget;
        if (target is null)
            return ApplicationToolTipsEnabled || PlayerToolTipsEnabled;

        var mainWindow = Current?.Windows.OfType<MainWindow>().FirstOrDefault();
        return mainWindow?.IsPlayerToolTipTarget(target) == true
            ? PlayerToolTipsEnabled
            : ApplicationToolTipsEnabled;
    }

    private void RaiseToolTipWindow(ToolTip toolTip, int attempt)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (!toolTip.IsOpen)
                return;

            if (PresentationSource.FromVisual(toolTip) is HwndSource source)
            {
                SetWindowPos(source.Handle, HwndTopmost, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
                foreach (var window in Windows.OfType<MainWindow>())
                    window.SetActiveToolTipHandle(source.Handle);
                return;
            }

            if (attempt < 3)
                RaiseToolTipWindow(toolTip, attempt + 1);
        });
    }

    private void ToolTip_OnClosed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToolTip toolTip)
            return;

        if (ReferenceEquals(_activeToolTip, toolTip))
            _activeToolTip = null;

        if (StableToolTipPlacementService.IsManaged(toolTip))
        {
            StableToolTipPlacementService.Closed(toolTip);
            return;
        }

        var source = PresentationSource.FromVisual(toolTip) as HwndSource;
        foreach (var window in Windows.OfType<MainWindow>())
            window.SetToolTipVisibilityState(false);
        if (source is not null)
        {
            SetWindowPos(source.Handle, HwndNotTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);
            foreach (var window in Windows.OfType<MainWindow>())
                window.ClearActiveToolTipHandle(source.Handle);
        }

    }

    private void ToolTipOwner_OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Button owner || _activeToolTip is null ||
            !ReferenceEquals(_activeToolTip.PlacementTarget, owner))
            return;

        if (StableToolTipPlacementService.IsManaged(_activeToolTip) &&
            StableToolTipPlacementService.PointerStillInside(owner)) return;

        // ToolTipService n'expose pas de délai de fermeture. Fermer la popup
        // sur la sortie du bouton évite le délai résiduel de WPF lors d'un
        // passage rapide vers le bouton voisin.
        _activeToolTip.IsOpen = false;
    }
}
