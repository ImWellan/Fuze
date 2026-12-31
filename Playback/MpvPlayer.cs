using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FusePlayer.Services;

namespace FusePlayer.Playback;

public enum PlaybackState
{
    NothingSpecial,
    Opening,
    Buffering,
    Playing,
    Paused,
    Stopped,
    Ended,
    Error
}

public enum AudioOutputStatus
{
    Unknown,
    Active,
    Missing
}

public enum MpvTrackType
{
    Video,
    Audio,
    Text,
    Unknown
}

public sealed record TrackDescription(int Id, string Name);

public sealed record ChapterDescription(long TimeOffset, string Name);

public sealed record AudioDeviceDescription(string Name, string Description);

public sealed record SubtitleRenderPreferences(
    string Encoding,
    string Font,
    int FontSize,
    string TextColor,
    string BorderColor,
    double BorderSize,
    bool Shadow,
    bool ForcePosition,
    string Position,
    int MarginX,
    int MarginY,
    bool ScaleWithWindow);

public sealed record TitleOverlayPreferences(
    string Position,
    string Font,
    int FontSize,
    string TextColor,
    string BorderColor,
    double BorderSize,
    bool Shadow,
    int MarginX,
    int MarginY,
    bool ScaleWithWindow);

public enum AudioOutputMode
{
    Automatic,
    Mono,
    Stereo,
    LeftChannel,
    RightChannel,
    ReversedStereo
}

[Flags]
public enum AudioTreatmentMode
{
    None = 0,
    Night = 1,
    DialogueBoost = 2,
    HeadphoneBinaural = 4,
    SurroundDownmix = 8
}

public sealed class MpvTrackData
{
    public MpvVideoTrackData Video { get; } = new();
    public MpvAudioTrackData Audio { get; } = new();
}

public sealed class MpvVideoTrackData
{
    public uint Width { get; set; }
    public uint Height { get; set; }
    public double PixelAspectRatio { get; set; } = 1;
    public double DisplayAspectRatio { get; set; }
    public int Rotation { get; set; }
    public uint FrameRateNum { get; set; }
    public uint FrameRateDen { get; set; }
}

public sealed class MpvAudioTrackData
{
    public uint Channels { get; set; }
}

public sealed class MpvMediaTrack
{
    public int Id { get; init; }
    public MpvTrackType TrackType { get; init; }
    public string Codec { get; init; } = string.Empty;
    public string? Language { get; init; }
    public string? Description { get; init; }
    public bool IsDefault { get; init; }
    public bool IsForced { get; init; }
    public long Bitrate { get; init; }
    public MpvTrackData Data { get; init; } = new();
}

public sealed class MpvMedia(string location) : IDisposable
{
    private MpvMediaTrack[] _tracks = [];

    public string Location { get; } = location;
    public MpvMediaTrack[] Tracks
    {
        get => Volatile.Read(ref _tracks);
        internal set => Volatile.Write(ref _tracks, value ?? []);
    }

    public string CodecDescription(MpvTrackType trackType, string codec) => codec;

    public void Dispose()
    {
    }
}

public sealed class BufferingEventArgs(float cache) : EventArgs
{
    public float Cache { get; } = cache;
}

public sealed class MpvStartupDiagnosticEventArgs(string stage, string details,
    long timestamp) : EventArgs
{
    public string Stage { get; } = stage;
    public string Details { get; } = details;
    public long Timestamp { get; } = timestamp;
}

public sealed class MpvException(string message) : Exception(message);

public sealed class VideoCadenceEventArgs(string location, double fps, string source) : EventArgs
{
    public string Location { get; } = location;
    public double FramesPerSecond { get; } = fps;
    public string Source { get; } = source;
}

/// <summary>
/// Thin managed owner for one libmpv client. The public surface is deliberately
/// small and tailored to Fuze; all decoding, timing and presentation remain in
/// libmpv.
/// </summary>
public sealed partial class MpvPlayer : IDisposable
{
    private readonly PlaybackFlightRecorder _flightRecorder;
    public MpvPlayer() => _flightRecorder = new PlaybackFlightRecorder(PassivePlaybackDiagnostic);
    internal long PlaybackDiagnosticGeneration => _flightRecorder.Generation;
    internal object PlaybackFlightSnapshot() => _flightRecorder.Snapshot();
    internal void TracePlaybackUi(long generation, string stage, string? location, string? detail = null,
        bool surfaceReady = false) =>
        _flightRecorder.UiStage(generation, stage, location, detail, surfaceReady);
    internal void SamplePlaybackDiagnosticContext(PlaybackStallContext context, string scheduler) =>
        _flightRecorder.SampleContext(context, scheduler);

    private string _rendererDiagnostic = "renderer=not-yet-configured";
    private int _rendererWarnings;
    // Never queries libmpv or takes a media lifetime lock. Safe even when the UI is stalled.
    internal string PassivePlaybackDiagnostic() =>
        $"state={_state} paused={_pauseRequested} time_ms={Time} duration_ms={Length} " +
        $"buffer_ahead_ms={BufferedTime} {Volatile.Read(ref _rendererDiagnostic)}";
    // Une minute de réserve est suffisante pour absorber les variations d'un
    // disque ou d'un partage réseau avant la première image. Cette limite ne
    // sert qu'au démarrage : dès que la lecture est lancée, la fenêtre de
    // lecture anticipée est libérée et mpv continue de remplir le cache sans
    // le découper artificiellement en tranches d'une minute.
    private const int MaximumStartupMpvLogMessages = 400;
    private static readonly string[] StartupMpvLogPrefixes =
    [
        "cplayer", "demux", "ffmpeg", "file", "stream", "cache",
        "vd", "ad", "vo", "ao", "mkv"
    ];

    private const ulong ObservePause = 1;
    private const ulong ObserveTracks = 2;
    private const ulong ObserveChapter = 3;
    private const ulong ObserveBuffering = 4;
    private const ulong ObserveIdle = 5;
    private const ulong ObserveDuration = 6;
    private const ulong ObserveTimePosition = 7;
    private const ulong ObserveAudioTrack = 8;
    private const ulong ObserveVideoTrack = 9;
    private const ulong ObserveSubtitleTrack = 10;
    private const ulong ObserveChapterList = 11;
    private const ulong ObserveDemuxerCacheTime = 12;
    private const ulong ObserveAudioOutput = 13;
    private const ulong ObservePlaybackSpeed = 14;
    private float _observedPlaybackSpeed = 1;

    private readonly object _lifetimeLock = new();
    private readonly object _startupVerboseLogLock = new();
    private readonly List<string> _startupVerboseLogLines = [];
    private IntPtr _handle;
    private IntPtr _windowHandle;
    private Thread? _eventThread;
    private bool _disposing;
    private bool _engineShutdown;
    private CancellationTokenSource? _videoCadenceCancellation;
    private string? _videoCadenceSamplingLocation;
    private VideoCadenceEventArgs? _lastVideoCadence;
    private int _videoCadenceSamplingTrack = -1;
    public bool DisplayCadenceDetectionEnabled { get; set; }
    private bool _initialized;
    private double _engineInitializationMilliseconds;
    private bool _playPending;
    private bool _playPendingPaused;
    private double? _playPendingStartSeconds;
    // L'état de mise en mémoire tampon peut rester signalé après une pause
    // prolongée. Conserver la demande de pause séparément de l'état de
    // décodage évite qu'un clic de reprise soit interprété comme une seconde
    // pause.
    private volatile bool _pauseRequested;
    private string? _loadedLocation;
    private long _nativeSeekSequence;
    private SeekRestartSnapshot? _latestSeekRestart;
    private PlaybackState _state = PlaybackState.NothingSpecial;
    private int _volume = 100;
    private bool _mute;
    private float _rate = 1f;
    private string _aspectRatio = "16:9";
    private double _videoZoom;
    private double _videoPanX;
    private double _videoPanY;
    private string _videoOutput = "auto";
    private string _audioDevice = "auto";
    private bool _audioFallbackActive;
    private string EffectiveAudioDevice => _audioFallbackActive ? "auto" : _audioDevice;
    private AudioOutputMode _audioOutputMode = AudioOutputMode.Automatic;
    private AudioTreatmentMode _audioTreatmentMode = AudioTreatmentMode.None;
    private bool _audioPassthrough;
    private bool _audioExclusive;
    private bool _hardwareDecoding = true;
    private bool _deinterlacing;
    private string _hdrMode = "auto";
    private bool _startupDiagnosticsAwaitingFirstFrame;
    private long _lastStartupBufferTraceTimestamp;
    private long _startupVerboseLoggingStartedAt;
    private int _startupVerboseLogMessageCount;
    private volatile bool _startupVerboseLoggingActive;
    private bool _startupVerboseLogTruncationReported;
    private int _runtimeMpvWarningCount;
    private long _loadCommandStartedTimestamp;
    private bool _autoLoadExternalSubtitles;
    private bool _audioNormalization;
    private string? _cachedAudioOutput;
    private int _audioOutputObserved;
    private SubtitleRenderPreferences _subtitlePreferences = new(
        "auto", "Arial", 42, "#FFFFFFFF", "#FF000000", 2.5,
        true, false, "bottom-center", 20, 36, true);
    private long _videoSyncMilliseconds;
    private long _audioSyncMilliseconds;
    private long _subtitleSyncMilliseconds;
    private MpvMedia? _media;
    // Ces valeurs sont lues par le dispatcher WPF jusqu'à 25 fois par seconde.
    // Les interroger directement auprès de libmpv pendant un chargement ou une
    // recherche exacte peut bloquer le thread d'interface. Le thread d'événements
    // mpv maintient donc un instantané sans verrou que l'interface peut consulter.
    private long _cachedLengthMilliseconds;
    private long _cachedTimeMilliseconds;
    private long _cachedBufferedTimeMilliseconds;
    private int _cachedAudioTrack = -1;
    private int _cachedVideoTrack = -1;
    private int _cachedSubtitleTrack = -1;
    private int _cachedChapterCount;
    private long _asyncCommandSequence = 1000;
    private readonly object _asyncCommandRepliesLock = new();
    private readonly Dictionary<ulong, Action<int>> _asyncCommandReplies = [];
    private readonly object _mediaTransitionLock = new();
    private PendingMediaLoad? _pendingMediaLoad;
    private bool _mediaTransitionActive;

    private sealed record PendingMediaLoad(
        string Location,
        bool StartPaused,
        double? StartSeconds);


    public event EventHandler? Opening;
    public event EventHandler<BufferingEventArgs>? Buffering;
    public event EventHandler? Playing;
    public event EventHandler? Paused;
    public event EventHandler? Stopped;
    public event EventHandler? EncounteredError;
    public event EventHandler? EndReached;
    public event EventHandler? ESAdded;
    public event EventHandler? ESDeleted;
    public event EventHandler? ESSelected;
    public event EventHandler? ChapterChanged;
    public event EventHandler? FileLoaded;
    public event EventHandler? VideoReconfigured;
    public event EventHandler? AudioReconfigured;
    public event EventHandler? PlaybackRestarted;
    public event EventHandler<VideoCadenceEventArgs>? VideoCadenceDetected;
    public event EventHandler? SessionLost;
    // Cached stream samples only; subscribers must never do I/O here.
    internal event Action<long, long, float>? PlaybackSample;
    internal event EventHandler? PlaybackSourceChanging;
    internal event EventHandler? PlaybackPositionDiscontinuity;
    public event EventHandler<MpvStartupDiagnosticEventArgs>? StartupDiagnostic;

    public MpvMedia? Media
    {
        get => _media;
        set
        {
            _media = value;
            if (value is null)
                _loadedLocation = null;
            ResetCachedPlaybackState();
        }
    }

    public IntPtr Hwnd
    {
        get => _windowHandle;
        set
        {
            if (value != IntPtr.Zero)
                AttachWindow(value);
        }
    }

    public PlaybackState State => _state;
    public bool IsPlaying => _state is PlaybackState.Playing or PlaybackState.Buffering;
    public bool IsPaused => _pauseRequested;
    public bool IsInitialized => _initialized;
    public double EngineInitializationMilliseconds => _engineInitializationMilliseconds;
    public string? LoadedLocation => _loadedLocation;

    public long Length => Volatile.Read(ref _cachedLengthMilliseconds);
    public long Time => Volatile.Read(ref _cachedTimeMilliseconds);
    internal sealed record SeekRestartSnapshot(long Sequence, string? Location, long? Position);
    internal long NativeSeekSequence => Volatile.Read(ref _nativeSeekSequence);
    internal SeekRestartSnapshot? LatestSeekRestart => Volatile.Read(ref _latestSeekRestart);
    /// <summary>
    /// Dernier horodatage que le démultiplexeur estime déjà disponible dans
    /// son cache. Cette valeur est maintenue par le thread d'événements mpv;
    /// l'interface peut donc l'afficher sans interroger libmpv sur le thread WPF.
    /// </summary>
    public long BufferedTime
    {
        get => Volatile.Read(ref _cachedBufferedTimeMilliseconds);
    }
    public string? MetadataTitle
    {
        get
        {
            var title = GetProperty("metadata/by-key/title")?.Trim();
            if (!string.IsNullOrWhiteSpace(title))
                return title;

            var count = Math.Max(0, GetInt32("metadata/list/count"));
            for (var index = 0; index < count; index++)
            {
                var key = GetProperty($"metadata/list/{index}/key");
                if (!string.Equals(key, "title", StringComparison.OrdinalIgnoreCase))
                    continue;

                title = GetProperty($"metadata/list/{index}/value")?.Trim();
                return string.IsNullOrWhiteSpace(title) ? null : title;
            }

            return null;
        }
    }

