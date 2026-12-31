using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FusePlayer.Services;

// This derived cache never changes a media association or user metadata. It is
// shared across the UI and synchronization worker, keyed by the remote movie ID.
internal sealed record MovieSagaFacts(int MovieId, int? CollectionId, string CollectionName,
    string ReleaseDate, string OriginalTitle, string DateSource, DateTime ObservedUtc)
{
    internal bool IsFresh(DateTime utcNow) => ObservedUtc > utcNow.AddDays(-14);
}

internal static class MovieSagaFactsStore
{
    private static string DirectoryPath => Path.Combine(StorageRootService.MetadataRoot, "movie-saga");
    private static string FilePath(int id) => Path.Combine(DirectoryPath, $"{id}.json");

    internal static MovieSagaFacts? Read(int id)
    {
        try
        {
            var facts = JsonSerializer.Deserialize<MovieSagaFacts>(File.ReadAllText(FilePath(id)));
            return facts is { MovieId: > 0, ObservedUtc.Ticks: > 0 } && facts.MovieId == id ? facts : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            BackgroundSchedulerTrace.Event("MOVIE_SAGA_CACHE_READ_FAILED", $"movie={id} error={error.GetType().Name}");
            return null;
        }
    }

    internal static void Save(MovieSagaFacts facts)
    {
        var temporary = FilePath(facts.MovieId) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(temporary, JsonSerializer.Serialize(facts));
            File.Move(temporary, FilePath(facts.MovieId), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            BackgroundSchedulerTrace.Event("MOVIE_SAGA_CACHE_WRITE_FAILED", $"movie={facts.MovieId} error={error.GetType().Name}");
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}

public sealed partial class TmdbMetadataService
{
    private readonly ConcurrentDictionary<(int Id, string Language),
        (DateTime Expires, TmdbCollectionDetail Detail)> _movieSagaCollectionCache = new();
    private readonly ConcurrentDictionary<(int Id, string Language), DateTime> _movieSagaCollectionRetryAfter = new();
    private readonly ConcurrentDictionary<int, DateTime> _movieSagaRetryAfter = new();
    private long _movieSagaRetryAllUntilTicks;

    internal async Task<MovieSagaFacts?> RecoverMovieSagaFactsAsync(int id, string? language,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (id <= 0 || Volatile.Read(ref _movieSagaRetryAllUntilTicks) > now.Ticks ||
            _movieSagaRetryAfter.TryGetValue(id, out var retry) && retry > now) return null;
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token)) return null;
        var resolved = ResolveLanguage(language);
        try
        {
            const BackgroundWorkPriority priority = BackgroundWorkPriority.Offscreen;
            var detail = await GetAsync<TmdbMovieDetail>($"movie/{id}?language={Uri.EscapeDataString(resolved)}",
                token, cancellationToken, workPriority: priority).ConfigureAwait(false);
            var facts = await ResolveMovieSagaFactsAsync(id, detail, resolved, token, cancellationToken, priority).ConfigureAwait(false);
            if (facts is null) throw new JsonException("Incomplete movie facts; prior cache retained.");
            _movieSagaRetryAfter.TryRemove(id, out _);
            return facts;
        }
        catch (Exception error) when (IsMovieSagaSourceError(error, cancellationToken))
        {
            _movieSagaRetryAfter[id] = DateTime.UtcNow.AddMinutes(15);
            if (error is HttpRequestException { StatusCode: null or HttpStatusCode.Unauthorized or
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests })
                Volatile.Write(ref _movieSagaRetryAllUntilTicks, DateTime.UtcNow.AddMinutes(5).Ticks);
            BackgroundSchedulerTrace.Event("MOVIE_SAGA_REFRESH_FAILED", $"movie={id} error={error.GetType().Name} status={(error as HttpRequestException)?.StatusCode}");
            return null;
        }
    }

