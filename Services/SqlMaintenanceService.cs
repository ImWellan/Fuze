using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

internal sealed record SqlMaintenanceIssue(string Code,
    SqlMaintenanceStage Stage, string Details, bool Critical,
    DateTime DetectedUtc);

internal sealed class SqlMaintenanceState
{
    public DateTime FirstObservedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastAttemptUtc { get; set; }
    public DateTime LastSuccessUtc { get; set; }
    public DateTime LastAnomalyUtc { get; set; }
    public DateTime NextAttemptUtc { get; set; }
    public DateTime LastQuickCheckUtc { get; set; }
    public DateTime LastIndexCheckUtc { get; set; }
    public DateTime LastWalCheckpointUtc { get; set; }
    public DateTime LastRelationCheckUtc { get; set; }
    public DateTime LastStatisticsUpdateUtc { get; set; }
    public DateTime LastGrowthCheckUtc { get; set; }
    public long LastDatabaseBytes { get; set; }
    public long LastWalBytes { get; set; }
    public long LastMediaCount { get; set; }
    public List<SqlMaintenanceIssue> Issues { get; set; } = [];
}

/// <summary>
/// One short, low-priority step per idle window. Findings are durable
/// diagnostics for the Health Center, never automatic media repairs.
/// </summary>
internal sealed class SqlMaintenanceService : IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(20);
    private static readonly string StatePath = Path.Combine(
        StorageRootService.Root, "sql-maintenance.json");
    private readonly MediaRepository _repository;
    private readonly BackgroundTaskScheduler _scheduler;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SqlMaintenanceState _state;
    private int _running;
    private long _lastDeferredLogTick;

    internal SqlMaintenanceService(MediaRepository repository,
        BackgroundTaskScheduler scheduler)
    {
        _repository = repository;
        _scheduler = scheduler;
        _state = LoadSnapshot();
    }

    internal static SqlMaintenanceState LoadSnapshot()
    {
        try
        {
            var state = File.Exists(StatePath)
                ? JsonSerializer.Deserialize<SqlMaintenanceState>(
                    File.ReadAllText(StatePath)) ?? new()
                : new();
            state.Issues ??= [];
            if (state.FirstObservedUtc == default)
                state.FirstObservedUtc = DateTime.UtcNow;
            return state;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or
                                      JsonException)
        {
            UiPerformanceTrace.Event("SQL_MAINTENANCE_STATE_READ_FAILED",
                error.ToString());
            return new();
        }
    }

    internal async Task TryRunIfIdleAsync(bool applicationReady)
    {
        if (!applicationReady)
        {
            LogDeferred("application busy");
            return;
        }
        if (_shutdown.IsCancellationRequested ||
            Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return;
        try
        {
            var now = DateTime.UtcNow;
            if (now < _state.NextAttemptUtc ||
                !File.Exists(FuzeCatalogDatabase.DatabasePath) ||
                FuzeBackupService.IsBusy)
            {
                LogDeferred("backup, retry window or no database");
                return;
            }
            var stage = NextDueStage(now);
            if (stage is null) return;
            if (!_scheduler.TryAcquireIdleMaintenance(QuietPeriod,
                    out var idleInterruption))
            {
                LogDeferred("scheduler or recent UI activity");
                return;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                _shutdown.Token, idleInterruption);
            UiPerformanceTrace.Event("SQL_MAINTENANCE_SCHEDULED",
                $"stage={stage}");
            try
            {
                var result = await _scheduler.Schedule(
                    "sql.maintenance", BackgroundWorkPriority.Maintenance,
                    BackgroundResource.Sql, token =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (FuzeBackupService.IsBusy)
                            throw new OperationCanceledException(token);
                        _state.LastAttemptUtc = DateTime.UtcNow;
                        Persist();
                        UiPerformanceTrace.Event("SQL_MAINTENANCE_STARTED",
                            $"stage={stage}");
                        return _repository.RunSqlMaintenanceStage(stage.Value,
                            token);
                    }, key: "sql.maintenance", cancellationToken: linked.Token)
                    .ConfigureAwait(false);
                Apply(result, DateTime.UtcNow);
                UiPerformanceTrace.Event("SQL_MAINTENANCE_COMPLETE",
                    $"stage={stage} issues={result.Findings.Count}");
            }
            catch (OperationCanceledException)
            {
                _state.NextAttemptUtc = DateTime.UtcNow.AddMinutes(5);
                Persist();
                UiPerformanceTrace.Event("SQL_MAINTENANCE_PAUSED",
                    $"stage={stage} reason=activity_or_shutdown");
            }
            catch (Exception error)
            {
                _state.NextAttemptUtc = DateTime.UtcNow.AddHours(1);
                Persist();
                UiPerformanceTrace.Event("SQL_MAINTENANCE_FAILED",
                    $"stage={stage} error={error}");
            }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private SqlMaintenanceStage? NextDueStage(DateTime now)
    {
        if (now - _state.LastQuickCheckUtc >= TimeSpan.FromDays(7))
            return SqlMaintenanceStage.QuickCheck;
        if (now - _state.LastIndexCheckUtc >= TimeSpan.FromDays(7))
            return SqlMaintenanceStage.Indexes;
        var walBytes = SafeLength(FuzeCatalogDatabase.DatabasePath + "-wal");
        if (walBytes >= 32L * 1024 * 1024 &&
            now - _state.LastWalCheckpointUtc >= TimeSpan.FromHours(12))
            return SqlMaintenanceStage.WalCheckpoint;
        if (now - _state.LastRelationCheckUtc >= TimeSpan.FromDays(7))
            return SqlMaintenanceStage.Relations;
        if (now - _state.LastGrowthCheckUtc >= TimeSpan.FromDays(1))
            return SqlMaintenanceStage.Growth;
        var dbBytes = SafeLength(FuzeCatalogDatabase.DatabasePath);
        if (dbBytes >= 32L * 1024 * 1024 &&
            now - _state.FirstObservedUtc >= TimeSpan.FromDays(7) &&
            now - _state.LastStatisticsUpdateUtc >= TimeSpan.FromDays(30))
            return SqlMaintenanceStage.Statistics;
        return null;
    }

    private void Apply(SqlMaintenanceProbeResult result, DateTime now)
    {
        _state.LastSuccessUtc = now;
        _state.NextAttemptUtc = DateTime.MinValue;
        _state.Issues.RemoveAll(item => item.Stage == result.Stage);
        foreach (var finding in result.Findings)
        {
            _state.Issues.Add(new SqlMaintenanceIssue(finding.Code,
                result.Stage, finding.Details, finding.Critical, now));
            _state.LastAnomalyUtc = now;
        }
        switch (result.Stage)
        {
            case SqlMaintenanceStage.QuickCheck:
                _state.LastQuickCheckUtc = now;
                break;
            case SqlMaintenanceStage.Indexes:
                _state.LastIndexCheckUtc = now;
                break;
            case SqlMaintenanceStage.WalCheckpoint:
                _state.LastWalCheckpointUtc = now;
                break;
            case SqlMaintenanceStage.Relations:
                _state.LastRelationCheckUtc = now;
                break;
            case SqlMaintenanceStage.Statistics:
                _state.LastStatisticsUpdateUtc = now;
                break;
            case SqlMaintenanceStage.Growth:
                if (_state.LastDatabaseBytes > 16L * 1024 * 1024 &&
                    result.DatabaseBytes > _state.LastDatabaseBytes * 3 / 2 &&
                    result.MediaCount <= _state.LastMediaCount * 11 / 10 + 10)
                {
                    _state.Issues.Add(new SqlMaintenanceIssue("database-growth",
                        result.Stage,
                        "La base a grossi fortement sans augmentation comparable du catalogue.",
                        false, now));
                    _state.LastAnomalyUtc = now;
                    UiPerformanceTrace.Event("SQL_DATABASE_GROWTH_WARNING",
                        $"before={_state.LastDatabaseBytes} after={result.DatabaseBytes} " +
                        $"media_before={_state.LastMediaCount} media_after={result.MediaCount}");
                }
                _state.LastDatabaseBytes = result.DatabaseBytes;
                _state.LastWalBytes = result.WalBytes;
                _state.LastMediaCount = result.MediaCount;
                _state.LastGrowthCheckUtc = now;
                break;
        }
        Persist();
    }

    private void LogDeferred(string reason)
    {
        var now = Environment.TickCount64;
        if (now - _lastDeferredLogTick < 60_000) return;
        _lastDeferredLogTick = now;
        UiPerformanceTrace.Event("SQL_MAINTENANCE_DEFERRED", reason);
    }

    internal void ResolveIssue(string code)
    {
        _state.Issues.RemoveAll(item => string.Equals(item.Code, code,
            StringComparison.Ordinal));
        if (code.StartsWith("index-missing:", StringComparison.Ordinal))
            _state.LastIndexCheckUtc = DateTime.MinValue;
        Persist();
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
            UiPerformanceTrace.Event("SQL_MAINTENANCE_STATE_WRITE_FAILED",
                error.ToString());
        }
    }

    private static long SafeLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        { return 0; }
    }

    public void Dispose() => _shutdown.Cancel();
}