    public int Volume
    {
        get => (int)Math.Round(GetDouble("volume", _volume));
        set
        {
            var requested = Math.Clamp(value, 0, 200);
            if (_volume == requested)
                return;
            _volume = requested;
            SetProperty("volume", _volume.ToString(CultureInfo.InvariantCulture));
        }
    }

    public bool Mute
    {
        get => GetBoolean("mute", _mute);
        set
        {
            if (_mute == value)
                return;
            _mute = value;
            SetProperty("mute", value ? "yes" : "no");
        }
    }

    public string AspectRatio
    {
        get => _aspectRatio;
        set
        {
            SetVideoAspectRatio(value);
        }
    }

    // Kept for the existing presentation call site. libmpv owns the actual GPU
    // scale and uses the complete host surface.
    public float Scale { get; set; }

    public int ChapterCount => Math.Max(0, Volatile.Read(ref _cachedChapterCount));
    public int Chapter => GetInt32("chapter", -1);

    public int AudioTrack => Volatile.Read(ref _cachedAudioTrack);
    public int VideoTrack => Volatile.Read(ref _cachedVideoTrack);
    public int Spu => Volatile.Read(ref _cachedSubtitleTrack);
    public TrackDescription[] VideoTrackDescription => GetTrackDescriptions(MpvTrackType.Video, false);
    public TrackDescription[] AudioTrackDescription => GetTrackDescriptions(MpvTrackType.Audio, false);
    public TrackDescription[] SpuDescription => GetTrackDescriptions(MpvTrackType.Text, true);
    public int VideoTrackCount => GetCachedTracks().Count(track => track.TrackType == MpvTrackType.Video);
    public int AudioTrackCount => GetCachedTracks().Count(track => track.TrackType == MpvTrackType.Audio);
    public int SpuCount => GetCachedTracks().Count(track => track.TrackType == MpvTrackType.Text) + 1;
    // Menus and session persistence need the user's choice, not a temporary route.
    public string AudioDevice => Volatile.Read(ref _audioDevice);
    /// <summary>
    /// Indique si libmpv possède encore une sortie audio active. La valeur
    /// « current-ao » devient « null » lorsque le périphérique disparaît ou
    /// que la chaîne audio reste suspendue, alors que la vidéo peut continuer.
    /// </summary>
    public AudioOutputStatus CurrentAudioOutputStatus
    {
        get
        {
            if (Volatile.Read(ref _audioOutputObserved) == 0)
                return AudioOutputStatus.Unknown;
            var output = Volatile.Read(ref _cachedAudioOutput);
            return Volatile.Read(ref _audioOutputParametersValid) != 0 &&
                   !string.IsNullOrWhiteSpace(output) &&
                   !string.Equals(output, "null", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(output, "disabled", StringComparison.OrdinalIgnoreCase)
                ? AudioOutputStatus.Active : AudioOutputStatus.Missing;
        }
    }
    public bool HasActiveAudioOutput =>
        CurrentAudioOutputStatus == AudioOutputStatus.Active;
    public string? CurrentAudioOutput => Volatile.Read(ref _cachedAudioOutput);

    /// <summary>
    /// Low-frequency diagnostic snapshot. Call from a worker, never from a
    /// video callback or WPF input handler.
    /// </summary>
    public string CaptureAudioHealthSnapshot()
    {
        var audioTrack = AudioTrack;
        var track = GetCachedTracks().FirstOrDefault(candidate =>
            candidate.TrackType == MpvTrackType.Audio &&
            candidate.Id == audioTrack);
        return $"loaded={_loadedLocation ?? "?"} " +
               $"aid={audioTrack} codec={track?.Codec ?? "?"} " +
               $"ao={GetProperty("current-ao") ?? "?"} " +
               $"device={GetProperty("audio-device") ?? "?"} " +
               $"rate={GetProperty("audio-out-params/samplerate") ?? "?"} " +
               $"channels={GetProperty("audio-out-params/channels") ?? "?"} " +
               $"format={GetProperty("audio-out-params/format") ?? "?"} " +
               $"audio_buffer={GetProperty("audio-buffer") ?? "?"} " +
               $"cache_seconds={GetProperty("demuxer-cache-time") ?? "?"} " +
               $"cache_percent={GetProperty("cache-buffering-state") ?? "?"} " +
               $"avsync={GetProperty("avsync") ?? "?"} " +
               $"dropped={GetProperty("drop-frame-count") ?? "?"} " +
               $"mistimed={GetProperty("mistimed-frame-count") ?? "?"} " +
               $"audio_delay={GetProperty("audio-delay") ?? "?"} " +
               $"state={State}";
    }
    public AudioOutputMode AudioMode => _audioOutputMode;
    public AudioTreatmentMode AudioTreatment => _audioTreatmentMode;
    public bool AudioPassthrough => _audioPassthrough;
    public bool AudioExclusive => _audioExclusive;
    public string VideoOutput => _videoOutput;

    public bool ConfigureVideoOutput(string? output)
    {
        if (_initialized)
            return false;

        _videoOutput = NormalizeVideoOutput(output);
        return true;
    }

    public bool SetHardwareDecoding(bool enabled)
    {
        _hardwareDecoding = enabled;
        return !_initialized || SetProperty("hwdec", enabled ? "auto-safe" : "no");
    }

    public bool SetDeinterlacing(bool enabled)
    {
        _deinterlacing = enabled;
        return !_initialized || SetProperty("deinterlace", enabled ? "yes" : "no");
    }

    public bool SetHdrMode(string? mode)
    {
        _hdrMode = mode?.Trim().ToLowerInvariant() switch
        {
            "yes" or "on" or "enabled" => "yes",
            "no" or "off" or "disabled" => "no",
            _ => "auto"
        };

        if (!_initialized)
            return true;

        var hint = _hdrMode == "no" ? "no" : "yes";
        var toneMapping = _hdrMode == "no" ? "no" : "auto";
        return SetProperty("target-colorspace-hint", hint) &&
               SetProperty("tone-mapping", toneMapping);
    }


    public bool SetExternalSubtitleAutoLoad(bool enabled)
    {
        _autoLoadExternalSubtitles = enabled;
        return !_initialized || SetProperty("sub-auto", enabled ? "fuzzy" : "no");
    }

    public bool SetAudioNormalization(bool enabled)
    {
        if (_audioNormalization == enabled)
            return true;
        _audioNormalization = enabled;
        return !_initialized || ApplyAudioConfiguration();
    }

    public AudioDeviceDescription[] AudioDeviceDescriptions
    {
        get
        {
            var count = Math.Max(0, GetInt32("audio-device-list/count"));
            var devices = new List<AudioDeviceDescription>(count);
            for (var index = 0; index < count; index++)
            {
                var prefix = $"audio-device-list/{index}/";
                var name = GetProperty(prefix + "name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var description = GetProperty(prefix + "description")?.Trim();
                devices.Add(new AudioDeviceDescription(name,
                    string.IsNullOrWhiteSpace(description) ? name : description));
            }

            return [.. devices];
        }
    }

    public void AttachWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || _disposing)
            return;

        lock (_lifetimeLock)
        {
            if (_initialized)
            {
                // Le même moteur mpv peut passer de la surface principale au
                // mini-lecteur sans recréer la lecture. L'option wid est
                // marquée UPDATE_VO dans mpv et réattache la sortie vidéo au
                // nouveau HWND en conservant le temps, l'audio et les pistes.
                if (_windowHandle != windowHandle)
                {
                    var value = windowHandle.ToInt64().ToString(CultureInfo.InvariantCulture);
                    if (SetProperty("wid", value))
                        _windowHandle = windowHandle;
                }
                return;
            }

            _windowHandle = windowHandle;
            InitializeEngine();
        }
    }

    public bool Play() => PlayCore(startPaused: false, startSeconds: null);

    public bool PlayFrom(TimeSpan position) => PlayCore(
        startPaused: false,
        startSeconds: Math.Max(0, position.TotalSeconds));

    /// <summary>
    /// Charge le média sans laisser le son prendre de l'avance sur la première
    /// image. L'interface peut alors terminer son placement avant de relancer
    /// la lecture avec <see cref="SetPause"/>.
    /// </summary>
    public bool PlayPaused() => PlayCore(startPaused: true, startSeconds: null);

    /// <summary>
    /// Conserve uniquement le média courant et place un seul fichier juste
    /// après lui dans la liste interne de mpv. Avec prefetch-playlist, mpv peut
    /// ouvrir ce fichier avant la fin du média courant et l'enchaîner sans
    /// repasser par un loadfile replace complet.
    /// </summary>
    public bool QueueNextMedia(string location)
    {
        if (!_initialized || _disposing || string.IsNullOrWhiteSpace(location))
            return false;

        if (CommandAsync("playlist-clear") < 0)
            return false;

        var accepted = CommandAsync("loadfile", location, "append") >= 0;
        _flightRecorder.QueueNext(accepted ? location : null);
        return accepted;
    }

    public void ClearQueuedMedia()
    {
        _flightRecorder.QueueNext(null);
        if (_initialized && !_disposing)
            CommandAsync("playlist-clear");
    }

    internal bool TryClearQueuedMediaImmediately()
    {
        if (Command("playlist-clear") < 0)
            return false;
        _flightRecorder.QueueNext(null);
        return true;
    }

    /// <summary>
    /// Rattache le modèle Fuze au fichier que mpv vient d'ouvrir lui-même en
    /// avançant dans sa liste. Aucun rechargement du fichier n'est effectué.
    /// </summary>
    public void AdoptLoadedMedia(MpvMedia media)
    {
        ArgumentNullException.ThrowIfNull(media);
        _media = media;
        _loadedLocation = media.Location;
        RefreshMediaTracks();
        RefreshCachedPlaybackState();
    }

    public void RenderPausedFrame()
    {
        if (_initialized && !_disposing)
            Command("frame-step");
    }

    private bool PlayCore(bool startPaused, double? startSeconds)
    {
        if (_media is null || _disposing)
            return false;

        if (!_initialized)
        {
            _playPending = true;
            _playPendingPaused = startPaused;
            _playPendingStartSeconds = startSeconds;
            _pauseRequested = startPaused;
            return true;
        }

        lock (_mediaTransitionLock)
        {
            if (!_mediaTransitionActive &&
                string.Equals(_loadedLocation, _media.Location, StringComparison.Ordinal))
            {
                SetPause(startPaused);
                return true;
            }
        }

        _state = PlaybackState.Opening;
        Opening?.Invoke(this, EventArgs.Empty);
        // Régler la propriété avant loadfile sans annoncer Playing/Paused :
        // mpv n'a encore ni fichier chargé ni première image à ce moment-ci.
        _pauseRequested = startPaused;
        SetProperty("pause", startPaused ? "yes" : "no");
        var request = new PendingMediaLoad(_media.Location, startPaused, startSeconds);
        QueueMediaLoad(request);
        // Les préférences sont déjà persistées dans le moteur et chaque
        // setter les applique au moment où elles changent. Les renvoyer toutes
        // pendant chaque loadfile réinitialisait notamment le décodage vidéo
        // et la sortie audio au pire moment de la transition.
        return true;
    }

    private void QueueMediaLoad(PendingMediaLoad request)
    {
        var beginTransition = false;
        lock (_mediaTransitionLock)
        {
            // Un clic ultérieur remplace la demande encore en attente. Une
            // seule transition mpv est exécutée à la fois afin que deux
            // loadfile ne puissent jamais se dépasser.
            _pendingMediaLoad = request;
            if (!_mediaTransitionActive)
            {
                _mediaTransitionActive = true;
                beginTransition = true;
            }
        }

        if (beginTransition)
            ContinueMediaTransition();
    }

    private void ContinueMediaTransition()
    {
        PendingMediaLoad? request;
        lock (_mediaTransitionLock)
        {
            request = _pendingMediaLoad;
            _pendingMediaLoad = null;
            if (request is null)
            {
                _mediaTransitionActive = false;
                return;
            }
        }

        QueueMediaReplacement(request);
    }

