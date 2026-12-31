using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace FusePlayer.Services;

internal sealed partial class StartupCoordinator
{
    private readonly object _phaseGate = new();
    private readonly Dictionary<string, StartupStepSnapshot> _steps = StartupPhaseCatalog.All
        .ToDictionary(step => step.Id, step => new StartupStepSnapshot(step, StartupStepResult.NotStarted));
    private readonly Dictionary<string, string> _context = new()
    {
        ["db.state"] = "not started", ["repository.state"] = "not started",
        ["preferences.state"] = "not started", ["theme.state"] = "not started",
        ["home.state"] = "not started", ["navigation.state"] = "not started",
        ["menus.state"] = "not started", ["scheduler.state"] = "not started"
    };
    private readonly Queue<string> _events = new();
    private readonly HashSet<string> _recoveryIds = [];
    private readonly List<Task> _reportWrites = [];
    private string _currentPhase = StartupPhaseCatalog.Preferences;
    private string _diagnosticId = "", _failurePhase = "", _failureSummary = "";
    private StartupReportLocation? _failureReport;
    internal string AttemptId { get; } = Guid.NewGuid().ToString("N");
    internal string CurrentPhase { get { lock (_phaseGate) return _currentPhase; } }
    public string DiagnosticId => _diagnosticId;
    public string FailurePhaseLabel => LocalizationService.Get(_failurePhase);
    public string FailureSummary => _failureSummary;
    internal Task DiagnosticTask { get; private set; } = Task.CompletedTask;
    internal StartupReportLocation? FailureReport => _failureReport;

