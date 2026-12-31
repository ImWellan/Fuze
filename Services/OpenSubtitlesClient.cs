using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

internal sealed record SubtitleLookup(string Title, int? Year = null, int? Season = null, int? Episode = null, int? TmdbId = null)
{
    internal static SubtitleLookup FromFile(string path)
    {
        var title = Regex.Replace(Path.GetFileNameWithoutExtension(path), @"[._]+", " ").Trim();
        var episode = Regex.Match(title, @"\bS(?<s>\d{1,3})[\s-]*E(?<e>\d{1,4})\b|\b(?<s>\d{1,3})x(?<e>\d{1,4})\b", RegexOptions.IgnoreCase);
        if (episode.Success)
        {
            var series = title[..episode.Index].Trim(' ', '-');
            if (series.Length == 0 && Path.GetDirectoryName(path) is { } parent)
            {
                series = Path.GetFileName(parent);
                if (Regex.IsMatch(series, @"^\s*(?:(?:season|saison|s)\s*[._-]?\s*)?\d+\s*$", RegexOptions.IgnoreCase) &&
                    Path.GetDirectoryName(parent) is { } seriesParent && Path.GetFileName(seriesParent) is { Length: > 0 } outer)
                    series = outer;
            }
            return new(series.Length > 0 ? series : title, Season: Parse(episode, "s"), Episode: Parse(episode, "e"));
        }
        var year = Regex.Match(title, @"(?<!\d)(?:19|20)\d{2}(?!\d)");
        if (year.Success && year.Index > 0)
            return new(title[..year.Index].Trim(' ', '-', '(', '[', '{'), int.Parse(year.Value, CultureInfo.InvariantCulture));
        var release = Regex.Match(title, @"\b(?:2160p|1080p|720p|480p|bluray|webrip|web-dl|hdtv|x26[45]|hevc)\b", RegexOptions.IgnoreCase);
        return new(release.Success && release.Index > 0 ? title[..release.Index].Trim(' ', '-') : title);
    }

    private static int? Parse(Match match, string group) =>
        int.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}

internal sealed record OnlineSubtitle(int Id, string Language, string Release, bool Exact, int Downloads);
internal sealed record SubtitleProviderSession(string User, string Token, string Host);
internal sealed record SubtitleDownload(byte[] Content, int? Remaining);
internal sealed class SubtitleProviderException(string key) : Exception
{
    internal string Key { get; } = key;
}

