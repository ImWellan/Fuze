using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>
/// Bounded, passive recorder. Its timer reads managed snapshots only: never mpv,
/// WPF or SQL. A native wait remains visible before the corresponding call returns.
/// PLAYBACK_RESTART is an engine readiness signal, NOT proof of pixels on screen.
/// </summary>
internal sealed class PlaybackFlightRecorder : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string> _nativeSnapshot;
    private readonly Queue<FlightEvent> _events = new();
    private readonly Dictionary<long, NativeCall> _calls = [];
    private readonly List<Incident> _incidents = [];
    private readonly Timer _timer;
    private Transition? _transition;
    private string? _queuedNext;
    private PlaybackStallContext? _uiContext;
    private string _scheduler = "not sampled yet";
    private long _sequence, _generation;
    private int _ticking, _disposed, _writeFailureReported;

    internal PlaybackFlightRecorder(Func<string> nativeSnapshot)
    {
        _nativeSnapshot = nativeSnapshot;
        _timer = new Timer(Tick, null, 500, 500);
    }

    internal long Generation { get { lock (_gate) return _transition?.Id ?? 0; } }

    internal void BeginRequest(string location, bool startPaused)
    {
        lock (_gate)
        {
            EndTransition("superseded_by_request");
            _queuedNext = null;
            _transition = new Transition(++_generation, "load_request", location, startPaused);
            Record("load_requested", location);
        }
    }

    internal void StartFile()
    {
        lock (_gate)
        {
            if (_transition is not { WaitingForStart: true })
            {
                EndTransition("superseded_by_native_start");
                // The previous loaded path is deliberately NOT used for the new file.
                _transition = new Transition(++_generation, "native_playlist_advance", "not resolved yet", false);
            }
            _transition.WaitingForStart = false;
            _queuedNext = null;
            Record("START_FILE_received", "before property reads or UI dispatch");
        }
    }

    internal void FileIdentity(string location)
    {
        lock (_gate)
        {
            if (_transition is not null)
            {
                _transition.Location = location;
                _transition.IdentityConfirmed = true;
            }
            Record("native_file_identity", location);
        }
    }

    internal void NativeEvent(string stage)
    {
        lock (_gate)
        {
            Record(stage + "_received", "native event thread; before handler/property reads");
            if (stage == "PLAYBACK_RESTART" && _transition is { Finished: false })
                _transition.EngineReady = true;
        }
    }

    internal void UiStage(long generation, string stage, string? location, string? detail = null,
        bool surfaceReady = false)
    {
        lock (_gate)
        {
            var current = _transition is not null && _transition.Id == generation &&
                string.Equals(_transition.Location, location, StringComparison.OrdinalIgnoreCase);
            Record(stage, $"event_generation={generation}; current={current}; path={location}; {detail}");
            if (!current || _transition!.Finished) return;
            if (stage == "restart_ui_processed") _transition.UiReady = true;
            if (surfaceReady || stage == "surface_reveal_applied") _transition.SurfaceReady = true;
            if (_transition.EngineReady && _transition.UiReady && _transition.SurfaceReady)
            {
                _transition.Finished = true;
                _transition.Outcome = "engine_ui_surface_ready";
                Record("transition_ready", "engine signal, matching UI callback and surface ready; pixels not measured");
            }
        }
    }

    internal void EndTransition(string reason)
    {
        lock (_gate)
        {
            if (_transition is not { Finished: false }) return;
            _transition.Finished = true;
            _transition.Outcome = reason;
            Record("transition_ended", reason);
        }
    }

    internal void EndFile(string reason, string? location)
    {
        lock (_gate)
        {
            // loadfile replace emits END_FILE for the OLD source before START_FILE.
            if (_transition is { WaitingForStart: false } transition &&
                string.Equals(transition.Location, location, StringComparison.OrdinalIgnoreCase))
                EndTransition("end_file_" + reason);
        }
    }

    internal void QueueNext(string? location)
    {
        lock (_gate)
        {
            _queuedNext = location;
            Record("queued_next_requested", location ?? "cleared");
        }
    }

    internal void Eof(string? endedLocation)
    {
        lock (_gate)
        {
            Record("EOF", endedLocation ?? "unknown source");
            if (_queuedNext is null) return;
            EndTransition("previous_source_eof");
            _transition = new Transition(++_generation, "eof_waiting_for_queued_source", _queuedNext, false);
            Record("awaiting_queued_source", "requested target only; native identity not confirmed yet");
        }
    }

    internal void Stage(string stage, string? detail = null)
    {
        lock (_gate) Record(stage, detail ?? string.Empty);
    }

    internal void SampleContext(PlaybackStallContext context, string scheduler)
    {
        lock (_gate) { _uiContext = context; _scheduler = scheduler; }
    }

    internal NativeScope EnterNative(string operation, string? location, bool trace = false)
    {
        lock (_gate)
        {
            if (_disposed != 0) return default;
            var call = new NativeCall(++_sequence, _transition?.Id ?? 0, Stopwatch.GetTimestamp(),
                DateTime.UtcNow, Environment.CurrentManagedThreadId, operation, Clip(location ?? "?"), trace);
            _calls[call.Id] = call;
            if (trace) Record("native_call_begin", $"call={call.Id}; operation={operation}; path={call.Location}");
            return new NativeScope(this, call.Id);
        }
    }

    private void ExitNative(long id)
    {
        lock (_gate)
        {
            if (!_calls.Remove(id, out var call)) return;
            var elapsed = Stopwatch.GetElapsedTime(call.Started).TotalMilliseconds;
            if (call.Trace || elapsed >= 100)
                Record("native_call_end", $"call={id}; generation={call.Generation}; operation={call.Operation}; " +
                    $"thread={call.Thread}; elapsed_ms={elapsed:F1}; path={call.Location}");
        }
    }

    internal readonly struct NativeScope(PlaybackFlightRecorder owner, long id) : IDisposable
    {
        public void Dispose() => owner?.ExitNative(id);
    }

    internal object Snapshot()
    {
        lock (_gate)
            return new
            {
                Transition = _transition is null ? null : new
                {
                    _transition.Id, _transition.Origin, Location = Clip(_transition.Location),
                    _transition.IdentityConfirmed, _transition.StartPaused,
                    _transition.EngineReady, _transition.UiReady, _transition.SurfaceReady, _transition.Finished,
                    _transition.Outcome,
                    ElapsedMilliseconds = Stopwatch.GetElapsedTime(_transition.Started).TotalMilliseconds
                },
                PendingNativeCalls = _calls.Values.Select(call => new
                {
                    call.Id, call.Generation, call.Operation, call.Location, call.Thread, call.Utc,
                    ElapsedMilliseconds = Stopwatch.GetElapsedTime(call.Started).TotalMilliseconds
                }).ToArray(),
                LastUiContext = _uiContext,
                Scheduler = _scheduler,
                CachedNative = _nativeSnapshot(),
                NativeSnapshotMeaning = "cached values; zero time/duration is not proof of an unloaded file",
                LastUserAction = UiPerformanceTrace.LastInputDescription,
                Events = _events.ToArray()
            };
    }

    private void Tick(object? unused)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try
        {
            var writes = new List<(Incident Incident, string Phase, object Snapshot)>();
            lock (_gate)
            {
                if (_transition is { Finished: false, Reported: false } transition &&
                    Stopwatch.GetElapsedTime(transition.Started).TotalSeconds >= 2)
                {
                    transition.Reported = true;
                    AddIncident($"transition={transition.Id}; engine_ready={transition.EngineReady}; " +
                        $"ui_ready={transition.UiReady}; surface_ready={transition.SurfaceReady}");
                }
                foreach (var call in _calls.Values.Where(call => !call.Reported &&
                    Stopwatch.GetElapsedTime(call.Started).TotalSeconds >= 2))
                {
                    call.Reported = true;
                    // One incident already captures all simultaneous pending calls.
                    if (!_incidents.Any(item => Stopwatch.GetElapsedTime(item.Started).TotalSeconds < 2))
                        AddIncident($"native_call={call.Id}; operation={call.Operation}; generation={call.Generation}");
                }
                foreach (var incident in _incidents.ToArray())
                {
                    var age = Stopwatch.GetElapsedTime(incident.Started).TotalSeconds;
                    var recovered = (_transition is null || _transition.Finished || _transition.Id != incident.Generation) &&
                        !_calls.Values.Any(call => call.Started <= incident.Started);
                    var phase = !incident.InitialWritten ? "initial" :
                        recovered && !incident.RecoveryWritten ? "recovered" :
                        age >= 10 && !incident.FollowupWritten ? "followup" :
                        age >= 120 ? "timeout" : null;
                    if (phase is null) continue;
                    writes.Add((incident, phase, Snapshot()));
                    incident.InitialWritten = true;
                    if (phase == "recovered") incident.RecoveryWritten = true;
                    if (phase == "followup") incident.FollowupWritten = true;
                    if (phase == "timeout" || (incident.RecoveryWritten && incident.FollowupWritten))
                        _incidents.Remove(incident);
                }
            }
            foreach (var write in writes) WriteReport(write.Incident, write.Phase, write.Snapshot);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _writeFailureReported, 1) == 0)
                UiPerformanceTrace.Event("PLAYBACK_FLIGHT_RECORDER_FAILED", error.GetType().Name);
        }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    private void AddIncident(string reason)
    {
        Record("diagnostic_triggered", reason);
        if (_incidents.Count >= 4) return;
        _incidents.Add(new Incident(_transition?.Id ?? 0, reason));
    }

    private void WriteReport(Incident incident, string phase, object snapshot)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Fuze", "PlaybackDiagnostics");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, incident.Id + "-" + phase + ".json");
        var report = new
        {
            incident.Id, incident.Reason, Phase = phase, TimestampUtc = DateTime.UtcNow,
            ProcessId = Environment.ProcessId, Snapshot = snapshot,
            Interpretation = "Readiness timeout or slow native call, not visual detection of a black frame. " +
                "PLAYBACK_RESTART also occurs after seeks. Paused loads/audio-only files may be legitimate waits. " +
                "Recovered means the recorded wait ended (possibly stop/replacement), not proof of visible video; see Outcome.",
            AutomaticRecovery = "none; no command, seek, restart, screenshot or renderer reset",
            PerformanceLog = UiPerformanceTrace.FilePath,
            RecentPlaybackEvents = UiPerformanceTrace.RecentPlaybackEvents().Select(Clip).ToArray()
        };
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(file + ".tmp", file, true);
        // Separate retention from UI stall reports; at most 24 incidents, 3 small snapshots each.
        foreach (var group in new DirectoryInfo(directory).EnumerateFiles("TRANSITION-*.json")
            .GroupBy(item => item.Name[..item.Name.LastIndexOf('-')])
            .OrderByDescending(group => group.Max(item => item.LastWriteTimeUtc)).Skip(24))
            foreach (var old in group) old.Delete();
        UiPerformanceTrace.Event("PLAYBACK_TRANSITION_DIAGNOSTIC", $"id={incident.Id}; phase={phase}; path={file}");
    }

    private void Record(string stage, string detail)
    {
        var entry = new FlightEvent(DateTime.UtcNow, Stopwatch.GetTimestamp(), _transition?.Id ?? 0,
            Environment.CurrentManagedThreadId, stage, Clip(detail));
        _events.Enqueue(entry);
        while (_events.Count > 384) _events.Dequeue();
        UiPerformanceTrace.Event("PLAYBACK_FLIGHT", $"generation={entry.Generation}; stage={stage}; {entry.Detail}");
    }

    // Do not retain URLs with credentials/query strings in this recorder.
    private static string Clip(string value)
    {
        if (value.Contains("://", StringComparison.Ordinal)) return "remote source (address omitted)";
        value = value.Replace('\r', ' ').Replace('\n', ' ');
        return value.Length <= 1400 ? value : value[..1400];
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _timer.Dispose();
    }

    private sealed record FlightEvent(DateTime Utc, long MonotonicTimestamp, long Generation,
        int Thread, string Stage, string Detail);
    private sealed record NativeCall(long Id, long Generation, long Started, DateTime Utc,
        int Thread, string Operation, string Location, bool Trace)
    { internal bool Reported { get; set; } }
    private sealed class Transition(long id, string origin, string location, bool startPaused)
    {
        internal readonly long Id = id, Started = Stopwatch.GetTimestamp();
        internal readonly string Origin = origin;
        internal readonly bool StartPaused = startPaused;
        internal string Location = location;
        internal string Outcome = "waiting";
        internal bool WaitingForStart = true, IdentityConfirmed, EngineReady, UiReady, SurfaceReady, Finished, Reported;
    }
    private sealed class Incident(long generation, string reason)
    {
        internal readonly string Id = $"TRANSITION-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        internal readonly long Generation = generation, Started = Stopwatch.GetTimestamp();
        internal readonly string Reason = reason;
        internal bool InitialWritten, RecoveryWritten, FollowupWritten;
    }
}
