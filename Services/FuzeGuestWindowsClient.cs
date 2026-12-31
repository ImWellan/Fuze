using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace FusePlayer.Services;

internal sealed class FuzeGuestWindowsClient : IDisposable
{
    internal sealed record Connection(string Host, string Pin, string Token, FuzeGuestRelayTransport.Descriptor? Relay = null,
        string? GuestProfileId = null)
    {
        public override string ToString() => nameof(Connection);
    }

    internal sealed record Profile(bool IsOwner, bool WindowsGuest, bool CanDownload, bool CanEditProgress,
        string? GuestProfileId, long TrackingRevision);
    internal sealed record Library(string Id, string Name);
    internal sealed record LibraryList(Library[] Libraries, bool ShowRecent = false);
    private sealed record Home(HomeSection[] Sections);
    private sealed record HomeSection(string Id, Media[] Items);
    internal sealed record Media(string? Id, string Title, string Year, bool Watched, long PositionMilliseconds,
        string? LibraryId = null)
    {
        internal Guid? MediaId => Guid.TryParseExact(Id, "N", out var id) || Guid.TryParseExact(Id, "D", out id) ? id : null;
        public string Label => (string.IsNullOrEmpty(Year) ? Title : $"{Title} ({Year})") +
            (Watched ? " · " + LocalizationService.GetKey("Settings.GuestWindows.Watched")
                : PositionMilliseconds > 0 ? " · " + LocalizationService.GetKey("Settings.GuestWindows.Resume") : "");
    }
    internal sealed record Page(Media[] Items, int? NextOffset);
    private sealed record Invitation(string Type, string[] Hosts, string Pin, string Code, string Authorization);
    private sealed record Session(string Token);
    internal sealed record Video(string Ticket, long Length, int BlockSize, string StreamMode,
        string Extension, string Title, long PositionMilliseconds, bool ProgressSupported,
        string? FileVersion, long ProgressRevision, long TrackingRevision, long DurationMilliseconds, bool Watched);
    internal sealed record OfflineSnapshot(string FileVersion, long ProgressRevision, long TrackingRevision,
        bool ProgressSupported, long PositionMilliseconds, long DurationMilliseconds, bool Watched);
    private sealed record OfflineReceipt(long Revision);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string ConnectionPath => Path.Combine(StorageRootService.AppDataRoot, "guest-windows-connection.dat");
    private Connection _connection;
    private readonly HttpClient _http;

    internal FuzeGuestWindowsClient(Connection connection)
    {
        if (!IsLanHost(connection.Host) || !IsHex(connection.Pin) || !IsHex(connection.Token))
            throw new FormatException();
        _connection = connection;
        if (connection.Relay is { } descriptor)
        {
            var relay = new FuzeGuestRelayTransport(descriptor, connection.Pin);
            // A logical base for relative paths; the handler sends only sealed relay requests.
            _http = new HttpClient(relay.CreateHandler(connection.Token))
            {
                BaseAddress = new Uri("https://relay.fuze.invalid/api/v1/"),
                Timeout = TimeSpan.FromSeconds(20),
                MaxResponseContentBufferSize = 2 * 1024 * 1024
            };
        }
        else
        {
            _http = OpenHttp(connection.Host, connection.Pin);
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        }
    }