internal static class OpenSubtitlesClient
{
    private const string ApiHost = "api.opensubtitles.com";
    private const string VipHost = "vip-api.opensubtitles.com";
    private const int Block = 64 * 1024;
    private const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(18)
    };
    private static readonly string? ApiKey = GetApiKey();
    internal static bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
    private static readonly string Agent =
        $"{typeof(OpenSubtitlesClient).Assembly.GetName().Name} {FuzeApplicationVersion.Label.TrimStart('V')}";

    private static string? GetApiKey()
    {
        var local = Environment.GetEnvironmentVariable("FUZE_OPENSUBTITLES_API_KEY");
        return !string.IsNullOrWhiteSpace(local) ? local.Trim() : typeof(OpenSubtitlesClient).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "FuzeOpenSubtitlesApiKey")?.Value?.Trim();
    }

    internal static async Task<SubtitleProviderSession> LoginAsync(string user, string password, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Post, ApiHost, "login", null,
            new { username = user, password }, ct).ConfigureAwait(false);
        var root = json.RootElement;
        var token = ReadString(root, "token");
        if (string.IsNullOrWhiteSpace(token))
            throw new SubtitleProviderException("LoginRejected");
        var host = ReadString(root, "base_url");
        if (Uri.TryCreate(host, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps)
            host = parsed.Host;
        if (host.Length == 0) host = ApiHost;
        if (!IsApiHost(host)) throw new SubtitleProviderException("Unavailable");
        return new(user, token, host);
    }

    internal static async Task<OnlineSubtitle[]> SearchAsync(SubtitleLookup lookup, string? path, string language,
        SubtitleProviderSession? account, CancellationToken ct)
    {
        var host = account?.Host ?? ApiHost;
        var hash = path is null ? null : await TryHashAsync(path, ct).ConfigureAwait(false);
        var found = new List<OnlineSubtitle>();
        var languages = language.Split(',');
        if (hash is not null)
            found.AddRange((await FindAsync(new() { ["languages"] = language, ["moviehash"] = hash }).ConfigureAwait(false)).Where(x => x.Exact));
        if (languages.Any(lang => !found.Any(item => item.Language == lang)))
        {
            var fallback = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["languages"] = language };
            if (lookup.Season is int season && lookup.Episode is int episode)
            {
                fallback["season_number"] = season.ToString(CultureInfo.InvariantCulture);
                fallback["episode_number"] = episode.ToString(CultureInfo.InvariantCulture);
                fallback["type"] = "episode";
            }
            else if (lookup.Year is int year)
                fallback["year"] = year.ToString(CultureInfo.InvariantCulture);
            if (lookup.TmdbId is > 0)
            {
                var idField = lookup.Episode is not null ? "parent_tmdb_id" : "tmdb_id";
                var byId = new SortedDictionary<string, string>(fallback, StringComparer.Ordinal)
                {
                    [idField] = lookup.TmdbId.Value.ToString(CultureInfo.InvariantCulture),
                    ["type"] = lookup.Episode is not null ? "episode" : "movie"
                };
                byId.Remove("year");
                var idResults = await FindAsync(byId).ConfigureAwait(false);
                found.AddRange(idResults);
            }
            if (lookup.Title.Length != 0 && languages.Any(lang => !found.Any(item => item.Language == lang)))
            {
                fallback["query"] = lookup.Title.ToLowerInvariant();
                found.AddRange(await FindAsync(fallback).ConfigureAwait(false));
            }
        }
        return found.OrderByDescending(x => x.Exact).ThenByDescending(x => x.Downloads)
            .DistinctBy(x => x.Id).Take(80).ToArray();

        async Task<IEnumerable<OnlineSubtitle>> FindAsync(SortedDictionary<string, string> query)
        {
            var arguments = string.Join("&", query.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value).Replace("%20", "+", StringComparison.Ordinal)}"));
            using var json = await RequestAsync(HttpMethod.Get, host, "subtitles?" + arguments, account, null, ct).ConfigureAwait(false);
            var results = new List<OnlineSubtitle>();
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new SubtitleProviderException("Unavailable");
            foreach (var row in data.EnumerateArray())
            {
                if (!row.TryGetProperty("attributes", out var a) || !a.TryGetProperty("files", out var files) ||
                    files.ValueKind != JsonValueKind.Array)
                    continue;
                var lang = ReadString(a, "language");
                if (!languages.Contains(lang, StringComparer.Ordinal)) continue;
                var exact = a.TryGetProperty("moviehash_match", out var match) && match.ValueKind == JsonValueKind.True;
                foreach (var f in files.EnumerateArray())
                {
                    if (ReadInt(f, "file_id") is not > 0) continue;
                    var id = ReadInt(f, "file_id")!.Value;
                    var release = ReadString(a, "release");
                    if (release.Length == 0) release = ReadString(f, "file_name");
                    results.Add(new(id, lang, release.Length > 240 ? release[..240] : release, exact, ReadInt(a, "download_count") ?? 0));
                }
            }
            return results;
        }
    }

    internal static async Task<SubtitleDownload> DownloadAsync(int id, SubtitleProviderSession? account, CancellationToken ct)
    {
        using var grant = await RequestAsync(HttpMethod.Post, account?.Host ?? ApiHost, "download", account,
            new { file_id = id, sub_format = "srt" }, ct).ConfigureAwait(false);
        var root = grant.RootElement;
        var remaining = ReadInt(root, "remaining");
        if (!Uri.TryCreate(ReadString(root, "link"), UriKind.Absolute, out var link) || !IsDownloadUri(link))
            throw new SubtitleProviderException(remaining == 0 ? "Quota" : "InvalidFile");

        for (var redirects = 0; redirects < 4; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            request.Headers.TryAddWithoutValidation("User-Agent", Agent);
            // Never forward the developer key, account token, or password to file hosts.
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(link, location, out var redirected) ||
                    !IsDownloadUri(redirected)) break;
                link = redirected;
                continue;
            }
            if (!response.IsSuccessStatusCode) throw new SubtitleProviderException("Unavailable");
            var bytes = await ReadBoundedAsync(response, ct).ConfigureAwait(false);
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.Any(c => c == '\0') || !Regex.IsMatch(text,
                @"(?m)^\s*\d{1,3}:\d{2}:\d{2}[,.]\d{3}\s*-->\s*\d{1,3}:\d{2}:\d{2}[,.]\d{3}", RegexOptions.CultureInvariant))
                throw new SubtitleProviderException("InvalidFile");
            return new(bytes, remaining);
        }
        throw new SubtitleProviderException("InvalidFile");
    }

    private static async Task<JsonDocument> RequestAsync(HttpMethod method, string host, string path,
        SubtitleProviderSession? account, object? body, CancellationToken ct)
    {
        if (!IsConfigured) throw new SubtitleProviderException("KeyMissing");
        var url = new Uri($"https://{host}/api/v1/{path}");
        for (var redirects = 0; redirects < 3; redirects++)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Add("Api-Key", ApiKey!);
            request.Headers.TryAddWithoutValidation("User-Agent", Agent);
            request.Headers.Accept.Add(new("application/json"));
            if (account is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                if (method != HttpMethod.Get || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(url, location, out var redirected) || !IsHttps(redirected) ||
                    redirected.Host != host || redirected.AbsolutePath != "/api/v1/subtitles") break;
                url = redirected;
                continue;
            }
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
                return JsonDocument.Parse(await ReadBoundedAsync(response, ct).ConfigureAwait(false));

            // OpenSubtitles uses 406 for the download allowance and 429 for request rate limiting.
            throw new SubtitleProviderException(status switch
            {
                406 when path == "download" => "Quota",
                429 => "RateLimited",
                401 when path == "login" => "LoginRejected",
                401 when account is not null => "LoginExpired",
                403 => "AccessDenied",
                _ => "Unavailable"
            });
        }
        throw new SubtitleProviderException("Unavailable");
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaximumBytes) throw new SubtitleProviderException("InvalidFile");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (data.Length + read > MaximumBytes) throw new SubtitleProviderException("InvalidFile");
            data.Write(buffer, 0, read);
        }
        return data.ToArray();
    }

    private static async Task<string?> TryHashAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, Block, true);
            long length = file.Length;
            if (length < 2 * Block) return null;
            ulong sum = (ulong)length;
            var bytes = new byte[Block];
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            sum = SumBlock(sum, bytes);
            file.Seek(length - Block, SeekOrigin.Begin);
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return SumBlock(sum, bytes).ToString("x16", CultureInfo.InvariantCulture);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ulong SumBlock(ulong sum, byte[] bytes)
    {
        for (var offset = 0; offset < bytes.Length; offset += 8)
            sum = unchecked(sum + BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8)));
        return sum;
    }

    private static bool IsApiHost(string host) => host is ApiHost or VipHost;
    private static bool IsHttps(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0;
    private static bool IsDownloadUri(Uri uri) => IsHttps(uri) &&
        (uri.Host == "opensubtitles.com" || uri.Host.EndsWith(".opensubtitles.com", StringComparison.OrdinalIgnoreCase));
    private static bool IsRedirect(HttpStatusCode status) => (int)status is 301 or 302 or 303 or 307 or 308;
    private static string ReadString(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
    private static int? ReadInt(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) ? number : null;
}
