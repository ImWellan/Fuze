using System.Windows;

namespace FusePlayer;

public partial class App
{
    private bool _startupMaximizationFallback;
    private bool _startupHomeViewportDeferred;

    private async Task ValidateHomeRevealGeometryAsync(MainWindow main)
    {
        try { await PrepareMaximizedHomeAsync(main); }
        catch (InvalidOperationException error)
        {
            await UseStartupWindowFallbackAsync(main, error);
            await StartupCoordinator.RecordRecoveryAsync(Services.StartupPhaseCatalog.Get(Services.StartupPhaseCatalog.HomeWindow),
                error, _startupMaximizationFallback
                    ? "Fenêtre valide conservée ; la maximisation n’a pas pu être confirmée."
                    : "Fenêtre maximisée conservée ; la disposition de l’Accueil est différée.");
        }
    }

    internal async Task PrepareMaximizedHomeAsync(MainWindow main, bool requireHome = true)
    {
        var token = StartupCoordinator.Cancellation;
        token.ThrowIfCancellationRequested();
        await main.WaitUntilStartupRestoredAsync(token);
        StartupCoordinator.Diagnostic("STARTUP_HOME_TRANSITION_BEGIN",
            $"requested=Maximized actual={main.WindowState} same_window=true");
        if (!_startupMaximizationFallback) main.RequestStartupMaximizedWindow();
        try { await main.WaitForStartupHomeGeometryAsync(!_startupMaximizationFallback, requireHome && !_startupHomeViewportDeferred, token); }
        catch (InvalidOperationException error) when (!requireHome)
        { await UseStartupWindowFallbackAsync(main, error, requireHome: false); }
        StartupCoordinator.SetContext("window.home_state", main.WindowState);
    }

    internal async Task UseStartupWindowFallbackAsync(MainWindow main, Exception error, bool requireHome = true)
    {
        var token = StartupCoordinator.Cancellation;
        token.ThrowIfCancellationRequested();
        if (!_startupMaximizationFallback)
        {
            // The first validation includes poster layout. A slow Home does
            // not mean Windows failed to maximize the outer window.
            await main.WaitUntilStartupRestoredAsync(token);
            main.RequestStartupMaximizedWindow(retryNative: true);
            try
            {
                await main.WaitForStartupHomeGeometryAsync(requireMaximized: true, requireHome: false, token);
                _startupHomeViewportDeferred |= requireHome;
                StartupCoordinator.Diagnostic("STARTUP_HOME_MAXIMIZED_RETRY_OK", $"home_viewport_deferred={_startupHomeViewportDeferred} cause={error.Message}");
                StartupCoordinator.SetContext("window.home_state", main.WindowState);
                return;
            }
            catch (InvalidOperationException retryError)
            {
                StartupCoordinator.Diagnostic("STARTUP_HOME_MAXIMIZED_RETRY_FAILED", retryError.ToString());
            }
        }
        StartupCoordinator.Diagnostic("STARTUP_HOME_MAXIMIZE_FALLBACK", error.ToString());
        _startupMaximizationFallback = true;
        main.WindowState = WindowState.Normal;
        await main.WaitForStartupHomeGeometryAsync(false, requireHome, token);
        StartupCoordinator.SetContext("window.home_state", main.WindowState);
    }
}