    private static HttpClient OpenHttp(string host, string pin)
    {
        var expected = Convert.FromHexString(pin);
        return new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null && DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() &&
                DateTime.UtcNow <= cert.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(cert.RawData))
        })
        {
            BaseAddress = new Uri($"https://{host}:{FuzeMobileApi.Port}/api/v1/"),
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
    }

    internal string Host => _connection.Host;
    internal bool UsesRelay => _connection.Relay is not null;
    internal string? OfflineScope => _connection.GuestProfileId is { } profileId
        ? _connection.Pin.ToUpperInvariant() + ":" + profileId : null;
    private static bool IsHex(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

    private static bool IsLanHost(string? value)
    {
        if (!IPAddress.TryParse(value, out var ip) || ip.ToString() != value) return false;
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and <= 31));
    }

    internal static async Task<FuzeGuestWindowsClient> PairAsync(string text, CancellationToken cancellation)
    {
        if (FuzeRemotePairingCode.NormalizeWindowsCode(text) is { } digits)
            return await PairRemoteAsync(digits, cancellation).ConfigureAwait(false);
        var invite = text.Length <= 4096 ? JsonSerializer.Deserialize<Invitation>(text, Json) : null;
        if (invite is not { Type: "fuze-lan-1", Hosts.Length: >= 1 and <= 16, Code.Length: 10 } ||
            !invite.Code.All(FuzeManualPairingCode.Alphabet.Contains) || !IsHex(invite.Pin) || !IsHex(invite.Authorization))
            throw new FormatException();
        var hosts = invite.Hosts.Where(IsLanHost).Distinct(StringComparer.Ordinal).ToArray();
        if (hosts.Length == 0) throw new FormatException();

        foreach (var host in hosts)
        {
            using var transport = OpenHttp(host, invite.Pin);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            HttpResponseMessage response;
            try
            {
                response = await transport.PostAsJsonAsync("pair-qr", new
                {
                    invite.Code, invite.Authorization, deviceName = GuestDeviceName(),
                    windowsGuest = true
                }, deadline.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException) { continue; }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { continue; }
            using (response)
            {
                response.EnsureSuccessStatusCode();
                var session = await response.Content.ReadFromJsonAsync<Session>(Json, cancellation).ConfigureAwait(false);
                if (!IsHex(session?.Token)) throw new InvalidDataException();
                return await RememberAsync(new(host, invite.Pin, session!.Token), cancellation).ConfigureAwait(false);
            }
        }
        throw new HttpRequestException();
    }

    private static async Task<FuzeGuestWindowsClient> PairRemoteAsync(string digits, CancellationToken cancellation)
    {
        var target = await FuzeRemotePairingCode.OpenWindowsInvitationAsync(digits, cancellation).ConfigureAwait(false);
        if (!IsLanHost(target.Host) || !IsHex(target.Pin)) throw new FormatException();
        var relay = new FuzeGuestRelayTransport(target.Relay, target.Pin);
        var grant = FuzeRemotePairingCode.Derive(digits, "authorization");
        byte[]? reply = null;
        try
        {
            reply = await relay.RedeemAsync(Convert.ToHexString(grant), GuestDeviceName(), cancellation).ConfigureAwait(false);
            var session = JsonSerializer.Deserialize<Session>(reply, Json);
            if (!IsHex(session?.Token)) throw new InvalidDataException();
            return await RememberAsync(new(target.Host, target.Pin, session!.Token, target.Relay), cancellation)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(grant);
            if (reply is not null) CryptographicOperations.ZeroMemory(reply);
        }
    }

    private static string GuestDeviceName()
    {
        var name = "PC Windows · " + Environment.MachineName;
        return name[..Math.Min(80, name.Length)];
    }

    private static async Task<FuzeGuestWindowsClient> RememberAsync(Connection connection, CancellationToken cancellation)
    {
        var client = new FuzeGuestWindowsClient(connection);
        try
        {
            var profile = await client.ReadProfileAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            client.SaveProfile(profile, registered: false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static FuzeGuestWindowsClient? Load()
    {
        try
        {
            if (!File.Exists(ConnectionPath)) return null;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(ConnectionPath), null, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<Connection>(bytes, Json) is { } connection ? new(connection) : null; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException)
        { return null; }
    }

    private static void Save(Connection connection)
    {
        Directory.CreateDirectory(StorageRootService.AppDataRoot);
        var file = ConnectionPath;
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var raw = JsonSerializer.SerializeToUtf8Bytes(connection, Json);
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal async Task<bool> SignOutAsync(CancellationToken cancellation)
    {
        // The PC can forget its local token even if the host cannot be reached.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(UsesRelay ? 14 : 3));
        bool confirmed = false;
        try
        {
            using var response = await _http.PostAsync("sign-out", null, deadline.Token).ConfigureAwait(false);
            confirmed = response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.Unauthorized;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or FuzeGuestRelayTransport.Unavailable) { }
        cancellation.ThrowIfCancellationRequested();
        File.Delete(ConnectionPath);
        return confirmed;
    }

    private async Task<T> ReadAsync<T>(string path, CancellationToken cancellation) where T : class =>
        await _http.GetFromJsonAsync<T>(path, Json, cancellation).ConfigureAwait(false) ?? throw new InvalidDataException();

    internal async Task<Profile> ReadProfileAsync(CancellationToken cancellation)
    {
        var profile = await ReadAsync<Profile>("me", cancellation).ConfigureAwait(false);
        if (profile is not { IsOwner: false, WindowsGuest: true } ||
            (_connection.GuestProfileId is { } pinned && pinned != profile.GuestProfileId))
            throw new InvalidDataException();
        if (profile.GuestProfileId is not null && !Guid.TryParseExact(profile.GuestProfileId, "N", out _))
            throw new InvalidDataException();
        _ = ReportDeviceStatusAsync("present");
        return profile;
    }

    internal async Task ReportDeviceStatusAsync(string state, string? ticket = null)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(UsesRelay ? 12 : 3));
            using var response = await _http.PostAsJsonAsync("device-status", new
                { version = FuzeApplicationVersion.Label.TrimStart('V'), state, ticket }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
        { /* Optional status must not change playback or account behavior on older hosts. */ }
    }

    internal void SaveProfile(Profile profile, bool registered = true)
    {
        if (registered && profile.GuestProfileId == _connection.GuestProfileId) return;
        var updated = _connection with { GuestProfileId = profile.GuestProfileId };
        Save(updated);
        _connection = updated;
    }

    internal Task<LibraryList> ReadLibrariesAsync(CancellationToken cancellation) => ReadAsync<LibraryList>("libraries", cancellation);
    internal async Task<Page> ReadRecentAsync(CancellationToken cancellation)
    {
        var home = await ReadAsync<Home>("home", cancellation).ConfigureAwait(false);
        var recent = home.Sections.FirstOrDefault(x => x.Id == "Recent");
        return new(recent?.Items.Where(x => x.MediaId.HasValue && !string.IsNullOrWhiteSpace(x.LibraryId)).ToArray() ?? [], null);
    }
    internal Task<Page> ReadPageAsync(string library, int offset, CancellationToken cancellation) =>
        ReadAsync<Page>($"libraries/{Uri.EscapeDataString(library)}/media?offset={offset.ToString(CultureInfo.InvariantCulture)}", cancellation);

    private static string MediaPath(string library, Guid media) =>
        $"libraries/{Uri.EscapeDataString(library)}/media/{media:N}";

    internal Task<OfflineSnapshot> ReadOfflineSnapshotAsync(string library, Guid media, CancellationToken cancellation) =>
        ReadAsync<OfflineSnapshot>(MediaPath(library, media) + "/offline-video?resume=1", cancellation);

    internal async Task<long> SyncOfflineProgressAsync(string library, Guid media, string version, long revision,
        long trackingRevision, long position, long duration, bool completed, CancellationToken cancellation)
    {
        if (_connection.GuestProfileId is not { } guestProfileId) throw new InvalidDataException();
        using var response = await _http.PostAsJsonAsync(MediaPath(library, media) + "/offline-progress", new
        {
            fileVersion = version, revision, trackingRevision, guestProfileId,
            positionMilliseconds = position, durationMilliseconds = duration, completed
        }, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var receipt = await response.Content.ReadFromJsonAsync<OfflineReceipt>(Json, cancellation).ConfigureAwait(false);
        return receipt is { Revision: var accepted } && accepted >= revision ? accepted : throw new InvalidDataException();
    }

    internal async Task<Video> OpenVideoAsync(string library, Guid media, bool download, CancellationToken cancellation)
    {
        var type = download ? "offline-video" : "video";
        var video = await ReadAsync<Video>(MediaPath(library, media) + "/" + type, cancellation).ConfigureAwait(false);
        if (!Guid.TryParseExact(video.Ticket, "N", out _) || video.StreamMode != "direct" ||
            video.Length <= 0 || video.BlockSize != 1024 * 1024 ||
            video.Extension is not { Length: >= 2 and <= 10 } || video.Extension[0] != '.' ||
            !video.Extension.Skip(1).All(char.IsAsciiLetterOrDigit)) throw new InvalidDataException();
        return video;
    }

    internal async Task<byte[]> ReadBlockAsync(Video video, long offset, CancellationToken cancellation)
    {
        var path = $"video/{video.Ticket}/block?offset={offset.ToString(CultureInfo.InvariantCulture)}";
        for (int attempt = 0; ; attempt++)
        {
            using var response = await _http.GetAsync(path, cancellation).ConfigureAwait(false);
            if ((response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 12) ||
                (UsesRelay && attempt < 2 &&
                    response.StatusCode is (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);
                continue;
            }
            response.EnsureSuccessStatusCode();
            var block = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
            if (block.LongLength != Math.Min(video.BlockSize, video.Length - offset)) throw new EndOfStreamException();
            return block;
        }
    }

    internal async Task SaveProgressAsync(Video video, long position, long duration, bool completed, long sequence,
        CancellationToken cancellation)
    {
        if (!video.ProgressSupported || duration is <= 0 or > int.MaxValue) return;
        using var response = await _http.PostAsJsonAsync($"video/{video.Ticket}/progress",
            new { positionMilliseconds = position, durationMilliseconds = duration, completed, sequence }, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    internal async Task DownloadAsync(Video video, string destination, IProgress<int> progress, CancellationToken cancellation)
    {
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var sink = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                for (long offset = 0; offset < video.Length; offset += video.BlockSize)
                {
                    var bytes = await ReadBlockAsync(video, offset, cancellation).ConfigureAwait(false);
                    await sink.WriteAsync(bytes, cancellation).ConfigureAwait(false);
                    progress.Report((int)(100.0 * (offset + bytes.Length) / video.Length));
                }
                await sink.FlushAsync(cancellation).ConfigureAwait(false);
            }
            File.Move(temp, destination);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static async Task<string> ConvertLocallyAsync(string original, int targetHeight, CancellationToken cancellation)
    {
        if (targetHeight is not (720 or 1080)) throw new ArgumentOutOfRangeException(nameof(targetHeight));
        var ffmpeg = FuzeMobileApi.FindPhoneVideoFfmpeg() ?? throw new FileNotFoundException("FFmpeg");
        var destination = Path.Combine(Path.GetDirectoryName(original)!,
            Path.GetFileNameWithoutExtension(original) + $" - {targetHeight}p.mp4");
        if (File.Exists(destination)) throw new IOException();
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-nostdin", "-n", "-loglevel", "error", "-i", original, "-map", "0:v:0",
            "-map", "0:a?", "-vf", $"scale=-2:trunc(min({targetHeight}\\,ih)/2)*2",
            "-c:v", "libx264", "-preset", "fast", "-crf", "20", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-movflags", "+faststart", "-f", "mp4", temp })
            info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info) ?? throw new IOException();
            try { await process.WaitForExitAsync(cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
                throw;
            }
            if (process.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0) throw new IOException();
            File.Move(temp, destination);
            return destination;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Dispose() => _http.Dispose();
}