    private async Task<MovieSagaFacts?> ResolveMovieSagaFactsAsync(int id, TmdbMovieDetail detail,
        string language, string token, CancellationToken cancellationToken, BackgroundWorkPriority? priority = null)
    {
        // Omission is not the same as an explicit null. A partial response
        // cannot clear a last known collection or date.
        if (detail.Id != id || !detail.CollectionProvided || !detail.ReleaseDateProvided ||
            detail.BelongsToCollection is { Id: <= 0 }) return null;
        var collectionId = detail.BelongsToCollection?.Id;
        var name = detail.BelongsToCollection?.Name ?? "";
        var date = NormalizeMovieSagaDate(detail.ReleaseDate);
        var dateSource = date.Length > 0 ? "TMDBMovieReleaseDate" : "DateUnavailable";
        if (collectionId is > 0)
        {
            try
            {
                using var optional = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                optional.CancelAfter(TimeSpan.FromSeconds(10));
                var collection = await GetCachedMovieCollectionAsync(collectionId.Value, language, token,
                    optional.Token, priority).ConfigureAwait(false);
                if (name.Length == 0) name = collection.Name ?? "";
                var matchingParts = (collection.Parts ?? []).Where(part => part.Id == id).ToArray();
                if (matchingParts.Length == 0)
                    BackgroundSchedulerTrace.Event("MOVIE_SAGA_MEMBERSHIP_MISMATCH",
                        $"movie={id} collection={collectionId} source=TMDBMovieDetail missing_in_parts=true");
                var dates = matchingParts
                    .Select(part => NormalizeMovieSagaDate(part.ReleaseDate)).Where(value => value.Length > 0)
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (date.Length == 0 && dates.Length == 1)
                {
                    date = dates[0];
                    dateSource = "TMDBCollectionPartReleaseDate";
                }
                else if (dates.Length > 0 && !dates.Contains(date))
                    BackgroundSchedulerTrace.Event("MOVIE_SAGA_DATE_MISMATCH",
                        $"movie={id} collection={collectionId} movie_date={date} part_dates={string.Join(",", dates)}");
            }
            catch (Exception error) when (IsMovieSagaSourceError(error, cancellationToken))
            {
                // The movie response is still authoritative for membership
                // and its own date; a failed optional request cannot erase it.
                if (error is OperationCanceledException)
                    _movieSagaCollectionRetryAfter[(collectionId.Value, language)] = DateTime.UtcNow.AddMinutes(5);
                BackgroundSchedulerTrace.Event("MOVIE_SAGA_COLLECTION_READ_FAILED",
                    $"movie={id} collection={collectionId} error={error.GetType().Name}");
                if (date.Length == 0)
                {
                    var previous = await BackgroundTaskScheduler.Shared.Schedule("tmdb.movie-saga-last-known",
                        priority ?? BackgroundTaskScheduler.CurrentPriority, BackgroundResource.Disk,
                        _ => MovieSagaFactsStore.Read(id), cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (previous?.CollectionId == collectionId && previous is { ReleaseDate.Length: > 0 })
                    {
                        date = previous.ReleaseDate;
                        dateSource = previous.DateSource;
                    }
                }
            }
        }
        var facts = new MovieSagaFacts(id, collectionId, name, date, FirstNonEmpty(detail.OriginalTitle, detail.Title),
            dateSource, DateTime.UtcNow);
        await BackgroundTaskScheduler.Shared.Schedule("tmdb.movie-saga-cache",
            priority ?? BackgroundTaskScheduler.CurrentPriority, BackgroundResource.Disk,
            _ => MovieSagaFactsStore.Save(facts), cancellationToken: cancellationToken).ConfigureAwait(false);
        return facts;
    }

    private async Task<TmdbCollectionDetail> GetCachedMovieCollectionAsync(int id, string language,
        string token, CancellationToken cancellationToken, BackgroundWorkPriority? priority = null)
    {
        var key = (id, language);
        if (_movieSagaCollectionCache.TryGetValue(key, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Detail;
        if (_movieSagaCollectionRetryAfter.TryGetValue(key, out var retry) && retry > DateTime.UtcNow)
            throw new HttpRequestException("TMDB collection refresh deferred.");
        try
        {
            var detail = await GetAsync<TmdbCollectionDetail>($"collection/{id}?language={Uri.EscapeDataString(language)}",
                token, cancellationToken, workPriority: priority).ConfigureAwait(false);
            if (detail.Id != id) throw new JsonException("TMDB movie collection identity mismatch.");
            if (_movieSagaCollectionCache.Count >= 512) _movieSagaCollectionCache.Clear();
            _movieSagaCollectionCache[key] = (DateTime.UtcNow.AddMinutes(30), detail);
            _movieSagaCollectionRetryAfter.TryRemove(key, out _);
            return detail;
        }
        catch (Exception error) when (IsMovieSagaSourceError(error, cancellationToken))
        {
            _movieSagaCollectionRetryAfter[key] = DateTime.UtcNow.AddMinutes(5);
            throw;
        }
    }

    private static bool IsMovieSagaSourceError(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException;

    private static string NormalizeMovieSagaDate(string? date) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
}
