using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace FusePlayer.Services;

internal sealed record WindowsUpdateRelease(Version Version, string VersionLabel,
    Uri DownloadUri, string FileName, long Size, string Sha256, DateTimeOffset ExpiresUtc)
{
    internal string DisplayVersion => $"V{VersionLabel}";
    internal bool IsExpired => ExpiresUtc <= DateTimeOffset.UtcNow;
    internal bool IsNewerThan(Version installed) =>
        Version > new Version(installed.Major, installed.Minor,
            Math.Max(0, installed.Build), Math.Max(0, installed.Revision));
}

internal static class WindowsUpdateService
{
    internal const string Website = "https://imwellan.com/projets/fuze-windows/";
    internal const string FeedBase = "https://imwellan.com/downloads/fuze-windows/";
    private const string LatestEndpoint = FeedBase + "latest.json";
    private const int MaxMetadataBytes = 8192;
    internal const long MaxArchiveBytes = 768L * 1024 * 1024;
    private static readonly HttpClient Client = CreateClient();
    internal static string? DistributionMetadata(string key) => typeof(WindowsUpdateService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == key)?.Value;
    internal static bool IsInstalledStable =>
        DistributionMetadata("FuzeDistributionChannel") == "site-stable" &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "fuze-stable.install"));

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Fuze-Windows-Update/1.0");
        return client;
    }

    internal static async Task<WindowsUpdateRelease?> CheckAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestEndpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxMetadataBytes, deadline.Token).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(body, new JsonDocumentOptions { MaxDepth = 4 },
            deadline.Token).ConfigureAwait(false);
        return WindowsSetupTrust.ReadRelease(document.RootElement);
    }

    internal static async Task DownloadAsync(WindowsUpdateRelease release, string destination,
        IProgress<int> progress, CancellationToken token)
    {
        if (release.IsExpired || File.Exists(destination))
            throw new IOException("Release expired or destination already exists.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var transfer = deadline.Token;
        string partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool ownsPartial = false;
        try
        {
            using var response = await Client.GetAsync(release.DownloadUri, HttpCompletionOption.ResponseHeadersRead,
                transfer).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Fuze installer unavailable.");
            if (response.Content.Headers.ContentLength is long size && size != release.Size)
                throw new InvalidDataException("Unexpected archive size.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsPartial = true;
                await using var input = await response.Content.ReadAsStreamAsync(transfer).ConfigureAwait(false);
                byte[] buffer = new byte[81920];
                long count = 0;
                int lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(), transfer).ConfigureAwait(false)) != 0)
                {
                    count += read;
                    if (count > release.Size) throw new InvalidDataException("Archive exceeds advertised size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), transfer).ConfigureAwait(false);
                    int percent = (int)(count * 99 / release.Size);
                    if (percent != lastPercent) { progress.Report(percent); lastPercent = percent; }
                }
                if (count != release.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                        Convert.FromHexString(release.Sha256)))
                    throw new InvalidDataException("Archive failed integrity checks.");
            }

            // Keep Windows' internet-file protections. If the destination
            // does not support this stream, the browser download is available.
            await File.WriteAllTextAsync(partial + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", transfer)
                .ConfigureAwait(false);
            transfer.ThrowIfCancellationRequested();
            if (release.IsExpired) throw new InvalidDataException("Fuze release expired during transfer.");
            File.Move(partial, destination);
            ownsPartial = false;
        }
        finally
        {
            if (ownsPartial)
            {
                try { File.Delete(partial); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

}
