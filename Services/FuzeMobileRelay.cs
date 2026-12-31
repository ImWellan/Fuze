using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace FusePlayer.Services;

/// <summary>Outbound-only relay connector; the normal mobile API remains the authorization boundary.</summary>
internal sealed class FuzeMobileRelay : IAsyncDisposable
{
    private static readonly byte[] Entropy = "Fuze.Mobile.Relay.Registration.v1"u8.ToArray();
    private static readonly Regex Catalog = new(
        @"\A/api/v1/libraries/[0-9A-F]{64}/media(?:/[0-9a-fA-F]{32}/(?:detail|episodes|artwork/(?:poster|backdrop|still)|play|play-episode|play-result|video|video-episode|offline-video|download-plan|download-next|download-episode))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VideoBlock = new(@"\A/api/v1/video/[0-9a-f]{32}/block\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VideoProgress = new(@"\A/api/v1/video/[0-9a-f]{32}/progress\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex OfflineProgress = new(@"\A/api/v1/libraries/[0-9A-F]{64}/media/[0-9a-fA-F]{32}/offline-progress\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VideoOffset = new(@"\A\?offset=[0-9]{1,19}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VideoConversion = new(@"\A/api/v1/video-conversion/[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VideoConversionCancel = new(@"\A/api/v1/video-conversion/[0-9a-f]{32}/cancel\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VideoCast = new(@"\A/api/v1/video/[0-9a-f]{32}/cast\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Offset = new(@"\A\?offset=[0-9]{1,7}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex EpisodeQuery = new(@"\A\?(?:season=[0-9]{1,10}&offset=[0-9]{1,7}|focus=[0-9a-fA-F]{32})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CatalogueRead = new(@"\A/api/v1/libraries/[0-9A-F]{64}/catalog\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex PlayerArtwork = new(@"\A/api/v1/player/artwork/[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex WatchRoute = new(@"\A/api/v1/libraries/[0-9A-F]{64}/media/[0-9a-fA-F]{32}/watch(?:/(?:result|undo))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex WatchQuery = new(@"\A\?(?:season=[0-9]{1,10}|scope=series)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex WatchReceipt = new(@"\A\?token=[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex QueueReceiptQuery = new(@"\A\?requestId=[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly X509Certificate2 _certificate;
    private readonly HttpClient _gateway, _local;
    private readonly Uri _origin;
    private readonly string _hostId, _registration, _localSecret;
    private readonly ConcurrentDictionary<string, long> _nonces = new(StringComparer.Ordinal);
    private readonly object _replayGate = new();
    private Task? _workers;
    private long _lastLog;
    internal object Descriptor { get; }
    internal Uri CastGateway => _origin;

    private FuzeMobileRelay(Uri origin, byte[] registration, X509Certificate2 certificate)
    {
        _origin = origin;
        _certificate = certificate;
        _registration = Convert.ToHexStringLower(registration);
        _hostId = Convert.ToHexStringLower(SHA256.HashData(registration));
        _localSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Descriptor = new { origin = origin.GetLeftPart(UriPartial.Authority), host = _hostId,
            certificate = Convert.ToBase64String(certificate.RawData) };
        _gateway = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromSeconds(12), BaseAddress = origin };
        var pin = SHA256.HashData(certificate.RawData);
        _local = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, remote, _, _) => remote is not null &&
                CryptographicOperations.FixedTimeEquals(pin, SHA256.HashData(remote.RawData)) })
        { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri($"https://127.0.0.1:{FuzeMobileApi.Port}/") };
    }

    internal static FuzeMobileRelay? TryCreate(X509Certificate2 certificate)
    {
        try
        {
            var path = Path.Combine(StorageRootService.AppDataRoot, "mobile-relay.json");
            if (!File.Exists(path)) return null; // Explicit per-install opt-in.
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var config = document.RootElement;
            if (!Uri.TryCreate(config.GetProperty("origin").GetString(), UriKind.Absolute, out var origin) ||
                origin.Scheme != Uri.UriSchemeHttps || !origin.IsDefaultPort || origin.HostNameType != UriHostNameType.Dns ||
                origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 ||
                origin.Fragment.Length != 0 || origin.IsLoopback)
                throw new InvalidDataException("Origine de relais invalide.");
            var registration = ProtectedData.Unprotect(Convert.FromBase64String(config.GetProperty("key").GetString()!),
                Entropy, DataProtectionScope.CurrentUser);
            try
            {
                if (registration.Length != 32) throw new InvalidDataException("Inscription de relais invalide.");
                return new(origin, registration, certificate);
            }
            finally { CryptographicOperations.ZeroMemory(registration); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or FormatException or CryptographicException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            UiPerformanceTrace.Event("MOBILE_RELAY_CONFIG_INVALID", $"error={error.GetType().Name}");
            return null; // A bad remote configuration must not disable LAN.
        }
    }

    internal void Start() => _workers = Task.WhenAll(Task.Run(PollAsync), Task.Run(PollAsync));

    internal bool AuthorizesLocal(string proof, PathString path, QueryString query, string method) =>
        proof.Length == 64 && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(proof), System.Text.Encoding.ASCII.GetBytes(_localSecret)) &&
        Allows(path.Value ?? "", query.Value ?? "", method);

    private static bool Allows(string path, string query, string method)
    {
        if (method == "GET")
        {
            if (VideoBlock.IsMatch(path)) return VideoOffset.IsMatch(query);
            if (VideoConversion.IsMatch(path)) return query.Length == 0;
            if (path == "/api/v1/player/queue") return query.Length == 0 || Offset.IsMatch(query);
            if (path == "/api/v1/player/queue/result") return QueueReceiptQuery.IsMatch(query);
            if (path == "/api/v1/diagnostics/report") return Regex.IsMatch(query, @"\A\?reportId=[0-9a-f]{32}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            if (WatchRoute.IsMatch(path)) return path.EndsWith("/result", StringComparison.Ordinal)
                ? WatchReceipt.IsMatch(query) : path.EndsWith("/watch", StringComparison.Ordinal) &&
                    (query.Length == 0 || WatchQuery.IsMatch(query));
            if (query.Length == 0 && path is "/api/v1/me" or "/api/v1/player" or "/api/v1/libraries" or "/api/v1/home") return true;
            if (query.Length == 0 && PlayerArtwork.IsMatch(path)) return true;
            if (!Catalog.IsMatch(path)) return false;
            if (path.EndsWith("/play-result", StringComparison.Ordinal)) return WatchReceipt.IsMatch(query);
            return query.Length == 0 ||
                ((query is "?compatible=1&quality=480p" or "?cast=1" or FuzeMobileApi.MobileVideoFullHdQuery or
                    FuzeMobileApi.MobileCastMp4Query or FuzeMobileApi.MobileCastFullHdQuery) &&
                    (path.EndsWith("/video", StringComparison.Ordinal) || path.EndsWith("/video-episode", StringComparison.Ordinal))) ||
                ((query == "?compatible=1" || query == "?resume=1") &&
                    (path.EndsWith("/video", StringComparison.Ordinal) || path.EndsWith("/video-episode", StringComparison.Ordinal) ||
                    path.EndsWith("/offline-video", StringComparison.Ordinal))) ||
                ((path.EndsWith("/media", StringComparison.Ordinal) ||
                  path.EndsWith("/download-next", StringComparison.Ordinal)) && Offset.IsMatch(query)) ||
                (path.EndsWith("/episodes", StringComparison.Ordinal) && EpisodeQuery.IsMatch(query));
        }
        return method == "POST" && query.Length == 0 &&
            (path is "/api/v1/pair-remote" or "/api/v1/player" or "/api/v1/player/queue" or "/api/v1/sign-out" or "/api/v1/app/close" or "/api/v1/libraries/search" or "/api/v1/device-status" ||
             CatalogueRead.IsMatch(path) || VideoProgress.IsMatch(path) || OfflineProgress.IsMatch(path) || VideoConversionCancel.IsMatch(path) ||
             VideoCast.IsMatch(path) || path is "/api/v1/video/cast/release" or "/api/v1/video/cast/prepare" ||
             (WatchRoute.IsMatch(path) && !path.EndsWith("/result", StringComparison.Ordinal)) ||
             (IsPlayRoute(path) && Catalog.IsMatch(path)));
    }

    private static bool IsPlayRoute(string path) => path.EndsWith("/play", StringComparison.Ordinal) ||
        path.EndsWith("/play-episode", StringComparison.Ordinal);

    private HttpRequestMessage GatewayRequest(string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, path);
        message.Headers.Add("X-Fuze-Host", _hostId);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _registration);
        return message;
    }

    internal async Task<bool> PublishInvitationAsync(byte[] lookup, byte[] capsule, CancellationToken cancellation)
    {
        using var request = GatewayRequest("v1/invite/publish");
        request.Content = new ByteArrayContent([..lookup, ..capsule]);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await _gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.NoContent;
    }

    private async Task PollAsync()
    {
        var cancellation = _shutdown.Token;
        var delay = 1;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var poll = GatewayRequest("v1/next");
                using var result = await _gateway.SendAsync(poll, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                if (result.StatusCode == HttpStatusCode.NoContent) { delay = 1; continue; }
                result.EnsureSuccessStatusCode();
                if (!result.Headers.TryGetValues("X-Fuze-Job", out var ids) ||
                    !Guid.TryParseExact(ids.FirstOrDefault(), "N", out var jobId)) throw new InvalidDataException();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                var envelope = await ReadBounded(result.Content, 8192, deadline.Token).ConfigureAwait(false);
                byte[] answer = [];
                try { if (envelope is not null) answer = await Execute(envelope, deadline.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is CryptographicException or JsonException or InvalidOperationException or FormatException) { }
                using var reply = GatewayRequest("v1/reply");
                reply.Headers.Add("X-Fuze-Job", jobId.ToString("N"));
                reply.Content = new ByteArrayContent(answer);
                using var acknowledgement = await _gateway.SendAsync(reply, deadline.Token).ConfigureAwait(false);
                if (acknowledgement.StatusCode != HttpStatusCode.NotFound) acknowledgement.EnsureSuccessStatusCode();
                delay = 1;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                var now = Environment.TickCount64;
                var last = Interlocked.Read(ref _lastLog);
                if (now - last >= 60_000 && Interlocked.CompareExchange(ref _lastLog, now, last) == last)
                    UiPerformanceTrace.Event("MOBILE_RELAY_RECONNECT", $"error={error.GetType().Name}");
                try { await Task.Delay(TimeSpan.FromSeconds(delay), cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                delay = Math.Min(30, delay * 2);
            }
        }
    }

    private async Task<byte[]> Execute(byte[] envelope, CancellationToken cancellation)
    {
        if (envelope.Length < 285) return [];
        using var rsa = _certificate.GetRSAPrivateKey();
        if (rsa is null || rsa.KeySize != 2048) return [];
        var key = rsa.Decrypt(envelope.AsSpan(0, 256).ToArray(), RSAEncryptionPadding.OaepSHA256);
        var clear = new byte[envelope.Length - 284];
        try
        {
            if (key.Length != 32) return [];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope.AsSpan(256, 12), envelope.AsSpan(268, clear.Length),
                envelope.AsSpan(268 + clear.Length, 16), clear, [0]);
            using var parsed = JsonDocument.Parse(clear);
            var item = parsed.RootElement;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("t", out var time) ||
                time.ValueKind != JsonValueKind.Number || !time.TryGetInt64(out var stamp)) return [];
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (stamp < now - 12_000 || stamp > now + 12_000) return [];
            var id = Convert.ToHexString(SHA256.HashData(envelope.AsSpan(0, 268)));
            lock (_replayGate)
            {
                foreach (var entry in _nonces)
                    if (entry.Value < now) _nonces.TryRemove(entry.Key, out _);
                if (_nonces.Count >= 512 || !_nonces.TryAdd(id, stamp + 12_001)) return [];
            }
            var method = ReadString(item, "method");
            var path = ReadString(item, "path");
            var bearer = ReadString(item, "bearer");
            var separator = path.IndexOf('?');
            var enrollment = path == "/api/v1/pair-remote" && method == "POST";
            if (path.Length > 190 || (enrollment ? bearer.Length != 0 :
                bearer.Length != 64 || bearer.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))) ||
                !Allows(separator < 0 ? path : path[..separator], separator < 0 ? "" : path[separator..], method)) return [];
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (!enrollment) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            request.Headers.Add("X-Fuze-Local-Agent", _localSecret);
            if (item.TryGetProperty("trace", out var trace) && trace.ValueKind == JsonValueKind.String &&
                Guid.TryParseExact(trace.GetString(), "N", out _)) request.Headers.Add("X-Fuze-Trace", trace.GetString());
            if (item.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null)
            {
                var content = System.Text.Encoding.UTF8.GetBytes(body.GetRawText());
                if (method != "POST" || content.Length > 4096) return [];
                request.Content = new ByteArrayContent(content);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            byte[] payload = [];
            var status = 503;
            var video = VideoBlock.IsMatch(separator < 0 ? path : path[..separator]);
            // A guest block can wait on the host's bandwidth budget. Leave time to
            // return the throttling status inside the existing relay job deadline.
            using var localDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            localDeadline.CancelAfter(TimeSpan.FromSeconds(video ? 6.5 : 5));
            try
            {
                using var result = await _local.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, localDeadline.Token).ConfigureAwait(false);
                status = (int)result.StatusCode;
                if (status == 200)
                {
                    var picture = path.Contains("/artwork/", StringComparison.Ordinal);
                    if (result.Content.Headers.ContentType?.MediaType != (video ? "application/octet-stream" : picture ? "image/jpeg" : "application/json"))
                        status = 502;
                    else if (await ReadBounded(result.Content, video ? FuzeMobileApi.MobileVideoBlockSize : picture ? 1_500_000 : 262144, localDeadline.Token).ConfigureAwait(false) is { } bytes)
                        payload = bytes;
                    else status = 502;
                }
            }
            catch (HttpRequestException) { status = 503; }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { status = 503; }
            var plain = new byte[2 + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(plain, (ushort)status);
            payload.CopyTo(plain, 2);
            var response = new byte[12 + plain.Length + 16];
            RandomNumberGenerator.Fill(response.AsSpan(0, 12));
            aes.Encrypt(response.AsSpan(0, 12), plain, response.AsSpan(12, plain.Length), response.AsSpan(12 + plain.Length, 16), [1]);
            CryptographicOperations.ZeroMemory(plain);
            return response;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static string ReadString(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static async Task<byte[]?> ReadBounded(HttpContent content, int max, CancellationToken token)
    {
        if (content.Headers.ContentLength > max) return null;
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var length = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (length == 0) return output.ToArray();
            if (output.Length + length > max) return null;
            output.Write(buffer, 0, length);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (_workers is not null) await _workers.ConfigureAwait(false);
        _gateway.Dispose();
        _local.Dispose();
        _shutdown.Dispose();
    }
}
