using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FusePlayer.Models;
using Matcher = FusePlayer.Services.MovieAssociationMatchingService;

namespace FusePlayer.Services;

public sealed partial class TmdbMetadataService
{
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, object Value)> _movieAssociationResponses = new();
    private readonly ConcurrentDictionary<int, (DateTimeOffset Expires, TmdbMovieDetail Detail)> _canonicalAssociationMovies = new();
    internal const string AssociationMovieRuntimeLanguage = "en-US";
    private const int InteractiveFinalSQueryLimit = 2;
    private static readonly TimeSpan InteractiveFinalSQueryDeadline = TimeSpan.FromSeconds(4);

    private sealed class MovieCandidate(TmdbSearchResult result)
    {
        internal readonly TmdbSearchResult Result = result;
        internal readonly List<string?> Titles = [result.Title, result.OriginalTitle];
        internal TmdbMovieDetail? Detail;
        internal TmdbMovieRuntime? TmdbRuntime;
        internal string? Collection;
        internal int? ReleasePosition;
        internal bool CollectionFamily;
    }

    private sealed record RankedMovie(MovieCandidate Candidate, Matcher.Evidence Evidence);
    private sealed record MovieMatches(RankedMovie[] Ranked, bool Complete);

    internal async Task<(IReadOnlyList<TmdbMediaSearchResult> Results, bool Complete)> SearchMovieAssociationAsync(
        string path, string query, int? year, int? durationHint, string language,
        Action<IReadOnlyList<TmdbMediaSearchResult>> interimResults, Action<string, string?> progress,
        CancellationToken token)
    {
        var credentials = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(credentials)) throw new TmdbNotConfiguredException();
        var matches = await FindMovieMatchesAsync(path, Matcher.Analyze(query, year), ResolveLanguage(language),
            credentials, true, durationHint, ranked => interimResults(ranked.Select(ToMovieSearchRow).ToArray()),
            progress, token).ConfigureAwait(false);
        return (matches.Ranked.Select(ToMovieSearchRow).ToArray(), matches.Complete);
    }

    private static TmdbMediaSearchResult ToMovieSearchRow(RankedMovie movie)
    {
        var source = movie.Candidate.Result;
        var row = new TmdbMediaSearchResult
        {
            TmdbId = source.Id, MediaType = "movie", Title = FirstNonEmpty(source.Title, source.OriginalTitle),
            OriginalTitle = FirstNonEmpty(source.OriginalTitle, source.Title),
            Year = movie.Evidence.CandidateYear, Overview = source.Overview ?? "",
            PosterPath = source.PosterPath, Popularity = source.Popularity, GenreIds = [.. source.GenreIds],
            MovieMatchEvidence = movie.Evidence
        };
        if (movie.Candidate.TmdbRuntime is { } runtime) row.SetTmdbCandidateRuntime(runtime);
        return row;
    }

    private async Task<(TmdbMovieDetail Detail, TmdbMovieRuntime Runtime)> GetCanonicalAssociationMovieAsync(
        int movieId, string credentials, BackgroundWorkPriority priority, CancellationToken token,
        Action<string, string?>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (_canonicalAssociationMovies.TryGetValue(movieId, out var cached) &&
            cached.Expires > DateTimeOffset.UtcNow && cached.Detail.Id == movieId)
            return (cached.Detail, new(movieId, cached.Detail.RawRuntime, TmdbMovieRuntimeSource.VerifiedCache));

        // TMDB can localize the top-level runtime as well as the title.
        // Use the same explicit reference locale for scoring and display,
        // even when the user browses the translated catalogue.
        var route = $"movie/{movieId}?language={AssociationMovieRuntimeLanguage}&append_to_response=alternative_titles,translations";
        var detail = await GetAsync<TmdbMovieDetail>(route, credentials, token,
            workPriority: priority, requestProgress: progress).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (detail.Id != movieId)
            throw new JsonException($"TMDB movie identity mismatch: expected {movieId}, received {detail.Id}.");
        if (_canonicalAssociationMovies.Count >= 192) _canonicalAssociationMovies.Clear();
        _canonicalAssociationMovies[movieId] = (DateTimeOffset.UtcNow.AddMinutes(10), detail);
        return (detail, new(movieId, detail.RawRuntime, TmdbMovieRuntimeSource.Network));
    }

    internal async Task<TmdbMovieRuntime> GetAssociationMovieRuntimeAsync(int movieId, CancellationToken token)
    {
        var credentials = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(credentials)) throw new TmdbNotConfiguredException();
        var details = await GetCanonicalAssociationMovieAsync(movieId, credentials,
            BackgroundWorkPriority.Visible, token).ConfigureAwait(false);
        return details.Runtime;
    }

    private async Task<MovieMatches> FindMovieMatchesAsync(string path, Matcher.Input input, string language,
        string credentials, bool interactive, int? durationHint, Action<RankedMovie[]>? interimResults,
        Action<string, string?>? progress, CancellationToken token)
    {
        var credentialKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials)));
        var priority = interactive ? BackgroundWorkPriority.Interaction : BackgroundTaskScheduler.CurrentPriority;
        var candidates = new Dictionary<int, MovieCandidate>();
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = true;
        var receivedSearch = false;
        var publishedCount = 0;
        double? actualMinutes = null;
        Task<double?>? durationWork = null;
        if (interactive) durationWork = ReadDurationAsync();
        var variants = input.Variants().Take(3).ToArray();
        var finalSVariants = interactive ? Matcher.FinalSQueryVariants(input).Take(InteractiveFinalSQueryLimit).ToArray() : [];
        BackgroundSchedulerTrace.Event("MOVIE_ASSOCIATION_INPUT",
            $"file={Path.GetFileName(path)} title={input.Title} original={input.OriginalTitle} year={input.Year} " +
            $"sequel_hint={input.Number} explicit_marker={input.ExplicitNumber} variants={string.Join(" | ", variants)}");
        try
        {
            if (variants.Length == 0) return new([], true);
            // Publish the first text-only results; details, alternative titles,
            // collection and file probing must not hold this first paint.
            await SearchAsync(variants[0], language, input.Year).ConfigureAwait(false);
            foreach (var query in variants.Skip(1))
                await SearchAsync(query, language, input.Year).ConfigureAwait(false);

            var preliminary = Rank();
            // Suggestions only, even when there is a strong exact result.
            // The year remains a ranking signal, not a filter for variants.
            foreach (var query in finalSVariants)
                await SearchAsync(query, language, year: null, finalSVariant: true).ConfigureAwait(false);

            bool StrongYearHit(RankedMovie[] ranked) => ranked.Length > 0 && ranked[0].Evidence.Exact &&
                ranked[0].Evidence.YearMatches && (ranked.Length == 1 ||
                ranked[0].Evidence.Score - ranked[1].Evidence.Score >= 18);
            // The second language and unrestricted year are bounded fallbacks.
            // TMDB text search already indexes translated and alternate titles.
            if (!StrongYearHit(preliminary) || input.Number is not null)
            {
                if (input.Year is not null)
                {
                    foreach (var query in variants)
                        await SearchAsync(query, language, null).ConfigureAwait(false);
                }
                if (!language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                {
                    await SearchAsync(variants[0], "en-US", input.Year).ConfigureAwait(false);
                    if (input.BaseTitle is not null && !StrongYearHit(Rank()))
                        await SearchAsync(input.BaseTitle, "en-US", input.Year).ConfigureAwait(false);
                }
            }

            preliminary = Rank();
            if (preliminary.Length == 0) return new([], complete);
            if (preliminary.Length != publishedCount) interimResults?.Invoke(preliminary);
            durationWork ??= ReadDurationAsync();
            // Two at a time, through the shared scheduler/HTTP rate limiter.
            var details = preliminary.Take(!interactive && input.Number is null && StrongYearHit(preliminary) ? 1 : 6)
                .Select(static movie => movie.Candidate).ToArray();
            foreach (var batch in details.Chunk(2))
                await Task.WhenAll(batch.Select(LoadDetailsAsync)).ConfigureAwait(false);

            if (input.Number is not null)
            {
                var collections = details.Where(candidate => candidate.Detail?.BelongsToCollection?.Id is > 0 &&
                        candidate.Titles.Any(title => Matcher.SharesTitlePrefix(Matcher.Key(title), Matcher.Key(input.BaseTitle))))
                    .Select(candidate => candidate.Detail!.BelongsToCollection!.Id).Distinct().Take(2).ToArray();
                foreach (var id in collections)
                    await ApplyCollectionAsync(id, details.First(candidate => candidate.Detail?.BelongsToCollection?.Id == id)
                        .Collection).ConfigureAwait(false);
            }
            actualMinutes = await durationWork.ConfigureAwait(false);
            var ranked = Rank();
            // An uninspected namesake beyond the six initial results isn't a
            // movie with a missing runtime. Check only plausible rivals before
            // letting a measured runtime decide, using the same two-slot limit.
            if (!interactive && complete && actualMinutes is > 0 && ranked[0].Evidence.Exact)
            {
                var remaining = ranked.Where(item => item.Candidate.TmdbRuntime is null &&
                        item.Evidence.PlausibleTitle && (!ranked[0].Evidence.YearMatches || item.Evidence.YearMatches))
                    .Select(item => item.Candidate).ToArray();
                foreach (var batch in remaining.Chunk(2))
                    await Task.WhenAll(batch.Select(LoadDetailsAsync)).ConfigureAwait(false);
                if (remaining.Length > 0) ranked = Rank();
            }
            BackgroundSchedulerTrace.Event("MOVIE_ASSOCIATION_RANK",
                $"file={Path.GetFileName(path)} year={input.Year} actual_minutes={actualMinutes:F2} duration_hint={durationHint} " +
                $"complete={complete} candidates={string.Join(" | ", ranked.Select(item =>
                    $"{item.Candidate.Result.Id}:score={item.Evidence.Score}:{item.Evidence}"))}");
            return new(ranked, complete);
        }
        finally
        {
            // Observe a probe started in parallel even when a request fails.
            // Caller cancellation still releases the editor via its deadline.
            if (durationWork is not null && !durationWork.IsCompletedSuccessfully)
                _ = durationWork.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        async Task<double?> ReadDurationAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                return await BackgroundTaskScheduler.Shared.ScheduleAsync("media.movie-association-duration", priority,
                    BackgroundResource.Disk, ct => Matcher.GetLocalMinutesAsync(path, ct),
                    cancellationToken: deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                BackgroundSchedulerTrace.Event("MOVIE_ASSOCIATION_DURATION_UNAVAILABLE", $"file={Path.GetFileName(path)} error={error.GetType().Name}");
                return null;
            }
        }

        RankedMovie[] Rank() => candidates.Values.Select(candidate => new RankedMovie(candidate,
                Matcher.Rank(input, candidate.Titles, GetYear(FirstNonEmpty(candidate.Detail?.ReleaseDate, candidate.Result.ReleaseDate)),
                    actualMinutes ?? durationHint, actualMinutes is > 0, candidate.TmdbRuntime?.Minutes, candidate.Collection,
                    candidate.ReleasePosition, candidate.CollectionFamily, interactive)))
            .OrderByDescending(static movie => movie.Evidence.Score)
            .ThenByDescending(static movie => movie.Candidate.Result.Popularity)
            .ThenBy(static movie => movie.Candidate.Result.Id).ToArray();

        async Task SearchAsync(string query, string locale, int? year, bool finalSVariant = false)
        {
            var route = $"search/movie?query={Uri.EscapeDataString(query)}&language={Uri.EscapeDataString(locale)}&include_adult=false";
            if (year is not null) route += $"&year={year.Value}";
            if (!routes.Add(route)) return;
            TmdbSearchResponse response;
            try
            {
                if (finalSVariant)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(InteractiveFinalSQueryDeadline);
                    response = await ReadAsync<TmdbSearchResponse>(route, deadline.Token)
                        .WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                else response = await ReadAsync<TmdbSearchResponse>(route).ConfigureAwait(false);
            }
            catch (Exception error) when (receivedSearch && CanKeepPartial(error))
            {
                LogPartial(route, error);
                return;
            }
            receivedSearch = true;
            var variantKey = finalSVariant ? Matcher.Key(query) : null;
            foreach (var hit in response.Results ?? [])
            {
                if (hit.Id <= 0) continue;
                // Do not admit unrelated results from the broadened query.
                if (variantKey is not null && Matcher.Key(hit.Title) != variantKey && Matcher.Key(hit.OriginalTitle) != variantKey)
                    continue;
                if (candidates.TryGetValue(hit.Id, out var existing)) existing.Titles.AddRange([hit.Title, hit.OriginalTitle]);
                else candidates.Add(hit.Id, new(hit));
            }
            if (interimResults is not null && candidates.Count > publishedCount && (publishedCount == 0 || finalSVariant))
            {
                publishedCount = candidates.Count;
                interimResults(Rank());
            }
        }

        async Task LoadDetailsAsync(MovieCandidate candidate)
        {
            var id = candidate.Result.Id;
            var route = $"movie/{id}?language={AssociationMovieRuntimeLanguage}";
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (interactive) deadline.CancelAfter(TimeSpan.FromSeconds(8));
                var (detail, runtime) = await GetCanonicalAssociationMovieAsync(id, credentials, priority,
                    deadline.Token, progress).WaitAsync(deadline.Token).ConfigureAwait(false);
                candidate.Detail = detail;
                candidate.TmdbRuntime = runtime;
                candidate.Titles.AddRange([detail.Title, detail.OriginalTitle]);
                candidate.Titles.AddRange((detail.AlternativeTitles?.Titles ?? []).Select(static entry => entry.Title));
                candidate.Titles.AddRange((detail.Translations?.Translations ?? [])
                    .Where(static entry => entry.Language is "fr" or "en").Select(static entry => entry.Data?.Title));
                candidate.Collection = detail.BelongsToCollection?.Id > 0 ? detail.BelongsToCollection.Name : null;
            }
            catch (Exception error) when (CanKeepPartial(error))
            {
                candidate.TmdbRuntime = new(id, null, TmdbMovieRuntimeSource.Unavailable);
                LogPartial(route, error);
            }
        }

        async Task ApplyCollectionAsync(int id, string? collectionName)
        {
            var route = $"collection/{id}?language={Uri.EscapeDataString(language)}";
            try
            {
                var collection = await ReadEnrichmentAsync<TmdbCollectionDetail>(route).ConfigureAwait(false);
                if (collection.Id != id) throw new JsonException("Collection details do not match the requested ID.");
                var parts = (collection.Parts ?? []).Where(static part => part.Id > 0).ToArray();
                var expectedBase = Matcher.Key(input.BaseTitle);
                // Do not infer saga identity from text alone. Require a
                // verified collection and a member with the actual base title.
                if (!parts.Any(part => Matcher.Key(part.Title ?? part.Name) == expectedBase ||
                                       Matcher.Key(part.OriginalTitle ?? part.OriginalName) == expectedBase)) return;
                var dated = parts.Select(part => (Part: part, Date: DateOnly.TryParseExact(part.ReleaseDate,
                    "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateOnly?)null)).ToArray();
                var reliable = dated.Length > 1 && dated.All(static item => item.Date is not null)
                    && dated.Select(static item => item.Date).Distinct().Count() == dated.Length
                    && dated.Select(static item => item.Part.Id).Distinct().Count() == dated.Length;
                var ordered = dated.OrderBy(static item => item.Date).ToArray();
                for (var index = 0; index < ordered.Length; index++)
                {
                    var part = ordered[index].Part;
                    int? position = reliable ? index + 1 : null;
                    if (!candidates.TryGetValue(part.Id, out var candidate))
                    {
                        if (position is null || position != input.Number) continue;
                        candidate = new(new TmdbSearchResult
                        {
                            Id = part.Id, Title = part.Title ?? part.Name, OriginalTitle = part.OriginalTitle ?? part.OriginalName,
                            ReleaseDate = part.ReleaseDate, PosterPath = part.PosterPath, Popularity = part.Popularity
                        });
                        candidates.Add(part.Id, candidate);
                        await LoadDetailsAsync(candidate).ConfigureAwait(false);
                    }
                    candidate.Collection ??= FirstNonEmpty(collectionName, collection.Name);
                    candidate.CollectionFamily = true;
                    candidate.ReleasePosition = position;
                }
            }
            catch (Exception error) when (CanKeepPartial(error)) { LogPartial(route, error); }
        }

        bool CanKeepPartial(Exception error) => !token.IsCancellationRequested && (error is JsonException or OperationCanceledException ||
            error is HttpRequestException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) });

        void LogPartial(string route, Exception error)
        {
            complete = false;
            BackgroundSchedulerTrace.Event("MOVIE_ASSOCIATION_PARTIAL",
                $"file={Path.GetFileName(path)} route={route} cause={error.GetType().Name} http={(error as HttpRequestException)?.StatusCode}");
        }

        async Task<T> ReadAsync<T>(string route, CancellationToken requestToken = default) where T : class
        {
            if (!requestToken.CanBeCanceled) requestToken = token;
            requestToken.ThrowIfCancellationRequested();
            var key = $"{typeof(T).Name}:{credentialKey}:{route}";
            if (_movieAssociationResponses.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
                return (T)cached.Value;
            var response = await GetAsync<T>(route, credentials, requestToken, workPriority: priority,
                requestProgress: progress).ConfigureAwait(false);
            if (_movieAssociationResponses.Count >= 192) _movieAssociationResponses.Clear();
            _movieAssociationResponses[key] = (DateTimeOffset.UtcNow.AddMinutes(10), response);
            return response;
        }

        async Task<T> ReadEnrichmentAsync<T>(string route) where T : class
        {
            if (!interactive) return await ReadAsync<T>(route).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            return await ReadAsync<T>(route, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
    }

    private async Task<TmdbSearchResult?> FindAutomaticMovieAsync(string path, string language,
        string credentials, CancellationToken token, Action? onConfirmationRequired)
    {
        var input = Matcher.Analyze(Path.GetFileNameWithoutExtension(path));
        var matches = await FindMovieMatchesAsync(path, input, language, credentials, false, null, null, null, token)
            .ConfigureAwait(false);
        var first = matches.Ranked.FirstOrDefault();
        if (first is null) return null;
        var evidence = first.Evidence;
        // Popularity is useful for ordering suggestions, not deciding an
        // association. Chronological collection position is not a sequel ID.
        var lead = matches.Ranked.Length == 1 ? (int?)null : evidence.Score - matches.Ranked[1].Evidence.Score;
        var rivals = matches.Ranked.Skip(1).Select(item => item.Evidence)
            .Where(rival => rival.PlausibleTitle && (!evidence.YearMatches || rival.YearMatches))
            .ToArray();
        var delta = evidence.MeasuredDelta;
        var closeExact = evidence.Exact && delta is <= 3;
        // A missing runtime isn't counterevidence against a close, measured
        // exact match. A failed request still prevents automatic selection.
        var unknownRivalRuntime = delta.HasValue && rivals.Any(rival => rival.CandidateRuntime is not > 0);
        // TMDB durations are in whole minutes. Do not let score cutoffs
        // (e.g. 0.99 vs 1.01 minutes) break a genuine tie.
        var runtimeTie = evidence.Exact && delta is double distance &&
            rivals.Any(rival => rival.MeasuredDelta is double other && other <= distance + 1);
        var clearLead = (lead is null or >= 14) && !runtimeTie && (!unknownRivalRuntime || closeExact);
        // Partial search hits (e.g. a sequel) don't disqualify a unique
        // exact title. Never extend this tolerance to a fuzzy title.
        var uniqueExact = evidence.Exact && delta is <= 7 && !rivals.Any(rival => rival.Exact);
        var supported = evidence.NearTitleWithVerifiedRuntime ||
            evidence.Exact &&
            (evidence.YearMatches || closeExact || uniqueExact ||
                (delta is null && input.Number is null && matches.Ranked.Length == 1)) ||
            evidence.TitleMatch == "WithoutNumber" && evidence.YearMatches &&
                (input.Number == 1 && (evidence.DurationClose || evidence.ReleasePosition == 1) ||
                 evidence.ReleasePosition == input.Number && evidence.DurationClose);
        var safe = matches.Complete && clearLead && supported && !evidence.YearConflict && !evidence.NumberConflict;
        if (!safe)
        {
            onConfirmationRequired?.Invoke();
            BackgroundSchedulerTrace.Event("MOVIE_ASSOCIATION_CONFIRMATION_REQUIRED",
                $"file={Path.GetFileName(path)} first={first.Candidate.Result.Id} complete={matches.Complete} clear_lead={clearLead} supported={supported} " +
                $"lead={lead} unknown_rival_runtime={unknownRivalRuntime} runtime_tie={runtimeTie} " +
                $"unique_exact={uniqueExact} delta_minutes={delta:F2} evidence={evidence}");
        }
        return safe ? first.Candidate.Result : null;
    }

    private static ParsedFileName ParseMovieFileName(string path)
    {
        var input = Matcher.Analyze(Path.GetFileNameWithoutExtension(path));
        return new(input.OriginalTitle.Length > 0 ? input.OriginalTitle : input.Title, input.Year, null, null);
    }

    private sealed class TmdbMovieAlternativeTitles
    {
        public List<TmdbAlternativeTitle> Titles { get; set; } = [];
    }

    private sealed class TmdbAlternativeTitle
    {
        public string? Title { get; set; }
    }

    private sealed class TmdbMovieTranslations
    {
        public List<TmdbMovieTranslation> Translations { get; set; } = [];
    }

    private sealed class TmdbMovieTranslation
    {
        [JsonPropertyName("iso_639_1")]
        public string? Language { get; set; }
        public TmdbAlternativeTitle? Data { get; set; }
    }
}
