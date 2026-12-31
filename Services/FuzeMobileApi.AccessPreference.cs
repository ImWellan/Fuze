using System.IO;

namespace FusePlayer.Services;

internal static partial class FuzeMobileApi
{
    private static readonly SemaphoreSlim AccessChoice = new(1, 1);
    private static int _accessChoice = -1; // not loaded
    internal static bool AccessEnabled => Volatile.Read(ref _accessChoice) == 1;
    private static string AccessPreferencePath => Path.Combine(StorageRootService.ConfigRoot, "mobile-access.txt");

    // Called only after normal Windows startup, off the UI thread. A short
    // retry window covers the network adapter coming up after the app.
    internal static async Task RestoreAccessAsync(CancellationToken cancellation)
    {
        foreach (var delay in new[] { 0, 3, 10 })
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), cancellation).ConfigureAwait(false);
                await AccessChoice.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    if (_accessChoice < 0) LoadAccessPreference();
                    if (!AccessEnabled)
                    {
                        LocalAccounts.RetireLegacyProfilesIfPresent();
                        return;
                    }
                    await StartAsync(cancellation).ConfigureAwait(false);
                    return;
                }
                finally { AccessChoice.Release(); }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("MOBILE_ACCESS_START_FAILED", $"error={error.GetType().Name}");
            }
        }
    }

    // UI only: writing OFF before shutdown prevents a pending automatic
    // startup (or a restart of Fuze) from overriding an explicit stop.
    internal static async Task SetAccessEnabledAsync(bool enabled)
    {
        await AccessChoice.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_accessChoice != (enabled ? 1 : 0)) SaveAccessPreference(enabled);
            if (enabled) await StartAsync().ConfigureAwait(false);
            else
            {
                LocalAccounts.ClearPendingDeviceInvitations();
                await StopAsync().ConfigureAwait(false);
                LocalAccounts.ClearPendingDeviceInvitations();
            }
        }
        finally { AccessChoice.Release(); }
    }

    private static void LoadAccessPreference()
    {
        string value;
        try { value = File.ReadAllText(AccessPreferencePath).Trim(); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // Prior releases did not store the choice. An active Android
            // pairing and the existing LAN certificate establish prior opt-in.
            // No previous pairing means no automatic network listener.
            var paired = File.Exists(Path.Combine(StorageRootService.AppDataRoot, "mobile-lan-tls.dat"))
                && LocalAccounts.HasExistingAndroidPairing();
            SaveAccessPreference(paired);
            return;
        }
        if (value is not ("on" or "off")) throw new InvalidDataException("Préférence d’accès mobile illisible.");
        Volatile.Write(ref _accessChoice, value == "on" ? 1 : 0);
    }

    private static void SaveAccessPreference(bool enabled)
    {
        var path = AccessPreferencePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, enabled ? "on" : "off");
            File.Move(temporary, path, overwrite: true);
            Volatile.Write(ref _accessChoice, enabled ? 1 : 0);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("MOBILE_ACCESS_PREFERENCE_CLEANUP_FAILED", $"error={error.GetType().Name}");
            }
        }
    }
}