    private void QueueMediaReplacement(PendingMediaLoad request)
    {
        lock (_mediaTransitionLock)
        {
            if (_pendingMediaLoad is not null)
            {
                // La demande capturée n'a jamais été chargée; prendre la plus
                // récente sans émettre une commande intermédiaire inutile.
                request = _pendingMediaLoad;
                _pendingMediaLoad = null;
            }
        }

        _flightRecorder.BeginRequest(request.Location, request.StartPaused);
        if (_startupVerboseLoggingActive)
            EndStartupVerboseLogging("remplacement du média avant PLAYBACK_RESTART");

        _pauseRequested = request.StartPaused;
        SetProperty("pause", request.StartPaused ? "yes" : "no");
        // Chaque nouveau média recommence avec sa réserve initiale. Le profil
        // précédent peut avoir déjà été promu en remplissage continu.
        _startupDiagnosticsAwaitingFirstFrame = false;
        _lastStartupBufferTraceTimestamp = 0;
        var cacheProfileStarted = Stopwatch.GetTimestamp();
        ResetPlaybackCacheProfile(request.Location);
        EmitStartupDiagnostic("profil de cache appliqué",
            $"directLocal={!_initialCachePauseActive}; buffering={_bufferingEnabled}; " +
            $"initialPause={_initialCachePauseActive}; wait={InitialPlaybackBufferSeconds}s; " +
            BuildStartupCacheState(), cacheProfileStarted);

        // Une reprise sur image-clé évite le décodage précis potentiellement
        // très long depuis le GOP précédent. Le cache initial empêche ensuite
        // la demi-seconde de lecture suivie d'un arrêt de plusieurs secondes.
        var options = request.StartSeconds is > 0
            ? $"start={request.StartSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture)},hr-seek=no"
            : null;
        // `loadfile replace` ferme lui-même le média précédent avant d'ouvrir
        // le nouveau. Envoyer d'abord `stop` ajoutait une transition complète
        // et attendait inutilement le démontage du démultiplexeur. La commande
        // asynchrone demeure sérialisée ici, donc deux médias ne peuvent pas
        // rester actifs simultanément.
        var loadCommandStarted = Stopwatch.GetTimestamp();
        _loadCommandStartedTimestamp = loadCommandStarted;
        BeginStartupVerboseLogging();
        EmitStartupDiagnostic("envoi de loadfile", request.Location);
        var result = options is null
            ? CommandAsync(error => CompleteMediaLoad(request, error),
                "loadfile", request.Location, "replace")
            : CommandAsync(error => CompleteMediaLoad(request, error),
                "loadfile", request.Location, "replace", "-1", options);
        EmitStartupDiagnostic("loadfile transmis à libmpv",
            $"résultat={result}", loadCommandStarted);

        if (result < 0)
            CompleteFailedMediaTransition();
    }


    private void CompleteMediaLoad(PendingMediaLoad request, int error)
    {
        var commandElapsed = _loadCommandStartedTimestamp > 0
            ? Stopwatch.GetElapsedTime(_loadCommandStartedTimestamp).TotalMilliseconds
            : 0;
        EmitStartupDiagnostic("réponse de loadfile",
            $"erreur={error}; durée commande={commandElapsed:0.0} ms");
        lock (_mediaTransitionLock)
        {
            if (error >= 0)
                _loadedLocation = request.Location;
        }

        if (error < 0)
        {
            CompleteFailedMediaTransition();
            return;
        }

        ContinueMediaTransition();
    }

    private void CompleteFailedMediaTransition()
    {
        lock (_mediaTransitionLock)
        {
            _loadedLocation = null;
            _mediaTransitionActive = false;
        }
        _state = PlaybackState.Error;
        EncounteredError?.Invoke(this, EventArgs.Empty);
    }

    public void SetPause(bool paused)
    {
        _pauseRequested = paused;
        if (!_initialized)
            return;

        SetProperty("pause", paused ? "yes" : "no");
        UpdatePauseState(paused);
    }

    public void Stop()
    {
        _flightRecorder.EndTransition("explicit_stop");
        _flightRecorder.QueueNext(null);
        CancelVideoCadence();
        _playPending = false;
        _playPendingPaused = false;
        _playPendingStartSeconds = null;
        _pauseRequested = false;
        lock (_mediaTransitionLock)
        {
            _pendingMediaLoad = null;
            _loadedLocation = null;
        }
        if (_initialized)
            Command("stop");
        SetState(PlaybackState.Stopped, Stopped);
    }

    internal bool TrySeekTo(TimeSpan position)
    {
        var seconds = Math.Max(0, position.TotalSeconds);
        return Command("seek", seconds.ToString("0.###", CultureInfo.InvariantCulture), "absolute", "exact") >= 0;
    }

    /// <summary>
    /// Reprend rapidement près du point sauvegardé. Un fichier sans index ou
    /// avec de très longs GOP peut obliger une recherche « exact » à décoder
    /// plusieurs minutes avant de rendre une image; la keyframe précédente est
    /// un compromis imperceptible pour une reprise et garde Fuse interactif.
    /// </summary>
    public void SeekToResumePoint(TimeSpan position)
    {
        var seconds = Math.Max(0, position.TotalSeconds);
        Command("seek", seconds.ToString("0.###", CultureInfo.InvariantCulture),
            "absolute+keyframes");
    }

    public bool SetRate(float rate)
    {
        _rate = Math.Clamp(rate, 0.01f, 100f);
        return SetProperty("speed", _rate.ToString(CultureInfo.InvariantCulture));
    }

    public bool SetAudioDevice(string name)
    {
        lock (_lifetimeLock)
        {
            var requested = string.IsNullOrWhiteSpace(name) ? "auto" : name.Trim();
            Interlocked.Increment(ref _audioChoiceRevision);
            if (string.Equals(_audioDevice, requested, StringComparison.OrdinalIgnoreCase))
                return true;
            var previous = _audioDevice;
            _audioDevice = requested;
            if (!_initialized || SetProperty("audio-device", requested))
            {
                _audioFallbackActive = false;
                return true;
            }

            _audioDevice = previous;
            return false;
        }
    }

