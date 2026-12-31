using System.IO;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed class StartupRecoveryState
{
    public int ConsecutiveFailures { get; set; }
    public int SafeModeFailures { get; set; }
    public int SettingsOpenFailures { get; set; }
    public string AttemptStatus { get; set; } = "none";
    public bool LastAttemptSafeMode { get; set; }
    public bool SafeModeLatch { get; set; }
    public bool ForceNormalNext { get; set; }
    public bool TrialNormalStart { get; set; }
    public DateTime LastValidatedUtc { get; set; }
    public DateTime LastAttemptUtc { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public List<SafeModeComponent> ReenabledComponents { get; set; } = [];
    public int OwnerProcessId { get; set; }
    public long OwnerStartTicks { get; set; }
    public DateTime BootUtc { get; set; }
}

/// <summary>
/// Independent startup marker. It never writes media, cache, backup or session
/// data. A previous pending attempt is evidence of an abrupt termination;
/// a graceful early exit is not counted as a crash.
/// </summary>
internal sealed class SafeModeService
{
    internal const int FailedStartupThreshold = 3;
    private const int ReducedSafeModeThreshold = 2;
    private static readonly string StatePath = Path.Combine(
        StartupDiagnosticStore.DirectoryPath, "startup-recovery.json");
    private readonly object _gate = new();
    private StartupRecoveryState _state = new();
    private bool _begun;

    public bool IsSafeMode { get; private set; }
    public bool IsReducedSafeMode { get; private set; }
    public string Reason => _state.Reason;
    public int ConsecutiveFailures => _state.ConsecutiveFailures;

    internal void BeginEphemeralSafeMode(string reason)
    {
        IsSafeMode = true;
        _state = new() { Reason = reason, LastAttemptSafeMode = true, AttemptStatus = "pending" };
        _begun = false; // no persistence retry against an unavailable location
    }

    internal void EnterSafeModeAfterPreferenceReadFailure(string reason)
    {
        lock (_gate)
        {
            IsSafeMode = true;
            _state.Reason = reason;
            if (!_begun) return;
            // The normal attempt reached the intentional recovery screen; it
            // wasn't a crash. Keep the marker accurate until validation/exit.
            _state.LastAttemptSafeMode = true;
            _state.TrialNormalStart = false;
            Persist();
        }
    }

    public void BeginStartup(bool requestedSafeMode = false,
        string? forcedReason = null, bool requestedNormal = false)
    {
        lock (_gate)
        {
            _state = ReadState();
            var interrupted = _state.AttemptStatus == "pending" && PreviousProcessTerminatedOnThisBoot(_state);
            if (interrupted)
            {
                if (_state.LastAttemptSafeMode)
                    _state.SafeModeFailures++;
                else
                    _state.ConsecutiveFailures++;
                _state.Reason = "Le démarrage précédent s’est interrompu avant validation.";
                UiPerformanceTrace.Event("STARTUP_FAILED",
                    $"normal={_state.ConsecutiveFailures} safe={_state.SafeModeFailures}");
            }
            // A user-requested clean retry also works when this small marker
            // cannot be written. It is a one-process intent, not a new latch.
            var forcedNormal = requestedNormal || _state.ForceNormalNext;
            var returningFromTrialCrash = _state.TrialNormalStart &&
                (_state.AttemptStatus == "failed" || interrupted);
            IsSafeMode = requestedSafeMode ||
                (forcedReason is not null && !forcedNormal) ||
                (!forcedNormal && (returningFromTrialCrash ||
                    (_state.SafeModeLatch && (_state.ConsecutiveFailures > 0 || _state.SettingsOpenFailures > 0)) ||
                    _state.SettingsOpenFailures >= FailedStartupThreshold ||
                    _state.ConsecutiveFailures >= FailedStartupThreshold ||
                    _state.SafeModeFailures > 0));
            IsReducedSafeMode = IsSafeMode &&
                _state.SafeModeFailures >= ReducedSafeModeThreshold;
            if (IsSafeMode)
            {
                _state.SafeModeLatch = true;
                _state.Reason = forcedReason ?? (requestedSafeMode
                    ? "Mode sans échec demandé manuellement."
                    : returningFromTrialCrash
                        ? "Le redémarrage normal d’essai a échoué."
                        : _state.SafeModeFailures > 0
                            ? "Un démarrage en mode sans échec s’est interrompu."
                        : _state.SettingsOpenFailures >= FailedStartupThreshold
                                ? "Les Paramètres principaux ont échoué plusieurs fois."
                            : _state.SafeModeLatch &&
                              !string.IsNullOrWhiteSpace(_state.Reason)
                                ? _state.Reason
                            : $"{_state.ConsecutiveFailures} démarrages non validés.");
                UiPerformanceTrace.Event("SAFE_MODE_TRIGGERED",
                    $"reduced={IsReducedSafeMode}");
                UiPerformanceTrace.Event("SAFE_MODE_REASON", _state.Reason);
            }
            _state.AttemptStatus = "pending";
            _state.LastAttemptSafeMode = IsSafeMode;
            _state.LastAttemptUtc = DateTime.UtcNow;
            _state.BootUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            using (var process = Process.GetCurrentProcess())
            { _state.OwnerProcessId = process.Id; _state.OwnerStartTicks = process.StartTime.ToUniversalTime().Ticks; }
            _state.Version = typeof(SafeModeService).Assembly.GetName()
                .Version?.ToString() ?? "unknown";
            _state.ForceNormalNext = false;
            _state.TrialNormalStart = forcedNormal && !IsSafeMode;
            _state.ReenabledComponents.Clear();
            _begun = true;
            Persist();
            UiPerformanceTrace.Event("STARTUP_ATTEMPT",
                $"safe={IsSafeMode} version={_state.Version} " +
                $"failed={_state.ConsecutiveFailures}");
            if (IsSafeMode)
                foreach (var component in Enum.GetValues<SafeModeComponent>())
                    UiPerformanceTrace.Event("SAFE_MODE_COMPONENT_SUSPENDED",
                        component.ToString());
        }
    }

    public bool IsEnabled(SafeModeComponent component)
    {
        lock (_gate)
            return !IsSafeMode || _state.ReenabledComponents.Contains(component);
    }

    public void Reenable(SafeModeComponent component)
    {
        lock (_gate)
        {
            if (!IsSafeMode || _state.ReenabledComponents.Contains(component))
                return;
            _state.ReenabledComponents.Add(component);
            Persist();
            UiPerformanceTrace.Event("SAFE_MODE_COMPONENT_REENABLED",
                component.ToString());
        }
    }

    public void MarkValidated()
    {
        lock (_gate)
        {
            if (!_begun || _state.AttemptStatus != "pending") return;
            _state.AttemptStatus = "validated";
            if (!IsSafeMode)
            {
                _state.LastValidatedUtc = DateTime.UtcNow;
                _state.ConsecutiveFailures = 0;
                _state.SafeModeLatch = false;
                _state.SettingsOpenFailures = 0;
            }
            _state.SafeModeFailures = 0;
            _state.TrialNormalStart = false;
            Persist();
            UiPerformanceTrace.Event("STARTUP_VALIDATED",
                $"safe={IsSafeMode}");
        }
    }

    public void MarkFailure(Exception error)
    {
        lock (_gate)
        {
            if (!_begun || _state.AttemptStatus == "failed") return;
            _state.AttemptStatus = "failed";
            if (IsSafeMode) _state.SafeModeFailures++;
            else _state.ConsecutiveFailures++;
            _state.Reason = error.GetType().Name + ": " + error.Message;
            Persist();
            UiPerformanceTrace.Event("STARTUP_FAILED", error.ToString());
        }
    }

    public void NoteSettingsOpenFailure(Exception error)
    {
        lock (_gate)
        {
            _state.SettingsOpenFailures++;
            if (_state.SettingsOpenFailures >= FailedStartupThreshold)
                _state.SafeModeLatch = true;
            Persist();
            UiPerformanceTrace.Event("MAIN_SETTINGS_OPEN_FAILED",
                $"count={_state.SettingsOpenFailures} error={error}");
        }
    }

    public void NoteSettingsOpened()
    {
        lock (_gate)
        {
            if (_state.SettingsOpenFailures == 0) return;
            _state.SettingsOpenFailures = 0;
            Persist();
        }
    }

    public void RequestNormalRestart()
    {
        lock (_gate)
        {
            _state.ForceNormalNext = true;
            _state.TrialNormalStart = true;
            _state.SafeModeLatch = false;
            Persist();
            UiPerformanceTrace.Event("SAFE_MODE_EXIT_REQUESTED", _state.Reason);
        }
    }

    public void MarkGracefulExit()
    {
        lock (_gate)
        {
            if (!_begun || _state.AttemptStatus != "pending") return;
            _state.AttemptStatus = "graceful";
            Persist();
        }
    }

    private static StartupRecoveryState ReadState()
    {
        try
        {
            // Adopt the previous marker without moving/deleting the user's
            // data-root copy. The independent local store works with a bad DB.
            if (!File.Exists(StatePath))
            {
                var legacy = Path.Combine(StorageRootService.Root, "startup-recovery.json");
                if (File.Exists(legacy))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
                    File.Copy(legacy, StatePath, overwrite: false);
                }
            }
            return File.Exists(StatePath)
                ? JsonSerializer.Deserialize<StartupRecoveryState>(
                    File.ReadAllText(StatePath)) ?? new()
                : new();
        }
        catch (Exception error) when (error is IOException or JsonException or
                                      UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("SAFE_MODE_STATE_READ_FAILED",
                error.ToString());
            try
            {
                if (File.Exists(StatePath))
                    File.Copy(StatePath, Path.Combine(
                        Path.GetDirectoryName(StatePath)!,
                        "startup-recovery.invalid." +
                        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json"),
                        overwrite: false);
            }
            catch (Exception copyError) when (copyError is IOException or
                                              UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("SAFE_MODE_CONFIG_ISOLATION_FAILED",
                    copyError.ToString());
            }
            return new StartupRecoveryState
            {
                SafeModeLatch = false,
                Reason = "État de démarrage illisible."
            };
        }
    }

    private static bool PreviousProcessTerminatedOnThisBoot(StartupRecoveryState state)
    {
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (state.OwnerProcessId <= 0 || state.OwnerStartTicks <= 0 ||
            Math.Abs((state.BootUtc - boot).TotalMinutes) > 2)
        {
            UiPerformanceTrace.Event("STARTUP_STALE_MARKER", "reason=legacy_or_previous_boot not_counted_as_crash=true");
            return false;
        }
        try
        {
            using var owner = Process.GetProcessById(state.OwnerProcessId);
            return owner.StartTime.ToUniversalTime().Ticks != state.OwnerStartTicks;
        }
        catch (ArgumentException) { return true; } // exited process, same boot
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { UiPerformanceTrace.Event("STARTUP_MARKER_OWNER_UNAVAILABLE", error.Message); return false; }
    }

    /// <summary>Read-only check: an unfinished critical mutation must not be
    /// replayed automatically during a recovery startup.</summary>
    public static string? FindInterruptedCriticalOperation()
    {
        if (!File.Exists(FuzeCatalogDatabase.DatabasePath)) return null;
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = FuzeCatalogDatabase.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT count(*) FROM operation_journal
                WHERE state IN ('InProgress', 'UndoInProgress',
                                'RecoveryRequired');
                """;
            var count = Convert.ToInt32(command.ExecuteScalar());
            return count > 0
                ? $"{count} opération(s) critique(s) interrompue(s)."
                : null;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 1 &&
                                            error.Message.Contains("no such table",
                                                StringComparison.OrdinalIgnoreCase))
        {
            // Older valid catalogues have not created the journal yet.
            return null;
        }
        catch (Exception error) when (error is SqliteException or IOException or
                                      UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("SAFE_MODE_JOURNAL_CHECK_FAILED",
                error.ToString());
            return null;
        }
    }

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(_state));
                File.Move(temporary, StatePath, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("SAFE_MODE_STATE_WRITE_FAILED",
                error.ToString());
        }
    }
}
