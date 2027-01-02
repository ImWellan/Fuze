using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _applicationStartupReady;
    private bool _applicationStartupPreparing;
    private bool _startupContentStarted;
    internal bool MainWindowReady { get; private set; }

    internal Task InitializeApplicationAsync()
    {
        if (!MainWindowReady || !IsLoaded)
            throw new InvalidOperationException("Le premier affichage du shell doit précéder l’initialisation des vues.");
        _startupExecution ??= CompleteApplicationStartupAsync();
        return StartupCompletion;
    }

    internal void PrepareShellForInteraction()
    {
        VerifyAccess();
        if (!_initialized || !IsVisible || IsStartupStopping)
            throw new InvalidOperationException("Le shell unique doit être visible et son contenu initialisé.");
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        if (chrome is null || WindowCloseCaption is null || TitleBar is null ||
            new WindowInteropHelper(this).Handle == IntPtr.Zero ||
            !double.IsFinite(dpi.DpiScaleX) || dpi.DpiScaleX <= 0 ||
            !double.IsFinite(Width) || Width <= 0 || !double.IsFinite(Height) || Height <= 0)
            throw new InvalidOperationException("Chrome, DPI ou dimensions du shell invalides avant Show.");
        UpdateLayout();
        MainWindowReady = true;
        ApplicationStartup.SetContext("window.ready_to_show", true);
        ApplicationStartup.Diagnostic("MAIN_WINDOW_READY_FOR_INTERACTION", $"state={WindowState} dpi={dpi.PixelsPerInchX} visible={IsVisible} single_window=true");
    }
    private bool _startupCloseRequested;
    private bool _startupMenusReady, _startupServicesReady, _startupHomeReady;
    private bool _startupHomeDegraded;
    private readonly HashSet<MediaLibraryData> _startupBaselineTrackingPending = [];
    private Task? _startupBaselineTrackingExecution;

    private async Task<T> TraceStartupLibraryOperationAsync<T>(MediaLibraryData library,
        string operation, Func<Task<T>> action, int? files = null)
    {
        var tracingStartup = !_applicationStartupReady;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (tracingStartup)
        {
            ApplicationStartup.SetContext("home.state", "preparing persisted projection");
            ApplicationStartup.SetContext("home.library", library.Name);
            ApplicationStartup.SetContext("home.operation", operation);
            ApplicationStartup.SetContext("home.files", files);
            ApplicationStartup.Diagnostic("STARTUP_HOME_OPERATION_BEGIN", $"library={library.Name} operation={operation} files={files}");
        }
        try
        {
            var result = await action().WaitAsync(ApplicationStartup.Cancellation);
            if (tracingStartup) ApplicationStartup.Diagnostic("STARTUP_HOME_OPERATION_READY",
                $"library={library.Name} operation={operation} duration_ms={watch.ElapsedMilliseconds}");
            return result;
        }
        catch (Exception error)
        {
            if (tracingStartup) ApplicationStartup.Diagnostic("STARTUP_HOME_OPERATION_FAILED",
                $"library={library.Name} operation={operation} duration_ms={watch.ElapsedMilliseconds} error={error}");
            throw;
        }
    }

    private Task TraceStartupLibraryOperationAsync(MediaLibraryData library, string operation,
        Func<Task> action, int? files = null) => TraceStartupLibraryOperationAsync(library, operation,
            async () => { await action(); return true; }, files);

    private async Task TrackDeferredStartupBaselinesAsync()
    {
        await ApplicationStartup.Released;
        foreach (var library in _startupBaselineTrackingPending.ToArray())
        {
            if (IsStartupStopping) return;
            _startupBaselineTrackingPending.Remove(library);
            if (!_mediaLibraries.Contains(library)) continue;
            try
            {
                // Resolve the current list now, not the startup snapshot:
                // a user scan/navigation may have published a newer index.
                if (_libraryFileCache.TryGetValue(library, out var files))
                    await TrackLibraryFileChangesAsync(library, files, BackgroundWorkPriority.Maintenance);
            }
            catch (OperationCanceledException) when (IsStartupStopping) { return; }
            catch (Exception error)
            {
                await ApplicationStartup.RecordRecoveryAsync(StartupPhaseCatalog.Get(StartupPhaseCatalog.Secondary), error,
                    $"Suivi des fichiers différé pour {library.Name}. L’Accueil reste disponible à partir du catalogue.");
            }
        }
    }

    private void ShowDegradedStartupHome()
    {
        _startupHomeDegraded = true;
        Interlocked.Increment(ref _libraryHomeSnapshotSaveGeneration);
        _libraryStartupPreloadGeneration++;
        _libraryStartupPreloadInProgress = false;
        _libraryHomeCardLayoutPending = false;
        _libraryHomeRefreshQueued = false;
        _startupHomeReady = true;
        // Only presentation is reset. No media/session/playlist is removed.
        ActivateLibraryHomePage(prepareInitialLayout: false);
        ApplicationStartup.SetContext("home.state", "degraded; catalogue preserved; projection writes suspended");
    }

    private void RenderDegradedHomeContent()
    {
        _isLibraryPlaylistsVisible = false;
        _selectedMediaLibrary = null;
        _selectedCustomPlaylist = null;
        _libraryHomeLastRenderedSections = null;
        LibraryHomeSectionsPanel.Children.Clear();
        LibraryHomeSectionsScrollViewer.Visibility = Visibility.Collapsed;
        LibraryFolderItemsPanel.Visibility = Visibility.Collapsed;
        LibraryPlaylistsPanel.Visibility = Visibility.Collapsed;
        LibraryMediaDetailsPanel.Visibility = Visibility.Collapsed;
        LibraryPersonDetailsPanel.Visibility = Visibility.Collapsed;
        LibraryFilterBar.Visibility = Visibility.Collapsed;
        LibraryContentEmptyState.Visibility = Visibility.Visible;
        LibraryContentTitleText.Text = LocalizationService.Get("Accueil");
        LibraryContentSubtitleText.Text = LocalizationService.Get("Sélectionnez une médiathèque à gauche pour afficher son contenu.");
        LibraryContentSubtitleText.Visibility = Visibility.Visible;
        LibraryNoMediaText.Text = LocalizationService.Get("Accueil temporairement simplifié");
        LibraryNoMediaDescription.Text = LocalizationService.Get("Vos médiathèques restent accessibles à gauche. Le Centre de santé contient le diagnostic et les possibilités de récupération.");
    }
    private Task? _startupExecution, _secondaryStartupExecution, _catalogPreparationExecution;
    private MediaLibraryData[] _startupLibrarySnapshot = [];
    private bool IsStartupStopping => _isClosing || _startupCloseRequested || ApplicationStartup.IsClosing || Dispatcher.HasShutdownStarted;
    private readonly TaskCompletionSource _criticalHomeData =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _startupCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string[]? _pendingStartupOpenLocations;
    private Task? _libraryHomeReloadTask;
    internal Task StartupCompletion => _startupExecution is { } execution
        ? Task.WhenAll(execution, _startupCompletion.Task) : _startupCompletion.Task;
    private StartupCoordinator ApplicationStartup => ((App)Application.Current).StartupCoordinator;
    private readonly TaskCompletionSource _firstContentFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _startupShellLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task StartupShellLoaded => _startupShellLoaded.Task;

    private async Task CompleteApplicationStartupAsync()
    {
        if (_applicationStartupPreparing || IsStartupStopping) return;
        _applicationStartupPreparing = true;
        try
        {
            var cancellation = ApplicationStartup.Cancellation;
            cancellation.ThrowIfCancellationRequested();
            ApplicationStartup.Phase(ApplicationStartupState.PreparingHome,
                "Préparation des médiathèques et de l’Accueil…");
            await ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.Menus, async token =>
            {
                // Prepare the same action/icon definitions used by every real menu,
                // on the dispatcher (WPF resources/visuals must not cross threads).
                _ = FindResource("FuzeContextMenuStyle");
                _ = FindResource("FuzeContextActionIconStyle");
                _ = FindResource("FuzeDestructiveContextActionIconStyle");
                var icons = Enum.GetValues<ContextMenuContext>().SelectMany(ContextMenuCatalog.For)
                    .SelectMany(definition => new[] { definition.ResolveIcon(false), definition.ResolveIcon(true) })
                    .Distinct().ToArray();
                foreach (var icon in icons)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var item = new MenuItem();
                    ContextMenuIconService.Apply(item, icon, destructive: false);
                    ((FuseActionIcon)item.Icon).Measure(new Size(20, 20));
                    // WPF assets stay on their dispatcher, without monopolizing it
                    // across every menu family. Close can cancel between batches.
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
                cancellation.ThrowIfCancellationRequested();
                UiPerformanceTrace.Event("STARTUP_MENUS_READY", "definitions=validated icons=prepared");
                _startupMenusReady = true;
                ApplicationStartup.SetContext("menus.state", "validated");
            }, (error, token) =>
            {
                var styles = new ResourceDictionary
                { Source = new Uri("/Fuze;component/Themes/RecoveryMenus.xaml", UriKind.Relative) };
                // Floating/secondary views resolve Application's canonical keys.
                foreach (var key in styles.Keys) Application.Current.Resources[key] = styles[key];
                ContextMenuIconService.RecoveryRendering = true;
                _startupMenusReady = true;
                ApplicationStartup.SetContext("menus.state", "recovery styles; information icon");
                return Task.CompletedTask;
            });
            await ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.Home, async token =>
            {
                if (!_safeMode.IsSafeMode && _mediaLibraries.Count > 0)
                {
                    QueueLibraryStartupPreload();
                    if (_libraryStartupPreloadTask is not { } preload)
                        throw new InvalidOperationException("La préparation locale n’a pas démarré.");
                    // Structured data finishes BEFORE opportunistic image warmup.
                    // Observe an early preload failure rather than waiting forever.
                    await Task.WhenAny(_criticalHomeData.Task, preload).WaitAsync(cancellation);
                    if (preload.IsCompleted && !_criticalHomeData.Task.IsCompleted)
                    {
                        await preload; // observe its original fault/cancellation
                        throw new InvalidOperationException("Le préchargement s’est terminé avant de publier les données de l’Accueil.");
                    }
                    if (preload.IsFaulted || preload.IsCanceled) await preload;
                    await _criticalHomeData.Task.WaitAsync(cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    _libraryStartupPreloadInProgress = false;
                    if (!TryBuildLibraryHomeSections(true, out var candidate, out var authoritative) || !authoritative)
                        throw new InvalidDataException("Les données essentielles de l’Accueil sont incomplètes.");
                    if (candidate.Count == 0 && ShouldVerifyLibraryHomeEmptyState())
                    {
                        QueueLibraryHomeReload("startup_empty_verification");
                        if (_libraryHomeReloadTask is { } reload) await reload.WaitAsync(cancellation);
                    }
                }
                if (IsStartupStopping || ApplicationStartup.HasFailed) return;
                // Only the authoritative first Home is built. No obsolete cache
                // loader or provisional card tree is constructed in Loaded.
                ActivateLibraryHomePage(prepareInitialLayout: true);
                // Safe mode deliberately retains its reduced/local-only view.
                // It must never re-enable disabled maintenance/preload components.
                RefreshLibraryHomeSections("startup_critical_data_ready");
                await Dispatcher.InvokeAsync(() => StartupRoot.UpdateLayout(), DispatcherPriority.Loaded);
                if (!_safeMode.IsSafeMode && ShouldVerifyLibraryHomeEmptyState() &&
                    _libraryHomeLastRenderedSections is not { Length: > 0 })
                    throw new InvalidDataException("L’Accueil n’a pas pu être préparé à partir du catalogue local.");
                if (_libraryHomeLastRenderedSections is { Length: > 0 } sections)
                {
                    await WaitForStartupViewportAsync();
                    if (!TryGetLibraryHomeViewportWidth(out _))
                        throw new InvalidOperationException("La surface de l’Accueil n’est pas encore mesurée.");
                    RenderLibraryHomeSections(sections);
                    await Dispatcher.InvokeAsync(() => StartupRoot.UpdateLayout(), DispatcherPriority.Loaded);
                    if (_libraryHomeCardLayoutPending)
                        throw new InvalidOperationException("La disposition de l’Accueil n’est pas prête.");
                }
                UiPerformanceTrace.Event("STARTUP_HOME_READY",
                    $"libraries={_mediaLibraries.Count} sections={LibraryHomeSectionsPanel.Children.Count} safe_mode={_safeMode.IsSafeMode}");
                _startupHomeReady = true;
                ApplicationStartup.SetContext("home.state", "validated");
            }, (error, token) =>
            {
                ShowDegradedStartupHome();
                return Task.CompletedTask;
            });
            ApplicationStartup.Phase(ApplicationStartupState.FinalizingUi, "Finalisation de Fuze…");
            ApplicationStartup.BeginFinalValidation(Dispatcher);
            await ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.Services,
                token => PrepareInteractiveStartupServicesAsync(), (error, token) =>
                {
                    // Playback validates its own endpoint on first use. Optional
                    // monitoring/hotkey setup must not block catalogue access.
                    _startupLibrarySnapshot = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
                    _startupServicesReady = true;
                    ApplicationStartup.SetContext("services.state", "optional monitoring unavailable; playback self-validates");
                    return Task.CompletedTask;
                });
            if (IsStartupStopping || ApplicationStartup.HasFailed) return;
            await ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.HomeWindow,
                token => ((App)Application.Current).PrepareMaximizedHomeAsync(this),
                (error, token) => ((App)Application.Current).UseStartupWindowFallbackAsync(this, error));
            await ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.Frame, async token =>
            {
                // Apply enabled-state templates and the final frame behind the
                // opaque/input barrier. This is not the first interactive frame.
                AppShell.IsEnabled = true;
                await Dispatcher.InvokeAsync(() => StartupRoot.UpdateLayout(), DispatcherPriority.ContextIdle);
                await PrepareFirstInteractiveFrameAsync(cancellation);
                if (!CanEnterInteractiveState(out var reason))
                    throw new InvalidOperationException("Fuze n’est pas encore prêt : " + reason);
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
                ApplicationStartup.SetContext("display.dpi", $"{dpi.PixelsPerInchX:F1}x{dpi.PixelsPerInchY:F1}");
                ApplicationStartup.SetContext("display.logical_viewport", $"{ActualWidth:F1}x{ActualHeight:F1}");
                ApplicationStartup.SetContext("scheduler.state", "ready; secondary work deferred");
            });
            ApplicationStartup.Phase(ApplicationStartupState.Ready, "Fuze est prêt.");
            await ((App)Application.Current).CommitStartupRevealAsync(this);
            if (IsStartupStopping || ApplicationStartup.HasFailed) return;
            _applicationStartupReady = true;
            if (IsActive) BringFullscreenWindowsAboveTaskbar();
            AppShell.IsEnabled = true;
            AppShell.IsHitTestVisible = true;
            Keyboard.ClearFocus();
            ApplicationStartup.Release();
            if (_startupHomeDegraded)
                QueueLibraryHomeSectionsRefresh(force: true, source: "startup_recovery_ready");
            QueueGlobalLibraryViewPreferenceMigration();
            _startupCompletion.TrySetResult();
            await ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.Commit, token => Task.Run(async () =>
            {
                _safeMode.MarkValidated();
                _sessionStore.MarkCurrentValidated();
                await ApplicationStartup.CompleteTelemetryAsync(safeMode: false);
            }, token), (error, token) => Task.CompletedTask);
            // No maintenance/network task competes with critical initialization.
            _secondaryStartupExecution = ApplicationStartup.RunPhaseAsync(StartupPhaseCatalog.Secondary,
                token => StartSecondaryStartupWorkAsync(), (error, token) => Task.CompletedTask);
            ApplicationStartup.ObserveDiagnosticTask(_secondaryStartupExecution);
            if (_pendingStartupOpenLocations is { } pending)
            {
                _pendingStartupOpenLocations = null;
                HandleExternalOpenRequest(pending);
            }
            else if (!_safeMode.IsSafeMode)
                OpenCommandLineMedia();
            ApplicationStartup.ObserveDiagnosticTask(OfferTmdbSetupAtStartupAsync());
            StartStableUpdateCheck();
        }
        catch (Exception error)
        {
            if (IsStartupStopping)
            {
                _startupCompletion.TrySetCanceled();
                return;
            }
            if (_applicationStartupReady)
            {
                // A diagnostic/secondary continuation after reveal must never
                // disable the already valid shell without a recovery surface.
                await ApplicationStartup.RecordRecoveryAsync(StartupPhaseCatalog.Get(StartupPhaseCatalog.Secondary),
                    error, "Continuation de démarrage secondaire interrompue ; application utilisable.");
                return;
            }
            _safeMode.MarkFailure(error);
            ApplicationStartup.Fail(error);
            _startupCompletion.TrySetException(error);
            AppShell.IsEnabled = false;
        }
    }

    private async Task PrepareInteractiveStartupServicesAsync()
    {
        ApplicationStartup.Cancellation.ThrowIfCancellationRequested();
        // Only the small saved counters belong to critical startup. No media,
        // portrait, thumbnail or remote validation happens before Ready here.
        await LoadOfficialSeriesCountSnapshotAsync();
        _localAvailability.SetValidationLibraries(_mediaLibraries.Select(CloneMediaLibrary).ToArray());
        await Task.Run(_localAvailability.LoadValidationState, ApplicationStartup.Cancellation);
        var started = UiPerformanceTrace.Start();
        RegisterWindowMoveHotkeys();
        InstallWindowMoveKeyboardHook();
        InstallDiscordOverlayProtection();
        await StartAudioEndpointMonitoring().WaitAsync(ApplicationStartup.Cancellation);
        ApplicationStartup.Cancellation.ThrowIfCancellationRequested();
        _audioRecoveryTimer.Start();
        _startupLibrarySnapshot = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
        _startupServicesReady = true;
        UiPerformanceTrace.End("startup.interactive-services", started, "thread=dispatcher async_audio=true");
    }

    private async Task PrepareFirstInteractiveFrameAsync(CancellationToken cancellation)
    {
        await _firstContentFrame.Task.WaitAsync(cancellation);
        await Dispatcher.InvokeAsync(() =>
        {
            UpdateMaximizedWorkAreaInsets();
            ChromeClientArea.UpdateLayout();
        }, DispatcherPriority.Render, cancellation);
        await Dispatcher.InvokeAsync(StartupRoot.InvalidateVisual, DispatcherPriority.Render, cancellation);
        // Drain the queued WPF render, without polling Rendering (which may be
        // throttled for an occluded HWND or a minimized owner).
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, cancellation);
        // The same HWND paints Home below its opaque startup layer. Await the
        // render queue and composition before removing only that layer.
        var result = await Task.Run(DwmFlush, cancellation).WaitAsync(cancellation);
        ApplicationStartup.Diagnostic("STARTUP_MAIN_FRAME_COMMITTED", $"content_rendered=true render_queue_drained=true dwm_hresult=0x{result:X8}");
    }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    internal async Task ConfirmActivatedStartupFrameAsync(CancellationToken cancellation)
    {
        await Dispatcher.InvokeAsync(StartupRoot.InvalidateVisual, DispatcherPriority.Render, cancellation);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, cancellation);
        var result = await Task.Run(DwmFlush, cancellation).WaitAsync(cancellation);
        ApplicationStartup.Diagnostic("STARTUP_ACTIVATED_FRAME_COMMITTED", $"dwm_hresult=0x{result:X8}");
    }

    private bool CanEnterInteractiveState(out string reason)
    {
        reason = !ApplicationStartup.CriticalDataReady ? "catalogue / repository" :
            !MainWindowReady || !_initialized || !IsLoaded || _windowHandle == IntPtr.Zero ? "fenêtre" :
            !_startupMenusReady ? "menus / icônes" :
            !_startupServicesReady ? "services interactifs" :
            !_startupHomeReady || _libraryHomeCardLayoutPending || _libraryHomeRefreshQueued ? "Accueil / disposition" :
            IsStartupStopping || ApplicationStartup.HasFailed ? "démarrage interrompu" : "";
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        if (reason.Length == 0 && (!double.IsFinite(dpi.DpiScaleX) || dpi.DpiScaleX <= 0 ||
            !double.IsFinite(dpi.DpiScaleY) || dpi.DpiScaleY <= 0)) reason = "DPI";
        UiPerformanceTrace.Event("STARTUP_INTERACTIVE_INVARIANTS",
            $"valid={reason.Length == 0} reason={reason} menus={_startupMenusReady} home={_startupHomeReady} services={_startupServicesReady}");
        return reason.Length == 0;
    }

    private async Task StartSecondaryStartupWorkAsync()
    {
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (IsStartupStopping || !_applicationStartupReady) return;
            _startupBaselineTrackingExecution = TrackDeferredStartupBaselinesAsync();
            ApplicationStartup.ObserveDiagnosticTask(_startupBaselineTrackingExecution);
            if (_safeMode.IsEnabled(SafeModeComponent.AutomaticAnalysis))
                _libraryCatalogPollTimer.Start();
            if (_safeMode.IsEnabled(SafeModeComponent.Maintenance))
                _sqlMaintenanceTimer.Start();
            foreach (var (library, files) in _libraryFileCache.ToArray())
            {
                if (IsStartupStopping) return;
                QueueMissingLibraryFilesForSynchronization(library, files);
            }
            // Register recoverable tasks even in safe mode, without restarting them.
            QueuePendingLibrarySynchronizationPrompt();
            if (!_safeMode.IsSafeMode)
            {
                ApplicationStartup.ObserveDiagnosticTask(RecoverSavedSeriesStructuresAsync());
                ApplicationStartup.ObserveDiagnosticTask(ResumeOrganizationDetailsAsync());
                var validation = _localAvailability.RecheckSavedLibrariesAsync(
                    _startupLibrarySnapshot, _backgroundTaskScheduler, ApplicationStartup.Cancellation,
                    () => _healthCenterService.CatalogSettling);
                ApplicationStartup.ObserveDiagnosticTask(validation);
                var keys = _mediaLibraries.Select(LibraryIndexStore.GetLibraryKey).ToHashSet(StringComparer.Ordinal);
                var completion = LocalDataCompletion; // Construct UI-owned dependencies before scheduling.
                await RunScheduled(() => completion.Restore(keys), BackgroundResource.Disk, BackgroundWorkPriority.Maintenance);
                if (!File.Exists(Path.Combine(StorageRootService.HealthRoot, "actor-reconciliation-267.json")))
                {
                    var libraries = _mediaLibraries.Select(CloneMediaLibrary).ToArray();
                    // Secondary, observed, local-only upgrade. Never part of Ready,
                    // never bulk HTTP, and it yields to active playback per person.
                    var reconciliation = Task.Run(() => _healthCenterService.ReconcileActorLocalDataAsync(
                        libraries, ApplicationStartup.Cancellation));
                    ApplicationStartup.ObserveDiagnosticTask(reconciliation);
                }
            }
            if (IsStartupStopping) return;
            // Presentation never starts a health scan. Startup recovery and the
            // automatic quick scan enter the central low-priority task queue.
            _healthCenterService.ConfigureAutomaticRefresh(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsStartupStopping) return;
                _healthCenterService.RequestAnalysis(_mediaLibraries.Select(CloneMediaLibrary).ToArray(),
                    _hideLibraryPlaylistsNavigation, deep: false, userRequested: false);
            })));
            await _healthCenterService.StartBackgroundAnalysesAsync(
                _startupLibrarySnapshot,
                _hideLibraryPlaylistsNavigation);
            if (IsStartupStopping) return;
            if (!_safeMode.IsSafeMode)
            {
                QueueFuzeLibraryCatalogPreparation();
                _ = _backgroundTaskScheduler.ScheduleAsync(
                "backup.scheduled", BackgroundWorkPriority.Maintenance,
                BackgroundResource.Disk,
                token => new FuzeBackupService().CreateScheduledIfDueAsync(token),
                key: "backup.scheduled").ContinueWith(task =>
                {
                    if (task.Exception is not null)
                        UiPerformanceTrace.Event("BACKUP_VALIDATION_FAILED",
                            task.Exception.ToString());
                }, TaskScheduler.Default);
            }
            else
                _ = Dispatcher.BeginInvoke(ShowSafeModeRecoveryPrompt,
                    DispatcherPriority.ApplicationIdle);
        }
        catch (OperationCanceledException) when (IsStartupStopping) { }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("STARTUP_SECONDARY_FAILED", error.ToString());
            throw; // phase runner observes/classifies it, then continues safely
        }
    }

    private async Task WaitForStartupViewportAsync()
    {
        if (WindowState != WindowState.Minimized && TryGetLibraryHomeViewportWidth(out _)) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (IsStartupStopping) ready.TrySetCanceled();
            else if (WindowState != WindowState.Minimized && TryGetLibraryHomeViewportWidth(out _))
                ready.TrySetResult();
        }
        void QueueCheck() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Check));
        SizeChangedEventHandler resized = (_, _) => QueueCheck();
        EventHandler stateChanged = (_, _) => QueueCheck();
        RoutedEventHandler loaded = (_, _) => QueueCheck();
        EventHandler closed = (_, _) => ready.TrySetCanceled();
        SizeChanged += resized;
        StateChanged += stateChanged;
        LibraryHomeSectionsScrollViewer.Loaded += loaded;
        Closed += closed;
        using var registration = ApplicationStartup.Cancellation.Register(() => ready.TrySetCanceled());
        try { QueueCheck(); await ready.Task; }
        finally
        {
            SizeChanged -= resized;
            StateChanged -= stateChanged;
            LibraryHomeSectionsScrollViewer.Loaded -= loaded;
            Closed -= closed;
        }
    }
}