    internal void ObserveDiagnosticTask(Task task)
    {
        lock (_phaseGate) _reportWrites.Add(task);
        _ = task.ContinueWith(completed => Diagnostic("STARTUP_REPORT_TASK_FAILED", completed.Exception!.ToString()),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    internal void SaveTerminatingDiagnostic(Exception error)
    {
        try
        {
            var phase = error is StartupPhaseException specific ? specific.Definition : StartupPhaseCatalog.Get(CurrentPhase);
            var report = CreateReport(phase, error, null);
            var saved = StartupDiagnosticStore.Save(report);
            Diagnostic("STARTUP_TERMINATING_REPORT", $"id={saved.Id} path={saved.TextPath}");
        }
        catch (Exception diagnosticError) { Diagnostic("STARTUP_TERMINATING_REPORT_FAILED", diagnosticError.ToString()); }
    }

    internal void SetContext(string name, object? value)
    { lock (_phaseGate) _context[name] = value?.ToString() ?? "unavailable"; }
    private void RememberEvent(string name, string detail)
    {
        lock (_phaseGate)
        {
            _events.Enqueue($"{DateTime.UtcNow:O} +{_clock.ElapsedMilliseconds}ms {name} {detail}");
            while (_events.Count > 200) _events.Dequeue();
        }
    }

    internal async Task RunPhaseAsync(string id, Func<CancellationToken, Task> action,
        Func<Exception, CancellationToken, Task>? fallback = null)
    {
        await RunPhaseAsync(id, async token => { await action(token); return true; },
            fallback is null ? null : async (error, token) => { await fallback(error, token); return true; });
    }

    internal async Task<T> RunPhaseAsync<T>(string id, Func<CancellationToken, Task<T>> action,
        Func<Exception, CancellationToken, Task<T>>? fallback = null)
    {
        var definition = StartupPhaseCatalog.Get(id);
        Cancellation.ThrowIfCancellationRequested();
        lock (_phaseGate)
        {
            var missing = definition.Dependencies.Where(dependency => _steps[dependency].Result is not
                (StartupStepResult.Succeeded or StartupStepResult.Recovered or StartupStepResult.Skipped)).ToArray();
            if (missing.Length != 0)
                throw new StartupPhaseException(definition, new InvalidOperationException("Dépendances non prêtes : " + string.Join(", ", missing)));
            _currentPhase = id;
        }
        var clock = Stopwatch.StartNew();
        var started = DateTime.UtcNow;
        Exception? failure = null;
        for (var attempt = 1; attempt <= definition.MaximumAttempts; attempt++)
        {
            Cancellation.ThrowIfCancellationRequested();
            Update(StartupStepResult.Running, attempt);
            Diagnostic("STARTUP_STEP_BEGIN", $"phase={id} service={definition.Service} criticality={definition.Criticality} attempt={attempt} thread={Environment.CurrentManagedThreadId}");
            try
            {
#if DEBUG
                // Development only: absent from Release and never persisted.
                if (Environment.GetEnvironmentVariable("FUSE_FAIL_STARTUP_AT") == id)
                    throw new InvalidOperationException("Injected development failure: " + id);
#endif
                var operation = action(Cancellation);
                // No artificial global deadline. A phase may opt into a real
                // bounded operation; never retry a timed-out, still-live task.
                T result;
                if (definition.TimeoutMilliseconds is { } deadline)
                {
                    try { result = await operation.WaitAsync(TimeSpan.FromMilliseconds(deadline), Cancellation); }
                    catch (TimeoutException)
                    {
                        _ = operation.ContinueWith(task => Diagnostic("STARTUP_TIMED_OUT_OPERATION_FINISHED",
                            $"phase={id} error={task.Exception}"), TaskScheduler.Default);
                        throw;
                    }
                }
                else result = await operation;
                Cancellation.ThrowIfCancellationRequested();
                Update(StartupStepResult.Succeeded, attempt);
                return result;
            }
            catch (OperationCanceledException) when (IsClosing)
            { Update(StartupStepResult.Cancelled, attempt); throw; }
            catch (Exception error)
            {
                failure = error;
                Diagnostic("STARTUP_STEP_EXCEPTION", $"phase={id} attempt={attempt} thread={Environment.CurrentManagedThreadId} error={error}");
                if (attempt < definition.MaximumAttempts && StartupPhaseCatalog.IsTransient(error))
                {
                    Diagnostic("STARTUP_STEP_RETRY", $"phase={id} next_attempt={attempt + 1} reason=transient_lock");
                    await Task.Delay(TimeSpan.FromMilliseconds(attempt * 150), Cancellation);
                    continue;
                }
                Update(StartupStepResult.Failed, attempt, error.ToString());
                break;
            }
        }
        Cancellation.ThrowIfCancellationRequested();
        if (fallback is not null && definition.Criticality != StartupCriticality.Critical)
        {
            try
            {
                var result = await fallback(failure!, Cancellation);
                Update(StartupStepResult.Recovered, Attempt(), failure!.ToString(), definition.Fallback);
                await RecordRecoveryAsync(definition, failure, definition.Fallback ?? "Fonction temporairement indisponible.");
                return result;
            }
            catch (OperationCanceledException) when (IsClosing) { throw; }
            catch (Exception recoveryError)
            {
                failure = new AggregateException("La récupération a également échoué.", failure!, recoveryError);
                Update(StartupStepResult.Failed, Attempt(), failure.ToString());
            }
        }
        throw new StartupPhaseException(definition, failure!);

        int Attempt() { lock (_phaseGate) return _steps[id].Attempt; }

        void Update(StartupStepResult result, int attempt, string? error = null, string? recovery = null)
        {
            lock (_phaseGate) _steps[id] = new(definition, result, started, clock.Elapsed.TotalMilliseconds,
                attempt, Environment.CurrentManagedThreadId, error, recovery);
            Diagnostic("STARTUP_STEP_" + result.ToString().ToUpperInvariant(),
                $"phase={id} elapsed_ms={clock.ElapsedMilliseconds} attempt={attempt} recovery={recovery}");
        }
    }

    internal void SkipPhase(string id, string reason)
    {
        lock (_phaseGate) _steps[id] = new(StartupPhaseCatalog.Get(id), StartupStepResult.Skipped, Recovery: reason);
        Diagnostic("STARTUP_STEP_SKIPPED", $"phase={id} reason={reason}");
    }

    private StartupReport CreateReport(StartupPhaseDefinition phase, Exception error, string? recovery)
    {
        Dictionary<string, string> context;
        StartupStepSnapshot[] steps;
        string[] events;
        lock (_phaseGate)
        {
            context = new(_context);
            steps = StartupPhaseCatalog.All.Select(step => _steps[step.Id]).Select(step => step.Result == StartupStepResult.Running && step.StartedUtc.HasValue
                ? step with { DurationMilliseconds = (DateTime.UtcNow - step.StartedUtc.Value).TotalMilliseconds } : step).ToArray();
            events = _events.ToArray();
        }
        context["application.version"] = typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";
        context["process.bitness"] = Environment.Is64BitProcess ? "64" : "32";
        context["windows.uptime_ms"] = Environment.TickCount64.ToString();
        context["dispatcher.thread"] = _dispatcher.Thread.ManagedThreadId.ToString();
        context["failure.thread"] = Environment.CurrentManagedThreadId.ToString();
        var chain = new List<StartupExceptionDetail>();
        void Add(Exception exception)
        {
            chain.Add(new(exception.GetType().FullName ?? exception.GetType().Name, exception.Message, exception.HResult, exception.StackTrace));
            if (exception is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) Add(inner);
            else if (exception.InnerException is { } inner) Add(inner);
        }
        Add(error);
        foreach (var step in steps)
            context.TryAdd("step." + step.Definition.Id, step.Result.ToString());
        var summary = recovery is null
            ? $"L’étape « {phase.Label} » a échoué. Vos données ne sont pas supprimées."
            : $"Fuze a récupéré d’une erreur dans « {phase.Label} ». {recovery}";
        return new(StartupDiagnosticStore.NewId(), AttemptId, DateTime.UtcNow, context["application.version"],
            RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription, Environment.ProcessId,
            Environment.CurrentManagedThreadId, _clock.Elapsed.TotalMilliseconds, phase.Id, phase.Service,
            phase.Criticality.ToString(), summary, error.ToString(), chain.ToArray(), steps, context, events,
            StartupDiagnosticStore.ChangesFromLastGood(context), recovery);
    }

    private void BeginFailureDiagnostic(Exception error)
    {
        var phase = error is StartupPhaseException specific ? specific.Definition : StartupPhaseCatalog.Get(CurrentPhase);
        var report = CreateReport(phase, error, null);
        _diagnosticId = report.Id; _failurePhase = phase.Label; _failureSummary = report.Summary;
        Changed(nameof(DiagnosticId)); Changed(nameof(FailurePhaseLabel)); Changed(nameof(FailureSummary));
        DiagnosticTask = PersistFailureAsync(report);
    }

    private void CaptureSlowDiagnostic()
    {
        if (HasFailed || IsClosing || IsReady) return;
        var phase = StartupPhaseCatalog.Get(CurrentPhase);
        var description = RunningPhaseDescription();
        var report = CreateReport(phase, new InvalidOperationException("Point de diagnostic de durée ; aucune annulation ou réparation. " + description), null)
            with
        {
            Classification = "Slow (not failed)",
            Summary = "Le démarrage est plus long que prévu. Opérations actives : " + description,
            Exception = "Aucune exception d’exécution signalée. Ceci est un instantané d’un démarrage encore en cours.",
            Exceptions = []
        };
        _diagnosticId = report.Id; _failurePhase = phase.Label;
        Changed(nameof(DiagnosticId)); Changed(nameof(FailurePhaseLabel));
        DiagnosticTask = PersistSlowAsync(report);
    }

    private async Task PersistSlowAsync(StartupReport report)
    {
        var saved = await StartupDiagnosticStore.SaveAsync(report);
        if (_diagnosticId == report.Id) _failureReport = saved;
    }

    private async Task PersistFailureAsync(StartupReport report)
    {
        _failureReport = await StartupDiagnosticStore.SaveAsync(report);
        Diagnostic("STARTUP_DIAGNOSTIC_CREATED", $"id={report.Id} path={_failureReport.TextPath} write_error={_failureReport.WriteError}");
        await StartupDiagnosticStore.CompleteAttemptAsync(AttemptId, false, false, report.ElapsedMilliseconds, report.Phase, report.Context);
    }

    internal async Task RecordRecoveryAsync(StartupPhaseDefinition phase, Exception error, string recovery)
    {
        try
        {
            lock (_phaseGate)
            {
                var previous = _steps[phase.Id];
                _steps[phase.Id] = previous with { Result = StartupStepResult.Recovered, Error = error.ToString(), Recovery = recovery };
            }
            var report = CreateReport(phase, error, recovery);
            var location = await StartupDiagnosticStore.SaveAsync(report);
            lock (_phaseGate) _recoveryIds.Add(report.Id);
            await StartupDiagnosticStore.ObserveRecoveryAsync(location, phase.Id, report.Summary);
            Diagnostic("STARTUP_RECOVERED", $"phase={phase.Id} diagnostic={report.Id} action={recovery}");
        }
        catch (Exception diagnosticError)
        {
            Diagnostic("STARTUP_RECOVERY_REPORT_FAILED", $"phase={phase.Id} original_error={error} diagnostic_error={diagnosticError}");
            // Reporting is infrastructure, not an additional readiness gate.
        }
    }

    internal string RunningPhaseDescription()
    {
        lock (_phaseGate) return string.Join("; ", _steps.Values.Where(step => step.Result == StartupStepResult.Running)
            .Select(step => $"{step.Definition.Id}/{step.Definition.Service} thread={step.ThreadId} elapsed_ms={(DateTime.UtcNow - step.StartedUtc!.Value).TotalMilliseconds:F0}"));
    }

    internal async Task CompleteTelemetryAsync(bool safeMode)
    {
        Task[] reports;
        HashSet<string> current;
        Dictionary<string, string> context;
        lock (_phaseGate) { reports = _reportWrites.ToArray(); current = new(_recoveryIds); context = new(_context); }
        await Task.WhenAll(reports);
        context["startup.recovery_ids"] = string.Join(",", current);
        context["application.version"] = typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";
        await StartupDiagnosticStore.CompleteAttemptAsync(AttemptId, true, safeMode, _clock.Elapsed.TotalMilliseconds, CurrentPhase, context);
        if (!safeMode) await StartupDiagnosticStore.ResolvePreviousObservationsAsync(current);
    }
}
