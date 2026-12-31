using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

public partial class GuestWindowsPlayer : Window
{
    private readonly MpvPlayer _player = new();
    private readonly FuzeGuestWindowsClient? _client;
    private readonly FuzeGuestWindowsClient.Video? _video;
    private readonly string? _offlineScope;
    private readonly Guid _downloadId;
    private readonly long _resumePosition;
    private readonly object _offlineGate = new();
    private readonly string _location;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _loaded, _closing, _updating, _played, _ended, _failed, _trackingClosed;
    private long _sequence, _lastPosition = -1, _position, _duration;
    private long _offlineApplied;
    private DateTime _lastFlush;
    private long _lastPresence;
    private string? _lastPresenceState;
    private Task _presence = Task.CompletedTask;
    internal Task FlushTask { get; private set; } = Task.CompletedTask;
    private bool _progressFailed;
    internal bool ProgressFailed { get => Volatile.Read(ref _progressFailed); private set => Volatile.Write(ref _progressFailed, value); }
    private static string L(string key) => LocalizationService.GetKey("Settings.GuestWindows." + key);

    internal GuestWindowsPlayer(FuzeGuestWindowsClient client, FuzeGuestWindowsClient.Video video, string location)
        : this(video.Title, video.PositionMilliseconds, location)
    {
        (_client, _video) = (client, video);
    }

    internal GuestWindowsPlayer(string scope, FuzeGuestOfflineStore.Download item, string location)
        : this(item.Title, item.ResumePosition, location)
    {
        (_offlineScope, _downloadId) = (scope, item.Id);
    }

    private GuestWindowsPlayer(string title, long resumePosition, string location)
    {
        (_resumePosition, _location) = (resumePosition, location);
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);
        Title = title;
        var attached = _player;
        attached.Playing += (_, _) => Dispatch(() =>
        {
            _played = true;
            PlaybackStatus.Text = "";
        });
        attached.EncounteredError += (_, _) => Dispatch(() =>
        {
            _failed = true;
            ReportPresence("idle");
            PauseButton.IsEnabled = Timeline.IsEnabled = false;
            PlaybackStatus.Text = L("PlaybackError");
        });
        attached.EndReached += (_, _) => Dispatch(() =>
        {
            if (!_played || _failed || _duration <= 0) return;
            _ended = true;
            ReportPresence("idle");
            _position = _duration;
            PauseButton.IsEnabled = Timeline.IsEnabled = false;
            PlaybackStatus.Text = L("PlaybackEnded");
            QueueProgress();
        });
        VideoSurface.Attach(attached);
        _tick.Tick += (_, _) => Sample();
    }

    private void Dispatch(Action action) =>
        _ = Dispatcher.InvokeAsync(() => { if (!_closing) action(); }, DispatcherPriority.Background);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        PlaybackStatus.Text = L("Opening");
        _player.Media = new MpvMedia(_location);
        if (!_player.PlayFrom(TimeSpan.FromMilliseconds(Math.Max(0, _resumePosition))))
        {
            _failed = true;
            PlaybackStatus.Text = L("PlaybackError");
            PauseButton.IsEnabled = false;
            return;
        }
        _tick.Start();
    }

    private void Sample()
    {
        if (!_played || _failed || _ended || _player.Length <= 0) return;
        ReportPresence(_player.IsPaused ? "paused" : "playing");
        _duration = _player.Length;
        _position = Math.Clamp(_player.Time, 0, _duration);
        if (!Timeline.IsMouseCaptureWithin)
        {
            _updating = true;
            try
            {
                Timeline.Maximum = _duration;
                Timeline.Value = _position;
            }
            finally { _updating = false; }
        }
        Timeline.IsEnabled = true;
        TimeLabel.Text = $"{Clock(_position)} / {Clock(_duration)}";
        if (DateTime.UtcNow - _lastFlush >= TimeSpan.FromSeconds(15)) QueueProgress();
    }

    private void ReportPresence(string state)
    {
        if (_client is not { } client || _video is not { } video) return;
        var now = Environment.TickCount64;
        if (state == _lastPresenceState && now - _lastPresence < 25_000) return;
        if (!_presence.IsCompleted && state != "idle") return;
        if (state == "idle" && _lastPresenceState == "idle") return;
        _lastPresenceState = state;
        _lastPresence = now;
        var previous = _presence;
        _presence = SendAsync();
        async Task SendAsync()
        {
            await previous.ConfigureAwait(false);
            await client.ReportDeviceStatusAsync(state, state == "idle" ? null : video.Ticket).ConfigureAwait(false);
        }
    }

    private static string Clock(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    private void QueueProgress()
    {
        if ((_offlineScope is null && _video?.ProgressSupported != true) || _trackingClosed || !_played || _duration <= 0 ||
            (!_ended && (_position <= 0 || (_position == _lastPosition && !ProgressFailed && !(_closing && _offlineScope is not null))))) return;
        _lastPosition = _position;
        _lastFlush = DateTime.UtcNow;
        var sequence = ++_sequence;
        if (_offlineScope is { } scope)
        {
            var (position, duration, ended) = (_position, _duration, _ended);
            if (_closing) WriteOffline(scope, position, duration, ended, sequence);
            else FlushTask = Task.Run(() => WriteOffline(scope, position, duration, ended, sequence));
            return;
        }
        var previous = FlushTask;
        FlushTask = WriteAsync(previous, _position, _duration, _ended, sequence);
    }

    private void WriteOffline(string scope, long position, long duration, bool ended, long sequence)
    {
        lock (_offlineGate)
        {
            if (sequence <= _offlineApplied) return;
            _offlineApplied = sequence;
            try
            {
                FuzeGuestOfflineStore.Record(scope, _downloadId, position, duration, ended);
                ProgressFailed = false;
                FuzeGuestOfflineSync.Signal();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
            {
                ProgressFailed = true;
                Dispatch(() => PlaybackStatus.Text = L("OfflineSaveFailed"));
            }
        }
    }

    private async Task WriteAsync(Task previous, long position, long duration, bool ended, long sequence)
    {
        await previous;
        if (_trackingClosed || _client is not { } client || _video is not { } video) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(client.UsesRelay ? 14 : 4));
            await client.SaveProgressAsync(video, position, duration, ended, sequence, timeout.Token);
            ProgressFailed = false;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            ProgressFailed = true;
            _trackingClosed = (e as HttpRequestException)?.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Gone
                or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound;
        }
    }

    private void Pause_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_played || _failed || _ended) return;
        var pause = !_player.IsPaused;
        _player.SetPause(pause);
        PauseButton.Content = L(pause ? "Resume" : "Pause");
        if (pause) { Sample(); QueueProgress(); }
    }

    private void Timeline_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_played && !_updating && !_ended && !_closing && (Timeline.IsMouseCaptureWithin || Timeline.IsKeyboardFocusWithin))
            _player.TrySeekTo(TimeSpan.FromMilliseconds(e.NewValue));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closing) return;
        _closing = true;
        _tick.Stop();
        Sample();
        ReportPresence("idle");
        QueueProgress();
        _player.Dispose();
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