    public bool SetVideoTrack(int id) =>
        SetProperty("vid", id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture));

    public bool SetVideoAspectRatio(string value)
    {
        var requested = string.IsNullOrWhiteSpace(value) ? "no" : value.Trim();
        var previous = _aspectRatio;
        var previousZoom = _videoZoom;
        var previousPanX = _videoPanX;
        var previousPanY = _videoPanY;
        _aspectRatio = requested;
        if (IsVideoFitToResolution)
            _videoZoom = _videoPanX = _videoPanY = 0;
        if (!_initialized || ApplyVideoFraming())
            return true;

        _aspectRatio = previous;
        _videoZoom = previousZoom;
        _videoPanX = previousPanX;
        _videoPanY = previousPanY;
        ApplyVideoFraming();
        return false;
    }

    // Persistent Fuse mode ID, never sent to mpv as an aspect override.
    public const string FitToResolutionAspect = "fit-resolution";
    private bool IsVideoFitToResolution => _aspectRatio == FitToResolutionAspect;
    private string NativeVideoAspect => IsVideoFitToResolution ? "no" : _aspectRatio;

    private bool ApplyVideoFraming()
    {
        // The VO fits the real, rotated/anamorphic video into its native child
        // viewport with min(viewportWidth/displayWidth, viewportHeight/displayHeight).
        // It recomputes this on source/rotation and window geometry changes.
        // Original and explicit ratios keep their historical panscan=1 behavior.
        return SetProperty("video-aspect-override", NativeVideoAspect) &&
            SetProperty("keepaspect", "yes") && SetProperty("video-unscaled", "no") &&
            SetProperty("panscan", IsVideoFitToResolution ? "0" : "1.0") &&
            SetProperty("video-zoom", _videoZoom.ToString("0.######", CultureInfo.InvariantCulture)) &&
            SetProperty("video-pan-x", _videoPanX.ToString("0.######", CultureInfo.InvariantCulture)) &&
            SetProperty("video-pan-y", _videoPanY.ToString("0.######", CultureInfo.InvariantCulture));
    }

    public bool SetVideoZoom(double value)
    {
        // libmpv exprime le zoom en paliers logarithmiques (2^zoom). La
        // limite précédente à 2 plafonnait donc toute valeur personnalisée
        // au-delà de 400 % : 500 % et 1 000 % finissaient avec le même zoom.
        // La valeur maximale de l'interface (1 000 %) correspond à log2(10).
        var requested = Math.Clamp(value, -2d, Math.Log(10d, 2d));
        if (IsVideoFitToResolution && requested != 0) return false;
        var previous = _videoZoom;
        _videoZoom = requested;
        if (!_initialized || SetProperty("video-zoom", requested.ToString("0.######", CultureInfo.InvariantCulture)))
            return true;

        _videoZoom = previous;
        return false;
    }

    public bool SetVideoPan(double x, double y)
    {
        // Les valeurs de pan de libmpv sont exprimées en fractions de la
        // vidéo mise à l'échelle. Une plage généreuse permet de déplacer une
        // image fortement zoomée sans laisser entrer de valeurs aberrantes.
        var requestedX = Math.Clamp(x, -2d, 2d);
        var requestedY = Math.Clamp(y, -2d, 2d);
        if (IsVideoFitToResolution && (requestedX != 0 || requestedY != 0)) return false;
        var previousX = _videoPanX;
        var previousY = _videoPanY;
        _videoPanX = requestedX;
        _videoPanY = requestedY;
        if (!_initialized ||
            (SetProperty("video-pan-x", requestedX.ToString("0.######", CultureInfo.InvariantCulture)) &&
             SetProperty("video-pan-y", requestedY.ToString("0.######", CultureInfo.InvariantCulture))))
            return true;

        _videoPanX = previousX;
        _videoPanY = previousY;
        return false;
    }

    public bool SetAudioOutputMode(AudioOutputMode mode)
    {
        if (_audioOutputMode == mode)
            return true;
        var previous = _audioOutputMode;
        _audioOutputMode = mode;
        if (!_initialized || ApplyAudioConfiguration())
            return true;

        _audioOutputMode = previous;
        ApplyAudioConfiguration();
        return false;
    }

    public bool SetAudioTreatmentMode(AudioTreatmentMode mode)
    {
        if (_audioTreatmentMode == mode)
            return true;
        var previous = _audioTreatmentMode;
        _audioTreatmentMode = mode;
        if (!_initialized || ApplyAudioConfiguration())
            return true;

        _audioTreatmentMode = previous;
        ApplyAudioConfiguration();
        return false;
    }

    public bool SetAudioPassthrough(bool enabled)
    {
        if (_audioPassthrough == enabled)
            return true;
        var previous = _audioPassthrough;
        _audioPassthrough = enabled;
        if (!_initialized || ApplyAudioConfiguration())
            return true;

        _audioPassthrough = previous;
        ApplyAudioConfiguration();
        return false;
    }

    public bool SetAudioExclusive(bool enabled)
    {
        if (_audioExclusive == enabled)
            return true;
        var previous = _audioExclusive;
        _audioExclusive = enabled;
        if (!_initialized || SetProperty("audio-exclusive", enabled ? "yes" : "no"))
            return true;

        _audioExclusive = previous;
        return false;
    }

    public bool SetTrackSynchronization(long videoMilliseconds, long audioMilliseconds,
        long subtitleMilliseconds)
    {
        videoMilliseconds = Math.Clamp(videoMilliseconds, -30000, 30000);
        audioMilliseconds = Math.Clamp(audioMilliseconds, -30000, 30000);
        subtitleMilliseconds = Math.Clamp(subtitleMilliseconds, -30000, 30000);
        if (_videoSyncMilliseconds == videoMilliseconds &&
            _audioSyncMilliseconds == audioMilliseconds &&
            _subtitleSyncMilliseconds == subtitleMilliseconds)
            return true;
        var previous = (_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds);
        _videoSyncMilliseconds = videoMilliseconds;
        _audioSyncMilliseconds = audioMilliseconds;
        _subtitleSyncMilliseconds = subtitleMilliseconds;
        if (!_initialized || ApplyTrackSynchronization())
            return true;

        (_videoSyncMilliseconds, _audioSyncMilliseconds, _subtitleSyncMilliseconds) = previous;
        ApplyTrackSynchronization();
        return false;
    }

    public bool SetAudioTrack(int id)
    {
        lock (_lifetimeLock)
        {
            var requested = id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture);
            if (_initialized && !SetProperty("aid", requested)) return false;
            _requestedAudioSelection = requested;
            Interlocked.Increment(ref _audioChoiceRevision);
            if (id >= 0) _lastWorkingAudioTrack = id;
            return true;
        }
    }

    /// <summary>
    /// Recrée uniquement la chaîne audio de la piste courante. Désactiver puis
    /// resélectionner la piste force libmpv à rattacher le décodeur et la
    /// sortie, sans recharger le fichier, la vidéo ou la position courante.
    /// </summary>
    public bool RefreshAudioOutput(string? expectedLocation = null,
        string? expectedDevice = null, bool confirmedOutputFailure = false,
        long? expectedPlaybackGeneration = null, long? expectedChoiceRevision = null,
        bool? useDefaultDevice = null)
    {
        lock (_lifetimeLock)
        lock (_mediaTransitionLock)
        {
        if (!_initialized || _disposing || _media is null)
            return false;
        // A queued recovery must not reset the next media, or an output that
        // became healthy again before the worker was scheduled.
        if ((expectedLocation is not null &&
             !string.Equals(_loadedLocation, expectedLocation,
                 StringComparison.OrdinalIgnoreCase)) ||
            (expectedDevice is not null && EffectiveAudioDevice != expectedDevice) ||
            (expectedPlaybackGeneration.HasValue && expectedPlaybackGeneration.Value != AudioPlaybackGeneration) ||
            (expectedChoiceRevision.HasValue && expectedChoiceRevision.Value != AudioChoiceRevision) ||
            _mediaTransitionActive || _requestedAudioSelection == "no" ||
            (!confirmedOutputFailure && CurrentAudioOutputStatus == AudioOutputStatus.Active))
            return false;

        var audioTrack = AudioTrack;
        // AO initialization failure deselects aid inside mpv. That is not a
        // user's "audio disabled" choice. Restore the intended/last good
        // track, or let mpv apply its normal automatic track selection.
        var trackId = _requestedAudioSelection != "auto" ? _requestedAudioSelection
            : audioTrack >= 0 ? audioTrack.ToString(CultureInfo.InvariantCulture)
            : _lastWorkingAudioTrack >= 0 && GetCachedTracks().Any(track =>
                track.TrackType == MpvTrackType.Audio && track.Id == _lastWorkingAudioTrack)
                ? _lastWorkingAudioTrack.ToString(CultureInfo.InvariantCulture) : "auto";
        var disabled = SetProperty("aid", "no");
        if (!disabled) return false; // Never open a second chain over the old one.
        var useFallback = useDefaultDevice ?? _audioFallbackActive;
        var route = useFallback ? "auto" : _audioDevice;
        var deviceApplied = SetProperty("audio-device", route);
        if (deviceApplied) _audioFallbackActive = useFallback;
        var restored = SetProperty("aid", trackId);
        // No loadfile/seek, pause rewrite, volume or filter reset. Those live
        // preferences remain owned by the current player/user interaction.
        // Accepted commands are NOT proof that WASAPI opened successfully.
        UiPerformanceTrace.Event("AUDIO_RECOVERY_COMMANDS",
            $"device={EffectiveAudioDevice} preferred={_audioDevice} track={trackId} device_applied={deviceApplied} restored={restored}");
        return deviceApplied && restored;
        }
    }

    public bool SetSpu(int id) => SetProperty("sid", id < 0 ? "no" : id.ToString(CultureInfo.InvariantCulture));

    public bool AddSubtitle(string path, bool select) =>
        Command("sub-add", path, select ? "select" : "auto") >= 0;

    internal (int Id, int Stream, bool External, string? Path, string? Codec) SelectedTrackSource(bool subtitle)
    {
        string prefix = subtitle ? "current-tracks/sub/" : "current-tracks/audio/";
        return (GetInt32(prefix + "id", -1), GetInt32(prefix + "ff-index", -1),
            GetBoolean(prefix + "external", false), GetProperty(prefix + "external-filename"), GetProperty(prefix + "codec"));
    }

    internal bool RemoveExternalSubtitle(int id) =>
        id >= 0 && Command("sub-remove", id.ToString(CultureInfo.InvariantCulture)) >= 0;

    internal int GetExternalSubtitleId(string path)
    {
        for (int index = 0, count = GetInt32("track-list/count"); index < count; index++)
        {
            string prefix = $"track-list/{index}/";
            if (GetProperty(prefix + "type") == "sub" &&
                string.Equals(GetProperty(prefix + "external-filename"), path, StringComparison.OrdinalIgnoreCase))
                return GetInt32(prefix + "id", -1);
        }
        return -1;
    }

    public bool SetSubtitlePreferences(SubtitleRenderPreferences preferences)
    {
        _subtitlePreferences = preferences with
        {
            Encoding = string.IsNullOrWhiteSpace(preferences.Encoding) ? "auto" : preferences.Encoding.Trim(),
            Font = string.IsNullOrWhiteSpace(preferences.Font) ? "Arial" : preferences.Font.Trim(),
            FontSize = Math.Clamp(preferences.FontSize, 12, 120),
            TextColor = NormalizeMpvColor(preferences.TextColor, "#FFFFFFFF"),
            BorderColor = NormalizeMpvColor(preferences.BorderColor, "#FF000000"),
            BorderSize = Math.Clamp(preferences.BorderSize, 0, 10),
            Position = NormalizeScreenPosition(preferences.Position),
            MarginX = Math.Clamp(preferences.MarginX, 0, 500),
            MarginY = Math.Clamp(preferences.MarginY, 0, 500)
        };
        return !_initialized || ApplySubtitlePreferences();
    }

    public bool ShowText(string text, int durationMilliseconds, TitleOverlayPreferences preferences)
    {
        if (!_initialized || string.IsNullOrWhiteSpace(text))
            return false;

        var (alignX, alignY) = GetMpvAlignment(preferences.Position);
        var applied = SetProperty("osd-align-x", alignX) &&
                      SetProperty("osd-align-y", alignY) &&
                      SetProperty("osd-font", string.IsNullOrWhiteSpace(preferences.Font)
                          ? "Arial"
                          : preferences.Font.Trim()) &&
                      SetProperty("osd-font-size", Math.Clamp(preferences.FontSize, 12, 120)
                          .ToString(CultureInfo.InvariantCulture)) &&
                      SetProperty("osd-scale-by-window", preferences.ScaleWithWindow ? "yes" : "no") &&
                      SetProperty("osd-color", NormalizeMpvColor(preferences.TextColor, "#FFFFFFFF")) &&
                      SetProperty("osd-border-color", NormalizeMpvColor(preferences.BorderColor, "#FF000000")) &&
                      SetProperty("osd-border-size", Math.Clamp(preferences.BorderSize, 0, 10)
                          .ToString("0.##", CultureInfo.InvariantCulture)) &&
                      SetProperty("osd-shadow-offset", preferences.Shadow ? "2" : "0") &&
                      SetProperty("osd-margin-x", Math.Clamp(preferences.MarginX, 0, 500)
                          .ToString(CultureInfo.InvariantCulture)) &&
                      SetProperty("osd-margin-y", Math.Clamp(preferences.MarginY, 0, 500)
                          .ToString(CultureInfo.InvariantCulture));
        return applied && Command("show-text", text, Math.Clamp(durationMilliseconds, 250, 30000)
            .ToString(CultureInfo.InvariantCulture), "0") >= 0;
    }

    public bool TakeSnapshot(string path) => Command("screenshot-to-file", path, "video") >= 0;

    public void NextChapter() => Command("add", "chapter", "1");
    public void PreviousChapter() => Command("add", "chapter", "-1");

    public ChapterDescription[] FullChapterDescriptions(int title)
    {
        var count = ChapterCount;
        var chapters = new List<ChapterDescription>(count);
        for (var index = 0; index < count; index++)
        {
            var seconds = GetDouble($"chapter-list/{index}/time");
            var name = GetProperty($"chapter-list/{index}/title");
            chapters.Add(new ChapterDescription(
                ToMilliseconds(seconds),
                string.IsNullOrWhiteSpace(name)
                    ? LocalizationService.Format("Chapitre {0}", index + 1)
                    : name));
        }

        return [.. chapters];
    }

    private void InitializeEngine()
    {
        var initializationStarted = Stopwatch.GetTimestamp();
        _handle = MpvNative.mpv_create();
        if (_handle == IntPtr.Zero)
            throw new MpvException("libmpv n'a pas pu créer le moteur de lecture.");

        SetOption("config", "no", required: true);
        SetOption("terminal", "no", required: true);
        SetOption("input-default-bindings", "no", required: true);
        SetOption("input-vo-keyboard", "no", required: true);
        SetOption("osc", "no", required: true);
        SetOption("osd-level", "0", required: true);
        SetOption("idle", "yes", required: true);
        SetOption("wid", _windowHandle.ToInt64().ToString(CultureInfo.InvariantCulture), required: true);
        // mpv ouvre l'entrée suivante de sa liste dès que la source courante
        // est suffisamment lue. Fuze n'y place qu'un seul prochain média.
        SetOption("prefetch-playlist", "yes");

        // Ne pas créer une sortie vidéo vide au démarrage. Le comportement
        // mpv normal attend qu'une vidéo soit réellement chargée, ce qui évite
        // d'exposer un HWND noir avant la première image.
        SetOption("force-window", "no");
        SetOption("video-latency-hacks", "no");

        ConfigureVideoOutputOptions();
        SetOption("profile", "high-quality");
        SetOption("hwdec", _hardwareDecoding ? "auto-safe" : "no");
        SetOption("deinterlace", _deinterlacing ? "yes" : "no");
        SetPlaybackCacheOptions();
        SetOption("target-colorspace-hint", "yes");
        SetOption("tone-mapping", _hdrMode == "no" ? "no" : "auto");
        SetOption("gamut-mapping-mode", "auto");
        SetOption("hdr-compute-peak", "auto");
        SetOption("dither-depth", "auto");
        SetOption("video-aspect-override", NativeVideoAspect);
        SetOption("keepaspect", "yes");
        SetOption("video-unscaled", "no");
        SetOption("panscan", IsVideoFitToResolution ? "0" : "1.0");
        SetOption("volume-max", "200");
        SetOption("sub-auto", _autoLoadExternalSubtitles ? "fuzzy" : "no");
        SetOption("audio-display", "no");
        // Preferences are applied before the first file can open an AO.
        SetOption("audio-device", EffectiveAudioDevice);
        SetOption("audio-exclusive", _audioExclusive ? "yes" : "no");
        SetOption("audio-spdif", _audioPassthrough ? "ac3,eac3,dts,dts-hd,truehd" : string.Empty);
        SetOption("aid", _requestedAudioSelection);
        MpvNative.mpv_request_log_messages(_handle, "warn");

        var result = MpvNative.mpv_initialize(_handle);
        if (result < 0)
        {
            var message = ErrorMessage(result);
            MpvNative.mpv_terminate_destroy(_handle);
            _handle = IntPtr.Zero;
            throw new MpvException($"libmpv n'a pas pu démarrer : {message}");
        }

        _initialized = true;
        var audioLogResult = MpvNative.mpv_request_log_messages(_handle, "warn");
        if (audioLogResult < 0) UiPerformanceTrace.Event("AUDIO_NATIVE_LOG_UNAVAILABLE", ErrorMessage(audioLogResult));
        UiPerformanceTrace.Event("AUDIO_ENGINE_INITIALIZED",
            $"device={EffectiveAudioDevice} preferred={_audioDevice} exclusive={_audioExclusive} audio_ready=false (no stream opened yet)");
        Observe(ObservePause, "pause");
        Observe(ObserveTracks, "track-list");
        Observe(ObserveChapter, "chapter");
        Observe(ObserveBuffering, "cache-buffering-state");
        Observe(ObserveIdle, "idle-active");
        Observe(ObserveDuration, "duration");
        Observe(ObserveTimePosition, "time-pos");
        Observe(ObserveAudioTrack, "aid");
        Observe(ObserveVideoTrack, "vid");
        Observe(ObserveSubtitleTrack, "sid");
        Observe(ObserveChapterList, "chapter-list");
        Observe(ObserveDemuxerCacheTime, "demuxer-cache-time");
        Observe(ObserveAudioOutput, "current-ao");
        Observe(ObservePlaybackSpeed, "speed");
        Observe(ObserveAudioDevices, "audio-device-list");
        Observe(ObserveAudioOutputParameters, "audio-out-params");

        ApplyRuntimePreferences();
        _engineInitializationMilliseconds = Stopwatch.GetElapsedTime(
            initializationStarted).TotalMilliseconds;
        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "Fuze libmpv events"
        };
        _eventThread.Start();

        if (_playPending)
        {
            var startPaused = _playPendingPaused;
            var startSeconds = _playPendingStartSeconds;
            _playPending = false;
            _playPendingPaused = false;
            _playPendingStartSeconds = null;
            PlayCore(startPaused, startSeconds);
        }
    }

    private void ConfigureVideoOutputOptions()
    {
        switch (_videoOutput)
        {
            case "d3d11":
                SetOption("vo", "gpu-next", required: true);
                SetOption("gpu-api", "d3d11");
                SetOption("gpu-context", "d3d11");
                break;
            case "d3d9":
                SetOption("vo", "gpu", required: true);
                SetOption("gpu-api", "opengl");
                SetOption("gpu-context", "angle");
                SetOption("angle-renderer", "d3d9");
                break;
            case "opengl":
                SetOption("vo", "gpu-next", required: true);
                SetOption("gpu-api", "opengl");
                SetOption("gpu-context", "win");
                break;
            case "software":
                SetOption("vo", "gpu", required: true);
                SetOption("gpu-api", "d3d11");
                SetOption("gpu-context", "d3d11");
                SetOption("d3d11-warp", "yes");
                break;
            default:
                SetOption("vo", "gpu-next", required: true);
                if (MpvNative.UsingBundledVulkanLoader)
                {
                    // A loader can satisfy imports without a Vulkan GPU driver.
                    SetOption("gpu-api", "d3d11");
                    SetOption("gpu-context", "d3d11");
                }
                break;
        }
    }

    private static string NormalizeVideoOutput(string? output) => output?.Trim().ToLowerInvariant() switch
    {
        "d3d11" => "d3d11",
        "d3d9" => "d3d9",
        "opengl" => "opengl",
        "software" => "software",
        _ => "auto"
    };

    private void ApplyRuntimePreferences()
    {
        if (!_initialized)
            return;

        SetProperty("volume", _volume.ToString(CultureInfo.InvariantCulture));
        SetProperty("mute", _mute ? "yes" : "no");
        SetProperty("speed", _rate.ToString(CultureInfo.InvariantCulture));
        ApplyVideoFraming();
        SetProperty("hwdec", _hardwareDecoding ? "auto-safe" : "no");
        SetProperty("deinterlace", _deinterlacing ? "yes" : "no");
        SetProperty("cache", _bufferingEnabled ? "yes" : "no");
        SetProperty("cache-pause", _bufferingEnabled ? "yes" : "no");
        SetProperty("cache-pause-initial", _bufferingEnabled ? "yes" : "no");
        SetProperty("sub-auto", _autoLoadExternalSubtitles ? "fuzzy" : "no");
        SetProperty("target-colorspace-hint", _hdrMode == "no" ? "no" : "yes");
        SetProperty("tone-mapping", _hdrMode == "no" ? "no" : "auto");
        SetProperty("audio-exclusive", _audioExclusive ? "yes" : "no");
        if (!SetProperty("audio-device", EffectiveAudioDevice))
        {
            UiPerformanceTrace.Event("AUDIO_DEVICE_CONFIGURATION_FAILED",
                $"device={EffectiveAudioDevice} preferred={_audioDevice}; preference retained for recovery");
        }
        ApplyAudioConfiguration();
        ApplySubtitlePreferences();
        ApplyTrackSynchronization();
    }

    private bool ApplySubtitlePreferences()
    {
        if (!_initialized)
            return true;

        var preferences = _subtitlePreferences;
        var (alignX, alignY) = preferences.ForcePosition
            ? GetMpvAlignment(preferences.Position)
            : ("center", "bottom");
        var marginX = preferences.ForcePosition ? preferences.MarginX : 20;
        var marginY = preferences.ForcePosition ? preferences.MarginY : 22;
        return SetProperty("sub-codepage", preferences.Encoding) &&
               SetProperty("sub-font", preferences.Font) &&
               SetProperty("sub-font-size", preferences.FontSize.ToString(CultureInfo.InvariantCulture)) &&
               SetProperty("sub-scale-by-window", preferences.ScaleWithWindow ? "yes" : "no") &&
               SetProperty("sub-color", preferences.TextColor) &&
               SetProperty("sub-border-color", preferences.BorderColor) &&
               SetProperty("sub-border-size", preferences.BorderSize.ToString("0.##", CultureInfo.InvariantCulture)) &&
               SetProperty("sub-shadow-offset", preferences.Shadow ? "2" : "0") &&
               SetProperty("sub-align-x", alignX) &&
               SetProperty("sub-align-y", alignY) &&
               SetProperty("sub-margin-x", marginX.ToString(CultureInfo.InvariantCulture)) &&
               SetProperty("sub-margin-y", marginY.ToString(CultureInfo.InvariantCulture));
    }

    private static (string X, string Y) GetMpvAlignment(string? position)
    {
        var normalized = NormalizeScreenPosition(position);
        var parts = normalized.Split('-', 2);
        return parts.Length == 2
            ? (parts[1], parts[0])
            : ("center", "bottom");
    }

    private static string NormalizeScreenPosition(string? position) => position?.Trim().ToLowerInvariant() switch
    {
        "top-left" => "top-left",
        "top-center" => "top-center",
        "top-right" => "top-right",
        "center-left" => "center-left",
        "center" or "center-center" => "center-center",
        "center-right" => "center-right",
        "bottom-left" => "bottom-left",
        "bottom-right" => "bottom-right",
        _ => "bottom-center"
    };

    private static string NormalizeMpvColor(string? color, string fallback)
    {
        var value = color?.Trim();
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (value.Length == 7 && value[0] == '#')
            return "#FF" + value[1..].ToUpperInvariant();
        if (value.Length == 9 && value[0] == '#')
            return value.ToUpperInvariant();
        return fallback;
    }

    private bool ApplyTrackSynchronization()
    {
        if (!_initialized)
            return true;

        var audioDelay = (_audioSyncMilliseconds - _videoSyncMilliseconds) / 1000d;
        var subtitleDelay = (_subtitleSyncMilliseconds - _videoSyncMilliseconds) / 1000d;
        var audioApplied = SetProperty("audio-delay", audioDelay.ToString("0.###", CultureInfo.InvariantCulture));
        var subtitleApplied = SetProperty("sub-delay", subtitleDelay.ToString("0.###", CultureInfo.InvariantCulture));
        return audioApplied && subtitleApplied;
    }

    private bool ApplyAudioConfiguration()
    {
        if (!_initialized)
            return true;

        var passthroughCodecs = _audioPassthrough
            ? "ac3,eac3,dts,dts-hd,truehd"
            : string.Empty;
        var passthroughApplied = SetProperty("audio-spdif", passthroughCodecs);
        if (_audioPassthrough)
        {
            var rawChannelsApplied = SetProperty("audio-channels", "auto-safe");
            var rawFiltersApplied = SetProperty("af", string.Empty);
            return passthroughApplied && rawChannelsApplied && rawFiltersApplied;
        }

        var (channels, filter) = _audioOutputMode switch
        {
            AudioOutputMode.Mono => ("mono", string.Empty),
            AudioOutputMode.Stereo => ("stereo", string.Empty),
            AudioOutputMode.LeftChannel =>
                ("stereo", "lavfi=[pan=stereo|c0=c0|c1=c0]"),
            AudioOutputMode.RightChannel =>
                ("stereo", "lavfi=[pan=stereo|c0=c1|c1=c1]"),
            AudioOutputMode.ReversedStereo =>
                ("stereo", "lavfi=[pan=stereo|c0=c1|c1=c0]"),
            _ => ("auto-safe", string.Empty)
        };

        if (_audioOutputMode == AudioOutputMode.Automatic &&
            (_audioTreatmentMode & (AudioTreatmentMode.HeadphoneBinaural | AudioTreatmentMode.SurroundDownmix)) != 0)
            channels = "stereo";

        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(filter))
            filters.Add(filter);
        if (_audioTreatmentMode.HasFlag(AudioTreatmentMode.Night))
            filters.Add("lavfi=[acompressor=threshold=0.125:ratio=4:attack=20:release=250:makeup=2]");
        if (_audioTreatmentMode.HasFlag(AudioTreatmentMode.DialogueBoost))
            filters.Add("lavfi=[equalizer=f=1700:t=q:w=1.1:g=3,equalizer=f=3200:t=q:w=1.2:g=2]");
        if ((_audioTreatmentMode & (AudioTreatmentMode.Night | AudioTreatmentMode.DialogueBoost)) != 0)
            filters.Add("lavfi=[alimiter=limit=0.95:attack=5:release=50]");
        if (_audioTreatmentMode.HasFlag(AudioTreatmentMode.HeadphoneBinaural))
            filters.Add("lavfi=[bs2b=profile=jmeier]");
        if (_audioNormalization)
            filters.Add("lavfi=[loudnorm=I=-16:TP=-1.5:LRA=11]");

        var channelsApplied = SetProperty("audio-channels", channels);
        var filtersApplied = SetProperty("af", string.Join(',', filters));
        return passthroughApplied && channelsApplied && filtersApplied;
    }

    private void SetOption(string name, string value, bool required = false)
    {
        using var nativeCall = _flightRecorder.EnterNative("set_option:" + name, _loadedLocation);
        var result = MpvNative.mpv_set_option_string(_handle, name, value);
        if (required && result < 0)
            throw new MpvException($"Option libmpv refusée ({name}) : {ErrorMessage(result)}");
    }

    private void Observe(ulong id, string property) =>
        MpvNative.mpv_observe_property(_handle, id, property, MpvNative.Format.None);

    private void EventLoop()
    {
        while (!_disposing && !_engineShutdown && _handle != IntPtr.Zero)
        {
            var eventPointer = MpvNative.mpv_wait_event(_handle, 0.1);
            StopStartupVerboseLoggingAfterTimeout();
            if (eventPointer == IntPtr.Zero)
                continue;

            var playerEvent = Marshal.PtrToStructure<MpvNative.Event>(eventPointer);
            if (playerEvent.EventId == MpvNative.EventId.None)
                continue;

            var eventReceivedAt = Stopwatch.GetTimestamp();
            var startupEventName = GetStartupEventName(playerEvent.EventId);
            // Independent of the UI dispatcher and the initial-open trace gate.
            // Record receipt BEFORE native queries in the handler can block.
            if (playerEvent.EventId == MpvNative.EventId.StartFile)
                _flightRecorder.StartFile();
            else if (startupEventName is not null)
                _flightRecorder.NativeEvent(startupEventName);
            try
            {
                if (playerEvent.EventId == MpvNative.EventId.LogMessage)
                {
                    HandleStartupLogMessage(playerEvent.Data, eventReceivedAt);
                    continue;
                }

                if (startupEventName is not null)
                    EmitStartupDiagnostic($"Événement mpv reçu : {startupEventName}",
                        timestamp: eventReceivedAt);

                var handlerStartedAt = Stopwatch.GetTimestamp();
                HandleEvent(playerEvent, eventReceivedAt);
                if (startupEventName is not null)
                {
                    var handlerDuration = Stopwatch.GetElapsedTime(handlerStartedAt).TotalMilliseconds;
                    EmitStartupDiagnostic($"Traitement de l’événement mpv terminé : {startupEventName}",
                        $"durée du traitement={handlerDuration:0.0} ms");
                }
            }
            catch when (_disposing)
            {
                return;
            }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("MPV_SESSION_LOST", error.Message);
                _engineShutdown = true;
                SessionLost?.Invoke(this, EventArgs.Empty);
                SetState(PlaybackState.Error, EncounteredError);
                return;
            }
        }
    }

    private void HandleEvent(MpvNative.Event playerEvent, long eventReceivedAt)
    {
        switch (playerEvent.EventId)
        {
            case MpvNative.EventId.StartFile:
                Interlocked.Increment(ref _audioPlaybackGeneration);
                ResetAudioFailureDiagnostics();
                _lastWorkingAudioTrack = -1;
                Interlocked.Exchange(ref _audioErrorLogCount, 0);
                PlaybackSourceChanging?.Invoke(this, EventArgs.Empty);
                CancelVideoCadence();
                _state = PlaybackState.Opening;
                Interlocked.Exchange(ref _runtimeMpvWarningCount, 0);
                ResetCachedPlaybackState();
                _startupDiagnosticsAwaitingFirstFrame = true;
                _lastStartupBufferTraceTimestamp = 0;
                var startFileStateStartedAt = Stopwatch.GetTimestamp();
                var startFileCacheState = BuildStartupCacheState();
                var startFileStateDuration = Stopwatch.GetElapsedTime(
                    startFileStateStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("START_FILE • état initial du cache après interrogation",
                    $"durée des lectures de propriétés={startFileStateDuration:0.0} ms; {startFileCacheState}",
                    eventReceivedAt);
                break;
            case MpvNative.EventId.CommandReply:
                CompleteAsyncCommand(playerEvent.ReplyUserdata, playerEvent.Error);
                break;
            case MpvNative.EventId.FileLoaded:
                var fileLoadedHandlerStartedAt = Stopwatch.GetTimestamp();
                EmitStartupDiagnostic("FILE_LOADED reçu; début du traitement Fuze",
                    timestamp: eventReceivedAt);
                var pathReadStartedAt = Stopwatch.GetTimestamp();
                var loadedLocation = GetProperty("path")?.Trim();
                var pathReadDuration = Stopwatch.GetElapsedTime(pathReadStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("FILE_LOADED • lecture de la propriété path",
                    $"durée={pathReadDuration:0.0} ms; chemin={(string.IsNullOrWhiteSpace(loadedLocation) ? "indisponible" : "lu")}");
                if (!string.IsNullOrWhiteSpace(loadedLocation))
                    _loadedLocation = loadedLocation;
                _flightRecorder.FileIdentity(_loadedLocation ?? "not resolved yet");

                var loadedIdentity = $"native={_loadedLocation ?? "?"} model={_media?.Location ?? "?"}";
                UiPerformanceTrace.Event("MPV_FILE_LOADED_IDENTITY", loadedIdentity);
                PlayerDiagnosticLog.Enqueue(startup: false, "MPV_FILE_LOADED_IDENTITY " + loadedIdentity);

                var trackRefreshStartedAt = Stopwatch.GetTimestamp();
                RefreshMediaTracks();

                var trackRefreshDuration = Stopwatch.GetElapsedTime(trackRefreshStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("FILE_LOADED • actualisation des pistes dans Fuze",
                    $"durée={trackRefreshDuration:0.0} ms; {BuildStartupTrackState()}");

                var playbackSnapshotStartedAt = Stopwatch.GetTimestamp();
                RefreshCachedPlaybackState();

                var playbackSnapshotDuration = Stopwatch.GetElapsedTime(
                    playbackSnapshotStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("FILE_LOADED • actualisation de l’instantané de lecture",
                    $"durée={playbackSnapshotDuration:0.0} ms");

                var loadedStateStartedAt = Stopwatch.GetTimestamp();
                var loadedCacheState = BuildStartupCacheState();
                var loadedStateDuration = Stopwatch.GetElapsedTime(loadedStateStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("FILE_LOADED • état de lecture après traitement Fuze",
                    $"durée des lectures de propriétés={loadedStateDuration:0.0} ms; " +
                    $"{BuildStartupTrackState()}; {loadedCacheState}");
                ESAdded?.Invoke(this, EventArgs.Empty);
                if (GetBoolean("pause", false))
                    UpdatePauseState(paused: true, force: true);
                FileLoaded?.Invoke(this, EventArgs.Empty);
                RequestVideoCadence();
                var fileLoadedHandlerDuration = Stopwatch.GetElapsedTime(
                    fileLoadedHandlerStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("FILE_LOADED • traitement Fuze terminé",
                    $"durée totale={fileLoadedHandlerDuration:0.0} ms");
                break;
            case MpvNative.EventId.EndFile:
                EndStartupVerboseLogging("END_FILE");
                HandleEndFile(playerEvent.Data);
                break;
            case MpvNative.EventId.Seek:
                Interlocked.Increment(ref _nativeSeekSequence);
                PlaybackPositionDiscontinuity?.Invoke(this, EventArgs.Empty);
                break;
            case MpvNative.EventId.PropertyChange:
                HandlePropertyChange(playerEvent.ReplyUserdata);
                break;
            case MpvNative.EventId.VideoReconfig:
                RefreshActiveVideoGeometry();
                var videoReconfigStartedAt = Stopwatch.GetTimestamp();
                var videoWidth = GetProperty("video-params/w") ?? "?";
                var videoHeight = GetProperty("video-params/h") ?? "?";
                Volatile.Write(ref _rendererDiagnostic,
                    $"size={videoWidth}x{videoHeight} codec={GetProperty("video-codec") ?? "?"} " +
                    $"renderer={GetProperty("current-vo") ?? "?"} hwdec={GetProperty("hwdec-current") ?? "?"}");
                var videoCacheState = BuildStartupCacheState();
                var videoReconfigDuration = Stopwatch.GetElapsedTime(
                    videoReconfigStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("VIDEO_RECONFIG • sortie/décodeur vidéo configuré",
                    $"dimensions={videoWidth}x{videoHeight}; durée lectures de propriétés={videoReconfigDuration:0.0} ms; " +
                    videoCacheState, eventReceivedAt);
                VideoReconfigured?.Invoke(this, EventArgs.Empty);
                RequestVideoCadence();
                break;
            case MpvNative.EventId.AudioReconfig:
                var audioReconfigStartedAt = Stopwatch.GetTimestamp();
                var audioOutput = GetProperty("current-ao");
                UpdateAudioOutputStatus(audioOutput);
                var audioTrack = GetTrackId("aid");
                if (audioTrack >= 0) _lastWorkingAudioTrack = audioTrack;
                var audioCacheState = BuildStartupCacheState();
                var audioReconfigDuration = Stopwatch.GetElapsedTime(
                    audioReconfigStartedAt).TotalMilliseconds;
                EmitStartupDiagnostic("AUDIO_RECONFIG • chaîne audio configurée (pas une mesure du premier échantillon audible)",
                    $"ao={audioOutput ?? "?"}; piste={audioTrack}; durée lectures de propriétés={audioReconfigDuration:0.0} ms; " +
                    audioCacheState, eventReceivedAt);
                UiPerformanceTrace.Event("MPV_AUDIO_RECONFIG",
                    $"path={_loadedLocation ?? "?"} ao={audioOutput ?? "?"} aid={audioTrack} " +
                    $"duration_ms={audioReconfigDuration:0.0}");
                AudioReconfigured?.Invoke(this, EventArgs.Empty);
                break;
            case MpvNative.EventId.PlaybackRestart:
                // mpv émet cet événement après avoir réinitialisé la lecture
                // (au démarrage et après une recherche). C'est le signal le
                // plus fiable pour synchroniser l'exposition de la surface
                // avec la première image, contrairement à VIDEO_RECONFIG qui
                // signifie seulement que la géométrie a changé.
                var playbackRestartStartedAt = Stopwatch.GetTimestamp();
                UpdatePauseState(GetBoolean("pause", false), force: true);
                var restartPosition = RefreshCachedPlaybackState();
                var seekSequence = NativeSeekSequence;
                if (seekSequence > (LatestSeekRestart?.Sequence ?? 0))
                    Volatile.Write(ref _latestSeekRestart, new SeekRestartSnapshot(seekSequence, _loadedLocation, restartPosition));
                var restartSnapshotDuration = Stopwatch.GetElapsedTime(
                    playbackRestartStartedAt).TotalMilliseconds;
                var restartStateStartedAt = Stopwatch.GetTimestamp();
                var restartCacheState = BuildStartupCacheState();
                EmitStartupDiagnostic("PLAYBACK_RESTART • première image/décodage prêt selon libmpv",
                    $"durée mise à jour de l’état={restartSnapshotDuration:0.0} ms; " +
                    $"durée lecture des propriétés={Stopwatch.GetElapsedTime(restartStateStartedAt).TotalMilliseconds:0.0} ms; " +
                    $"{BuildStartupTrackState()}; {restartCacheState}", eventReceivedAt);
                _startupDiagnosticsAwaitingFirstFrame = false;
                EndStartupVerboseLogging("PLAYBACK_RESTART");
                PlaybackRestarted?.Invoke(this, EventArgs.Empty);
                break;
            case MpvNative.EventId.Shutdown:
                _flightRecorder.EndTransition("native_shutdown");
                _engineShutdown = true;
                SessionLost?.Invoke(this, EventArgs.Empty);
                if (!_disposing) SetState(PlaybackState.Error, EncounteredError);
                break;
        }
    }

    /// <summary>
    /// Bounded per-file sampling of actual decoder/filter output. No per-frame
    /// observer and no permanent polling. Reject unstable/VFR results.
    /// </summary>
    private void CancelVideoCadence()
    {
        lock (_lifetimeLock)
        {
            _videoCadenceCancellation?.Cancel();
            _videoCadenceSamplingLocation = null;
            Volatile.Write(ref _lastVideoCadence, null);
        }
    }

    public void RequestVideoCadence()
    {
        if (!DisplayCadenceDetectionEnabled || !_initialized || _disposing || _engineShutdown) return;
        var location = _loadedLocation;
        if (string.IsNullOrWhiteSpace(location)) return;
        CancellationToken token;
        lock (_lifetimeLock)
        {
            if (_videoCadenceSamplingLocation == location && _videoCadenceSamplingTrack == VideoTrack)
            {
                var known = Volatile.Read(ref _lastVideoCadence);
                if (known is not null) VideoCadenceDetected?.Invoke(this, known);
                return;
            }
            _videoCadenceCancellation?.Cancel();
            _videoCadenceCancellation?.Dispose();
            _videoCadenceCancellation = new CancellationTokenSource();
            Volatile.Write(ref _lastVideoCadence, null);
            token = _videoCadenceCancellation.Token;
            _videoCadenceSamplingLocation = location;
            _videoCadenceSamplingTrack = VideoTrack;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var measured = new List<double>(4);
                double declared = 0;
                for (var sample = 0; sample < 4; sample++)
                {
                    await Task.Delay(200, token).ConfigureAwait(false);
                    double fps;
                    lock (_lifetimeLock)
                    {
                        if (_disposing || _engineShutdown || _loadedLocation != location || token.IsCancellationRequested) return;
                        if (GetInt32("video-params/w") <= 0) continue;
                        declared = GetDouble("container-fps");
                        fps = GetDouble("estimated-vf-fps");
                    }
                    if (double.IsFinite(fps) && fps is >= 10 and <= 240) measured.Add(fps);
                }
                token.ThrowIfCancellationRequested();
                if (_loadedLocation != location || _disposing || _engineShutdown) return;
                double cadence;
                string source;
                if (measured.Count >= 2)
                {
                    var average = measured.Average();
                    if ((measured.Max() - measured.Min()) / average > .005)
                    {
                        UiPerformanceTrace.Event("DISPLAY_REFRESH_DETECTED_FPS", "Unstable/VFR output; automatic change skipped.");
                        VideoCadenceDetected?.Invoke(this, new VideoCadenceEventArgs(location, 0, "Unstable/VFR output"));
                        return;
                    }
                    var agrees = double.IsFinite(declared) && declared is >= 10 and <= 240 &&
                        Math.Abs(average - declared) / declared <= .005;
                    cadence = agrees ? declared : average;
                    source = agrees ? "mpv:container-fps confirmed by estimated-vf-fps" : "mpv:stable estimated-vf-fps";
                }
                else
                {
                    // A paused first frame may not yet provide ten durations.
                    // Corroborate its declared cadence with the selected stream.
                    var track = _media?.Tracks.FirstOrDefault(t => t.TrackType == MpvTrackType.Video && t.Id == VideoTrack);
                    var stream = track?.Data.Video;
                    var trackFps = stream is { FrameRateDen: > 0 } ? (double)stream.FrameRateNum / stream.FrameRateDen : 0;
                    if (!double.IsFinite(declared) || Math.Abs(declared - trackFps) > .005 ||
                        !new[] { 24000d / 1001, 24, 25, 30, 30000d / 1001, 50, 60000d / 1001, 60 }
                            .Any(f => Math.Abs(f - declared) < .005))
                    {
                        VideoCadenceDetected?.Invoke(this, new VideoCadenceEventArgs(location, 0, "No reliable stream cadence"));
                        return;
                    }
                    cadence = declared;
                    source = "mpv:selected demux stream (output estimate unavailable)";
                }
                var detected = new VideoCadenceEventArgs(location, cadence, source);
                Volatile.Write(ref _lastVideoCadence, detected);
                VideoCadenceDetected?.Invoke(this, detected);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { UiPerformanceTrace.Event("DISPLAY_REFRESH_DETECTED_FPS", "Unavailable: " + error.Message); }
        });
    }

    private void HandleEndFile(IntPtr data)
    {
        if (data == IntPtr.Zero)
            return;

        var end = Marshal.PtrToStructure<MpvNative.EndFileEvent>(data);
        if (end.Reason == MpvNative.EndFileReason.Error)
            ReportMpvAudioOutputFailure(end.Error);
        var endedIdentity = $"reason={end.Reason} error={end.Error} " +
            $"entry={end.PlaylistEntryId} native={_loadedLocation ?? "?"} model={_media?.Location ?? "?"}";
        UiPerformanceTrace.Event("MPV_END_FILE_IDENTITY", endedIdentity);
        PlayerDiagnosticLog.Enqueue(startup: false, "MPV_END_FILE_IDENTITY " + endedIdentity);
        _flightRecorder.Stage("end_file_identity", endedIdentity);
        if (end.Reason is MpvNative.EndFileReason.Error or MpvNative.EndFileReason.Stop or MpvNative.EndFileReason.Quit)
            _flightRecorder.EndFile(end.Reason.ToString(), _loadedLocation);
        switch (end.Reason)
        {
            case MpvNative.EndFileReason.Eof:
                _flightRecorder.Eof(_loadedLocation);
                SetState(PlaybackState.Ended, EndReached);
                break;
            case MpvNative.EndFileReason.Error:
                SetState(PlaybackState.Error, EncounteredError);
                break;
            case MpvNative.EndFileReason.Stop:
                SetState(PlaybackState.Stopped, Stopped);
                break;
            case MpvNative.EndFileReason.Quit:
                SessionLost?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void HandlePropertyChange(ulong observedProperty)
    {
        switch (observedProperty)
        {
            case ObservePause:
                var paused = GetBoolean("pause", false);
                _pauseRequested = paused;
                UpdatePauseState(paused);
                break;
            case ObserveTracks:
                RefreshMediaTracks();
                ESDeleted?.Invoke(this, EventArgs.Empty);
                ESAdded?.Invoke(this, EventArgs.Empty);
                ESSelected?.Invoke(this, EventArgs.Empty);
                break;
            case ObserveChapter:
                ChapterChanged?.Invoke(this, EventArgs.Empty);
                break;
            case ObserveBuffering:
                var cache = Math.Clamp(GetDouble("cache-buffering-state", 100), 0, 100);
                var isPaused = GetBoolean("pause", _pauseRequested);
                _pauseRequested = isPaused;
                if (_startupDiagnosticsAwaitingFirstFrame)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (_lastStartupBufferTraceTimestamp == 0 ||
                        Stopwatch.GetElapsedTime(_lastStartupBufferTraceTimestamp, now) >=
                        TimeSpan.FromMilliseconds(500))
                    {
                        _lastStartupBufferTraceTimestamp = now;
                        EmitStartupDiagnostic("progression du buffer avant première image",
                            $"cache={cache:0.#}%; {BuildStartupCacheState()}", now);
                    }
                }
                if (cache < 100)
                {
                    if (isPaused)
                    {
                        // Une pause prolongée peut faire évoluer le cache sans
                        // que la lecture ait repris. Garder l'état Paused est
                        // essentiel pour que le prochain clic relance le média.
                        UpdatePauseState(paused: true, force: true);
                    }
                    else
                    {
                        if (_state != PlaybackState.Buffering)
                            UiPerformanceTrace.Event("MPV_BUFFERING_START",
                                $"path={_loadedLocation ?? "?"} cache={cache:0.#} " +
                                $"ahead_ms={BufferedTime}");
                        _state = PlaybackState.Buffering;
                        Buffering?.Invoke(this, new BufferingEventArgs((float)cache));
                    }
                }
                else if (!isPaused && !GetBoolean("idle-active", true))
                {
                    if (_state == PlaybackState.Buffering)
                        UiPerformanceTrace.Event("MPV_BUFFERING_END",
                            $"path={_loadedLocation ?? "?"} cache={cache:0.#}");
                    // Pour une source réseau, cache-pause-initial garde le
                    // lecteur en pause jusqu'à la réserve initiale. Pour un
                    // fichier local, la lecture peut commencer tout de suite;
                    // dans les deux cas, cette transition marque le moment où
                    // la limite initiale peut être remplacée par le remplissage
                    // continu.
                    PromoteToContinuousCache();
                    if (_startupDiagnosticsAwaitingFirstFrame)
                        EmitStartupDiagnostic("mpv en état Playing / buffer initial libéré",
                            BuildStartupCacheState());
                    SetState(PlaybackState.Playing, Playing);
                }
                break;
            case ObserveIdle:
                if (GetBoolean("idle-active", false) && _state is not PlaybackState.Ended and not PlaybackState.Error)
                {
                    if (_state is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Buffering)
                        SetState(PlaybackState.Stopped, Stopped);
                    else _state = PlaybackState.Stopped;
                }
                break;
            case ObserveDuration:
                Volatile.Write(ref _cachedLengthMilliseconds,
                    ToMilliseconds(GetDouble("duration")));
                break;
            case ObserveTimePosition:
                if (RefreshCachedTime() is long sampledTime)
                    PlaybackSample?.Invoke(sampledTime,
                        Volatile.Read(ref _cachedLengthMilliseconds), _observedPlaybackSpeed);
                break;
            case ObservePlaybackSpeed:
                var observedSpeed = GetDouble("speed");
                _observedPlaybackSpeed = double.IsFinite(observedSpeed) && observedSpeed > 0
                    ? (float)observedSpeed : 1;
                break;
            case ObserveAudioDevices:
                AudioDevicesChanged?.Invoke(this, EventArgs.Empty);
                break;
            case ObserveAudioOutputParameters:
                UpdateAudioOutputStatus(GetProperty("current-ao"));
                AudioReconfigured?.Invoke(this, EventArgs.Empty);
                break;
            case ObserveAudioTrack:
                Volatile.Write(ref _cachedAudioTrack, GetTrackId("aid"));
                break;
            case ObserveVideoTrack:
                var previousVideoTrack = VideoTrack;
                Volatile.Write(ref _cachedVideoTrack, GetTrackId("vid"));
                if (previousVideoTrack != VideoTrack) RequestVideoCadence();
                break;
            case ObserveSubtitleTrack:
                Volatile.Write(ref _cachedSubtitleTrack, GetTrackId("sid"));
                break;
            case ObserveChapterList:
                Volatile.Write(ref _cachedChapterCount,
                    Math.Max(0, GetInt32("chapter-list/count")));
                break;
            case ObserveDemuxerCacheTime:
                Volatile.Write(ref _cachedBufferedTimeMilliseconds,
                    ToMilliseconds(GetDouble("demuxer-cache-time")));
                break;
            case ObserveAudioOutput:
                UpdateAudioOutputStatus(GetProperty("current-ao"));
                break;
        }
    }

    private void UpdatePauseState(bool paused, bool force = false)
    {
        _pauseRequested = paused;

        // Une modification de la propriété pause envoyée avant loadfile peut
        // être observée pendant Opening. Ce n'est pas encore une lecture et
        // ne doit pas déclencher l'interface Playing avant la première image.
        if (!force && _state == PlaybackState.Opening)
            return;

        var next = paused ? PlaybackState.Paused : PlaybackState.Playing;
        if (!force && _state == next)
            return;

        UpdatePlaybackCacheForPauseState(paused);

        SetState(next, paused ? Paused : Playing);
    }

    private void SetState(PlaybackState state, EventHandler? handler)
    {
        if (_state == state && state is not PlaybackState.Ended and not PlaybackState.Error)
            return;

        _state = state;
        handler?.Invoke(this, EventArgs.Empty);
    }

    private TrackDescription[] GetTrackDescriptions(MpvTrackType type, bool includeDisabled)
    {
        var descriptions = GetCachedTracks()
            .Where(track => track.TrackType == type)
            .Select(track => new TrackDescription(track.Id, BuildTrackName(track)))
            .ToList();
        if (includeDisabled)
            descriptions.Insert(0, new TrackDescription(-1,
                LocalizationService.Get("Désactivés")));
        return [.. descriptions];
    }

    private MpvMediaTrack[] GetCachedTracks() => _media?.Tracks ?? [];

    private void ResetCachedPlaybackState()
    {
        Volatile.Write(ref _cachedLengthMilliseconds, 0);
        Volatile.Write(ref _cachedTimeMilliseconds, 0);
        Volatile.Write(ref _cachedBufferedTimeMilliseconds, 0);
        Volatile.Write(ref _cachedAudioTrack, -1);
        Volatile.Write(ref _cachedVideoTrack, -1);
        Volatile.Write(ref _cachedSubtitleTrack, -1);
        Volatile.Write(ref _cachedChapterCount, 0);
        Volatile.Write(ref _cachedAudioOutput, null);
        Volatile.Write(ref _audioOutputParametersValid, 0);
        Volatile.Write(ref _audioOutputObserved, 0);
    }

    private void UpdateAudioOutputStatus(string? output)
    {
        var previous = CurrentAudioOutputStatus;
        Volatile.Write(ref _cachedAudioOutput, output?.Trim());
        Volatile.Write(ref _audioOutputParametersValid,
            GetDouble("audio-out-params/samplerate") > 0 &&
            !string.IsNullOrWhiteSpace(GetProperty("audio-out-params/channels")) ? 1 : 0);
        Volatile.Write(ref _audioOutputObserved, 1);
        var current = CurrentAudioOutputStatus;
        if (previous != current && current == AudioOutputStatus.Missing &&
            _media is not null && _state == PlaybackState.Playing)
            UiPerformanceTrace.Event("AUDIO_OUTPUT_MISSING",
                $"path={_media.Location} previous={previous} current_ao={output ?? "?"}");
    }

    private void EmitStartupDiagnostic(string stage, string? details = null,
        long? timestamp = null)
    {
        // Keep automatic episode transitions even after the UI startup trace ends.
        _flightRecorder.Stage(stage, details);
        StartupDiagnostic?.Invoke(this, new MpvStartupDiagnosticEventArgs(
            stage, details ?? string.Empty, timestamp ?? Stopwatch.GetTimestamp()));
    }

    private void BeginStartupVerboseLogging()
    {
        if (!_initialized || _handle == IntPtr.Zero || _disposing)
            return;

        lock (_startupVerboseLogLock)
        {
            _startupVerboseLogLines.Clear();
            _startupVerboseLogMessageCount = 0;
            _startupVerboseLogTruncationReported = false;
            Interlocked.Exchange(ref _startupVerboseLoggingStartedAt, Stopwatch.GetTimestamp());
            _startupVerboseLoggingActive = true;
        }
        using var nativeCall = _flightRecorder.EnterNative("request_log_messages:debug", _loadedLocation);
        var result = MpvNative.mpv_request_log_messages(_handle, "debug");
        if (result < 0)
        {
            lock (_startupVerboseLogLock)
                _startupVerboseLoggingActive = false;
        }
        EmitStartupDiagnostic("libmpv diagnostic détaillé activé pour l’ouverture",
            result >= 0 ? "niveau debug, limité à la phase de démarrage" :
            $"activation refusée : {ErrorMessage(result)}");
    }

    private void EndStartupVerboseLogging(string reason)
    {
        string[] logLines;
        int messageCount;
        lock (_startupVerboseLogLock)
        {
            if (!_startupVerboseLoggingActive)
                return;

            _startupVerboseLoggingActive = false;
            logLines = [.. _startupVerboseLogLines];
            messageCount = _startupVerboseLogMessageCount;
        }

        using var nativeCall = _flightRecorder.EnterNative("request_log_messages:warn", _loadedLocation);
        var result = _handle != IntPtr.Zero && !_disposing
            ? MpvNative.mpv_request_log_messages(_handle, "warn")
            : 0;
        EmitStartupDiagnostic("libmpv diagnostic détaillé désactivé",
            $"raison={reason}; messages enregistrés={messageCount}" +
            (result < 0 ? $"; désactivation refusée={ErrorMessage(result)}" : string.Empty));
        if (logLines.Length > 0)
            EmitStartupDiagnostic("journal interne libmpv pendant l’ouverture",
                string.Join(Environment.NewLine, logLines));
    }

    private void StopStartupVerboseLoggingAfterTimeout()
    {
        var startedAt = Interlocked.Read(ref _startupVerboseLoggingStartedAt);
        if (!_startupVerboseLoggingActive || startedAt == 0 ||
            Stopwatch.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(90))
            return;

        EndStartupVerboseLogging("limite diagnostique de 90 secondes");
    }

    private void HandleStartupLogMessage(IntPtr data, long timestamp)
    {
        if (data == IntPtr.Zero)
            return;

        var message = Marshal.PtrToStructure<MpvNative.EventLogMessage>(data);
        var prefix = Marshal.PtrToStringUTF8(message.Prefix)?.Trim();
        var level = Marshal.PtrToStringUTF8(message.Level)?.Trim();
        var text = Marshal.PtrToStringUTF8(message.Text)?.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return;
        text = text.Replace('\r', ' ').Replace('\n', ' ');
        NoteNativeWasapiMessage(prefix, level, text);
        LogNativeAudioFailure(prefix, level, text);

        var isImportant = level is "fatal" or "error" or "warn";
        // Repeated demuxer/codec warnings must not exhaust the runtime log
        // allowance before a later D3D/device-loss warning can be recorded.
        if (isImportant && (prefix?.StartsWith("vo", StringComparison.OrdinalIgnoreCase) == true ||
            text.Contains("device lost", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("device removed", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("swapchain", StringComparison.OrdinalIgnoreCase)) &&
            Interlocked.Increment(ref _rendererWarnings) <= 32)
            UiPerformanceTrace.Event("MPV_RENDERER_WARNING", $"source={prefix} level={level} message={text[..Math.Min(400, text.Length)]}");
        if (!_startupVerboseLoggingActive)
        {
            if (isImportant &&
                Interlocked.Increment(ref _runtimeMpvWarningCount) <= 100)
                UiPerformanceTrace.Event("MPV_RUNTIME_WARNING",
                    $"path={_loadedLocation ?? "?"} level={level ?? "?"} " +
                    $"source={prefix ?? "?"} message={text[..Math.Min(400, text.Length)]}");
            return;
        }
        if (!isImportant && (string.IsNullOrWhiteSpace(prefix) ||
            !StartupMpvLogPrefixes.Any(candidate =>
                prefix.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))))
            return;

        lock (_startupVerboseLogLock)
        {
            if (!_startupVerboseLoggingActive)
                return;

            if (_startupVerboseLogMessageCount >= MaximumStartupMpvLogMessages)
            {
                if (!_startupVerboseLogTruncationReported)
                {
                    _startupVerboseLogTruncationReported = true;
                    _startupVerboseLogLines.Add(
                        $"… journal tronqué à {MaximumStartupMpvLogMessages} messages …");
                }
                return;
            }

            _startupVerboseLogMessageCount++;
            var elapsed = _startupVerboseLoggingStartedAt == 0
                ? 0
                : Stopwatch.GetElapsedTime(_startupVerboseLoggingStartedAt, timestamp).TotalSeconds;
            var clippedText = text.Length <= 600 ? text : text[..600] + "…";
            _startupVerboseLogLines.Add(
                $"+{elapsed:0.000}s [{level ?? "?"}] {prefix ?? "?"}: {clippedText}");
        }
    }

    private static string? GetStartupEventName(MpvNative.EventId eventId) => eventId switch
    {
        MpvNative.EventId.StartFile => "START_FILE",
        MpvNative.EventId.FileLoaded => "FILE_LOADED",
        MpvNative.EventId.VideoReconfig => "VIDEO_RECONFIG",
        MpvNative.EventId.AudioReconfig => "AUDIO_RECONFIG",
        MpvNative.EventId.PlaybackRestart => "PLAYBACK_RESTART",
        MpvNative.EventId.EndFile => "END_FILE",
        _ => null
    };

    private string BuildStartupTrackState()
    {
        var tracks = GetCachedTracks();
        return string.Create(CultureInfo.InvariantCulture,
            $"pistes vidéo={tracks.Count(track => track.TrackType == MpvTrackType.Video)}, audio={tracks.Count(track => track.TrackType == MpvTrackType.Audio)}, sous-titres={tracks.Count(track => track.TrackType == MpvTrackType.Text)}");
    }

    private string BuildStartupCacheState() => string.Create(
        CultureInfo.InvariantCulture,
        $"cache={GetDouble("cache-buffering-state", 0):0.#}%; avance={GetDouble("demuxer-cache-time", 0):0.##}s; cache-secs={GetDouble("cache-secs", 0):0.##}s; pause={GetProperty("cache-pause") ?? "?"}; pause-initial={GetProperty("cache-pause-initial") ?? "?"}; pause-wait={GetProperty("cache-pause-wait") ?? "?"}s");

    private long? RefreshCachedTime()
    {
        var seconds = GetDouble("time-pos", double.NaN);
        if (!double.IsFinite(seconds))
            return null;
        var position = ToMilliseconds(seconds);
        Volatile.Write(ref _cachedTimeMilliseconds, position);
        return position;
    }

    private long? RefreshCachedPlaybackState()
    {
        Volatile.Write(ref _cachedLengthMilliseconds,
            ToMilliseconds(GetDouble("duration")));
        var position = RefreshCachedTime();
        Volatile.Write(ref _cachedBufferedTimeMilliseconds,
            ToMilliseconds(GetDouble("demuxer-cache-time")));
        Volatile.Write(ref _cachedAudioTrack, GetTrackId("aid"));
        Volatile.Write(ref _cachedVideoTrack, GetTrackId("vid"));
        Volatile.Write(ref _cachedSubtitleTrack, GetTrackId("sid"));
        Volatile.Write(ref _cachedChapterCount,
            Math.Max(0, GetInt32("chapter-list/count")));
        return position;
    }

    private static string BuildTrackName(MpvMediaTrack track)
    {
        var title = track.Description?.Trim();
        var language = track.Language?.Trim();
        if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(language))
            return $"{title} · {language}";
        if (!string.IsNullOrWhiteSpace(title))
            return title;
        if (!string.IsNullOrWhiteSpace(language))
            return language;
        return LocalizationService.Format("Piste {0}", track.Id);
    }

    private MpvMediaTrack[] GetTracks()
    {
        if (!_initialized)
            return [];

        var count = Math.Max(0, GetInt32("track-list/count"));
        var tracks = new List<MpvMediaTrack>(count);
        for (var index = 0; index < count; index++)
        {
            var prefix = $"track-list/{index}/";
            var type = GetProperty(prefix + "type") switch
            {
                "video" => MpvTrackType.Video,
                "audio" => MpvTrackType.Audio,
                "sub" => MpvTrackType.Text,
                _ => MpvTrackType.Unknown
            };
            var framesPerSecond = GetDouble(prefix + "demux-fps");
            tracks.Add(new MpvMediaTrack
            {
                Id = GetInt32(prefix + "id", index + 1),
                TrackType = type,
                Codec = GetProperty(prefix + "codec-desc") ?? GetProperty(prefix + "codec") ?? string.Empty,
                Language = GetProperty(prefix + "lang"),
                Description = GetProperty(prefix + "title"),
                IsDefault = GetBoolean(prefix + "default", false),
                IsForced = GetBoolean(prefix + "forced", false),
                Bitrate = Math.Max(0, (long)Math.Round(GetDouble(prefix + "demux-bitrate"))),
                Data = new MpvTrackData
                {
                    Video =
                    {
                        Width = ToUInt32(GetInt32(prefix + "demux-w")),
                        Height = ToUInt32(GetInt32(prefix + "demux-h")),
                        PixelAspectRatio = GetDouble(prefix + "demux-par", 1),
                        Rotation = GetInt32(prefix + "demux-rotation"),
                        FrameRateNum = framesPerSecond > 0 ? (uint)Math.Round(framesPerSecond * 1000) : 0,
                        FrameRateDen = framesPerSecond > 0 ? 1000u : 0
                    },
                    Audio =
                    {
                        Channels = ToUInt32(GetInt32(prefix + "demux-channel-count"))
                    }
                }
            });
        }

        return [.. tracks];
    }

    private void RefreshMediaTracks()
    {
        if (_media is not null)
        {
            _media.Tracks = GetTracks();
            RefreshActiveVideoGeometry();
        }
    }

    private void RefreshActiveVideoGeometry()
    {
        var activeId = GetTrackId("vid");
        var track = GetCachedTracks().FirstOrDefault(candidate =>
            candidate.TrackType == MpvTrackType.Video && candidate.Id == activeId);
        if (track is null) return;
        // Decoder geometry without user aspect overrides. The media's reported
        // ratio must not turn into 16:9 merely because the user forces that mode.
        var width = GetInt32("video-dec-params/w");
        var height = GetInt32("video-dec-params/h");
        if (width <= 0 || height <= 0) return;
        track.Data.Video.Width = (uint)width;
        track.Data.Video.Height = (uint)height;
        track.Data.Video.DisplayAspectRatio = GetDouble("video-dec-params/aspect");
        track.Data.Video.PixelAspectRatio = GetDouble("video-dec-params/par", track.Data.Video.PixelAspectRatio);
        track.Data.Video.Rotation = GetInt32("video-dec-params/rotate", track.Data.Video.Rotation);
    }

    private int GetTrackId(string property)
    {
        var value = GetProperty(property);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : -1;
    }

    private int GetInt32(string property, int fallback = 0)
    {
        var value = GetProperty(property);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : fallback;
    }

    private double GetDouble(string property, double fallback = 0)
    {
        var value = GetProperty(property);
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
               double.IsFinite(number)
            ? number
            : fallback;
    }

    private bool GetBoolean(string property, bool fallback)
    {
        var value = GetProperty(property);
        return value switch
        {
            "yes" or "true" => true,
            "no" or "false" => false,
            _ => fallback
        };
    }

    private string? GetProperty(string name)
    {
        if (!_initialized || _handle == IntPtr.Zero || _disposing)
            return null;

        using var nativeCall = _flightRecorder.EnterNative("get_property:" + name, _loadedLocation);
        var value = MpvNative.mpv_get_property_string(_handle, name);
        if (value == IntPtr.Zero)
            return null;

        try
        {
            return Marshal.PtrToStringUTF8(value);
        }
        finally
        {
            MpvNative.mpv_free(value);
        }
    }

    private bool SetProperty(string name, string value)
    {
        if (!_initialized || _handle == IntPtr.Zero || _disposing)
            return false;
        // Record names, never property values (which can contain addresses/secrets).
        using var nativeCall = _flightRecorder.EnterNative("set_property:" + name, _loadedLocation,
            trace: name is "pause" or "aid" or "sid" or "vid" or "audio-device" or "vo" or "hwdec" or "wid");
        var result = MpvNative.mpv_set_property_string(_handle, name, value);
        var applied = result >= 0;
        if (!applied && (name.StartsWith("audio", StringComparison.Ordinal) || name == "aid"))
            UiPerformanceTrace.Event("AUDIO_PROPERTY_FAILED",
                $"property={name} device={EffectiveAudioDevice} result={result} error={ErrorMessage(result)}");
        if (name is "audio-device" or "audio-exclusive" or "audio-spdif" or
            "audio-channels" or "audio-delay" or "af" or "aid" or "speed" or
            "pause" or "cache" or "cache-pause" or "cache-pause-initial" or
            "cache-pause-wait" or "cache-secs" or "demuxer-readahead-secs")
            UiPerformanceTrace.Event("MPV_SET_PROPERTY",
                $"path={_media?.Location ?? "?"} name={name} value={value} " +
                $"success={applied}");
        return applied;
    }

    private int Command(params string[] arguments)
    {
        return InvokeCommand(arguments, asynchronous: false);
    }

    private int CommandAsync(params string[] arguments)
    {
        return InvokeCommand(arguments, asynchronous: true, completion: null);
    }

    private int CommandAsync(Action<int> completion, params string[] arguments) =>
        InvokeCommand(arguments, asynchronous: true, completion);

    private int InvokeCommand(string[] arguments, bool asynchronous,
        Action<int>? completion = null)
    {
        if (!_initialized || _handle == IntPtr.Zero || _disposing || arguments.Length == 0)
            return -1;

        if (arguments[0] is "loadfile" or "seek" or "stop" or
            "playlist-play-index" or "screenshot-to-file")
            UiPerformanceTrace.Event("MPV_COMMAND",
                $"path={_loadedLocation ?? "?"} command={string.Join(' ', arguments)} " +
                $"async={asynchronous}");

        var strings = new IntPtr[arguments.Length];
        var array = IntPtr.Zero;
        try
        {
            for (var index = 0; index < arguments.Length; index++)
                strings[index] = Marshal.StringToCoTaskMemUTF8(arguments[index]);

            array = Marshal.AllocHGlobal(IntPtr.Size * (strings.Length + 1));
            for (var index = 0; index < strings.Length; index++)
                Marshal.WriteIntPtr(array, index * IntPtr.Size, strings[index]);
            Marshal.WriteIntPtr(array, strings.Length * IntPtr.Size, IntPtr.Zero);
            using var nativeCall = _flightRecorder.EnterNative(
                (asynchronous ? "command_async:" : "command:") + arguments[0], _loadedLocation,
                trace: arguments[0] is "loadfile" or "seek" or "stop" or "playlist-play-index");
            if (!asynchronous)
                return MpvNative.mpv_command(_handle, array);

            // mpv copie les arguments dans sa file interne avant le retour de
            // mpv_command_async. Le chargement, l'analyse du conteneur et le
            // positionnement initial ne peuvent donc plus bloquer le thread
            // WPF qui reçoit la souris et anime les commandes.
            var replyUserdata = unchecked((ulong)Interlocked.Increment(
                ref _asyncCommandSequence));
            if (completion is not null)
            {
                lock (_asyncCommandRepliesLock)
                    _asyncCommandReplies[replyUserdata] = completion;
            }

            var result = MpvNative.mpv_command_async(_handle, replyUserdata, array);
            if (arguments[0] is "loadfile" or "seek" or "stop" or "playlist-play-index")
                _flightRecorder.Stage("async_command_submitted",
                    $"request={replyUserdata}; operation={arguments[0]}; result={result}");
            if (result < 0 && completion is not null)
            {
                lock (_asyncCommandRepliesLock)
                    _asyncCommandReplies.Remove(replyUserdata);
            }
            return result;
        }
        finally
        {
            if (array != IntPtr.Zero)
                Marshal.FreeHGlobal(array);
            foreach (var value in strings)
            {
                if (value != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(value);
            }
        }
    }

    private void CompleteAsyncCommand(ulong replyUserdata, int error)
    {
        _flightRecorder.Stage("command_reply", $"request={replyUserdata}; result={error}");
        Action<int>? completion;
        lock (_asyncCommandRepliesLock)
        {
            if (!_asyncCommandReplies.Remove(replyUserdata, out completion))
                return;
        }

        completion(error);
    }

    private static string ErrorMessage(int error)
    {
        var pointer = MpvNative.mpv_error_string(error);
        return pointer == IntPtr.Zero ? $"erreur {error}" : Marshal.PtrToStringUTF8(pointer) ?? $"erreur {error}";
    }

    private static long ToMilliseconds(double seconds) =>
        !double.IsFinite(seconds) || seconds <= 0 ? 0 : (long)Math.Round(seconds * 1000d);

    private static uint ToUInt32(int value) => value <= 0 ? 0u : (uint)value;

    public void Dispose()
    {
        lock (_lifetimeLock)
        {
            if (_disposing)
                return;
            _disposing = true;
            _videoCadenceCancellation?.Cancel();
        }

        _flightRecorder.EndTransition("player_dispose");
        _flightRecorder.Dispose();

        if (_handle != IntPtr.Zero)
            MpvNative.mpv_wakeup(_handle);
        if (_eventThread is not null && _eventThread != Thread.CurrentThread)
            _eventThread.Join(TimeSpan.FromSeconds(2));

        lock (_lifetimeLock)
        {
            if (_handle != IntPtr.Zero)
            {
                MpvNative.mpv_terminate_destroy(_handle);
                _handle = IntPtr.Zero;
            }
            _initialized = false;
        }
    }
}
