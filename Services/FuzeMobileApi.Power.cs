using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    internal sealed record MobileCloseRequest(string? Instance);
    private static readonly Lazy<long> MobilePowerInstance = new(() =>
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    });

    private static async Task<IResult> CloseWindowsAsync(HttpContext context, MobileCloseRequest request)
    {
        if (MobileBearer(context) is not { } bearer) return Results.Unauthorized();
        if (!AccessEnabled || !LocalAccounts.CanCloseWindowsFromAndroid(bearer))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!long.TryParse(request.Instance, NumberStyles.None, CultureInfo.InvariantCulture, out var instance))
            return Results.BadRequest();
        if (instance != MobilePowerInstance.Value) return Results.Conflict();
        var accepted = await OnMainWindow(context, main => main.TryQueueMobileClose() ? "accepted" : "busy")
            .ConfigureAwait(false);
        return accepted switch
        {
            "accepted" => Results.Ok(new { accepted = true }),
            "busy" => Results.StatusCode(StatusCodes.Status423Locked),
            _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
        };
    }

    // This local handoff contains no tokens. The relay still checks the live
    // access preference and the owner device session on every power request.
    private static void WriteRelayPowerConfiguration()
    {
        var file = Path.Combine(StorageRootService.AppDataRoot, "mobile-power.json");
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new
            {
                executable = Path.Combine(StorageRootService.InstallRoot, "Fuze.exe"),
                database = FuzeCatalogDatabase.DatabasePath,
                access = AccessPreferencePath,
                storageStamp = File.GetLastWriteTimeUtc(StorageRootService.BootstrapPath).Ticks,
                portableStamp = File.GetLastWriteTimeUtc(StorageRootService.PortableMarkerPath).Ticks
            }));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("MOBILE_POWER_CONFIG_UNAVAILABLE", $"error={error.GetType().Name}");
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
