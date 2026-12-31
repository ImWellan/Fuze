using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Windows guest client for the existing Fuze relay protocol. The relay never receives a clear API request.</summary>
internal sealed class FuzeGuestRelayTransport
{
    internal sealed record Descriptor(string Origin, string Host, string Certificate)
    {
        public override string ToString() => nameof(Descriptor);
    }

    internal sealed class Unavailable : IOException { }

    private const string ApiPrefix = "/api/v1/";
    private static readonly HttpClient Gateway = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _route;
    private readonly string _host;
    private readonly RSAParameters _publicKey;

    internal FuzeGuestRelayTransport(Descriptor descriptor, string pin)
    {
        if (!Uri.TryCreate(descriptor.Origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.AbsolutePath != "/" ||
            uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback || !uri.IdnHost.Contains('.') ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            descriptor.Host is not { Length: 64 } || !descriptor.Host.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')) ||
            descriptor.Certificate is not { Length: >= 1 and <= 4096 } ||
            pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit))
            throw new FormatException();
        var encoded = Convert.FromBase64String(descriptor.Certificate);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(encoded), Convert.FromHexString(pin)))
            throw new FormatException();
        using var certificate = X509CertificateLoader.LoadCertificate(encoded);
        var now = DateTime.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            throw new FormatException();
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is null || rsa.KeySize != 2048) throw new FormatException();
        _publicKey = rsa.ExportParameters(false);
        _route = new Uri(uri, "/v1/request");
        _host = descriptor.Host;
    }

    internal HttpMessageHandler CreateHandler(string token) => new ClientHandler(this, token);

    internal async Task<byte[]> RedeemAsync(string authorization, string deviceName, CancellationToken cancellation)
    {
        var body = JsonSerializer.SerializeToElement(new { authorization, deviceName, windowsGuest = true });
        using var response = await SendAsync(HttpMethod.Post, ApiPrefix + "pair-remote", "", body, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string bearer, JsonElement? body,
        CancellationToken cancellation)
    {
        var enrollment = method == HttpMethod.Post && path == ApiPrefix + "pair-remote";
        if (!path.StartsWith(ApiPrefix, StringComparison.Ordinal) || path.Length > 190 ||
            (method != HttpMethod.Get && method != HttpMethod.Post) ||
            (enrollment ? bearer.Length != 0 :
                bearer.Length != 64 || !bearer.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F'))))
            throw new FormatException();

        var isBlock = method == HttpMethod.Get && path.StartsWith(ApiPrefix + "video/", StringComparison.Ordinal) &&
            path.Contains("/block?offset=", StringComparison.Ordinal);
        var limit = isBlock ? FuzeMobileApi.MobileVideoBlockSize : enrollment ? 8192 : 262_144;
        var key = RandomNumberGenerator.GetBytes(32);
        byte[]? clear = null, opened = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(14));
        try
        {
            clear = JsonSerializer.SerializeToUtf8Bytes(new
            {
                t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), method = method.Method, path, bearer, body
            });
            if (clear.Length > 8192 - 284) throw new InvalidDataException();
            var envelope = new byte[284 + clear.Length];
            using (var rsa = RSA.Create())
            {
                rsa.ImportParameters(_publicKey);
                rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA256).CopyTo(envelope, 0);
            }
            RandomNumberGenerator.Fill(envelope.AsSpan(256, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(256, 12), clear, envelope.AsSpan(268, clear.Length),
                envelope.AsSpan(268 + clear.Length, 16), [0]);
            using var request = new HttpRequestMessage(HttpMethod.Post, _route) { Content = new ByteArrayContent(envelope) };
            request.Headers.Add("X-Fuze-Host", _host);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var response = await Gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (isBlock && response.StatusCode is
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                return new HttpResponseMessage(response.StatusCode);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentType?.MediaType != "application/octet-stream")
                throw new Unavailable();
            var answer = await ReadBoundedAsync(response.Content, limit + 30, deadline.Token).ConfigureAwait(false);
            if (answer.Length < 30) throw new Unavailable();
            opened = new byte[answer.Length - 28];
            aes.Decrypt(answer.AsSpan(0, 12), answer.AsSpan(12, opened.Length), answer.AsSpan(12 + opened.Length, 16),
                opened, [1]);
            var status = BinaryPrimitives.ReadUInt16BigEndian(opened);
            if (status is < 200 or > 599) throw new Unavailable();
            var result = new HttpResponseMessage((HttpStatusCode)status);
            if (status == 200)
            {
                result.Content = new ByteArrayContent(opened[2..]);
                result.Content.Headers.ContentType = new MediaTypeHeaderValue(isBlock ? "application/octet-stream" : "application/json");
            }
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new Unavailable(); }
        catch (Exception error) when (error is HttpRequestException or CryptographicException or InvalidDataException)
        { throw new Unavailable(); }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (clear is not null) CryptographicOperations.ZeroMemory(clear);
            if (opened is not null) CryptographicOperations.ZeroMemory(opened);
        }
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellation)
    {
        if (content.Headers.ContentLength is long length)
        {
            if (length < 0 || length > limit) throw new InvalidDataException();
            await using var input = await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var bytes = new byte[(int)length];
            await input.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
            return bytes;
        }
        await using var stream = await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellation).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException();
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private sealed class ClientHandler(FuzeGuestRelayTransport transport, string token) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            JsonElement? body = request.Content is { } content
                ? await content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false)
                : null;
            var result = await transport.SendAsync(request.Method, request.RequestUri!.PathAndQuery, token, body,
                cancellationToken).ConfigureAwait(false);
            result.RequestMessage = request;
            return result;
        }
    }
}
