using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private static void MapMobileDiagnostics(RouteGroupBuilder api) => api.MapGet("/diagnostics/report",
        async (HttpContext context, string reportId) =>
        {
            if (MobileBearer(context) is not { } bearer || LocalAccounts.ReadConnectedAccount(bearer) is null) return Results.Unauthorized();
            if (!Guid.TryParseExact(reportId, "N", out _)) return Results.BadRequest();
            // Only the owner with system-administration permission sees player internals.
            var detailed = LocalAccounts.CanCloseWindowsFromAndroid(bearer);
            var state = detailed ? await OnMainWindow(context, main => main.CaptureMobileDiagnosticState()).ConfigureAwait(false) : null;
            UiPerformanceTrace.Event("MOBILE_SHARED_REPORT", $"report={reportId} details={detailed} ready={state is not null}");
            return Results.Ok(new
            {
                schemaVersion = 1, reportId, capturedUtc = DateTime.UtcNow,
                windowsVersion = typeof(FuzeMobileApi).Assembly.GetName().Version?.ToString() ?? "unknown",
                windowsBuild = typeof(FuzeMobileApi).Module.ModuleVersionId.ToString("N")[..12],
                accessRunning = IsRunning, discoveryAvailable = DiscoveryAvailable, relayConfigured = Volatile.Read(ref _relay) is not null,
                detailsAuthorized = detailed, player = state,
                retentionMinutes = 15, maxEvents = 128, events = FuzeMobileDiagnosticTrace.Read(bearer)
            });
        });
}
