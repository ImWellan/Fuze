using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FusePlayer.Services;

namespace FusePlayer.Playback;

// Only this allow-listed, non-personal snapshot is included in shared reports.
// Device IDs, file names and native free text remain in the local journal.
internal sealed record AudioFailureDiagnostic(DateTimeOffset Utc, int ProcessId, long Playback,
    int? MpvError, bool WasapiEvidence, uint? WindowsHResult, bool Exclusive,
    bool Passthrough, int? LastSampleRate, long? CreditsTargetMs, long? TailAfterCreditsMs,
    long? MillisecondsSinceCredits);

public sealed partial class MpvPlayer
{
    internal const int AudioOutputInitFailed = -14; // MPV_ERROR_AO_INIT_FAILED.
    internal const string AudioFailureReportMarker = "AUDIO_FAILURE_REPORT ";
    private const int AudioFailureWindowMs = 8_000;
    private static readonly (uint Code, string Symbol)[] WindowsAudioErrors =
    [
        (0x88890004u, "AUDCLNT_E_DEVICE_INVALIDATED"),
        (0x88890008u, "AUDCLNT_E_UNSUPPORTED_FORMAT"),
        (0x8889000Au, "AUDCLNT_E_DEVICE_IN_USE"),
        (0x8889000Eu, "AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED"),
        (0x8889000Fu, "AUDCLNT_E_ENDPOINT_CREATE_FAILED"),
        (0x88890010u, "AUDCLNT_E_SERVICE_NOT_RUNNING"),
        (0x88890018u, "AUDCLNT_E_BUFFER_ERROR"),
        (0x88890026u, "AUDCLNT_E_RESOURCES_INVALIDATED")
    ];
    private static readonly Regex WindowsAudioHex = new(@"\b0x(?<code>8889[0-9a-f]{4})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record AudioFormatNote(string Driver, string EffectiveDevice, int Rate, string Channels);
    private sealed record NativeAudioNote(long Tick, uint? HResult, string Text);
    private sealed record CreditsAudioNote(long Tick, long Target, long Remaining);
    private AudioFormatNote? _lastDiagnosticAudioFormat;
    private NativeAudioNote? _lastDiagnosticWasapiMessage, _lastDiagnosticWasapiCode;
    private CreditsAudioNote? _lastDiagnosticCreditsSkip;
    private long _audioDiagnosticPlayback;
    private int _wasapiDiagnosticMessages;

    private void ResetAudioFailureDiagnostics()
    {
        Interlocked.Increment(ref _audioDiagnosticPlayback);
        Volatile.Write(ref _lastDiagnosticAudioFormat, null);
        Volatile.Write(ref _lastDiagnosticWasapiMessage, null);
        Volatile.Write(ref _lastDiagnosticWasapiCode, null);
        Volatile.Write(ref _lastDiagnosticCreditsSkip, null);
        Interlocked.Exchange(ref _wasapiDiagnosticMessages, 0);
    }

    private void NoteDiagnosticAudioFormat(string? driver, string effective, int rate, string? channels)
    {
        if (string.IsNullOrWhiteSpace(driver) || rate <= 0 || string.IsNullOrWhiteSpace(channels)) return;
        Volatile.Write(ref _lastDiagnosticAudioFormat, new AudioFormatNote(driver, effective, rate, channels));
    }

    internal void NoteDiagnosticCreditsSkip(long target, long duration) =>
        Volatile.Write(ref _lastDiagnosticCreditsSkip,
            new CreditsAudioNote(Stopwatch.GetTimestamp(), target, Math.Max(0, duration - target)));

    private void NoteNativeWasapiMessage(string? prefix, string? level, string text)
    {
        if (level is not ("warn" or "error" or "fatal") ||
            (prefix?.Contains("wasapi", StringComparison.OrdinalIgnoreCase) != true &&
             !text.Contains("AUDCLNT_E_", StringComparison.OrdinalIgnoreCase))) return;

        uint? code = null;
        var hex = WindowsAudioHex.Match(text);
        if (hex.Success && uint.TryParse(hex.Groups["code"].ValueSpan,
                NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) code = value;
        if (!code.HasValue)
            foreach (var entry in WindowsAudioErrors)
                if (text.Contains(entry.Symbol, StringComparison.OrdinalIgnoreCase))
                { code = entry.Code; break; }

        var note = new NativeAudioNote(Stopwatch.GetTimestamp(), code,
            text[..Math.Min(text.Length, 500)].Replace('\n', ' ').Replace('\r', ' '));
        Volatile.Write(ref _lastDiagnosticWasapiMessage, note);
        if (code.HasValue) Volatile.Write(ref _lastDiagnosticWasapiCode, note);
        else if (level == "warn") return;
        // A native failure can arrive after END_FILE or recover without it.
        // Keep it independently correlatable by process and playback number.
        if (Interlocked.Increment(ref _wasapiDiagnosticMessages) <= 8)
            WriteAudioFailureReport(mpvError: null, native: note, isWasapi: true);
    }

    internal static string DescribeWindowsAudioError(uint? code)
    {
        if (code is not uint value) return "not_reported";
        foreach (var entry in WindowsAudioErrors)
            if (entry.Code == value) return entry.Symbol;
        return "unknown_hresult";
    }

    private void ReportMpvAudioOutputFailure(int error)
    {
        if (error != AudioOutputInitFailed) return;
        var note = RecentAudioNote(Volatile.Read(ref _lastDiagnosticWasapiCode)) ??
                   RecentAudioNote(Volatile.Read(ref _lastDiagnosticWasapiMessage));
        var format = Volatile.Read(ref _lastDiagnosticAudioFormat);
        var wasapi = note is not null || string.Equals(format?.Driver, "wasapi", StringComparison.OrdinalIgnoreCase) ||
            _audioDevice.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase);
        WriteAudioFailureReport(error, note, wasapi);
    }

    private static NativeAudioNote? RecentAudioNote(NativeAudioNote? note) =>
        note is not null && Stopwatch.GetElapsedTime(note.Tick).TotalMilliseconds <= AudioFailureWindowMs ? note : null;

    private void WriteAudioFailureReport(int? mpvError, NativeAudioNote? native, bool isWasapi)
    {
        var format = Volatile.Read(ref _lastDiagnosticAudioFormat);
        var credits = Volatile.Read(ref _lastDiagnosticCreditsSkip);
        var elapsed = credits is null ? long.MaxValue : (long)Stopwatch.GetElapsedTime(credits.Tick).TotalMilliseconds;
        if (elapsed > AudioFailureWindowMs) credits = null;
        var report = new AudioFailureDiagnostic(DateTimeOffset.UtcNow, Environment.ProcessId,
            Interlocked.Read(ref _audioDiagnosticPlayback), mpvError, isWasapi, native?.HResult,
            _audioExclusive, _audioPassthrough, format?.Rate,
            credits?.Target, credits?.Remaining, credits is null ? null : elapsed);
        var details = $"AUDIO_FAILURE_CONTEXT pid={report.ProcessId} playback={report.Playback} " +
            $"mpv_error={(mpvError is int code ? ErrorMessage(code) : "none")} " +
            $"backend={(isWasapi ? "wasapi" : format?.Driver ?? "unconfirmed")} " +
            $"windows_error={DescribeWindowsAudioError(report.WindowsHResult)} " +
            $"preferred={_audioDevice} last_effective={format?.EffectiveDevice ?? "unconfirmed"} " +
            $"last_channels={format?.Channels ?? "unknown"} native_message={native?.Text ?? "not_reported"}";
#if FUZE_LITE_PLAYER
        PlaybackStallJournal.WriteAudio(AudioFailureReportMarker + JsonSerializer.Serialize(report));
        PlaybackStallJournal.WriteAudio(details);
#else
        PlayerDiagnosticLog.Enqueue(startup: false, AudioFailureReportMarker + JsonSerializer.Serialize(report));
        PlayerDiagnosticLog.Enqueue(startup: false, details);
        if (mpvError.HasValue)
            UiPerformanceTrace.Event("AUDIO_OUTPUT_FAILURE",
                $"mpv_error={mpvError} wasapi_evidence={isWasapi} windows_error={DescribeWindowsAudioError(report.WindowsHResult)}");
#endif
    }
}
