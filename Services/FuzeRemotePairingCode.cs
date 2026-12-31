using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FusePlayer.Services;

// The rendezvous service receives a random-looking lookup and an opaque capsule.
// It receives neither the numeric code, the redemption secret, nor a session.
internal static class FuzeRemotePairingCode
{
    internal sealed record WindowsTarget(string Host, string Pin, FuzeGuestRelayTransport.Descriptor Relay, bool WindowsGuest);
    private const int CapsuleLimit = 4064;
    private static readonly Uri Directory = new("https://imwellan.com/fuze/remote-pairing");
    private static readonly HttpClient DirectoryClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(3)
    }) { Timeout = TimeSpan.FromSeconds(5) };

    internal static string NewDigits() => string.Create(30, 0, static (chars, _) =>
    {
        for (var i = 0; i < chars.Length; i++) chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
    });

    internal static byte[] Derive(string digits, string purpose)
    {
        var secret = Encoding.ASCII.GetBytes(digits);
        try { return HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes("Fuze remote invite v1:" + purpose)); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal static byte[] Seal(string digits, byte[] lookup, string host, string pin, object relay, bool windowsGuest = false)
    {
        var key = Derive(digits, "capsule");
        var clear = windowsGuest
            ? JsonSerializer.SerializeToUtf8Bytes(new { host, pin, relay, windowsGuest })
            : JsonSerializer.SerializeToUtf8Bytes(new { host, pin, relay });
        try
        {
            var blob = new byte[28 + clear.Length];
            RandomNumberGenerator.Fill(blob.AsSpan(0, 12));
            using var gcm = new AesGcm(key, 16);
            gcm.Encrypt(blob.AsSpan(0, 12), clear, blob.AsSpan(12, clear.Length), blob.AsSpan(12 + clear.Length), lookup);
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static async Task<bool> DirectoryHasAsync(byte[] lookup, byte[] capsule, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Directory) { Content = new ByteArrayContent(lookup) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await DirectoryClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength != capsule.Length ||
            response.Content.Headers.ContentType?.MediaType != "application/octet-stream") return false;
        var result = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(capsule, result);
    }

    internal static string? NormalizeWindowsCode(string text)
    {
        if (text.Length is < 30 or > 120) return null;
        Span<char> digits = stackalloc char[30];
        int count = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            if (!char.IsAsciiDigit(ch) || count == digits.Length) return null;
            digits[count++] = ch;
        }
        return count == digits.Length ? new string(digits) : null;
    }

    internal static async Task<WindowsTarget> OpenWindowsInvitationAsync(string digits, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var lookup = Derive(digits, "lookup");
        var key = Derive(digits, "capsule");
        byte[]? clear = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Directory) { Content = new ByteArrayContent(lookup) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var response = await DirectoryClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentType?.MediaType != "application/octet-stream")
                throw new FuzeGuestRelayTransport.Unavailable();
            var capsule = await FuzeGuestRelayTransport.ReadBoundedAsync(response.Content, CapsuleLimit, deadline.Token)
                .ConfigureAwait(false);
            if (capsule.Length <= 28) throw new InvalidDataException();
            clear = new byte[capsule.Length - 28];
            using (var gcm = new AesGcm(key, 16))
                gcm.Decrypt(capsule.AsSpan(0, 12), capsule.AsSpan(12, clear.Length), capsule.AsSpan(12 + clear.Length, 16),
                    clear, lookup);
            var target = JsonSerializer.Deserialize<WindowsTarget>(clear, JsonSerializerOptions.Web);
            if (target is not { WindowsGuest: true, Relay: not null }) throw new FormatException();
            return target;
        }
        catch (CryptographicException)
        {
            throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new FuzeGuestRelayTransport.Unavailable();
        }
        catch (HttpRequestException error) when (error.StatusCode is null)
        {
            throw new FuzeGuestRelayTransport.Unavailable();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(lookup);
            CryptographicOperations.ZeroMemory(key);
            if (clear is not null) CryptographicOperations.ZeroMemory(clear);
        }
    }
}
