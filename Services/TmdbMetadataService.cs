using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Globalization;
using System.IO;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Synchronise les fichiers locaux avec TMDB. La synchronisation reste
/// explicite; les portraits manquants des fiches ouvertes sont résolus à la
/// demande et ne bloquent pas l'interface.
/// </summary>
public sealed partial class TmdbMetadataService
{
    // La version 5 ajoute le statut global des séries aux fiches persistées;
    // la version 6 conserve toutes les certifications TMDB par pays pour que
    // l'affichage global puisse changer de territoire sans deviner les notes.
    // Incrémenter le schéma force les associations existantes à être actualisées.
    private const int CurrentMetadataSchemaVersion = 6;
    // La version 8 remplace les 20 crédits populaires artificiels par la
    // sélection known_for réellement renvoyée par la recherche TMDB.
    private const int CurrentPersonDataVersion = 8;
    private const string ApiBaseUrl = "https://api.themoviedb.org/3/";
    // La vue en grille peut maintenant afficher seulement cinq grandes cartes
    // par rangée. w780 devenait alors une source trop petite et l'agrandissement
    // WPF rendait les affiches floues. w1280 garde une réserve de pixels pour
    // les cartes agrandies sans télécharger systématiquement l'original.
    private const string ImageBaseUrl = "https://image.tmdb.org/t/p/";
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly TmdbCredentialStore _credentials;
    private readonly MediaRepository _repository;
    // Le chemin préféré est stable pour une fiche et évite de redemander la
    // galerie TMDB pour chaque épisode ou chaque lecture d'une même fiche.
    private readonly ConcurrentDictionary<string, string> _preferredPosterPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, Lazy<Task<string?>>>
        _personProfileImageLoads = new();
    private readonly SemaphoreSlim _personProfileImageLoadGate = new(4, 4);
    private readonly SemaphoreSlim _episodeStillImageLoadGate = new(4, 4);
    private readonly AsyncLocal<ConcurrentDictionary<string, object>?> _targetedResponses = new();
    private readonly AsyncLocal<bool> _deferCastPortraitDownloads = new();
    private sealed class TargetedResponseScope(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
    internal IDisposable BeginTargetedSynchronizationScope()
    {
        var previous = _targetedResponses.Value;
        _targetedResponses.Value = new(StringComparer.Ordinal);
        return new TargetedResponseScope(() => _targetedResponses.Value = previous);
    }

    public TmdbMetadataService(TmdbCredentialStore? credentials = null,
        TmdbMetadataStore? store = null, MediaRepository? repository = null)
    {
        _credentials = credentials ?? new TmdbCredentialStore();
        _repository = repository ?? (store is null
            ? MediaRepository.Shared : new MediaRepository(store));
    }

    public bool IsConfigured => _credentials.HasToken;

    /// <summary>
    /// Répertoire local partagé des affiches et images TMDB. L'interface peut
    /// ainsi réutiliser immédiatement une affiche de série déjà téléchargée
    /// même si l'entrée d'association d'un épisode est incomplète.
    /// </summary>
    public string ImagesDirectory => _repository.ImagesDirectory;

    public bool IsCatalogReady => _repository.IsCatalogReady();

    /// <summary>
    /// Révision locale utilisée pour savoir si un instantané d'Accueil
    /// contient encore les mêmes associations et métadonnées que le catalogue.
    /// </summary>
    public (DateTime LastWriteUtc, long Length) GetMetadataFileStamp()
    {
        try
        {
            return _repository.GetMetadataFileStamp();
        }
        catch (Exception)
        {
            // La validation de l'instantané est opportuniste. Une base
            // momentanément occupée doit simplement empêcher son réemploi.
            return (DateTime.MinValue, 0);
        }
    }

    public bool AreCatalogThumbnailsReady => _repository.AreCatalogThumbnailsReady();

    public bool IsCatalogCastIndexReady => _repository.IsCatalogCastIndexReady();

    public bool PrepareCatalogFromLegacy(IProgress<string>? progress = null) =>
        _repository.PrepareCatalogFromLegacy(progress);

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadCachedMetadata() =>
        _repository.Load();

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadCachedMetadataForFiles(
        IEnumerable<string> files) => _repository.LoadForFiles(files);

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadCachedMetadataSummariesForFiles(
        IEnumerable<string> files) => _repository.LoadSummariesForFiles(files);

    public IReadOnlyDictionary<string, TmdbMediaMetadata> LoadCachedMetadataSummariesForTmdbIds(
        IEnumerable<int> movieIds, IEnumerable<int> seriesIds) =>
        _repository.LoadSummariesForTmdbIds(movieIds, seriesIds);

    public IReadOnlyDictionary<string, TmdbMediaMetadata>
        LoadCachedMetadataSummariesForFiles(IEnumerable<string> files, bool includeCast) =>
        _repository.LoadSummariesForFiles(files, includeCast);

    public IReadOnlyDictionary<int, IReadOnlyList<TmdbMediaMetadata>>
        LoadCachedMetadataSummariesForCastMembers(IEnumerable<int> personIds) =>
        _repository.LoadSummariesForCastMembers(personIds);

    public int PrepareCatalogCastIndex() => _repository.PrepareCatalogCastIndex();

    public int PrepareCatalogThumbnails(IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var paths = _repository.LoadCatalogPaths();
        var prepared = 0;
        foreach (var batch in paths.Chunk(64))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BackgroundTaskScheduler.Shared.YieldToPlayback(cancellationToken);
            var metadata = _repository.LoadForFiles(batch);
            LibraryThumbnailStore.PrepareMetadata(metadata.Values, progress,
                cancellationToken);
            prepared += metadata.Count;
        }
        return prepared;
    }

    public void MarkCatalogThumbnailsReady() =>
        _repository.MarkCatalogThumbnailsReady();

    private void InvalidateMetadataCache() =>
        _repository.InvalidateReadCache();

    public IReadOnlyList<TmdbSeriesSeasonMetadata> LoadCachedSeriesSeasons(
        int seriesId, string? language) => _repository.LoadSeriesSeasons(seriesId, language);

    public void SaveSeriesSeasons(int seriesId, string? language,
        IEnumerable<TmdbSeriesSeasonMetadata> seasons) =>
        _repository.SaveSeriesSeasons(seriesId, language, seasons);

    /// <summary>
    /// Returns the ordered gallery descriptors, never a barrier on image downloads.
    /// </summary>
    public Task<IReadOnlyList<TmdbArtworkOption>> LoadArtworkOptionsAsync(
        int tmdbId, string mediaType, string? language = null,
        CancellationToken cancellationToken = default)
    {
        var type = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase)
            ? "tv" : "movie";
        // Ne pas envoyer `language` ici. Sur les routes /images, TMDB
        // l'interprète comme un filtre et retire toutes les affiches des
        // autres langues. L'éditeur doit refléter la galerie complète de la
        // fiche TMDB, pas seulement les images françaises et sans langue.
        return LoadArtworkDescriptorListAsync($"{type}/{tmdbId}/images", tmdbId, cancellationToken);
    }

    /// <summary>
    /// Charge uniquement les affiches appartenant à une saison précise. Une
    /// saison ne possède pas de fond d’écran indépendant dans l’éditeur Fuze;
    /// utiliser la route de saison évite de lui proposer les affiches de la
    /// série complète.
    /// </summary>
    public Task<IReadOnlyList<TmdbArtworkOption>> LoadSeasonArtworkOptionsAsync(
        int seriesId, int seasonNumber,
        CancellationToken cancellationToken = default)
    {
        return seasonNumber < 0 ? Task.FromResult<IReadOnlyList<TmdbArtworkOption>>([]) :
            LoadArtworkDescriptorListAsync($"tv/{seriesId}/season/{seasonNumber}/images", seriesId, cancellationToken);
    }

    private static int GetPosterLanguagePriority(string? language,
        string? preferredLanguage = null)
    {
        // TMDB utilise ici des codes ISO 639-1. Les langues préférées sont
        // regroupées au début sans modifier l'ordre TMDB à l'intérieur de
        // chaque groupe.
        var code = language?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(preferredLanguage) &&
            string.Equals(code, preferredLanguage, StringComparison.OrdinalIgnoreCase))
            return 0;

        return code switch
        {
            "fr" => string.Equals(preferredLanguage, "fr", StringComparison.OrdinalIgnoreCase) ? 0 : 1,
            "en" => string.Equals(preferredLanguage, "en", StringComparison.OrdinalIgnoreCase) ? 0 : 2,
            "ja" => string.Equals(preferredLanguage, "ja", StringComparison.OrdinalIgnoreCase) ? 0 : 3,
            _ => 4
        };
    }

    private static string? ResolveArtworkLanguagePreference(string? preference,
        string? libraryLanguage)
    {
        var value = preference?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(value) || value == "library")
            value = ResolveLanguage(libraryLanguage).Split('-', 2)[0];

        return value switch
        {
            "fr" or "en" or "ja" or "es" or "de" or "it" or "pt" or "ko" or "zh" => value,
            _ => null
        };
    }

    private async Task<string?> ResolvePreferredPosterPathAsync(string mediaType,
        int tmdbId, string? fallbackPath, string token,
        CancellationToken cancellationToken, string? preferredLanguage = null)
    {
        if (tmdbId <= 0)
            return fallbackPath;

        var type = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase)
            ? "tv" : "movie";
        var cacheKey = $"{type}:{tmdbId}:{preferredLanguage ?? "default"}";
        if (_preferredPosterPaths.TryGetValue(cacheKey, out var cachedPath))
            return cachedPath;

        try
        {
            // Ne pas transmettre la langue de la médiathèque ici : TMDB
            // filtrerait la galerie et empêcherait la priorité fr/en/ja.
            var response = await GetAsync<TmdbImagesResponse>(
                $"{type}/{tmdbId}/images", token, cancellationToken);
            var preferredPath = (response.Posters ?? [])
                .Where(image => !string.IsNullOrWhiteSpace(image.FilePath))
                .Select((image, originalIndex) =>
                    new { Image = image, OriginalIndex = originalIndex })
                .OrderBy(entry => GetPosterLanguagePriority(entry.Image.Iso6391,
                    preferredLanguage))
                .ThenBy(entry => entry.OriginalIndex)
                .Select(entry => entry.Image.FilePath)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));

            if (!string.IsNullOrWhiteSpace(preferredPath))
            {
                _preferredPosterPaths[cacheKey] = preferredPath;
                return preferredPath;
            }
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException &&
            !cancellationToken.IsCancellationRequested)
        {
            // La fiche principale et son affiche de secours restent valides
            // si la galerie d'images n'est pas accessible.
        }

        return fallbackPath;
    }

    private async Task<string?> CachePreferredPosterAsync(string? preferredPath,
        string? fallbackPath, string kind, int identifier, string token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(preferredPath) || identifier <= 0)
            return null;

        if (string.Equals(preferredPath, fallbackPath,
                StringComparison.OrdinalIgnoreCase))
            return await CacheImageAsync(preferredPath, kind, identifier, token,
                cancellationToken);

        // Le même identifiant peut déjà avoir une ancienne affiche japonaise
        // dans le cache. Inclure le file_path dans la clé garantit qu'une
        // affiche française ou anglaise remplace réellement cette image au
        // lieu de réutiliser l'ancien fichier local.
        var identity = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(preferredPath)))[..12];
        return await CacheImageAsync(preferredPath,
            $"{kind}-preferred-{identity}", identifier, token, cancellationToken);
    }

    public void SaveMetadata(TmdbMediaMetadata metadata)
    {
        if (metadata is null || string.IsNullOrWhiteSpace(metadata.FilePath))
            return;

        if (_repository.Merge([metadata]))
            InvalidateMetadataCache();
    }

    /// <summary>
    /// Enregistre plusieurs associations en une seule écriture. Une
    /// association manuelle de série doit pouvoir être propagée aux épisodes
    /// locaux sans relire/réécrire le fichier JSON pour chaque épisode.
    /// </summary>
    public void SaveMetadataRange(IEnumerable<TmdbMediaMetadata> metadataEntries)
    {
        TrySaveMetadataRange(metadataEntries);
    }

    public bool TrySaveMetadataRange(IEnumerable<TmdbMediaMetadata> metadataEntries,
        bool replaceLegacyAutoTitles = false, bool explicitMatch = false)
    {
        var entries = metadataEntries
            .Where(metadata => metadata is not null &&
                               !string.IsNullOrWhiteSpace(metadata.FilePath))
            .ToArray();
        if (entries.Length == 0)
            return false;

        if (!_repository.Merge(entries, replaceLegacyAutoTitles, explicitMatch: explicitMatch))
            return false;

        InvalidateMetadataCache();
        return true;
    }

    /// <summary>
    /// Recherche des films et séries sans modifier le cache. La langue
    /// demandée est prioritaire; lorsque ce n'est pas l'anglais, une recherche
    /// anglaise complète les résultats sans remplacer les résultats localisés.
    /// </summary>
    public async Task<IReadOnlyList<TmdbMediaSearchResult>> SearchMediaAsync(
        string query, int? year = null, string? mediaType = null,
        string? language = null, int? durationMinutes = null,
        CancellationToken cancellationToken = default, Action<string, string?>? searchProgress = null,
        bool seriesOnly = false)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token))
            throw new TmdbNotConfiguredException();

        query = query.Trim();
        if (query.Length == 0)
            return [];

        var resolvedLanguage = ResolveLanguage(language);
        var normalizedType = mediaType?.Trim().ToLowerInvariant() ?? string.Empty;
        var endpoints = normalizedType switch
        {
            "movie" or "film" or "films" or "animated-movie" or "documentary" =>
                new[] { "movie" },
            "tv" or "series" or "television" => new[] { "tv" },
            "anime" or "animé" => new[] { "multi" },
            _ => new[] { "multi" }
        };
        var primaryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<string, TmdbMediaSearchResult>(
            StringComparer.OrdinalIgnoreCase);

        await SearchMediaLanguageAsync(query, year, normalizedType, endpoints,
            resolvedLanguage, token, primaryKeys, results, cancellationToken, searchProgress);

        if (!resolvedLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            await SearchMediaLanguageAsync(query, year, normalizedType, endpoints,
                "en-US", token, null, results, cancellationToken, searchProgress);
        }

        var ordered = results.Values
            .Where(result => result.TmdbId > 0 && (!seriesOnly || result.MediaType == "tv") &&
                (year is null || result.Year == year))
            .Where(result => !string.Equals(normalizedType, "anime",
                StringComparison.OrdinalIgnoreCase) || IsAnimeSearchResult(result))
            .OrderByDescending(result => primaryKeys.Contains(GetSearchKey(result)))
            .ThenByDescending(result => ScoreSearchResult(result, query, year))
            .ThenByDescending(result => result.Popularity)
            .ThenBy(result => result.TmdbId)
            .Take(40)
            .ToArray();

        if (durationMinutes is > 0 && ordered.Length > 0)
        {
            var durationMatches = new List<TmdbMediaSearchResult>();
            foreach (var result in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var runtime = await GetSearchResultRuntimeAsync(result, resolvedLanguage,
                    token, cancellationToken, searchProgress);
                if (result.MediaType != "movie") result.RuntimeMinutes = runtime;
                if (runtime is not null && Math.Abs(runtime.Value - durationMinutes.Value) <= 3)
                    durationMatches.Add(result);
            }
            ordered = durationMatches.ToArray();
        }

        return ordered;
    }

    // The picker only needs the list, not a synchronization of every poster,
    // episode still or local association in the selected series.
    internal sealed record AssociationRow(int Id, int Number, string Name, OtherSeasonMatch? Match = null);

    internal async Task<AssociationRow[]> AssociationSeasonsAsync(
        int seriesId, string language, CancellationToken cancellation)
    {
        var token = _credentials.LoadToken();
        if (seriesId <= 0 || string.IsNullOrWhiteSpace(token)) return [];
        var detail = await GetAsync<TmdbTvDetail>(
            $"tv/{seriesId}?language={Uri.EscapeDataString(ResolveLanguage(language))}", token, cancellation,
            captureCollection: false);
        if (detail.Id != seriesId) return [];
        return detail.Seasons.Where(s => s.Id > 0 && s.SeasonNumber >= 0)
            .OrderBy(s => s.SeasonNumber).Select(s => new AssociationRow(s.Id, s.SeasonNumber, s.Name ?? "")).ToArray();
    }

    internal async Task<AssociationRow[]> AssociationEpisodesAsync(
        int seriesId, string seriesTitle, int seasonId, int seasonNumber, string language, CancellationToken cancellation)
    {
        var token = _credentials.LoadToken();
        if (seriesId <= 0 || seasonId <= 0 || seasonNumber < 0 || string.IsNullOrWhiteSpace(token)) return [];
        var detail = await GetAsync<TmdbTvSeasonDetail>(
            $"tv/{seriesId}/season/{seasonNumber}?language={Uri.EscapeDataString(ResolveLanguage(language))}", token, cancellation,
            captureCollection: false);
        if (detail.Id != seasonId) return [];
        return detail.Episodes.Where(e => e.Id > 0 && e.EpisodeNumber >= 0)
            .OrderBy(e => e.EpisodeNumber).Select(e => new AssociationRow(e.Id, e.EpisodeNumber, e.Name ?? "",
                new OtherSeasonMatch("episode", e.Id, seriesId, seasonNumber, e.EpisodeNumber,
                    $"{seriesTitle} — S{seasonNumber:00}E{e.EpisodeNumber:00}", e.Name ?? "", e.Overview ?? "",
                    null, e.AirDate ?? "", e.Runtime, e.StillPath))).ToArray();
    }

    internal async Task<string?> CacheOtherArtworkAsync(OtherSeasonMatch match, CancellationToken cancellation)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token)) return null;
        return await CacheImageAsync(match.ImageReference, $"other-{match.Type}", match.Id, token, cancellation);
    }

    /// <summary>
    /// Charge les détails et les images de la fiche choisie. La publication
    /// persistante est laissée à l'appelant afin qu'elle puisse être confiée
    /// au processus Fuze Library et regroupée avec les épisodes de la série.
    /// </summary>
    public async Task<TmdbMediaMetadata?> CreateMetadataForSearchResultAsync(
        string filePath, TmdbMediaSearchResult selected, string? language = null,
        CancellationToken cancellationToken = default,
        MediaLibraryData? sourceLibrary = null)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Media(filePath, selected?.Title, filePath));
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token) || selected is null || selected.TmdbId <= 0)
            return null;

        var resolvedLanguage = ResolveLanguage(language);
        // Réutiliser les dossiers de la médiathèque est essentiel pour une
        // association manuelle de série. Sans eux, un fichier nommé
        // « S6\\E02.mkv » est analysé comme un titre « E02 » et TMDB produit
        // une fiche de série générique sans saison ni épisode.
        var library = sourceLibrary is null
            ? new MediaLibraryData
            {
                Type = string.Equals(selected.MediaType, "tv", StringComparison.OrdinalIgnoreCase)
                    ? "tv" : "movie"
            }
            : new MediaLibraryData
            {
                Type = sourceLibrary.Type,
                Language = sourceLibrary.Language,
                CertificationCountry = sourceLibrary.CertificationCountry,
                ArtworkLanguagePreference = sourceLibrary.ArtworkLanguagePreference,
                UseOriginalTitles = sourceLibrary.UseOriginalTitles,
                HideSingleSeason = sourceLibrary.HideSingleSeason,
                Folders = [.. sourceLibrary.Folders ?? []],
                Files = [.. sourceLibrary.Files ?? []]
            };
        if (string.IsNullOrWhiteSpace(library.Type))
            library.Type = string.Equals(selected.MediaType,
                "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
        var parsed = string.Equals(selected.MediaType, "movie", StringComparison.OrdinalIgnoreCase)
            ? ParseMovieFileName(filePath)
            : ParseFileName(library, filePath);
        var selectedResult = new TmdbSearchResult
        {
            Id = selected.TmdbId,
            MediaType = selected.MediaType,
            Title = selected.MediaType == "tv" ? null : selected.Title,
            Name = selected.MediaType == "tv" ? selected.Title : null,
            OriginalTitle = selected.MediaType == "tv" ? null : selected.OriginalTitle,
            OriginalName = selected.MediaType == "tv" ? selected.OriginalTitle : null,
            Overview = selected.Overview,
            PosterPath = selected.PosterPath,
            GenreIds = [.. selected.GenreIds],
            ReleaseDate = selected.MediaType == "tv" ? null :
                selected.Year?.ToString(CultureInfo.InvariantCulture),
            FirstAirDate = selected.MediaType == "tv" ?
                selected.Year?.ToString(CultureInfo.InvariantCulture) : null
        };

        TmdbMediaMetadata? metadata = string.Equals(selected.MediaType, "tv",
            StringComparison.OrdinalIgnoreCase)
            ? await MatchEpisodeOrSeriesAsync(parsed, resolvedLanguage, token,
                cancellationToken, selectedResult,
                certificationCountry: library.CertificationCountry,
                preferredArtworkLanguage: ResolveArtworkLanguagePreference(
                    library.ArtworkLanguagePreference, library.Language),
                allowSeriesFallback: true)
            : await MatchMovieAsync(parsed, filePath, resolvedLanguage, token,
                cancellationToken, selectedResult,
                certificationCountry: library.CertificationCountry,
                preferredArtworkLanguage: ResolveArtworkLanguagePreference(
                    library.ArtworkLanguagePreference, library.Language));
        if (metadata is null)
            return null;

        // Une réponse de détail doit toujours appartenir au résultat choisi.
        // Cette vérification évite qu'une réponse mise en cache ou une fiche
        // d'épisode d'une autre série soit publiée pour le fichier courant.
        var selectedIsSeries = string.Equals(selected.MediaType, "tv",
            StringComparison.OrdinalIgnoreCase);
        var resolvedSelectedId = selectedIsSeries
            ? metadata.SeriesTmdbId ?? metadata.TmdbId
            : metadata.TmdbId;
        var resolvedSelectedType = selectedIsSeries
            ? string.Equals(metadata.MediaType, "tv",
                  StringComparison.OrdinalIgnoreCase) ||
              string.Equals(metadata.MediaType, "episode",
                  StringComparison.OrdinalIgnoreCase)
            : string.Equals(metadata.MediaType, "movie",
                StringComparison.OrdinalIgnoreCase);
        if (!resolvedSelectedType || resolvedSelectedId != selected.TmdbId)
            return null;

        metadata.FilePath = filePath;
        metadata.AssociationScope = IsSeriesLibrary(library.Type)
            ? GetSeriesAssociationScope(library, filePath)
            : string.Empty;
        metadata.MatchedQuery = parsed.Query;
        metadata.FileLastWriteTimeUtc = File.Exists(filePath)
            ? File.GetLastWriteTimeUtc(filePath) : DateTime.UtcNow;
        metadata.MatchedUtc = DateTime.UtcNow;
        return metadata;
    }

    /// <summary>
    /// Restores the metadata snapshot captured before a synchronization.
    /// This is used by the explicit "Cancel" action so partial matches are
    /// not left in the user's cache.
    /// </summary>
    public void RestoreCachedMetadata(
        IReadOnlyDictionary<string, TmdbMediaMetadata> snapshot)
    {
        // Compatibilité avec les anciens appelants : restaurer uniquement les
        // chemins contenus dans le snapshot. Un snapshot en mémoire n'est
        // jamais autorisé à effacer les fiches ajoutées plus récemment par un
        // autre worker ou une autre médiathèque.
        if (_repository.RestoreFiles(snapshot.Keys, snapshot))
            InvalidateMetadataCache();
    }

    public void RestoreCachedMetadataForFiles(IEnumerable<string> files,
        IReadOnlyDictionary<string, TmdbMediaMetadata> snapshot)
    {
        var paths = files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
            return;

        if (_repository.RestoreFiles(paths, snapshot))
            InvalidateMetadataCache();
    }

    public bool TryMoveMetadataPaths(IEnumerable<TmdbMetadataPathMove> moves,
        out int moved, IReadOnlyDictionary<string, string?>? expectedIdentities = null,
        int? expectedMetadataCount = null, Action<TmdbMediaMetadata>? remapLocalAssets = null,
        Action? onCommitted = null, IReadOnlyList<RenameDisplacedMedia>? displaced = null, string? renameOperationId = null,
        IReadOnlyList<RenameDisplacedMedia>? restoreDisplaced = null, string? restoreOperationId = null)
    {
        var succeeded = _repository.MovePaths(moves, out moved, expectedIdentities, expectedMetadataCount, remapLocalAssets, onCommitted,
            displaced, renameOperationId, restoreDisplaced, restoreOperationId);
        if (succeeded && moved > 0)
            InvalidateMetadataCache();
        return succeeded;
    }

    public void ClearCachedMetadata()
    {
        _repository.Clear();
        InvalidateMetadataCache();
    }

    public int RemoveMetadataForFiles(IEnumerable<string> files)
    {
        var paths = files
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
            return 0;

        var removed = _repository.Remove(paths);
        if (removed > 0)
            InvalidateMetadataCache();
        return removed;
    }

    /// <summary>
    /// Réconcilie les associations de séries qui pointent vers la même portée
    /// physique. Une ancienne synchronisation pouvait conserver, pour les
    /// mêmes fichiers, une fiche TMDB associée et une seconde fiche locale
    /// non associée (ou associée à un autre identifiant). Le fichier est la
    /// source de vérité : toutes les entrées d'une même portée sont rattachées
    /// à l'association valide choisie comme canonique. Aucun fichier média
    /// n'est supprimé.
    /// </summary>
    public int ReconcileDuplicateSeriesAssociations(
        MediaLibraryData library, IReadOnlyCollection<string>? indexedFiles = null)
    {
        if (!IsSeriesLibrary(library.Type))
            return 0;

        var indexed = indexedFiles is null
            ? null
            : indexedFiles
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(NormalizeFilePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roots = (library.Folders ?? [])
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(NormalizePathScope)
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .ToArray();
        if (roots.Length == 0)
            return 0;

        var entries = LoadCachedMetadata().Values
            .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath))
            .Where(entry => !LocalEpisodeStructure.IsOtherFile(entry.FilePath))
            .Where(entry => indexed is null || indexed.Contains(NormalizeFilePath(entry.FilePath)))
            .Where(entry => IsPathUnderAnyRoot(entry.FilePath, roots))
            .Select(entry => new
            {
                Entry = entry,
                Scope = GetSeriesAssociationScope(library, entry.FilePath)
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Scope))
            .ToArray();
        if (entries.Length == 0)
            return 0;

        var updates = new List<TmdbMediaMetadata>();
        foreach (var scopeGroup in entries.GroupBy(item => item.Scope,
                     StringComparer.OrdinalIgnoreCase))
        {
            var associated = scopeGroup
                .Where(item => GetAssociatedSeriesId(item.Entry) > 0)
                .GroupBy(item => GetAssociatedSeriesId(item.Entry))
                .Where(group => group.Key > 0)
                .OrderByDescending(group => group.Count(item =>
                    item.Entry.IsManualAssociation))
                .ThenByDescending(group => group.Count())
                .ThenByDescending(group => group.Max(item =>
                    item.Entry.MatchedUtc))
                .FirstOrDefault();
            if (associated is null)
                continue;

            var canonical = associated
                .OrderByDescending(item =>
                    (item.Entry.UserEditedFields &
                     TmdbMediaEditedFields.DisplayTitle) != 0)
                .ThenByDescending(item => item.Entry.TmdbId > 0)
                .ThenByDescending(item => string.Equals(item.Entry.MediaType,
                    "tv", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(item => item.Entry.IsManualAssociation)
                .ThenByDescending(item => item.Entry.CastDataVersion)
                .ThenByDescending(item => item.Entry.MatchedUtc)
                .Select(item => item.Entry)
                .First();
            var canonicalSeriesId = GetAssociatedSeriesId(canonical);
            if (canonicalSeriesId <= 0)
                continue;
            var canonicalTitle = GetCachedSeriesBaseTitle(canonical);
            var hasAuthoritativeTitle = !string.IsNullOrWhiteSpace(canonicalTitle) &&
                (canonical.TmdbId > 0 || canonical.IsManualAssociation);

            foreach (var item in scopeGroup)
            {
                var currentSeriesId = GetAssociatedSeriesId(item.Entry);
                var expectedScope = scopeGroup.Key;
                if (currentSeriesId == canonicalSeriesId &&
                    string.Equals(NormalizePathScope(item.Entry.AssociationScope),
                        expectedScope, StringComparison.OrdinalIgnoreCase))
                {
                    if (hasAuthoritativeTitle &&
                        RepairCachedSeriesTitle(item.Entry, canonicalTitle!, library)
                        is { } titleRepair)
                        updates.Add(titleRepair);
                    continue;
                }

                updates.Add(RebindSeriesMetadataToCanonical(
                    item.Entry, canonical, library, expectedScope));
            }
        }

        if (updates.Count == 0)
            return 0;

        return TrySaveMetadataRange(updates, replaceLegacyAutoTitles: true)
            ? updates.Count : 0;
    }

    private static string GetCachedSeriesBaseTitle(TmdbMediaMetadata metadata)
    {
        var title = metadata.DisplayTitle?.Trim() ?? string.Empty;
        var separator = title.IndexOf(" — S", StringComparison.OrdinalIgnoreCase);
        return separator > 0 ? title[..separator].Trim() : title;
    }

    private static TmdbMediaMetadata? RepairCachedSeriesTitle(
        TmdbMediaMetadata current, string canonicalTitle, MediaLibraryData library)
    {
        if ((current.UserEditedFields & TmdbMediaEditedFields.DisplayTitle) != 0)
            return null;

        var parsed = ParseFileName(library, current.FilePath);
        var season = parsed.Season ?? current.SeasonNumber;
        var episode = parsed.Episode ?? current.EpisodeNumber;
        var expected = season is >= 0 && episode is >= 0
            ? $"{canonicalTitle} — S{season:00}E{episode:00}"
            : canonicalTitle;
        if (string.Equals(current.DisplayTitle, expected, StringComparison.Ordinal))
            return null;

        // Une ancienne association peut avoir déjà reçu le bon ID de série
        // tout en gardant le titre du dossier local. Corriger seulement les
        // titres automatiques conserve l'épisode, son image et sa progression.
        var repaired = current.CreateSynchronizationSnapshot();
        repaired.DisplayTitle = expected;
        if ((current.UserEditedFields & TmdbMediaEditedFields.SortTitle) == 0 &&
            string.Equals(current.SortTitle, current.DisplayTitle,
                StringComparison.OrdinalIgnoreCase))
            repaired.SortTitle = string.Empty;
        repaired.MatchedUtc = DateTime.UtcNow;
        return repaired;
    }

    public (TmdbPersonMetadata Person, bool IsFresh)? LoadCachedPerson(
        int personId, string? language = null)
    {
        if (personId <= 0)
            return null;
        var cached = _repository.LoadPerson(personId, ResolveLanguage(language));
        return cached is { } entry
            ? (SanitizeLegacyPersonMetadata(entry.Person),
                entry.Person.DataVersion >= CurrentPersonDataVersion &&
                DateTime.UtcNow - entry.UpdatedUtc < TimeSpan.FromDays(30))
            : null;
    }

    public async Task<TmdbPersonMetadata?> LoadPersonAsync(int personId, string? language = null,
        CancellationToken cancellationToken = default, bool requirePortrait = false,
        bool prefetch = false, bool forceRefresh = false)
    {
        if (personId <= 0)
            return null;

        var resolvedLanguage = ResolveLanguage(language);
        var cached = _repository.LoadPerson(personId, resolvedLanguage);
        using var personElementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Person(personId, cached?.Person.Name));
        var profileEvidence = _repository.LoadPersonSourceEvidence(personId, "Profile", resolvedLanguage);
        if (!forceRefresh && SourceData.IsVerified(profileEvidence) && profileEvidence!.Availability == SourceDataAvailability.Unavailable &&
            DateTime.UtcNow - profileEvidence.VerifiedUtc < TimeSpan.FromDays(30)) return cached?.Person;
        var policy = CacheProfileService.Current;
        var requestedFlags = prefetch
            ? (policy.DownloadBiographies ? 1 : 0) |
              (policy.DownloadFilmographies ? 2 : 0)
            : 3;
        // Never downgrade a previously complete local record when the active
        // profile requests less information for future prefetches.
        var requiredFlags = requestedFlags | (cached?.Person.CachedDetailFlags ?? 0);
        if (!forceRefresh && cached is { } fresh &&
            fresh.Person.DataVersion >= CurrentPersonDataVersion &&
            (fresh.Person.CachedDetailFlags & requiredFlags) == requiredFlags &&
            DateTime.UtcNow - fresh.UpdatedUtc < TimeSpan.FromDays(30) &&
            ValidCachedPortrait(fresh.Person.ProfileLocalPath) &&
            IsPreferredArtworkVariantReady(fresh.Person.ProfileLocalPath) &&
            (!requirePortrait ||
             !string.IsNullOrWhiteSpace(fresh.Person.ProfileLocalPath) ||
             SourceData.IsUnavailable(fresh.Person.SourceData, "Portrait") &&
             !SourceData.IsRevalidationDue(fresh.Person.SourceData.GetValueOrDefault("Portrait"))))
            return fresh.Person;

        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token))
            return cached is { } offlineCached
                ? SanitizeLegacyPersonMetadata(offlineCached.Person)
                : null;

        try
        {
            var append = (requiredFlags & 2) != 0
                ? "combined_credits,external_ids" : "external_ids";
            var detail = await GetAsync<TmdbPersonDetail>(
                $"person/{personId}?language={Uri.EscapeDataString(resolvedLanguage)}&append_to_response={append}", token, cancellationToken,
                allowMissingSource: true);
            if (detail is null)
            {
                _repository.SavePersonSourceEvidence(personId, "Profile", resolvedLanguage, SourceData.Verified(false));
                BackgroundSchedulerTrace.Event("PERSON_SYNC_DATA_UNAVAILABLE_AT_SOURCE", $"person={personId} field=Profile status=404");
                return cached?.Person; // Keep valid old data; don't fabricate a new person sheet.
            }
            if (detail.Id != personId || string.IsNullOrWhiteSpace(detail.Name))
                throw new JsonException("La réponse TMDB ne contient pas l’identité de la personne demandée.");
            using var namedElementScope = BackgroundTaskScheduler.EnterElementScope(
                BackgroundTaskElementResolver.Person(personId, detail.Name));
            _repository.SavePersonSourceEvidence(personId, "Profile", resolvedLanguage, SourceData.Verified(true));

            // La biographie suit la langue de l'interface. En français, le
            // repli est anglais; en anglais, le repli est français.
            var fallbackLanguage = SameLanguage(resolvedLanguage, "fr-FR")
                ? "en-US" : "fr-FR";
            var fallbackDetail = (requiredFlags & 1) != 0 &&
                string.IsNullOrWhiteSpace(detail.Biography)
                ? await TryLoadPersonBiographyAsync(personId, fallbackLanguage,
                    token, cancellationToken)
                : null;
            var biography = (requiredFlags & 1) != 0
                ? FirstNonEmpty(detail.Biography, fallbackDetail?.Biography)
                : string.Empty;

            var profileTask = CacheImageAsync(detail.ProfilePath, "person",
                personId, token, cancellationToken);
            var knownForTask = (requiredFlags & 2) != 0
                ? LoadPersonKnownForAsync(personId, detail.Name,
                    detail.KnownForDepartment, resolvedLanguage, token,
                    cancellationToken)
                : Task.FromResult((new List<TmdbKnownForMetadata>(), true));
            var profile = await profileTask;
            var (knownFor, knownForVerified) = await knownForTask;
            var personCredits = (requiredFlags & 2) != 0
                ? BuildPersonCredits(detail.CombinedCredits)
                : [];

            var person = new TmdbPersonMetadata
            {
                // Une recherche indisponible ne doit pas figer pendant 30 jours
                // une sélection Known For absente du cache.
                DataVersion = knownForVerified ? CurrentPersonDataVersion : 7,
                CachedDetailFlags = requiredFlags,
                TmdbId = personId,
                Name = detail.Name ?? string.Empty,
                // Le nom de scène est distinct des alias. N'utiliser que le
                // champ explicite stage_name s'il est réellement retourné.
                StageName = detail.StageName?.Trim() ?? string.Empty,
                AlsoKnownAs = (detail.AlsoKnownAs ?? [])
                    .Where(alias => !string.IsNullOrWhiteSpace(alias))
                    .Select(alias => alias.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                Biography = biography,
                BiographyLanguage = string.IsNullOrWhiteSpace(detail.Biography) ? fallbackLanguage : resolvedLanguage,
                KnownForDepartment = detail.KnownForDepartment ?? string.Empty,
                Gender = detail.Gender switch
                {
                    1 => "Femme",
                    2 => "Homme",
                    3 => "Non-binaire",
                    _ => string.Empty
                },
                Birthday = DateTime.TryParse(detail.Birthday, out var birthday)
                    ? birthday : null,
                PlaceOfBirth = detail.PlaceOfBirth ?? string.Empty,
                ProfileLocalPath = profile ?? cached?.Person.ProfileLocalPath,
                Instagram = detail.ExternalIds?.InstagramId,
                Facebook = detail.ExternalIds?.FacebookId,
                Twitter = detail.ExternalIds?.TwitterId,
                TikTok = detail.ExternalIds?.TikTokId,
                YouTube = detail.ExternalIds?.YouTubeId,
                KnownFor = knownFor,
                Credits = personCredits
            };
            person.SourceData = new(cached?.Person.SourceData ?? []);
            person.SourceData["Profile"] = SourceData.Verified(true);
            person.SourceData["Portrait"] = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.ProfilePath)) with
                { SynchronizationFailed = !string.IsNullOrWhiteSpace(detail.ProfilePath) && string.IsNullOrWhiteSpace(profile) };
            if ((requiredFlags & 1) != 0)
            {
                var verified = !string.IsNullOrWhiteSpace(detail.Biography) || fallbackDetail is not null;
                person.SourceData["Biography"] = verified ? SourceData.Verified(!string.IsNullOrWhiteSpace(biography))
                    : SourceData.IsAvailable(cached?.Person.SourceData, "Biography")
                        ? cached!.Value.Person.SourceData["Biography"] with { SynchronizationFailed = true }
                        : new(SourceDataAvailability.Failed, DateTime.UtcNow);
                if (!verified)
                {
                    person.Biography = cached?.Person.Biography ?? "";
                    person.BiographyLanguage = cached?.Person.BiographyLanguage;
                    person.CachedDetailFlags = (person.CachedDetailFlags & ~1) | (cached?.Person.CachedDetailFlags & 1 ?? 0);
                }
            }
            if ((requiredFlags & 2) != 0)
            {
                person.SourceData["Filmography"] = detail.CombinedCredits is not null
                    ? SourceData.Verified(personCredits.Count > 0)
                    : SourceData.IsAvailable(cached?.Person.SourceData, "Filmography")
                        ? cached!.Value.Person.SourceData["Filmography"] with { SynchronizationFailed = true }
                        : new(SourceDataAvailability.Failed, DateTime.UtcNow);
                if (detail.CombinedCredits is null)
                {
                    person.Credits = cached?.Person.Credits ?? [];
                    person.CachedDetailFlags = (person.CachedDetailFlags & ~2) | (cached?.Person.CachedDetailFlags & 2 ?? 0);
                }
            }
            person.SourceData["Birthday"] = SourceData.Verified(person.Birthday.HasValue);
            // A failed portrait download must not erase an intact old portrait.
            if (profile is null && ValidCachedPortrait(cached?.Person.ProfileLocalPath))
                person.ProfileLocalPath = cached?.Person.ProfileLocalPath;
            if (string.IsNullOrWhiteSpace(person.Biography) && !string.IsNullOrWhiteSpace(cached?.Person.Biography))
                person.Biography = cached.Value.Person.Biography;
            if (person.Credits.Count == 0 && cached?.Person.Credits is { Count: > 0 } oldCredits)
                person.Credits = oldCredits;
            cancellationToken.ThrowIfCancellationRequested();
            _repository.SavePerson(person, resolvedLanguage);
            _repository.SavePersonSourceEvidence(personId, "Portrait", resolvedLanguage, person.SourceData["Portrait"]);
            foreach (var (field, evidence) in person.SourceData)
                BackgroundSchedulerTrace.Event(evidence.Availability == SourceDataAvailability.Unavailable
                    ? "PERSON_SYNC_DATA_UNAVAILABLE_AT_SOURCE" : evidence.Availability == SourceDataAvailability.Available
                    ? "PERSON_SYNC_DATA_AVAILABLE" : "PERSON_SYNC_FAILED", $"person={personId} field={field} source=TMDB");
            return person;
        }
        catch (Exception exception) when (cached is not null &&
                                          !cancellationToken.IsCancellationRequested &&
                                          exception is HttpRequestException or
                                              JsonException or IOException or
                                              TaskCanceledException)
        {
            return SanitizeLegacyPersonMetadata(cached.Value.Person);
        }
    }

    public async Task<string?> LoadPersonProfileImageAsync(int personId,
        string? language = null, CancellationToken cancellationToken = default)
    {
        if (personId <= 0)
            return null;

        var cachedPath = _repository.LoadPersonProfileImagePath(personId);
        if (!string.IsNullOrWhiteSpace(cachedPath))
            return cachedPath;

        var profileRecord = _repository.LoadPerson(personId, ResolveLanguage(language));
        var knownProfile = _repository.LoadPersonSourceEvidence(personId, "Profile", ResolveLanguage(language));
        var knownPortrait = _repository.LoadPersonSourceEvidence(personId, "Portrait", ResolveLanguage(language));
        if (new[] { knownProfile, knownPortrait }.Any(evidence => SourceData.IsVerified(evidence) &&
            evidence!.Availability == SourceDataAvailability.Unavailable && DateTime.UtcNow - evidence.VerifiedUtc < TimeSpan.FromDays(30))) return null;
        if (profileRecord is { } verified && SourceData.IsUnavailable(verified.Person.SourceData, "Portrait") &&
            DateTime.UtcNow - verified.Person.SourceData["Portrait"].VerifiedUtc < TimeSpan.FromDays(30))
            return null;

        var load = _personProfileImageLoads.GetOrAdd(personId, id =>
            new Lazy<Task<string?>>(
                () => FetchPersonProfileImageAsync(id,
                    ResolveLanguage(language)),
                LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await load.Value.WaitAsync(cancellationToken);
        }
        finally
        {
            if (load.IsValueCreated && load.Value.IsCompleted)
                _personProfileImageLoads.TryRemove(
                    new KeyValuePair<int, Lazy<Task<string?>>>(personId, load));
        }
    }

    private async Task<string?> FetchPersonProfileImageAsync(int personId,
        string language)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using (BackgroundTaskScheduler.EnterExternalWait("WaitingForLock", "Portrait acteur — slot partagé"))
            await _personProfileImageLoadGate.WaitAsync(deadline.Token);
        try
        {
            // Une fiche acteur a pu terminer son propre chargement entre le
            // premier contrôle et l'acquisition du sémaphore.
            var cachedPath = _repository.LoadPersonProfileImagePath(personId);
            if (!string.IsNullOrWhiteSpace(cachedPath))
                return cachedPath;

            var token = _credentials.LoadToken();
            if (string.IsNullOrWhiteSpace(token))
                return null;

            var detail = await GetAsync<TmdbPersonProfileDetail>(
                $"person/{personId}?language={Uri.EscapeDataString(language)}",
                token, deadline.Token, allowMissingSource: true);
            if (detail is null)
            {
                // Only the person endpoint can establish a missing sheet. A
                // missing image/CDN response must remain a download failure.
                _repository.SavePersonSourceEvidence(personId, "Profile", language, SourceData.Verified(false));
                BackgroundSchedulerTrace.Event("PERSON_SYNC_DATA_UNAVAILABLE_AT_SOURCE", $"person={personId} field=Profile status=404");
                return null;
            }
            if (detail.Id != personId || string.IsNullOrWhiteSpace(detail.Name))
                throw new JsonException("Réponse de portrait TMDB sans identité valide.");
            using var elementScope = BackgroundTaskScheduler.EnterElementScope(
                BackgroundTaskElementResolver.Person(personId, detail.Name, "Portrait"));
            _repository.SavePersonSourceEvidence(personId, "Profile", language, SourceData.Verified(true));
            var portraitEvidence = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.ProfilePath));
            _repository.SavePersonSourceEvidence(personId, "Portrait", language, portraitEvidence with
                { SynchronizationFailed = portraitEvidence.Availability == SourceDataAvailability.Available });
            var profile = await CacheImageAsync(detail.ProfilePath, "person",
                personId, token, deadline.Token);
            _repository.SavePersonSourceEvidence(personId, "Portrait", language,
                SourceData.Verified(!string.IsNullOrWhiteSpace(detail.ProfilePath)) with
                { SynchronizationFailed = !string.IsNullOrWhiteSpace(detail.ProfilePath) && string.IsNullOrWhiteSpace(profile) });
            if (!string.IsNullOrWhiteSpace(profile))
                _repository.SavePersonProfileImagePath(personId, language, profile);
            return profile;
        }
        catch (Exception exception) when (exception is HttpRequestException or
                                          JsonException or IOException or
                                          TaskCanceledException or
                                          UnauthorizedAccessException)
        {
            BackgroundSchedulerTrace.Event("TMDB_PERSON_PROFILE_FETCH_FAILED",
                $"person={personId} language={language} error={exception.GetType().Name}:{exception.Message}");
            return null;
        }
        finally
        {
            _personProfileImageLoadGate.Release();
        }
    }

    private static TmdbPersonMetadata SanitizeLegacyPersonMetadata(
        TmdbPersonMetadata person)
    {
        // Les versions antérieures à 8 dérivaient KnownFor des crédits
        // combinés. Ne jamais afficher ces cartes obsolètes pendant le
        // rafraîchissement de la fiche.
        if (person.DataVersion >= CurrentPersonDataVersion)
            return person;

        return new TmdbPersonMetadata
        {
            DataVersion = person.DataVersion,
            SourceData = new(person.SourceData ?? []),
            CachedDetailFlags = person.CachedDetailFlags,
            TmdbId = person.TmdbId,
            Name = person.Name,
            StageName = person.DataVersion >= 7 ? person.StageName : string.Empty,
            AlsoKnownAs = person.AlsoKnownAs ?? [],
            Biography = person.Biography,
            KnownForDepartment = person.KnownForDepartment,
            Gender = person.Gender,
            Birthday = person.Birthday,
            PlaceOfBirth = person.PlaceOfBirth,
            ProfileLocalPath = person.ProfileLocalPath,
            Instagram = person.Instagram,
            Facebook = person.Facebook,
            Twitter = person.Twitter,
            TikTok = person.TikTok,
            YouTube = person.YouTube,
            KnownFor = [],
            Credits = person.Credits ?? []
        };
    }

    private async Task<(List<TmdbKnownForMetadata> Items, bool IsVerified)>
        LoadPersonKnownForAsync(
        int personId, string? name, string? department, string language,
        string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
            return ([], false);

        try
        {
            // /person/{id} ne fournit pas de liste known_for. La recherche
            // des personnes, elle, renvoie cette sélection TMDB séparément
            // des combined_credits. L'ID empêche de prendre un homonyme.
            for (var page = 1; page <= 3; page++)
            {
                var search = await GetAsync<TmdbPersonSearchResponse>(
                    $"search/person?query={Uri.EscapeDataString(name)}&language={Uri.EscapeDataString(language)}&include_adult=false&page={page}",
                    token, cancellationToken);
                var person = search.Results?.FirstOrDefault(result =>
                    result.Id == personId);
                if (person is not null)
                {
                    var selected = (person.KnownFor ?? [])
                        .Where(media => media.Id > 0 &&
                            (string.Equals(media.MediaType, "movie",
                                 StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(media.MediaType, "tv",
                                 StringComparison.OrdinalIgnoreCase)))
                        .DistinctBy(media =>
                            $"{media.MediaType!.ToLowerInvariant()}:{media.Id}",
                            StringComparer.Ordinal)
                        .ToArray();
                    var posterTasks = selected.Select(media => CacheImageAsync(
                        media.PosterPath, $"known-for-{media.MediaType!.ToLowerInvariant()}",
                        media.Id, token, cancellationToken)).ToArray();
                    var posters = await Task.WhenAll(posterTasks);
                    return (selected.Select((media, index) =>
                        new TmdbKnownForMetadata
                        {
                            TmdbId = media.Id,
                            Title = FirstNonEmpty(media.Title, media.Name,
                                media.OriginalTitle, media.OriginalName),
                            MediaType = media.MediaType!,
                            Department = department ?? string.Empty,
                            Year = GetYear(FirstNonEmpty(media.ReleaseDate,
                                media.FirstAirDate))?.ToString() ?? string.Empty,
                            PosterLocalPath = posters[index]
                        }).ToList(), true);
                }

                if (page >= search.TotalPages)
                    break;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                          exception is HttpRequestException or
                                              JsonException or IOException or
                                              TaskCanceledException)
        {
            // Sans liste officielle disponible, conserver uniquement les
            // œuvres possédées; ne pas recréer un faux Known For à partir
            // de la filmographie complète.
        }

        return ([], false);
    }

    private static List<TmdbPersonCreditMetadata> BuildPersonCredits(
        TmdbCombinedCredits? combinedCredits)
    {
        var entries = (combinedCredits?.Cast ?? [])
            .Select(credit => (Credit: credit, IsCast: true,
                Department: "Acting"))
            .Concat((combinedCredits?.Crew ?? []).Select(credit =>
                (Credit: credit, IsCast: false,
                    Department: credit.Department ?? string.Empty)))
            .Where(entry => entry.Credit.Id > 0 &&
                (string.Equals(entry.Credit.MediaType, "movie",
                     StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(entry.Credit.MediaType, "tv",
                     StringComparison.OrdinalIgnoreCase)))
            .GroupBy(entry => new
            {
                entry.Credit.Id,
                MediaType = entry.Credit.MediaType!.ToLowerInvariant()
            });

        return entries.Select(group =>
        {
            var title = group.Select(entry => FirstNonEmpty(entry.Credit.Title,
                    entry.Credit.Name, entry.Credit.OriginalTitle,
                    entry.Credit.OriginalName))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ??
                string.Empty;
            var year = group.Select(entry => GetYear(FirstNonEmpty(
                    entry.Credit.ReleaseDate, entry.Credit.FirstAirDate)))
                .FirstOrDefault(value => value.HasValue);
            var roles = group.Select(entry => new TmdbPersonCreditRoleMetadata
                {
                    Department = entry.IsCast ? "Acting" :
                        entry.Department.Trim(),
                    Job = entry.IsCast ? "Acting" :
                        FirstNonEmpty(entry.Credit.Job, entry.Department),
                    Character = entry.IsCast
                        ? entry.Credit.Character?.Trim() ?? string.Empty
                        : string.Empty,
                    EpisodeCount = entry.IsCast
                        ? entry.Credit.EpisodeCount : null
                })
                .DistinctBy(role => string.Join('|', role.Department,
                    role.Job, role.Character, role.EpisodeCount?.ToString() ?? ""),
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new TmdbPersonCreditMetadata
            {
                TmdbId = group.Key.Id,
                MediaType = group.Key.MediaType,
                Title = title,
                Year = year,
                Roles = roles
            };
        })
        .Where(credit => !string.IsNullOrWhiteSpace(credit.Title))
        .ToList();
    }

    private async Task<TmdbPersonDetail?> TryLoadPersonBiographyAsync(int personId,
        string language, string token, CancellationToken cancellationToken)
    {
        try
        {
            return await GetAsync<TmdbPersonDetail>(
                $"person/{personId}?language={Uri.EscapeDataString(language)}",
                token, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                          exception is HttpRequestException or
                                              JsonException or IOException or
                                              TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Charge uniquement les médias appartenant à la même collection TMDB
    /// qu'un film. Les recommandations et les titres similaires ne sont pas
    /// des associations fiables (par exemple « The Boys » pour « Halo ») et
    /// sont donc volontairement exclus. TMDB ne fournit pas de collection
    /// équivalente pour les séries : la section reste alors masquée.
    /// </summary>
    public async Task<IReadOnlyList<TmdbRelatedMediaMetadata>> LoadRelatedMediaAsync(
        int tmdbId, string? mediaType, string? language = null,
        CancellationToken cancellationToken = default)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token) || tmdbId <= 0)
            return [];

        if (!string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase))
            return [];

        const string type = "movie";
        var resolvedLanguage = ResolveLanguage(language);
        TmdbMovieDetail detail;
        try
        {
            detail = await GetAsync<TmdbMovieDetail>(
                $"movie/{tmdbId}?language={Uri.EscapeDataString(resolvedLanguage)}",
                token, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }

        var collectionId = detail.BelongsToCollection?.Id ?? 0;
        if (collectionId <= 0)
            return [];

        TmdbCollectionDetail collection;
        try
        {
            collection = await GetCachedMovieCollectionAsync(collectionId, resolvedLanguage, token, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }

        var distinct = (collection.Parts ?? [])
            .Where(entry => entry.Id > 0 && entry.Id != tmdbId)
            .GroupBy(entry => entry.Id)
            .Select(group => group.OrderByDescending(entry => entry.Popularity).First())
            .OrderByDescending(entry => entry.Popularity)
            .Take(20)
            .ToArray();
        if (distinct.Length == 0)
            return [];

        var result = new List<TmdbRelatedMediaMetadata>(distinct.Length);
        foreach (var entry in distinct)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var poster = await CacheImageAsync(entry.PosterPath, type, entry.Id,
                token, cancellationToken);
            result.Add(new TmdbRelatedMediaMetadata
            {
                TmdbId = entry.Id,
                MediaType = type,
                Title = FirstNonEmpty(entry.Title, entry.Name, entry.OriginalTitle,
                    entry.OriginalName),
                Year = GetYear(FirstNonEmpty(entry.ReleaseDate, entry.FirstAirDate))?.ToString() ??
                       string.Empty,
                Popularity = entry.Popularity,
                PosterLocalPath = poster
            });
        }

        return result;
    }

    internal static BackgroundTaskElement DisplayElement(TmdbMediaMetadata? metadata, string? path = null, string? identity = null) =>
        BackgroundTaskElementResolver.Media(identity ?? metadata?.FilePath ?? path ?? "", metadata?.DisplayTitle, path ?? metadata?.FilePath,
            metadata?.SeasonNumber, metadata?.EpisodeNumber, metadata?.SecondaryText);

    public async Task<TmdbMediaMetadata?> EnrichMediaAsync(TmdbMediaMetadata existing,
        string? language = null, CancellationToken cancellationToken = default, bool persist = true)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(DisplayElement(existing));
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token) || existing.TmdbId <= 0)
            return existing;

        var resolvedLanguage = ResolveLanguage(language);
        existing.SourceData = new(existing.SourceData ?? []);
        if (string.Equals(existing.MediaType, "movie", StringComparison.OrdinalIgnoreCase))
        {
            var detail = await GetAsync<TmdbMovieDetail>(
                $"movie/{existing.TmdbId}?language={Uri.EscapeDataString(resolvedLanguage)}&append_to_response=credits,videos",
                token, cancellationToken);
            existing.Overview = await ResolveOverviewFallbackAsync(
                detail.Overview, resolvedLanguage, detail.OriginalLanguage,
                async fallbackLanguage =>
                {
                    var localized = await GetAsync<TmdbMovieDetail>(
                        $"movie/{existing.TmdbId}?language={Uri.EscapeDataString(fallbackLanguage)}",
                        token, cancellationToken);
                    return localized.Overview;
                }, cancellationToken);
            existing.RuntimeMinutes = detail.Runtime > 0 ? detail.Runtime : existing.RuntimeMinutes;
            existing.Budget = detail.Budget > 0 ? detail.Budget : existing.Budget;
            existing.Revenue = detail.Revenue > 0 ? detail.Revenue : existing.Revenue;
            existing.Directors = BuildCrewNames(detail.Credits, "Director");
            existing.Writers = BuildCrewNames(detail.Credits, "Writer", "Screenplay", "Story");
            existing.Producers = BuildCrewNames(detail.Credits, "Producer", "Executive Producer", "Co-Producer");
            existing.Countries = BuildNames(detail.ProductionCountries);
            existing.Studios = BuildNames(detail.ProductionCompanies);
            var saga = await ResolveMovieSagaFactsAsync(existing.TmdbId, detail, resolvedLanguage, token, cancellationToken);
            if (saga is not null)
            {
                existing.CollectionId = saga.CollectionId;
                existing.CollectionName = saga.CollectionName;
                existing.MovieCollectionLoaded = true;
                existing.MovieReleaseDate = saga.ReleaseDate;
            }
            existing.OriginalTitle = FirstNonEmpty(detail.OriginalTitle, existing.OriginalTitle);
            existing.ReleaseYear = GetYear(FirstNonEmpty(detail.ReleaseDate))?.ToString() ?? existing.ReleaseYear;
            existing.MetadataSchemaVersion = CurrentMetadataSchemaVersion;
            existing.TrailerUrl ??= FindTrailerUrl(detail.Videos);
            if (string.IsNullOrWhiteSpace(existing.PosterLocalPath) || !ValidCachedPortrait(existing.PosterLocalPath))
                existing.PosterLocalPath = await CacheImageAsync(detail.PosterPath, "movie", existing.TmdbId, token, cancellationToken);
            if (string.IsNullOrWhiteSpace(existing.BackdropLocalPath) || !ValidCachedPortrait(existing.BackdropLocalPath))
                existing.BackdropLocalPath = await CacheImageAsync(detail.BackdropPath, "backdrop-movie", existing.TmdbId, token, cancellationToken);
            existing.SourceData["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.PosterPath));
            existing.SourceData["Backdrop"] = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.BackdropPath));
            existing.SourceData["Trailer"] = SourceData.Verified(!string.IsNullOrWhiteSpace(FindTrailerUrl(detail.Videos)));
            var availableCastCount = (detail.Credits?.Cast ?? [])
                .Count(member => member.Id > 0);
            if (existing.Cast.Count < availableCastCount)
                existing.Cast = await CacheCastImagesAsync(detail.Credits, token, cancellationToken);
            if (detail.Credits is not null) existing.CastDataVersion = 1;
        }
        else
        {
            var seriesId = existing.SeriesTmdbId ?? existing.TmdbId;
            var detail = await GetAsync<TmdbTvDetail>(
                $"tv/{seriesId}?language={Uri.EscapeDataString(resolvedLanguage)}&append_to_response=credits,aggregate_credits,videos",
                token, cancellationToken);
            var seriesOverview = await ResolveOverviewFallbackAsync(
                detail.Overview, resolvedLanguage, detail.OriginalLanguage,
                async fallbackLanguage =>
                {
                    var localized = await GetAsync<TmdbTvDetail>(
                        $"tv/{seriesId}?language={Uri.EscapeDataString(fallbackLanguage)}",
                        token, cancellationToken);
                    return localized.Overview;
                }, cancellationToken);
            if (string.Equals(existing.MediaType, "episode",
                    StringComparison.OrdinalIgnoreCase) &&
                existing.SeasonNumber is >= 0 && existing.EpisodeNumber is >= 0)
            {
                var primaryEpisode = await GetAsync<TmdbEpisodeDetail>(
                    $"tv/{seriesId}/season/{existing.SeasonNumber.Value}/episode/{existing.EpisodeNumber.Value}?language={Uri.EscapeDataString(resolvedLanguage)}",
                    token, cancellationToken, allowMissingSource: true);
                existing.SourceData["Episode"] = SourceData.Verified(primaryEpisode is not null);
                existing.SourceData["EpisodeTitle"] = SourceData.Verified(
                    SourceData.HasDescriptiveEpisodeTitle(primaryEpisode?.Name, existing.EpisodeNumber));
                if (primaryEpisode is null)
                {
                    // Official numbering isn't a prerequisite for a valid
                    // local episode. Preserve its local title/association.
                    existing.SourceData["EpisodeStill"] = SourceData.Verified(false);
                    existing.EpisodeStillResolved = true;
                }
                else
                {
                existing.SourceData["EpisodeStill"] = SourceData.Verified(!string.IsNullOrWhiteSpace(primaryEpisode.StillPath));
                if (string.IsNullOrWhiteSpace(existing.EpisodeStillLocalPath) || !ValidCachedPortrait(existing.EpisodeStillLocalPath))
                    existing.EpisodeStillLocalPath = await CacheImageAsync(primaryEpisode.StillPath, "episode-still",
                        primaryEpisode.Id > 0 ? primaryEpisode.Id : existing.TmdbId, token, cancellationToken);
                existing.EpisodeStillResolved = true;
                var episodeOverview = await ResolveOverviewFallbackAsync(
                    primaryEpisode.Overview, resolvedLanguage, detail.OriginalLanguage,
                    async fallbackLanguage =>
                    {
                        var episode = await GetAsync<TmdbEpisodeDetail>(
                            $"tv/{seriesId}/season/{existing.SeasonNumber.Value}/episode/{existing.EpisodeNumber.Value}?language={Uri.EscapeDataString(fallbackLanguage)}",
                            token, cancellationToken);
                        return episode.Overview;
                    }, cancellationToken);
                existing.Overview = FirstNonEmpty(episodeOverview,
                    existing.Overview);
                }
                existing.SeriesOverview = seriesOverview;
                existing.SeriesOverviewLoaded = true;
            }
            else if (string.Equals(existing.MediaType, "season",
                         StringComparison.OrdinalIgnoreCase) &&
                     existing.SeasonNumber is >= 0)
            {
                var seasonNumber = existing.SeasonNumber.Value;
                var season = await GetAsync<TmdbTvSeasonDetail>(
                    $"tv/{seriesId}/season/{seasonNumber}?language={Uri.EscapeDataString(resolvedLanguage)}",
                    token, cancellationToken);
                existing.Overview = await ResolveOverviewFallbackAsync(
                    season.Overview, resolvedLanguage, detail.OriginalLanguage,
                    async fallbackLanguage =>
                    {
                        var localized = await GetAsync<TmdbTvSeasonDetail>(
                            $"tv/{seriesId}/season/{seasonNumber}?language={Uri.EscapeDataString(fallbackLanguage)}",
                            token, cancellationToken);
                        return localized.Overview;
                    }, cancellationToken);
                existing.SeriesOverview = seriesOverview;
                existing.SeriesOverviewLoaded = true;
            }
            else
            {
                // Pour une entrée TV, une réponse vide doit rester vide :
                // l'ancien Overview peut être un synopsis d'épisode mémorisé
                // par une version antérieure et ne constitue pas un fallback
                // valide pour la série.
                existing.Overview = seriesOverview;
                existing.SeriesOverview = existing.Overview;
                existing.SeriesOverviewLoaded = true;
            }
            existing.RuntimeMinutes ??= detail.EpisodeRunTime.FirstOrDefault(value => value > 0) is var runtime && runtime > 0
                ? runtime
                : null;
            existing.SeriesStatus = detail.Status ?? existing.SeriesStatus;
            existing.SeriesStatusLoaded = true;
            existing.Directors = BuildCrewNames(detail.Credits, "Director");
            existing.Writers = BuildCrewNames(detail.Credits, "Writer", "Screenplay", "Story");
            existing.Producers = BuildCrewNames(detail.Credits, "Producer", "Executive Producer", "Co-Producer");
            existing.Countries = BuildNames(detail.ProductionCountries);
            existing.Studios = BuildNames(detail.ProductionCompanies);
            existing.CollectionName = string.Empty;
            existing.CollectionId = null;
            existing.MovieCollectionLoaded = false;
            existing.MovieReleaseDate = string.Empty;
            existing.ReleaseYear = GetYear(FirstNonEmpty(detail.FirstAirDate))?.ToString() ?? existing.ReleaseYear;
            existing.MetadataSchemaVersion = CurrentMetadataSchemaVersion;
            existing.TrailerUrl ??= FindTrailerUrl(detail.Videos);
            existing.SourceData["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.PosterPath));
            existing.SourceData["Backdrop"] = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.BackdropPath));
            existing.SourceData["Trailer"] = SourceData.Verified(!string.IsNullOrWhiteSpace(FindTrailerUrl(detail.Videos)));
            // Une ancienne association pouvait avoir le titre et les détails
            // de la série sans avoir téléchargé ses affiches. Les récupérer
            // ici permet à la fiche principale de série de s'afficher même si
            // elle a été construite à partir d'un épisode local.
            var seriesPoster = await CacheImageAsync(detail.PosterPath, "tv",
                seriesId, token, cancellationToken);
            if (string.IsNullOrWhiteSpace(existing.PosterLocalPath) ||
                !File.Exists(existing.PosterLocalPath))
                existing.PosterLocalPath = seriesPoster;
            var seriesBackdrop = await CacheImageAsync(detail.BackdropPath,
                "backdrop-tv", seriesId, token, cancellationToken);
            if (string.IsNullOrWhiteSpace(existing.BackdropLocalPath) ||
                !File.Exists(existing.BackdropLocalPath))
                existing.BackdropLocalPath = seriesBackdrop;
            var aggregateCastCount = detail.AggregateCredits?.Cast
                .Count(member => member.Id > 0) ?? 0;
            var standardCastCount = detail.Credits?.Cast
                .Count(member => member.Id > 0) ?? 0;
            var availableCastCount = aggregateCastCount > 0
                ? aggregateCastCount
                : standardCastCount;
            if (existing.CastDataVersion < 2 || existing.Cast.Count < availableCastCount)
                existing.Cast = await CacheCastImagesAsync(detail.Credits, token,
                    cancellationToken, detail.AggregateCredits);
            existing.CastDataVersion = 2;
        }

        existing.SourceData["Synopsis"] = SourceData.Verified(!string.IsNullOrWhiteSpace(existing.Overview));
        cancellationToken.ThrowIfCancellationRequested();
        if (persist && _repository.Merge([existing]))
            InvalidateMetadataCache();
        return existing;
    }

    /// <summary>
    /// Charge uniquement les résumés de saisons d'une série. Les épisodes
    /// sont chargés à la demande lorsqu'une saison est sélectionnée afin de
    /// garder l'ouverture de la fiche rapide.
    /// </summary>
    public async Task<IReadOnlyList<TmdbSeriesSeasonMetadata>> LoadSeriesSeasonsAsync(
        int seriesId, string? language = null,
        CancellationToken cancellationToken = default)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token) || seriesId <= 0)
            return [];

        var resolvedLanguage = ResolveLanguage(language);
        var detail = await GetAsync<TmdbTvDetail>(
            $"tv/{seriesId}?language={Uri.EscapeDataString(resolvedLanguage)}&append_to_response=seasons",
            token, cancellationToken);
        var verifiedSpecialEpisodeCount = await LoadSpecialEpisodeCountAsync(
            seriesId, resolvedLanguage, token, cancellationToken);
        var result = new List<TmdbSeriesSeasonMetadata>();
        foreach (var season in (detail.Seasons ?? [])
                     .Where(season => season.SeasonNumber >= 0)
                     .OrderBy(season => season.SeasonNumber))
        {
            var imageId = season.Id > 0
                ? season.Id
                : (seriesId * 1000) + season.SeasonNumber;
            var poster = await CacheImageAsync(season.PosterPath, "season", imageId,
                token, cancellationToken, verifyExisting: true);
            var generatedName = GeneratedSeasonName(season.SeasonNumber, resolvedLanguage);
            result.Add(new TmdbSeriesSeasonMetadata
            {
                SeriesTmdbId = seriesId,
                SeasonNumber = season.SeasonNumber,
                Name = FirstNonEmpty(season.Name, generatedName),
                SortTitle = FirstNonEmpty(season.Name, generatedName),
                HasGeneratedName = string.IsNullOrWhiteSpace(season.Name),
                Overview = season.Overview ?? string.Empty,
                AirDate = season.AirDate ?? string.Empty,
                EpisodeCount = season.SeasonNumber == 0 &&
                               verifiedSpecialEpisodeCount is int verifiedCount
                    ? verifiedCount
                    : season.EpisodeCount,
                PosterLocalPath = poster,
                SynchronizedPosterLocalPath = poster,
                PosterRemotePath = season.PosterPath,
                PosterSource = SeasonPosterSource.SeasonMetadata,
                IsPosterUserEdited = false,
                SourceData = new() { ["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(season.PosterPath)) with
                    { SynchronizationFailed = !string.IsNullOrWhiteSpace(season.PosterPath) && poster is null } }
            });
        }

        if (verifiedSpecialEpisodeCount is > 0 &&
            !result.Any(season => season.SeasonNumber == 0))
        {
            result.Add(new TmdbSeriesSeasonMetadata
            {
                SeriesTmdbId = seriesId,
                SeasonNumber = 0,
                Name = GeneratedSeasonName(0, resolvedLanguage),
                SortTitle = GeneratedSeasonName(0, resolvedLanguage),
                HasGeneratedName = true,
                EpisodeCount = verifiedSpecialEpisodeCount.Value
            });
        }

        return result;
    }

    /// <summary>
    /// Charge les épisodes d'une saison avec leurs images fixes, sans toucher
    /// au cache d'association des fichiers locaux.
    /// </summary>
    public async Task<IReadOnlyList<TmdbSeriesEpisodeMetadata>> LoadSeriesEpisodesAsync(
        int seriesId, int seasonNumber, string? language = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? localFiles = null, bool requireOfficialList = false)
    {
        if (seriesId <= 0 || seasonNumber < 0)
            return [];

        var resolvedLanguage = ResolveLanguage(language);
        if (!requireOfficialList && localFiles is { Count: > 0 })
        {
            var cached = LoadCachedMetadataSummariesForFiles(localFiles).Values
                .Where(entry => entry.SeriesTmdbId == seriesId &&
                    entry.SeasonNumber == seasonNumber &&
                    entry.EpisodeNumber is >= 0)
                .OrderBy(entry => entry.EpisodeNumber)
                .ToArray();
            if (cached.Length == localFiles.Distinct(
                    StringComparer.OrdinalIgnoreCase).Count() &&
                cached.All(entry => entry.EpisodeStillResolved))
            {
                return cached.Select(entry => new TmdbSeriesEpisodeMetadata
                {
                    SeriesTmdbId = seriesId,
                    SeasonNumber = seasonNumber,
                    EpisodeNumber = entry.EpisodeNumber!.Value,
                    TmdbId = entry.TmdbId,
                    Name = FirstNonEmpty(entry.SecondaryText,
                        resolvedLanguage.StartsWith("fr", StringComparison.OrdinalIgnoreCase)
                            ? $"Épisode {entry.EpisodeNumber}" : $"Episode {entry.EpisodeNumber}"),
                    Overview = entry.Overview,
                    AirDate = string.Empty,
                    RuntimeMinutes = entry.RuntimeMinutes,
                    StillLocalPath = entry.EpisodeStillLocalPath,
                    LocalFilePath = entry.FilePath
                }).ToArray();
            }
        }

        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token))
            return [];
        var detail = await GetAsync<TmdbTvSeasonDetail>(
            $"tv/{seriesId}/season/{seasonNumber}?language={Uri.EscapeDataString(resolvedLanguage)}",
            token, cancellationToken, allowMissingSource: true);
        // An official season can be absent while its local files remain
        // perfectly valid. The caller retains its complete local projection.
        if (detail is null) return [];
        // Les noms sont essentiels, les illustrations ne le sont pas. Écrire
        // avant le premier téléchargement d'image, même si l'utilisateur
        // quitte la saison pendant le chargement de ses miniatures.
        IReadOnlyDictionary<int, string> stills = new Dictionary<int, string>();
        IReadOnlySet<int> resolvedStills = new HashSet<int>();
        IReadOnlyDictionary<int, TmdbMediaMetadata> localByEpisode =
            new Dictionary<int, TmdbMediaMetadata>();
        if (localFiles is { Count: > 0 })
        {
            var persisted = LoadCachedMetadataSummariesForFiles(localFiles);
            localByEpisode = persisted.Values
                .Where(entry => entry.SeriesTmdbId == seriesId &&
                    entry.SeasonNumber == seasonNumber &&
                    entry.EpisodeNumber is >= 0)
                .GroupBy(entry => entry.EpisodeNumber!.Value)
                .ToDictionary(group => group.Key, group => group.First());
            await BackgroundTaskScheduler.Shared.Schedule("tmdb.episode-names",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                _ => PersistEpisodeNames(seriesId, seasonNumber, detail, localFiles),
                cancellationToken: cancellationToken);
            (stills, resolvedStills) = await CacheLocalEpisodeStillsAsync(
                detail, localByEpisode, token, cancellationToken);
            if (stills.Count > 0 || resolvedStills.Count > 0)
            {
                var names = new Dictionary<int, string>();
                await BackgroundTaskScheduler.Shared.Schedule("tmdb.episode-stills",
                    BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                    _ => _repository.UpdateEpisodeNames(seriesId,
                        seasonNumber, names, localFiles, stills, resolvedStills),
                    cancellationToken: cancellationToken);
                InvalidateMetadataCache();
            }
        }
        var result = new List<TmdbSeriesEpisodeMetadata>();
        foreach (var episode in (detail.Episodes ?? [])
                     .Where(episode => episode.EpisodeNumber >= 0)
                     .OrderBy(episode => episode.EpisodeNumber))
        {
            var imageId = episode.Id > 0
                ? episode.Id
                : (seriesId * 100000) + (seasonNumber * 1000) + episode.EpisodeNumber;
            var still = stills.TryGetValue(episode.EpisodeNumber, out var cachedStill)
                ? cachedStill
                : localByEpisode.TryGetValue(episode.EpisodeNumber, out var localEpisode)
                    ? localEpisode.EpisodeStillLocalPath
                    : null;
            result.Add(new TmdbSeriesEpisodeMetadata
            {
                SeriesTmdbId = seriesId,
                SeasonNumber = seasonNumber,
                EpisodeNumber = episode.EpisodeNumber,
                TmdbId = episode.Id,
                Name = FirstNonEmpty(episode.Name,
                    resolvedLanguage.StartsWith("fr", StringComparison.OrdinalIgnoreCase)
                        ? $"Épisode {episode.EpisodeNumber}"
                        : $"Episode {episode.EpisodeNumber}"),
                Overview = episode.Overview ?? string.Empty,
                AirDate = episode.AirDate ?? string.Empty,
                RuntimeMinutes = episode.Runtime > 0 ? episode.Runtime : null,
                StillLocalPath = still
            });
        }

        return result;
    }

    private async Task<(IReadOnlyDictionary<int, string> Paths, IReadOnlySet<int> Resolved)>
        CacheLocalEpisodeStillsAsync(TmdbTvSeasonDetail detail,
            IReadOnlyDictionary<int, TmdbMediaMetadata> localByEpisode,
            string token, CancellationToken cancellationToken)
    {
        var stills = new ConcurrentDictionary<int, string>();
        var resolved = new ConcurrentDictionary<int, byte>();
        var tasks = (detail.Episodes ?? [])
            .Where(episode => episode.EpisodeNumber >= 0 &&
                              localByEpisode.ContainsKey(episode.EpisodeNumber))
            .Select(async episode =>
            {
                if (string.IsNullOrWhiteSpace(episode.StillPath))
                {
                    resolved.TryAdd(episode.EpisodeNumber, 0);
                    return;
                }

                var existing = localByEpisode[episode.EpisodeNumber]
                    .EpisodeStillLocalPath;
                if (localByEpisode[episode.EpisodeNumber].EpisodeAssociationVersion >= 1 &&
                    localByEpisode[episode.EpisodeNumber].TmdbId == episode.Id &&
                    !string.IsNullOrWhiteSpace(existing) && LibraryThumbnailStore.IsImageReadable(existing))
                {
                    stills.TryAdd(episode.EpisodeNumber, existing);
                    resolved.TryAdd(episode.EpisodeNumber, 0);
                    return;
                }

                await _episodeStillImageLoadGate.WaitAsync(cancellationToken);
                try
                {
                    var imageId = episode.Id > 0
                        ? episode.Id
                        : (localByEpisode[episode.EpisodeNumber].SeriesTmdbId!.Value *
                           100000) +
                          (localByEpisode[episode.EpisodeNumber].SeasonNumber!.Value *
                           1000) + episode.EpisodeNumber;
                    var cachedPath = await CacheImageAsync(episode.StillPath,
                        "episode-still", imageId, token, cancellationToken, verifyExisting: true);
                    if (string.IsNullOrWhiteSpace(cachedPath))
                        return;
                    stills[episode.EpisodeNumber] = cachedPath;
                    resolved.TryAdd(episode.EpisodeNumber, 0);
                }
                finally
                {
                    _episodeStillImageLoadGate.Release();
                }
            });
        await Task.WhenAll(tasks);
        return (new Dictionary<int, string>(stills),
            new HashSet<int>(resolved.Keys));
    }

    private void PersistEpisodeNames(int seriesId, int seasonNumber,
        TmdbTvSeasonDetail detail, IEnumerable<string> files)
    {
        var names = (detail.Episodes ?? [])
            .Where(episode => episode.EpisodeNumber >= 0 &&
                !string.IsNullOrWhiteSpace(episode.Name))
            .GroupBy(episode => episode.EpisodeNumber)
            .ToDictionary(group => group.Key, group => group.First().Name!);
        _repository.UpdateEpisodeNames(seriesId, seasonNumber, names, files);
        InvalidateMetadataCache();
    }

    public async Task RepairEpisodeMetadataAsync(IReadOnlyCollection<string> files,
        string? language = null, CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token))
            throw new TmdbNotConfiguredException();
        var resolvedLanguage = ResolveLanguage(language);
        await SynchronizeEpisodeNamesAsync(files, resolvedLanguage,
            token, forceRefresh: false, cancellationToken, progress).ConfigureAwait(false);
        // Explicit targeted synchronization also knows the absent seasons,
        // without constructing them in the local library or downloading art.
        await EnsureRegularCollectionFactsAsync(LoadCachedMetadataSummariesForFiles(files).Values,
            resolvedLanguage, token, forceRefresh: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Une requête par saison, jamais par épisode; prépare aussi les images des fichiers locaux.</summary>
    private async Task<bool> SynchronizeEpisodeNamesAsync(
        IReadOnlyCollection<string> files, string language, string token,
        bool forceRefresh, CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        var completed = true;
        var episodes = LoadCachedMetadataSummariesForFiles(files).Values
            .Where(entry => entry.SeriesTmdbId is > 0 &&
                entry.SeasonNumber is >= 0 && entry.EpisodeNumber is >= 0);
        var seasons = episodes.GroupBy(entry =>
            (Series: entry.SeriesTmdbId!.Value, Season: entry.SeasonNumber!.Value)).ToArray();
        var processedSeasons = 0;
        BackgroundTaskScheduler.Shared.ReportParentStage("Épisodes", 0, seasons.Length, "saisons vérifiées");
        foreach (var season in seasons)
        {
            if (!forceRefresh && season.All(entry =>
                    entry.EpisodeAssociationVersion >= 1 &&
                    (SourceData.IsUnavailable(entry.SourceData, "Episode") ||
                    !string.IsNullOrWhiteSpace(entry.SecondaryText) &&
                    (entry.EpisodeStillResolved ||
                     !string.IsNullOrWhiteSpace(entry.EpisodeStillLocalPath) &&
                     LibraryThumbnailStore.IsImageReadable(entry.EpisodeStillLocalPath)))))
            {
                BackgroundTaskScheduler.Shared.ReportParentStage("Épisodes", ++processedSeasons, seasons.Length, "saisons vérifiées");
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var detail = await GetAsync<TmdbTvSeasonDetail>(
                    $"tv/{season.Key.Series}/season/{season.Key.Season}?language={Uri.EscapeDataString(language)}",
                    token, cancellationToken, allowMissingSource: true);
                var seasonEntries = season.ToArray();
                if (detail is null)
                {
                    _repository.UpdateExactEpisodeDetails(season.Key.Series, season.Key.Season,
                        new Dictionary<int, TmdbSeriesEpisodeMetadata>(), seasonEntries.Select(entry => entry.FilePath), new HashSet<int>());
                    BackgroundTaskScheduler.Shared.ReportParentStage("Épisodes", ++processedSeasons, seasons.Length, "saisons vérifiées");
                    continue;
                }
                var localByEpisode = seasonEntries
                    .Where(entry => entry.EpisodeNumber is >= 0)
                    .GroupBy(entry => entry.EpisodeNumber!.Value)
                    .ToDictionary(group => group.Key, group => group.First());
                var (stillPaths, resolvedStills) = await CacheLocalEpisodeStillsAsync(
                    detail, localByEpisode, token, cancellationToken);
                foreach (var episode in (detail.Episodes ?? []).Where(episode => localByEpisode.ContainsKey(episode.EpisodeNumber)))
                {
                    if (episode.Id <= 0) throw new JsonException("La réponse TMDB ne contient pas une identité d’épisode valide.");
                    episode.Overview = await ResolveOverviewFallbackAsync(episode.Overview, language, null,
                        async fallbackLanguage => (await GetAsync<TmdbEpisodeDetail>(
                            $"tv/{season.Key.Series}/season/{season.Key.Season}/episode/{episode.EpisodeNumber}?language={Uri.EscapeDataString(fallbackLanguage)}",
                            token, cancellationToken)).Overview, cancellationToken);
                }
                var exactDetails = (detail.Episodes ?? []).Where(episode => episode.EpisodeNumber >= 0)
                    .GroupBy(episode => episode.EpisodeNumber).ToDictionary(group => group.Key, group =>
                    {
                        var episode = group.First();
                        return new TmdbSeriesEpisodeMetadata
                        {
                            SeriesTmdbId = season.Key.Series, SeasonNumber = season.Key.Season,
                            EpisodeNumber = episode.EpisodeNumber, TmdbId = episode.Id,
                            Name = episode.Name ?? "", Overview = episode.Overview ?? "",
                            AirDate = episode.AirDate ?? "", RuntimeMinutes = episode.Runtime > 0 ? episode.Runtime : null,
                            StillLocalPath = stillPaths.GetValueOrDefault(episode.EpisodeNumber)
                        };
                    });
                _repository.UpdateExactEpisodeDetails(season.Key.Series, season.Key.Season, exactDetails,
                    seasonEntries.Select(entry => entry.FilePath), resolvedStills);
                InvalidateMetadataCache();
                progress?.Report($"Images d’épisodes — TMDB {season.Key.Series}, saison {season.Key.Season}");
            }
            catch (Exception exception) when (exception is HttpRequestException or
                                              JsonException or IOException ||
                                              exception is TaskCanceledException &&
                                              !cancellationToken.IsCancellationRequested)
            {
                // Une saison indisponible n'empêche pas de réparer les autres.
                completed = false;
                progress?.Report($"Titres non disponibles — TMDB {season.Key.Series}, " +
                    $"saison {season.Key.Season} : {exception.Message}");
                BackgroundTaskScheduler.Shared.WarnParentOperation("Certaines données d’épisodes nécessitent une nouvelle tentative.");
            }
            BackgroundTaskScheduler.Shared.ReportParentStage("Épisodes", ++processedSeasons, seasons.Length, "saisons vérifiées");
        }
        return completed;
    }

    // Keep a single task, checkpoint and report for a mixed library. Only the
    // per-file matching context changes; never retag the user's library.
    private const string MixedSeriesContext = "tmdb:series-in-mixed-library";

    private sealed record SyncMediaPlan(MediaLibraryData Library, MediaLibraryData Series,
        HashSet<string> SeriesFiles, bool Mixed)
    {
        public MediaLibraryData ForFile(string path) => SeriesFiles.Contains(path) ? Series : Library;
    }

    private SyncMediaPlan PlanMediaSync(MediaLibraryData library, IReadOnlyCollection<string> files,
        CancellationToken cancellationToken)
    {
        var series = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (LibraryMediaTypePolicy.ContentKinds(library.Type) != LibraryContentKinds.Mixed)
        {
            if (IsSeriesLibrary(library.Type)) series.UnionWith(files);
            return new(library, library, series, false);
        }

        var known = LoadCachedMetadataSummariesForFiles(files);
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = LibraryMediaTypePolicy.MetadataKind(known.GetValueOrDefault(path));
            // Trust an existing match over a misleading file name. A year or
            // a numbered sequel alone is never evidence of a TV episode.
            if (kind == LibraryMediaKind.Series || (kind == LibraryMediaKind.Unknown &&
                (EpisodePattern().IsMatch(Path.GetFileNameWithoutExtension(path).Replace('_', ' ')) ||
                 LocalEpisodeStructure.TryNumbers(path, out _, out _) ||
                 LocalEpisodeStructure.TrySeasonName(Path.GetFileName(Path.GetDirectoryName(path)), out _))))
                series.Add(path);
        }
        var tv = new MediaLibraryData
        {
            Name = library.Name, Type = MixedSeriesContext, Language = library.Language,
            CertificationCountry = library.CertificationCountry,
            ArtworkLanguagePreference = library.ArtworkLanguagePreference,
            UseOriginalTitles = library.UseOriginalTitles, Folders = library.Folders
        };
        return new(library, tv, series, true);
    }

    public async Task<TmdbSynchronizationReport> SynchronizeLibraryAsync(MediaLibraryData library,
        IReadOnlyCollection<string> files, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, bool forceRefresh = false,
        string? synchronizationKey = null, bool resumeRequested = false)
    {
        // Credits (names and roles) belong to the media. Their portraits and
        // individual profiles must not hold up catalog synchronization.
        var previousPortraitPolicy = _deferCastPortraitDownloads.Value;
        _deferCastPortraitDownloads.Value = true;
        using var portraitPolicy = new TargetedResponseScope(
            () => _deferCastPortraitDownloads.Value = previousPortraitPolicy);
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token))
            throw new TmdbNotConfiguredException();

        if (!LibraryMediaTypePolicy.SupportsTmdb(library.Type))
            return new TmdbSynchronizationReport(0, 0, 0, files.Count, 0,
                Inspected: files.Count);

        if ((LibraryMediaTypePolicy.ContentKinds(library.Type) & LibraryContentKinds.Series) != 0)
        {
            // Keep extras in the file index, but never use them to infer,
            // repair or update the parent series (including single-file scans).
            files = files.Where(file => !LocalEpisodeStructure.IsOtherFile(file)).ToArray();
            if (files.Count == 0) return new TmdbSynchronizationReport(0, 0, 0, 0, 0, Inspected: 0);
        }
        var excluded = TmdbMetadataStore.ExcludedMatchPaths();
        if (excluded.Count > 0)
        {
            files = files.Where(file => !excluded.Contains(file)).ToArray();
            if (files.Count == 0) return new TmdbSynchronizationReport(0, 0, 0, 0, 0, Inspected: 0);
        }
        var plan = PlanMediaSync(library, files, cancellationToken);
        var hasSeries = plan.SeriesFiles.Count > 0;
        if (hasSeries)
            _repository.ReconcileEpisodeFiles(plan.Series, plan.SeriesFiles, cancellationToken);

        var cache = new Dictionary<string, TmdbMediaMetadata>(
            LoadCachedMetadataForFiles(files),
            StringComparer.OrdinalIgnoreCase);
        // Capturer l'état avant toute réparation ou requête. Une fiche déjà
        // associée au début de la passe ne peut pas devenir une « nouvelle
        // correspondance » simplement parce qu'elle a été revérifiée.
        var initialMetadata = cache.ToDictionary(pair => pair.Key,
            pair => pair.Value.CreateSynchronizationSnapshot(),
            StringComparer.OrdinalIgnoreCase);
        var checkpoint = new TmdbSyncCheckpointStore(
            synchronizationKey ?? LibraryIndexStore.GetLibraryKey(library),
            library.Name);
        var signature = TmdbSyncCheckpointStore.Signature(files) +
            (plan.Mixed ? "|mixed-v1" : hasSeries ? "|exact-episode-v1" : "");
        var restored = checkpoint.Begin(signature, resumeRequested);
        var language = ResolveLanguage(library.Language);
        var sharedMovieMetadata = FuzeCatalogDatabase.LoadMovieCanonicalPaths(
            files.Where(file => !plan.SeriesFiles.Contains(file)));
        if (resumeRequested && !restored.ExistingRun && files.Count > 0 &&
            files.All(file => File.Exists(file) &&
                cache.TryGetValue(file, out var entry) &&
                entry.FileLastWriteTimeUtc == File.GetLastWriteTimeUtc(file) &&
                HasUsableFinalTmdbAssociation(plan.ForFile(file), file, entry)) &&
            (!hasSeries || cache.Values.Where(entry =>
                    entry.SeasonNumber is >= 0 && entry.EpisodeNumber is >= 0)
                .All(entry => !string.IsNullOrWhiteSpace(entry.SecondaryText))))
        {
            // Older interrupted runs had no checkpoint table. The persisted
            // associations and episode titles prove these stages finished;
            // recover that fact instead of repeating them after an upgrade.
            checkpoint.SetStage(TmdbSyncCheckpointStore.Metadata, "Completed",
                files.Count, files.Count);
            checkpoint.SetStage(TmdbSyncCheckpointStore.Episodes, "Completed");
            restored = new TmdbSyncCheckpointStore.Snapshot(restored.RunId,
                "Running", new Dictionary<string, string>
                {
                    [TmdbSyncCheckpointStore.Metadata] = "Completed",
                    [TmdbSyncCheckpointStore.Episodes] = "Completed"
                }, false);
            BackgroundSchedulerTrace.Event("SYNC_STAGE_RESTORED",
                $"run={restored.RunId} source=legacy_cache stages=metadata,episodes");
        }
        if (resumeRequested && restored.Status == "Completed" &&
            restored.Completed(TmdbSyncCheckpointStore.Thumbnails))
        {
            BackgroundSchedulerTrace.Event("SYNC_STAGE_RESTORED",
                $"run={restored.RunId} stage=all status=Completed");
            return new TmdbSynchronizationReport(0, files.Count, 0, 0, 0,
                Inspected: files.Count);
        }
        if (restored.Completed(TmdbSyncCheckpointStore.Metadata))
        {
            BackgroundSchedulerTrace.Event("SYNC_STAGE_RESTORED",
                $"run={restored.RunId} stage=metadata status=Completed");
            return await CompleteSynchronizationStagesAsync(plan, files,
                initialMetadata, [], files.Count, language,
                token, progress, cancellationToken, forceRefresh, checkpoint,
                restored);
        }
        checkpoint.SetStage(TmdbSyncCheckpointStore.Metadata, "Running", files.Count);
        var metadataStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (hasSeries && !plan.Mixed)
        {
            // Réparer d'abord les anciennes associations concurrentes. Ainsi
            // la sélection de la fiche canonique est déjà utilisée pour les
            // nouveaux épisodes et les problèmes signalés dans cette passe
            // ne peuvent plus être rattachés au parent fantôme.
            ReconcileDuplicateSeriesAssociations(library, files);
            cache = new Dictionary<string, TmdbMediaMetadata>(
                LoadCachedMetadataForFiles(files),
                StringComparer.OrdinalIgnoreCase);
        }
        var pendingWrites = new List<TmdbMediaMetadata>();
        var inspected = 0;
        var problems = new List<TmdbSynchronizationProblem>();
        // Tous les épisodes d'une même série partagent les détails de la
        // série, son affiche et sa distribution. Réutiliser le premier
        // résultat pendant ce passage évite de demander des centaines de fois
        // les mêmes crédits TMDB; les noms d'épisodes détaillés restent
        // disponibles via le chargement ciblé d'une saison dans Fuse.
        var seriesMetadataCache = new Dictionary<string, TmdbMediaMetadata>(
            StringComparer.OrdinalIgnoreCase);
        var reusedSeriesIds = new HashSet<int>();
        // Une distribution est partagée par la série. Garder exactement un
        // exemplaire avec les images de profils lors de la reconstruction des
        // entrées d'épisodes évite à la fois de la perdre et de la dupliquer
        // dans chaque payload local.
        var seriesCastSeeded = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        // Une association manuelle est portée par la portée persistante du
        // dossier de série, pas par le texte du nom local. Lorsqu'un nouveau
        // fichier apparaît sous ce même dossier, réutiliser cette fiche évite
        // de recréer une seconde série non associée simplement parce que le
        // nom Windows (« Opération Spéciale Lioness ») diffère du titre TMDB
        // (« Lioness »).
        var associationLookupEntries = hasSeries
            ? LoadCachedMetadata().Values
            : cache.Values;
        var associatedSeriesTemplatesByScope = hasSeries
            ? BuildAssociatedSeriesTemplatesByScope(associationLookupEntries,
                plan.Series)
            : new Dictionary<string, TmdbMediaMetadata>(
                StringComparer.OrdinalIgnoreCase);
        if (hasSeries)
        {
            // Une synchronisation explicite doit aussi actualiser les fiches
            // déjà présentes, même si leurs fichiers n'ont pas changé. La
            // vérification ciblée de la route Saison 0 reste beaucoup plus
            // légère qu'une reconstruction complète de chaque épisode.
            var relevantScopes = plan.SeriesFiles
                .Select(file => GetSeriesAssociationScope(plan.Series, file))
                .Where(scope => !string.IsNullOrWhiteSpace(scope))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seriesRows = cache.Values.Where(row => plan.SeriesFiles.Contains(row.FilePath)).ToArray();
            var relevantSeriesIds = seriesRows
                .Select(GetAssociatedSeriesId)
                .Concat(associatedSeriesTemplatesByScope
                    .Where(pair => relevantScopes.Contains(pair.Key))
                    .Select(pair => GetAssociatedSeriesId(pair.Value)))
                .Where(seriesId => seriesId > 0)
                .Distinct()
                .ToArray();
            foreach (var relevantSeriesId in relevantSeriesIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Les fiches épisode peuvent être réutilisées comme modèle
                // pour toute la série. Si ce modèle date d'avant le champ
                // SeriesOverview, le clonage seul ne le remplira jamais.
                // Charger le synopsis de la fiche TV une seule fois par série
                // et le propager aux épisodes déjà associés avant le clonage.
                var seriesEntries = seriesRows.Where(entry =>
                    GetAssociatedSeriesId(entry) == relevantSeriesId).ToArray();
                var seriesTemplatePairs = associatedSeriesTemplatesByScope
                    .Where(pair => GetAssociatedSeriesId(pair.Value) ==
                                   relevantSeriesId).ToArray();
                var seriesTemplates = seriesTemplatePairs
                    .Select(pair => pair.Value).ToArray();

                // Les épisodes clonés ne portent pas chacun les centaines de
                // crédits agrégés d'une série. Une ancienne reconstruction
                // pouvait toutefois retirer aussi le seul exemplaire conservé
                // tout en gardant CastDataVersion=2. Réhydrater une seule fois
                // les crédits manquants depuis TMDB, puis les réutiliser comme
                // modèle de la portée locale.
                var castSource = seriesEntries.Concat(seriesTemplates)
                    .Where(entry => entry.Cast is { Count: > 0 })
                    .OrderByDescending(entry => entry.CastDataVersion)
                    .ThenByDescending(entry => entry.Cast.Count)
                    .FirstOrDefault();
                var castMembers = castSource?.Cast ?? [];
                var castDataVersion = castSource?.CastDataVersion ?? 0;
                // Une synchronisation forcée actualise les crédits déjà
                // présents; une synchronisation ordinaire ne contacte TMDB
                // pour ce champ que si aucun exemplaire valide n'existe. En
                // cas d'échec réseau, le meilleur cache local reste utilisable.
                if (forceRefresh || castSource is null ||
                    castSource.CastDataVersion < 2)
                {
                    try
                    {
                        var refreshedCast = await LoadSeriesCastAsync(
                            relevantSeriesId, language, token, cancellationToken);
                        if (refreshedCast.Count > 0)
                        {
                            castMembers = refreshedCast;
                            castDataVersion = 3;
                        }
                    }
                    catch (Exception exception) when (
                        !cancellationToken.IsCancellationRequested &&
                        exception is (HttpRequestException or JsonException or
                            IOException or TaskCanceledException))
                    {
                        // L'association locale reste utilisable si TMDB est
                        // momentanément indisponible. Le prochain passage
                        // pourra retenter l'hydratation des crédits.
                    }
                }

                if (castMembers.Count > 0)
                {
                    // Garder un exemplaire par dossier local. Cela couvre une
                    // même série TMDB présente dans plusieurs médiathèques ou
                    // dossiers sans dupliquer les centaines de portraits sur
                    // chaque épisode, et élimine les anciens exemplaires qui
                    // pourraient autrement masquer la liste actualisée.
                    var entryScopes = seriesEntries.Select(entry =>
                            !string.IsNullOrWhiteSpace(entry.AssociationScope)
                                ? NormalizePathScope(entry.AssociationScope)
                                : GetSeriesAssociationScope(plan.Series,
                                    entry.FilePath))
                        .Where(scope => !string.IsNullOrWhiteSpace(scope));
                    var castScopes = entryScopes
                        .Concat(seriesTemplatePairs.Select(pair => pair.Key))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

                    foreach (var scope in castScopes)
                    {
                        var scopedEntries = seriesEntries.Where(entry =>
                        {
                            var entryScope = !string.IsNullOrWhiteSpace(
                                entry.AssociationScope)
                                ? NormalizePathScope(entry.AssociationScope)
                                : GetSeriesAssociationScope(plan.Series,
                                    entry.FilePath);
                            return string.Equals(entryScope, scope,
                                StringComparison.OrdinalIgnoreCase);
                        }).ToArray();
                        var activeCastEntry = scopedEntries.FirstOrDefault(entry =>
                            entry.Cast is { Count: > 0 } &&
                            entry.CastDataVersion >= castDataVersion) ??
                            scopedEntries.FirstOrDefault();
                        if (activeCastEntry is not null)
                        {
                            if (activeCastEntry.CastDataVersion < castDataVersion ||
                                !AreCastMembersEquivalent(activeCastEntry.Cast,
                                    castMembers))
                            {
                                activeCastEntry.Cast = [.. castMembers];
                                activeCastEntry.CastDataVersion = castDataVersion;
                                activeCastEntry.MetadataSchemaVersion =
                                    CurrentMetadataSchemaVersion;
                                pendingWrites.Add(activeCastEntry);
                            }

                            foreach (var obsoleteCastEntry in scopedEntries.Where(
                                         entry => !ReferenceEquals(entry,
                                             activeCastEntry) &&
                                             entry.Cast.Count > 0))
                            {
                                obsoleteCastEntry.Cast = [];
                                pendingWrites.Add(obsoleteCastEntry);
                            }
                        }

                        var template = seriesTemplatePairs.FirstOrDefault(pair =>
                            string.Equals(pair.Key, scope,
                                StringComparison.OrdinalIgnoreCase)).Value;
                        if (template is not null &&
                            (template.CastDataVersion < castDataVersion ||
                             !AreCastMembersEquivalent(template.Cast,
                                 castMembers)))
                        {
                            template.Cast = [.. castMembers];
                            template.CastDataVersion = castDataVersion;
                            template.MetadataSchemaVersion =
                                CurrentMetadataSchemaVersion;
                        }
                    }
                }

                if (seriesEntries.Concat(seriesTemplates).Any(entry =>
                        !entry.SeriesOverviewLoaded ||
                        string.IsNullOrWhiteSpace(entry.SeriesOverview)))
                {
                    var seriesOverview = await LoadSeriesOverviewAsync(
                        relevantSeriesId, language, token, cancellationToken);
                    if (seriesOverview is not null)
                    {
                        foreach (var template in seriesTemplates)
                            ApplySeriesOverview(template, seriesOverview);
                        foreach (var entry in seriesEntries)
                        {
                            if (ApplySeriesOverview(entry, seriesOverview))
                                pendingWrites.Add(entry);
                        }
                    }
                }

                // Le statut peut changer sur TMDB même si les fichiers et
                // leur association restent identiques. Le relire une fois par
                // série à chaque synchronisation explicite, puis propager la
                // valeur aux épisodes et modèles locaux avant le clonage.
                var seriesStatus = await LoadSeriesStatusAsync(
                    relevantSeriesId, language, token, cancellationToken);
                if (!string.IsNullOrWhiteSpace(seriesStatus))
                {
                    foreach (var template in seriesTemplates)
                    {
                        template.SeriesStatus = seriesStatus;
                        template.SeriesStatusLoaded = true;
                        template.MetadataSchemaVersion =
                            CurrentMetadataSchemaVersion;
                    }

                    foreach (var entry in seriesEntries)
                    {
                        if (entry.SeriesStatusLoaded && string.Equals(
                                entry.SeriesStatus, seriesStatus,
                                StringComparison.Ordinal) &&
                            entry.MetadataSchemaVersion >=
                            CurrentMetadataSchemaVersion)
                            continue;

                        entry.SeriesStatus = seriesStatus;
                        entry.SeriesStatusLoaded = true;
                        entry.MetadataSchemaVersion =
                            CurrentMetadataSchemaVersion;
                        pendingWrites.Add(entry);
                    }
                }

                var verifiedCount = await LoadSpecialEpisodeCountAsync(
                    relevantSeriesId, language, token, cancellationToken);
                if (verifiedCount is not int specialCount)
                    continue;

                SaveVerifiedSpecialEpisodeCount(relevantSeriesId,
                    library.Language, specialCount);

                foreach (var template in associatedSeriesTemplatesByScope.Values
                             .Where(template =>
                                 GetAssociatedSeriesId(template) == relevantSeriesId))
                {
                    template.SpecialEpisodeCount = specialCount;
                    template.SpecialEpisodeCountLoaded = true;
                }

                foreach (var entry in seriesRows.Where(entry =>
                             GetAssociatedSeriesId(entry) == relevantSeriesId))
                {
                    if (entry.SpecialEpisodeCount == specialCount &&
                        entry.SpecialEpisodeCountLoaded)
                        continue;
                    entry.SpecialEpisodeCount = specialCount;
                    entry.SpecialEpisodeCountLoaded = true;
                    pendingWrites.Add(entry);
                }
            }
        }

        try
        {
            var verifiedFiles = 0;
            foreach (var file in files)
            {
                await BackgroundTaskScheduler.Shared.WaitForPlaybackBudgetAsync(cancellationToken,
                    BackgroundWorkPriority.UserSynchronization).ConfigureAwait(false);
                var fileLibrary = plan.ForFile(file);
                var seriesContext = plan.SeriesFiles.Contains(file);
                BackgroundTaskScheduler.Shared.ReportParentStage("Vérification", verifiedFiles++, files.Count);
                if (!File.Exists(file))
                {
                    problems.Add(CreateSynchronizationProblem(fileLibrary, file, null,
                        "Fichier introuvable", "Le fichier n’existe plus à cet emplacement."));
                    continue;
                }

                inspected++;

                if (sharedMovieMetadata.TryGetValue(file, out var canonicalPath) &&
                    !string.Equals(canonicalPath, file,
                        StringComparison.OrdinalIgnoreCase))
                {
                    // The physical version retains its own Media ID,
                    // progress and tracks. Its work's common TMDB data is
                    // read from the canonical file at presentation time.
                    progress?.Report($"Version partagée — {Path.GetFileName(file)}");
                    continue;
                }

                // Une synchronisation explicite doit montrer que chaque
                // entrée a réellement été vérifiée, même lorsque son cache
                // est encore valide. Auparavant, l'interface retirait ces
                // chemins avant d'appeler le service et affichait donc « déjà
                // à jour » sans repasser par cette validation locale.
                progress?.Report($"Vérification — {Path.GetFileName(file)}");
                var fileTimestamp = File.GetLastWriteTimeUtc(file);
                if (plan.Mixed && cache.TryGetValue(file, out var pinned) &&
                    pinned.IsManualAssociation && HasUsableTmdbAssociation(pinned))
                    continue;
                var persistedSeriesScope = seriesContext
                    ? GetSeriesAssociationScope(fileLibrary, file)
                    : string.Empty;
                var hasAssociatedScopeTemplate = seriesContext &&
                    !string.IsNullOrWhiteSpace(persistedSeriesScope) &&
                    associatedSeriesTemplatesByScope.ContainsKey(
                        persistedSeriesScope);
                var cachedSeriesNeedsScopeRepair = hasAssociatedScopeTemplate &&
                    cache.TryGetValue(file, out var cachedSeriesEntry) &&
                    GetAssociatedSeriesId(cachedSeriesEntry) !=
                    GetAssociatedSeriesId(associatedSeriesTemplatesByScope[
                        persistedSeriesScope]);
                if (cache.TryGetValue(file, out var existing) &&
                    !forceRefresh &&
                    // Les anciennes fiches de séries (et les fiches créées
                    // avant l'utilisation de `aggregate_credits`) ne sont
                    // pas réellement à jour, même si leur horodatage local
                    // n'a pas changé. Les traiter à nouveau corrige le
                    // compteur « déjà à jour » et complète la distribution.
                    !(seriesContext && existing.CastDataVersion < 2) &&
                    // Les anciennes fiches d'épisodes ne conservaient pas le
                    // synopsis parent séparément. Les resynchroniser une fois
                    // l'enregistre sans réutiliser leur synopsis d'épisode
                    // sur la fiche de série.
                    !(seriesContext && !existing.SeriesOverviewLoaded) &&
                    // Le statut global TMDB n'était pas conservé par les
                    // anciennes versions. Le récupérer une fois lors d'une
                    // synchronisation permet de compléter les fiches déjà
                    // associées sans demander à l'interface de deviner l'état.
                    !(seriesContext &&
                      (string.Equals(existing.MediaType, "tv",
                           StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(existing.MediaType, "episode",
                           StringComparison.OrdinalIgnoreCase) ||
                       existing.SeriesTmdbId is > 0) &&
                      !existing.SeriesStatusLoaded) &&
                    // Une ancienne association peut avoir mémorisé un
                    // synopsis vide. La repasser par TMDB permet de récupérer
                    // une traduction devenue disponible sans resynchroniser
                    // manuellement chaque fichier.
                    !(existing.TmdbId > 0 && string.IsNullOrWhiteSpace(
                        existing.Overview)) &&
                    existing.FileLastWriteTimeUtc == fileTimestamp &&
                    !string.IsNullOrWhiteSpace(existing.DisplayTitle) &&
                    IsCachedMetadataCompatibleWithFile(fileLibrary, file, existing) &&
                    existing.MetadataSchemaVersion >= CurrentMetadataSchemaVersion &&
                    !(string.Equals(existing.MediaType, "movie",
                        StringComparison.OrdinalIgnoreCase) && !existing.MovieCollectionLoaded) &&
                     !(seriesContext &&
                       (string.Equals(existing.MediaType, "tv",
                            StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(existing.MediaType, "episode",
                           StringComparison.OrdinalIgnoreCase) ||
                       existing.SeriesTmdbId is > 0) &&
                       !existing.SpecialEpisodeCountLoaded) &&
                     !cachedSeriesNeedsScopeRepair &&
                     HasUsableTmdbAssociation(existing))
                {
                    if (seriesContext && GetAssociatedSeriesId(existing) is var cachedSeriesId && cachedSeriesId > 0)
                        reusedSeriesIds.Add(cachedSeriesId);
                    if (seriesContext && string.IsNullOrWhiteSpace(existing.AssociationScope))
                    {
                        // Migrer silencieusement les anciennes entrées vers
                        // une portée locale. Cela ne change ni l'identifiant
                        // TMDB ni les métadonnées; cela verrouille seulement
                        // l'association contre les futures collisions de
                        // cache entre deux dossiers de séries.
                        var legacyScope = GetSeriesAssociationScope(fileLibrary, file);
                        if (!string.IsNullOrWhiteSpace(legacyScope))
                        {
                            existing.AssociationScope = legacyScope;
                            cache[file] = existing;
                            pendingWrites.Add(existing);
                        }
                    }
                    continue;
                }

                progress?.Report(Path.GetFileName(file));
                try
                {
                    var parsed = seriesContext ? ParseFileName(fileLibrary, file) : null;
                    var hadIncompatibleAssociation = seriesContext &&
                        cache.TryGetValue(file, out var previousAssociation) &&
                        !IsCachedMetadataCompatibleWithFile(fileLibrary, file,
                            previousAssociation);
                    // La requête TMDB seule n'est pas une portée suffisante:
                    // deux dossiers locaux peuvent produire un titre identique
                    // ou presque identique. Inclure l'identité du dossier de la
                    // série empêche qu'une fiche (et surtout ses images) soit
                    // clonée dans une autre série pendant la même passe.
                    var seriesScope = seriesContext && parsed is not null
                        ? GetSeriesAssociationScope(fileLibrary, file)
                        : string.Empty;
                    var seriesCacheKey = seriesContext && parsed is not null &&
                                         !string.IsNullOrWhiteSpace(parsed.Query)
                        ? BuildSeriesCacheKey(parsed.Query, seriesScope)
                        : string.Empty;
                    TmdbMediaMetadata? metadata = null;
                    var reusedSeriesTemplate = false;
                    var movieNeedsConfirmation = false;
                    if (hasAssociatedScopeTemplate &&
                        associatedSeriesTemplatesByScope.TryGetValue(
                            seriesScope, out var scopedSeriesTemplate))
                    {
                        // La portée du dossier local est l'identité stable de
                        // la série. Elle prime sur le nom extrait du chemin et
                        // rattache les nouveaux épisodes à l'association TMDB
                        // déjà validée, sans créer un parent parallèle.
                        metadata = CloneCachedSeriesEpisode(
                            scopedSeriesTemplate, file, parsed!,
                            includeCast: !string.IsNullOrWhiteSpace(seriesScope) &&
                                !seriesCastSeeded.Contains(seriesScope));
                        reusedSeriesTemplate = true;
                        if (metadata.Cast.Count > 0 &&
                            !string.IsNullOrWhiteSpace(seriesScope))
                            seriesCastSeeded.Add(seriesScope);
                        var reusedSeriesId = GetAssociatedSeriesId(
                            scopedSeriesTemplate);
                        if (reusedSeriesId > 0)
                            reusedSeriesIds.Add(reusedSeriesId);
                        if (!string.IsNullOrWhiteSpace(seriesCacheKey))
                            seriesMetadataCache[seriesCacheKey] = metadata;
                    }
                    else if (!string.IsNullOrWhiteSpace(seriesCacheKey) &&
                        seriesMetadataCache.TryGetValue(seriesCacheKey, out var seriesTemplate))
                    {
                        var castKey = !string.IsNullOrWhiteSpace(seriesScope)
                            ? seriesScope : seriesCacheKey;
                        metadata = CloneCachedSeriesEpisode(seriesTemplate, file,
                            parsed!, includeCast: !seriesCastSeeded.Contains(castKey));
                        if (GetAssociatedSeriesId(seriesTemplate) is var cachedSeriesId && cachedSeriesId > 0)
                            reusedSeriesIds.Add(cachedSeriesId);
                        reusedSeriesTemplate = true;
                        if (metadata.Cast.Count > 0)
                            seriesCastSeeded.Add(castKey);
                    }
                    else
                    {
                        if (!seriesContext && existing?.TmdbId > 0 &&
                            string.Equals(existing.MediaType, "movie",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            // Rafraîchir la fiche déjà associée par son ID,
                            // pas par une nouvelle recherche sur un nom de
                            // fichier ambigu (« Thor 1 », par exemple).
                            // Modifier l'association TMDB reste la seule
                            // action qui choisit un autre ID pour ce fichier.
                            metadata = await MatchMovieAsync(
                                ParseMovieFileName(file), file, language,
                                token, cancellationToken,
                                new TmdbSearchResult { Id = existing.TmdbId });
                            if (metadata is not null)
                            {
                                metadata.IsManualAssociation =
                                    existing.IsManualAssociation;
                                metadata.UserEditedFields = existing.UserEditedFields;
                            }
                        }
                        else
                        {
                            metadata = await MatchFileAsync(fileLibrary, file,
                                language, token, cancellationToken,
                                // Une seule fiche par série télécharge la
                                // distribution; les épisodes suivants réutilisent
                                // le résultat sans dupliquer les centaines d'images
                                // d'acteurs dans le cache.
                                includeCastImages: !seriesContext ||
                                    !seriesMetadataCache.ContainsKey(seriesCacheKey),
                                onMovieConfirmationRequired: () => movieNeedsConfirmation = true);
                        }
                        if (metadata is not null && !string.IsNullOrWhiteSpace(seriesCacheKey))
                            seriesMetadataCache[seriesCacheKey] = metadata;
                        if (metadata?.Cast is { Count: > 0 })
                            seriesCastSeeded.Add(!string.IsNullOrWhiteSpace(seriesScope)
                                ? seriesScope : seriesCacheKey);
                    }
                    if (metadata is null)
                    {
                        var hadPreviousAssociation = cache.TryGetValue(file,
                            out var previousMetadata) &&
                            HasUsableTmdbAssociation(previousMetadata);
                        if (hadPreviousAssociation && !hadIncompatibleAssociation)
                        {
                            // L'ancienne fiche reste la source de vérité si
                            // une vérification TMDB ponctuelle ne renvoie rien.
                            // Elle est donc toujours valide au terme de cette
                            // synchronisation et ne doit pas devenir un faux
                            // problème « sans correspondance ».
                            continue;
                        }

                        problems.Add(CreateSynchronizationProblem(fileLibrary, file, parsed,
                            movieNeedsConfirmation ? "Association TMDB à confirmer" : hadIncompatibleAssociation
                                ? "Association incorrecte"
                                : hadPreviousAssociation || !seriesContext
                                    ? "Métadonnées impossibles à charger"
                                    : "Sans correspondance TMDB",
                            movieNeedsConfirmation
                                ? "Vérifiez les candidats dans Modifier l’association TMDB et confirmez le bon film."
                                : hadIncompatibleAssociation
                                ? "L’association précédente ne correspond plus au dossier local."
                                : hadPreviousAssociation
                                    ? "L’association existante n’a pas pu être revérifiée."
                                    : "Aucune fiche TMDB exploitable n’a été trouvée pour ce fichier."));
                        continue;
                    }

                    metadata.FilePath = file;
                    metadata.AssociationScope = seriesScope;
                    metadata.FileLastWriteTimeUtc = fileTimestamp;
                    metadata.MatchedUtc = DateTime.UtcNow;
                    cache[file] = metadata;
                    pendingWrites.Add(metadata);
                    if (pendingWrites.Count >= 25)
                    {
                        _repository.Merge(pendingWrites);
                        pendingWrites.Clear();
                    }
                    // Une cadence modérée protège le quota de l'utilisateur et ne
                    // monopolise pas la connexion pendant la lecture d'un média.
                    // Les épisodes clonés depuis le même résultat ne font pas
                    // de requête réseau et ne doivent pas ralentir la passe.
                    if (!reusedSeriesTemplate)
                        await Task.Delay(180, cancellationToken);
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Un délai d'attente HTTP sur un seul fichier ne doit pas
                    // annuler toute une médiathèque. Les correspondances déjà
                    // obtenues seront conservées et le fichier sera signalé comme
                    // échoué dans le rapport final.
                    problems.Add(CreateSynchronizationProblem(fileLibrary, file,
                        seriesContext ? ParseFileName(fileLibrary, file) : null,
                        "Métadonnées impossibles à charger",
                        "La requête TMDB a dépassé le délai d’attente."));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (HttpRequestException exception) when (exception.StatusCode is
                       HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException or
                                                  JsonException or IOException or UnauthorizedAccessException)
                {
                    problems.Add(CreateSynchronizationProblem(fileLibrary, file,
                        seriesContext ? ParseFileName(fileLibrary, file) : null,
                        "Métadonnées impossibles à charger", exception.Message));
                }
            }

            // Le rattachement par portée réutilise volontairement la fiche TV
            // locale pour éviter un doublon. Recharger ensuite les résumés de
            // saisons de cette fiche garantit que les nouvelles saisons sont
            // également présentes dans le cache TMDB, même si aucun nouveau
            // fichier n'a eu besoin d'une recherche par titre.
            foreach (var reusedSeriesId in reusedSeriesIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var refreshedSeasons = await LoadSeriesSeasonsAsync(
                        reusedSeriesId, library.Language, cancellationToken);
                    if (refreshedSeasons.Count > 0)
                        _repository.SaveSeriesSeasons(reusedSeriesId,
                            library.Language, refreshedSeasons);
                }
                catch (Exception exception) when (exception is HttpRequestException or
                                                  JsonException or IOException or
                                                  TaskCanceledException)
                {
                    // L'association locale reste valide hors connexion; les
                    // résumés seront rafraîchis à la prochaine synchronisation.
                }
            }
        }
        finally
        {
            // Le cache doit être publié même si un fichier provoque une erreur
            // imprévue. Sinon une longue médiathèque peut terminer sans afficher
            // aucune des correspondances déjà récupérées.
            if (pendingWrites.Count > 0)
                _repository.Merge(pendingWrites);
            InvalidateMetadataCache();
            if (hasSeries && !plan.Mixed)
                ReconcileDuplicateSeriesAssociations(library, files);
            InvalidateMetadataCache();
        }

        checkpoint.SetStage(TmdbSyncCheckpointStore.Metadata, "Completed",
            files.Count, inspected);
        BackgroundSchedulerTrace.Event("CATALOG_METADATA_TIMING",
            $"run={restored.RunId} files={inspected} elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(metadataStarted).TotalMilliseconds:F0}");
        BackgroundTaskScheduler.Shared.ReportParentStage("Vérification", files.Count, files.Count);
        return await CompleteSynchronizationStagesAsync(plan, files,
            initialMetadata, problems, inspected, language,
            token, progress, cancellationToken, forceRefresh, checkpoint,
            restored);
    }

    private async Task<TmdbSynchronizationReport> CompleteSynchronizationStagesAsync(
        SyncMediaPlan plan, IReadOnlyCollection<string> files,
        IReadOnlyDictionary<string, TmdbMediaMetadata> initialMetadata,
        IReadOnlyCollection<TmdbSynchronizationProblem> problems, int inspected,
        string language, string token,
        IProgress<string>? progress, CancellationToken cancellationToken,
        bool forceRefresh, TmdbSyncCheckpointStore checkpoint,
        TmdbSyncCheckpointStore.Snapshot restored)
    {

        // Les modèles de série évitent les requêtes N+1, mais ne contiennent
        // pas les noms des autres épisodes. Compléter chaque saison en bloc
        // APRÈS leur publication, sans dépendre de l'ouverture d'une fiche.
        var seriesContext = plan.SeriesFiles.Count > 0;
        var episodeComplete = !seriesContext ||
            restored.Completed(TmdbSyncCheckpointStore.Episodes);
        if (seriesContext && !restored.Completed(TmdbSyncCheckpointStore.Episodes))
        {
            checkpoint.SetStage(TmdbSyncCheckpointStore.Episodes, "Running");
            var episodeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var episodeSuccess = await SynchronizeEpisodeNamesAsync(plan.SeriesFiles, language, token,
                    forceRefresh, cancellationToken, progress);
                episodeComplete = episodeSuccess;
                checkpoint.SetStage(TmdbSyncCheckpointStore.Episodes,
                    episodeSuccess ? "Completed" : "Failed",
                    errors: episodeSuccess ? 0 : 1);
            }
            catch (Exception exception) when (exception is HttpRequestException or
                                              JsonException or IOException ||
                                              exception is TaskCanceledException &&
                                              !cancellationToken.IsCancellationRequested)
            {
                episodeComplete = false;
                progress?.Report($"Noms d'épisodes non actualisés : {exception.Message}");
                checkpoint.SetStage(TmdbSyncCheckpointStore.Episodes, "Failed", errors: 1);
            }
            finally
            {
                BackgroundSchedulerTrace.Event("CATALOG_EPISODE_TIMING",
                    $"run={restored.RunId} completed={episodeComplete} elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(episodeStarted).TotalMilliseconds:F0}");
            }
        }
        else if (!seriesContext)
            checkpoint.SetStage(TmdbSyncCheckpointStore.Episodes, "Completed");
        else
            BackgroundSchedulerTrace.Event("SYNC_STAGE_RESTORED",
                $"run={restored.RunId} stage=episodes status=Completed");

        // Le rapport publié décrit l'état persistant final, après toutes les
        // écritures et la réconciliation des séries. Les échecs temporaires
        // et les compteurs accumulés pendant les étapes intermédiaires ne
        // peuvent donc plus produire une correspondance ou un problème fantôme.
        var excludedAtCompletion = TmdbMetadataStore.ExcludedMatchPaths();
        var finalFiles = files
            .Where(file => !string.IsNullOrWhiteSpace(file) && !excludedAtCompletion.Contains(file))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var finalMetadata = LoadCachedMetadataForFiles(finalFiles);
        await EnsureRegularCollectionFactsAsync(finalMetadata.Values, language, token,
            forceRefresh, cancellationToken).ConfigureAwait(false);
        var finalProblems = new List<TmdbSynchronizationProblem>();
        var matched = 0;
        var cached = 0;
        var modified = 0;
        foreach (var file in finalFiles)
        {
            var library = plan.ForFile(file);
            var exists = File.Exists(file);
            finalMetadata.TryGetValue(file, out var metadata);
            if (!exists || !HasUsableFinalTmdbAssociation(library, file, metadata))
            {
                var reported = problems.LastOrDefault(problem =>
                    string.Equals(problem.FilePath, file,
                        StringComparison.OrdinalIgnoreCase));
                finalProblems.Add(reported ?? CreateSynchronizationProblem(
                    library, file,
                    plan.SeriesFiles.Contains(file) ? ParseFileName(library, file) : null,
                    exists ? "Sans correspondance TMDB" : "Fichier introuvable",
                    exists
                        ? "Aucune association TMDB valide n'est enregistrée pour ce fichier."
                        : "Le fichier n'existe plus à cet emplacement."));
                continue;
            }

            initialMetadata.TryGetValue(file, out var initial);
            if (!HasUsableFinalTmdbAssociation(library, file, initial))
            {
                matched++;
                continue;
            }

            var changed = initial!.FileLastWriteTimeUtc !=
                          metadata!.FileLastWriteTimeUtc ||
                          HasMeaningfulMetadataChange(initial, metadata);
            if (changed)
                modified++;
            else
                cached++;
        }

        var unmatched = finalProblems.Count(problem =>
            problem.ProblemType.Contains("sans correspondance",
                StringComparison.OrdinalIgnoreCase));
        var failed = finalProblems.Count - unmatched;
        if (!restored.Completed(TmdbSyncCheckpointStore.Thumbnails))
        {
            checkpoint.SetStage(TmdbSyncCheckpointStore.Thumbnails, "Running");
            var thumbnailStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            progress?.Report("Préparation des miniatures…");
            await BackgroundTaskScheduler.Shared.Schedule("worker.sync-thumbnails",
                BackgroundWorkPriority.UserSynchronization, BackgroundResource.Image,
                thumbnailToken => LibraryThumbnailStore.PrepareMetadata(finalMetadata.Values,
                    cancellationToken: thumbnailToken, includeProfiles: false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            checkpoint.SetStage(TmdbSyncCheckpointStore.Thumbnails, "Completed");
            BackgroundSchedulerTrace.Event("CATALOG_THUMBNAIL_TIMING",
                $"run={restored.RunId} elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(thumbnailStarted).TotalMilliseconds:F0}");
        }
        checkpoint.SetStage(TmdbSyncCheckpointStore.Finalize,
            episodeComplete ? "Completed" : "Failed", finalFiles.Length,
            finalFiles.Length, episodeComplete ? 0 : 1);
        return new TmdbSynchronizationReport(matched, cached, unmatched, 0,
            failed, inspected, Modified: modified, Problems: finalProblems.ToArray());
    }

    internal async Task<bool> SynchronizeActorProfilesAsync(string libraryKey,
        string libraryName, string? libraryLanguage, IReadOnlyCollection<string> files,
        Func<CancellationToken, Task> waitForCatalog, CancellationToken cancellationToken)
    {
        await waitForCatalog(cancellationToken).ConfigureAwait(false);
        if (CacheProfileService.Current.ActorPreloadDepth == 0) return true;
        if (string.IsNullOrWhiteSpace(_credentials.LoadToken()))
            throw new TmdbNotConfiguredException();

        var language = ResolveLanguage(libraryLanguage);
        var entries = LoadCachedMetadataForFiles(files).Values.ToList();
        // Targeted synchronization may only include the new episodes, while
        // the shared cast is stored on a different episode of the same series.
        var missingCastSeries = entries.GroupBy(GetAssociatedSeriesId)
            .Where(group => group.Key > 0 && !group.Any(entry => entry.Cast is { Count: > 0 }))
            .Select(group => group.Key).ToArray();
        foreach (var seriesId in missingCastSeries)
        {
            await waitForCatalog(cancellationToken).ConfigureAwait(false);
            entries.AddRange(_repository.LoadSeriesMembers(seriesId)
                .Where(entry => entry.Cast is { Count: > 0 }));
        }
        // Separate journals: an actor failure/cancellation cannot alter the
        // media checkpoint, and a new catalog pass cannot reset actor work.
        var checkpoint = new TmdbSyncCheckpointStore(libraryKey + ":actor-profiles", libraryName);
        checkpoint.Begin(TmdbSyncCheckpointStore.Signature(files) + "|" + language,
            resumeRequested: true);
        try
        {
            var success = await CacheCastPersonDetailsAsync(entries, language, cancellationToken,
                checkpoint, waitForCatalog).ConfigureAwait(false);
            checkpoint.SetStage(TmdbSyncCheckpointStore.Finalize,
                success ? "Completed" : "Failed");
            return success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { checkpoint.Pause("actor_sync_canceled"); }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or
                                          IOException or UnauthorizedAccessException)
            {
                BackgroundSchedulerTrace.Event("ACTOR_SYNC_CHECKPOINT_FAILED", error.Message);
            }
            throw;
        }
    }

    private async Task<bool> CacheCastPersonDetailsAsync(
        IEnumerable<TmdbMediaMetadata> mediaEntries, string language,
        CancellationToken cancellationToken, TmdbSyncCheckpointStore checkpoint,
        Func<CancellationToken, Task> waitForCatalog)
    {
        var cachePolicy = CacheProfileService.Current;
        if (cachePolicy.ActorPreloadDepth == 0)
        {
            checkpoint.SetStage(TmdbSyncCheckpointStore.Actors, "Completed");
            return true;
        }
        var requiredDetailFlags =
            (cachePolicy.DownloadBiographies ? 1 : 0) |
            (cachePolicy.DownloadFilmographies ? 2 : 0);
        var castMembers = mediaEntries
            .SelectMany(entry => entry.Cast ?? [])
            .ToArray();
        var personIds = castMembers
            .Select(member => member.TmdbId)
            .Where(personId => personId > 0)
            .Distinct()
            .ToArray();
        // Newly indexed credits intentionally do not contain a downloaded
        // portrait path. Require a local portrait or verified source absence.
        var portraitRequiredIds = personIds.ToHashSet();
        if (personIds.Length == 0)
        {
            checkpoint.SetStage(TmdbSyncCheckpointStore.Actors, "Completed");
            return true;
        }

        checkpoint.SetStage(TmdbSyncCheckpointStore.Actors, "Running",
            personIds.Length);
        BackgroundTaskScheduler.Shared.ReportParentStage("Acteurs", 0, personIds.Length);
        var checkpointIds = checkpoint.CompletedActors(language);
        var ready = _repository.LoadFreshPersonIds(personIds, language,
            CurrentPersonDataVersion, portraitRequiredIds,
            requiredDetailFlags);
        cancellationToken.ThrowIfCancellationRequested();
        var recovered = ready.Where(id => !checkpointIds.Contains(id)).ToArray();

        var completed = ready.Count;
        BackgroundTaskScheduler.Shared.ReportParentStage("Acteurs", completed, personIds.Length);
        BackgroundSchedulerTrace.Event("ACTOR_CACHE_QUEUE_REBUILT",
            $"total={personIds.Length} cached={completed} checkpoint={checkpointIds.Count} " +
            $"remaining={personIds.Length - completed}");
        BackgroundSchedulerTrace.Event("ACTOR_CACHE_HIT", $"count={completed}");
        BackgroundSchedulerTrace.Event("ACTOR_CACHE_MISS",
            $"count={personIds.Length - completed}");
        // Recover pre-checkpoint installations from their actual local person
        // records. Persist in bounded transactions, never one SQLite write per
        // actor and never 20,000 queued scheduler jobs at once.
        foreach (var batch in recovered.Chunk(64))
            checkpoint.RecordActors(language, batch,
                new Dictionary<int, string>(), personIds.Length, completed, 0);

        var failed = 0;
        foreach (var batch in personIds.Where(id => !ready.Contains(id)).Chunk(16))
        {
            await waitForCatalog(cancellationToken).ConfigureAwait(false);
            var results = await Task.WhenAll(batch.Select(async personId =>
            {
                // Recheck before admission, never while holding a scheduler slot.
                await waitForCatalog(cancellationToken).ConfigureAwait(false);
                try
                {
                    var person = await BackgroundTaskScheduler.Shared.ScheduleAsync(
                        "tmdb.actor-prefetch",
                        BackgroundWorkPriority.Offscreen,
                        BackgroundResource.Cpu,
                        token => LoadPersonAsync(personId, language, token,
                            requirePortrait: portraitRequiredIds.Contains(personId),
                            prefetch: true),
                        key: $"tmdb-person:{personId}:{language}",
                        cancellationToken: cancellationToken,
                        element: BackgroundTaskElementResolver.Person(personId,
                            castMembers.FirstOrDefault(member => member.TmdbId == personId)?.Name)).ConfigureAwait(false);
                    var evidence = _repository.LoadPersonSourceEvidenceSet(personId, language, person);
                    return (Id: personId,
                        Error: SourceData.IsUnavailable(evidence, "Profile") || person is not null &&
                               (!portraitRequiredIds.Contains(personId) ||
                                SourceData.IsUnavailable(evidence, "Portrait") ||
                                !string.IsNullOrWhiteSpace(person.ProfileLocalPath)) &&
                               ValidCachedPortrait(person.ProfileLocalPath)
                            ? string.Empty : "Fiche ou portrait indisponible");
                }
                catch (Exception exception) when (
                    !cancellationToken.IsCancellationRequested &&
                    exception is HttpRequestException or JsonException or IOException or
                        TaskCanceledException or UnauthorizedAccessException)
                {
                    return (Id: personId, Error: exception.Message);
                }
            })).ConfigureAwait(false);
            var successful = results.Where(result => result.Error.Length == 0)
                .Select(result => result.Id).ToArray();
            var errors = results.Where(result => result.Error.Length > 0)
                .ToDictionary(result => result.Id, result => result.Error);
            completed += successful.Length;
            failed += errors.Count;
            foreach (var error in errors)
                BackgroundSchedulerTrace.Event("TASK_ITEM_FAILED", $"person={error.Key} stage=actors error={error.Value}");
            checkpoint.RecordActors(language, successful, errors,
                personIds.Length, completed, failed);
            BackgroundTaskScheduler.Shared.ReportParentStage("Acteurs", completed + failed, personIds.Length);
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_PROGRESS",
                $"completed={completed} total={personIds.Length} failed={failed}");
        }

        var success = completed == personIds.Length;
        checkpoint.SetStage(TmdbSyncCheckpointStore.Actors,
            success ? "Completed" : "Failed", personIds.Length, completed, failed);
        if (!success)
        {
            BackgroundTaskScheduler.Shared.WarnParentOperation($"{failed} fiche(s) d’acteurs à réessayer; les données valides sont conservées.");
            BackgroundTaskScheduler.Shared.ReportParentStage("Acteurs", completed + failed, personIds.Length);
        }
        try
        {
            // Post-sync cache optimization is reconstructible, not a required
            // actor checkpoint. It has its own bounded file count and warnings.
            if (personIds.Length == ready.Count) return success;
            await waitForCatalog(cancellationToken).ConfigureAwait(false);
            using var optimizationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            optimizationCancellation.CancelAfter(TimeSpan.FromSeconds(130));
            var result = await BackgroundTaskScheduler.Shared.ScheduleAsync(
                "tmdb.actor-cache-dedup",
                BackgroundWorkPriority.Offscreen,
                BackgroundResource.Disk,
                token => ActorArtworkCacheDeduplicator.DeduplicateConfirmedAsync(
                    _repository.ImagesDirectory, token),
                cancellationToken: optimizationCancellation.Token)
                .WaitAsync(optimizationCancellation.Token).ConfigureAwait(false);
            if (result.Deferred || result.Errors > 0)
                BackgroundTaskScheduler.Shared.WarnParentOperation("Optimisation du cache des acteurs terminée avec avertissements; catalogue conservé.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Even a driver/SQL call that ignores cancellation must not keep
            // the functional synchronization alive. Only reconstructible cache
            // work is detached; its token forbids subsequent delete steps.
            BackgroundTaskScheduler.Shared.WarnParentOperation("Optimisation du cache reportée : délai dépassé; synchronisation du catalogue terminée.");
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUP_STALLED", "wall_budget_seconds=130 action=cancel_cache_only");
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                                       error is IOException or UnauthorizedAccessException or
                                           Microsoft.Data.Sqlite.SqliteException or TimeoutException)
        {
            BackgroundTaskScheduler.Shared.WarnParentOperation("Optimisation du cache non terminée : " + error.Message);
            BackgroundSchedulerTrace.Event("ACTOR_CACHE_DEDUPLICATED",
                $"status=skipped error={error.Message}");
        }
        return success;
    }

    private static bool ValidCachedPortrait(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;
        try
        {
            return new FileInfo(path).Length > 0;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsPreferredArtworkVariantReady(string? path)
    {
        if (!CacheProfileService.Current.KeepOriginalImages ||
            string.IsNullOrWhiteSpace(path)) return true;
        var filename = Path.GetFileNameWithoutExtension(path);
        return !Regex.IsMatch(filename, @"-w(?:342|500|780)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool HasUsableTmdbAssociation(TmdbMediaMetadata? metadata) =>
        metadata is not null && (metadata.TmdbId > 0 || metadata.SeriesTmdbId is > 0);

    private static bool HasUsableFinalTmdbAssociation(MediaLibraryData library,
        string file, TmdbMediaMetadata? metadata)
    {
        if (metadata is null)
            return false;
        if (!IsSeriesLibrary(library.Type))
            return metadata.TmdbId > 0;
        if (GetAssociatedSeriesId(metadata) <= 0)
            return false;

        var parsed = ParseFileName(library, file);
        return parsed.Season is not >= 0 || parsed.Episode is not >= 0 ||
               metadata.SeasonNumber == parsed.Season && metadata.EpisodeNumber == parsed.Episode &&
               metadata.EpisodeAssociationVersion >= 1;
    }

    private static bool HasMeaningfulMetadataChange(TmdbMediaMetadata previous,
        TmdbMediaMetadata current)
    {
        var previousCast = previous.Cast ?? [];
        var currentCast = current.Cast ?? [];
        if (previous.TmdbId != current.TmdbId ||
            previous.SeriesTmdbId != current.SeriesTmdbId ||
            previous.SeasonNumber != current.SeasonNumber ||
            previous.EpisodeNumber != current.EpisodeNumber ||
            !string.Equals(previous.MediaType, current.MediaType,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previous.DisplayTitle, current.DisplayTitle,
                StringComparison.Ordinal) ||
            !string.Equals(previous.OriginalTitle, current.OriginalTitle,
                StringComparison.Ordinal) ||
            !string.Equals(previous.SortTitle, current.SortTitle,
                StringComparison.Ordinal) ||
            previous.SpecialEpisodeCount != current.SpecialEpisodeCount ||
            previous.SeriesStatusLoaded != current.SeriesStatusLoaded ||
            !string.Equals(previous.SeriesStatus, current.SeriesStatus,
                StringComparison.Ordinal) ||
            !string.Equals(previous.SecondaryText, current.SecondaryText,
                StringComparison.Ordinal) ||
            !string.Equals(previous.ReleaseYear, current.ReleaseYear,
                StringComparison.Ordinal) ||
            !string.Equals(previous.ContentRating, current.ContentRating,
                StringComparison.Ordinal) ||
            !string.Equals(previous.Genres, current.Genres,
                StringComparison.Ordinal) ||
            !string.Equals(previous.Directors, current.Directors,
                StringComparison.Ordinal) ||
            !string.Equals(previous.Writers, current.Writers,
                StringComparison.Ordinal) ||
            !string.Equals(previous.Producers, current.Producers,
                StringComparison.Ordinal) ||
            !string.Equals(previous.Countries, current.Countries,
                StringComparison.Ordinal) ||
            !string.Equals(previous.Studios, current.Studios,
                StringComparison.Ordinal) ||
            !string.Equals(previous.CollectionName, current.CollectionName,
                StringComparison.Ordinal) ||
            previous.CollectionId != current.CollectionId ||
            previous.MovieCollectionLoaded != current.MovieCollectionLoaded ||
            !string.Equals(previous.MovieReleaseDate, current.MovieReleaseDate,
                StringComparison.Ordinal) ||
            previous.TmdbRating != current.TmdbRating ||
            !string.Equals(previous.Overview, current.Overview,
                StringComparison.Ordinal) ||
            !string.Equals(previous.SeriesOverview, current.SeriesOverview,
                StringComparison.Ordinal) ||
            previous.SeriesOverviewLoaded != current.SeriesOverviewLoaded ||
            !string.Equals(previous.PosterLocalPath, current.PosterLocalPath,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previous.BackdropLocalPath, current.BackdropLocalPath,
                StringComparison.OrdinalIgnoreCase) ||
            previous.RuntimeMinutes != current.RuntimeMinutes ||
            previous.Budget != current.Budget ||
            previous.Revenue != current.Revenue ||
            !string.Equals(previous.TrailerUrl, current.TrailerUrl,
                StringComparison.Ordinal) ||
            previousCast.Count != currentCast.Count)
            return true;

        for (var index = 0; index < previousCast.Count; index++)
        {
            var oldCast = previousCast[index];
            var newCast = currentCast[index];
            if (oldCast.TmdbId != newCast.TmdbId ||
                !string.Equals(oldCast.Name, newCast.Name, StringComparison.Ordinal) ||
                !string.Equals(oldCast.Character, newCast.Character,
                    StringComparison.Ordinal) ||
                !string.Equals(oldCast.ProfileLocalPath, newCast.ProfileLocalPath,
                    StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static TmdbSynchronizationProblem CreateSynchronizationProblem(
        MediaLibraryData library, string file, ParsedFileName? parsed,
        string problemType, string details) => new()
    {
        LibraryName = library.Name ?? string.Empty,
        FilePath = file,
        MediaTitle = parsed?.Query ?? Path.GetFileNameWithoutExtension(file),
        SeasonNumber = parsed?.Season,
        EpisodeNumber = parsed?.Episode,
        ProblemType = problemType,
        Details = details,
        DetectedUtc = DateTime.UtcNow
    };

    private static TmdbMediaMetadata CloneCachedSeriesEpisode(
        TmdbMediaMetadata source, string file, ParsedFileName parsed,
        bool includeCast = false)
    {
        var hasEpisode = parsed.Season is >= 0 && parsed.Episode is >= 0;
        var sameEpisode = hasEpisode && source.SeasonNumber == parsed.Season && source.EpisodeNumber == parsed.Episode;
        var title = source.DisplayTitle ?? string.Empty;
        var separator = title.IndexOf(" — S", StringComparison.OrdinalIgnoreCase);
        if (separator > 0)
            title = title[..separator].Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = parsed.Query;

        return new TmdbMediaMetadata
        {
            FilePath = file,
            FileLastWriteTimeUtc = File.Exists(file)
                ? File.GetLastWriteTimeUtc(file) : DateTime.UtcNow,
            // Cette copie est reconstruite par le moteur courant et contient
            // les champs de série migrés ci-dessus; elle appartient donc au
            // schéma courant même si son modèle provenait d'un ancien cache.
            MetadataSchemaVersion = CurrentMetadataSchemaVersion,
            MediaType = hasEpisode ? "episode" : source.MediaType,
            // Conserver un identifiant TMDB non nul marque l'entrée comme
            // associée dans le cache. Les détails précis d'un épisode sont
            // rechargés par numéro S/E dans la fiche de saison; cet identifiant
            // sert uniquement à distinguer une entrée locale d'une entrée sans
            // correspondance.
            TmdbId = hasEpisode && !sameEpisode ? source.SeriesTmdbId ?? source.TmdbId : source.TmdbId,
            SeriesTmdbId = source.SeriesTmdbId ??
                (string.Equals(source.MediaType, "tv", StringComparison.OrdinalIgnoreCase)
                    ? source.TmdbId : null),
            SeasonNumber = hasEpisode ? parsed.Season : source.SeasonNumber,
            EpisodeNumber = hasEpisode ? parsed.Episode : source.EpisodeNumber,
            EpisodeAssociationVersion = sameEpisode ? source.EpisodeAssociationVersion : 0,
            EpisodeAirDate = sameEpisode ? source.EpisodeAirDate : "",
            EpisodeStillLocalPath = sameEpisode ? source.EpisodeStillLocalPath : null,
            EpisodeStillResolved = sameEpisode && source.EpisodeStillResolved,
            SpecialEpisodeCount = source.SpecialEpisodeCount,
            SpecialEpisodeCountLoaded = source.SpecialEpisodeCountLoaded,
            SeriesStatus = source.SeriesStatus,
            SeriesStatusLoaded = source.SeriesStatusLoaded,
            DisplayTitle = hasEpisode
                ? $"{title} — S{parsed.Season:00}E{parsed.Episode:00}"
                : source.DisplayTitle ?? string.Empty,
            SortTitle = source.SortTitle,
            OriginalTitle = source.OriginalTitle,
            MatchedQuery = parsed.Query,
            AssociationScope = source.AssociationScope,
            IsManualAssociation = source.IsManualAssociation,
            UserEditedFields = hasEpisode && !sameEpisode
                ? source.UserEditedFields & ~(TmdbMediaEditedFields.DisplayTitle | TmdbMediaEditedFields.SortTitle | TmdbMediaEditedFields.Overview)
                : source.UserEditedFields,
            // Le nom de l'épisode sera remplacé par la réponse TMDB lors de
            // l'ouverture de sa saison; ne pas afficher celui du premier
            // fichier sur toute la médiathèque.
            SecondaryText = hasEpisode && !sameEpisode ? string.Empty : source.SecondaryText,
            ReleaseYear = source.ReleaseYear,
            ContentRating = source.ContentRating,
            CertificationRatingsByCountry = new(source.CertificationRatingsByCountry,
                StringComparer.OrdinalIgnoreCase),
            Genres = source.Genres,
            Directors = source.Directors,
            Writers = source.Writers,
            Producers = source.Producers,
            Countries = source.Countries,
            Studios = source.Studios,
            CollectionName = source.CollectionName,
            CollectionId = source.CollectionId,
            MovieCollectionLoaded = source.MovieCollectionLoaded,
            MovieReleaseDate = source.MovieReleaseDate,
            TmdbRating = source.TmdbRating,
            Overview = hasEpisode && !sameEpisode ? string.Empty : source.Overview,
            SeriesOverview = !string.IsNullOrWhiteSpace(source.SeriesOverview)
                ? source.SeriesOverview
                : string.Equals(source.MediaType, "tv",
                    StringComparison.OrdinalIgnoreCase)
                    ? source.Overview : string.Empty,
            SeriesOverviewLoaded = source.SeriesOverviewLoaded ||
                (string.Equals(source.MediaType, "tv",
                     StringComparison.OrdinalIgnoreCase) &&
                 !string.IsNullOrWhiteSpace(source.Overview)),
            PosterLocalPath = source.PosterLocalPath,
            // The episode synopsis is not the source episode's synopsis.
            SourceData = (source.SourceData ?? []).Where(pair => !hasEpisode || sameEpisode || pair.Key is not ("Synopsis" or "EpisodeStill" or "Episode" or "EpisodeTitle"))
                .ToDictionary(pair => pair.Key, pair => pair.Value),
            BackdropLocalPath = source.BackdropLocalPath,
            RuntimeMinutes = source.RuntimeMinutes,
            Budget = source.Budget,
            Revenue = source.Revenue,
            TrailerUrl = source.TrailerUrl,
            // Les épisodes partagent la distribution de leur série. Le moteur
            // la conserve sur un seul fichier représentatif plutôt que de
            // recopier toutes les images de profils dans chaque entrée.
            Cast = includeCast || !hasEpisode ? [.. source.Cast] : [],
            CastDataVersion = source.CastDataVersion,
            MatchedUtc = DateTime.UtcNow
        };
    }

    private async Task<TmdbMediaMetadata?> MatchFileAsync(MediaLibraryData library, string file,
        string language, string token, CancellationToken cancellationToken,
        bool includeCastImages = true, Action? onMovieConfirmationRequired = null)
    {
        var isSeries = IsSeriesLibrary(library.Type);
        var parsed = isSeries ? ParseFileName(library, file) : ParseMovieFileName(file);
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Media(file, parsed.Query, file));
        if (string.IsNullOrWhiteSpace(parsed.Query))
            return null;

        var metadata = isSeries
            ? await MatchEpisodeOrSeriesAsync(parsed, language, token, cancellationToken,
                includeCastImages: includeCastImages,
                certificationCountry: library.CertificationCountry,
                preferredArtworkLanguage: ResolveArtworkLanguagePreference(
                    library.ArtworkLanguagePreference, library.Language))
            : await MatchMovieAsync(parsed, file, language, token, cancellationToken,
                includeCastImages: includeCastImages,
                certificationCountry: library.CertificationCountry,
                preferredArtworkLanguage: ResolveArtworkLanguagePreference(
                    library.ArtworkLanguagePreference, library.Language),
                onConfirmationRequired: onMovieConfirmationRequired);
        if (metadata is not null)
            metadata.MatchedQuery = parsed.Query;
        return metadata;
    }

    private async Task SearchMediaLanguageAsync(string query, int? year,
        string normalizedType, IReadOnlyList<string> endpoints, string language,
        string token, HashSet<string>? primaryKeys,
        Dictionary<string, TmdbMediaSearchResult> results,
        CancellationToken cancellationToken, Action<string, string?>? searchProgress = null)
    {
        foreach (var endpoint in endpoints)
        {
            var url = $"search/{endpoint}?query={Uri.EscapeDataString(query)}&language={Uri.EscapeDataString(language)}&include_adult=false";
            if (endpoint == "movie" && year is not null)
                url += $"&year={year.Value}";
            else if (endpoint == "tv" && year is not null)
                url += $"&first_air_date_year={year.Value}";

            var search = await GetAssociationSearchJsonAsync<TmdbSearchResponse>(url, token, cancellationToken, searchProgress);
            searchProgress?.Invoke("BuildSearchRows", $"Search JSON received; results={search.Results?.Count ?? 0}");
            foreach (var item in search.Results ?? [])
            {
                if (item.Id <= 0)
                    continue;

                var itemType = endpoint == "multi"
                    ? item.MediaType?.Trim().ToLowerInvariant()
                    : endpoint;
                if (itemType is not ("movie" or "tv"))
                    continue;

                var result = new TmdbMediaSearchResult
                {
                    TmdbId = item.Id,
                    MediaType = itemType,
                    Title = FirstNonEmpty(item.Title, item.Name, item.OriginalTitle,
                        item.OriginalName, query),
                    OriginalTitle = FirstNonEmpty(item.OriginalTitle, item.OriginalName,
                        item.Title, item.Name),
                    Overview = item.Overview ?? string.Empty,
                    Year = GetYear(FirstNonEmpty(item.ReleaseDate, item.FirstAirDate)),
                    Popularity = item.Popularity,
                    PosterPath = item.PosterPath,
                    GenreIds = [.. item.GenreIds]
                };
                var key = GetSearchKey(result);
                if (!results.ContainsKey(key))
                    results[key] = result;
                primaryKeys?.Add(key);
            }
        }
    }

    internal async Task<int?> GetAssociationCandidateRuntimeAsync(TmdbMediaSearchResult result,
        string language, CancellationToken cancellationToken)
    {
        var token = _credentials.LoadToken();
        if (string.IsNullOrWhiteSpace(token) || result.TmdbId <= 0) return null;
        return await GetSearchResultRuntimeAsync(result, ResolveLanguage(language), token, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int?> GetSearchResultRuntimeAsync(TmdbMediaSearchResult result,
        string language, string token, CancellationToken cancellationToken, Action<string, string?>? searchProgress = null)
    {
        if (string.Equals(result.MediaType, "movie", StringComparison.OrdinalIgnoreCase))
        {
            var details = await GetCanonicalAssociationMovieAsync(result.TmdbId, token,
                BackgroundWorkPriority.Interaction, cancellationToken, searchProgress).ConfigureAwait(false);
            result.SetTmdbCandidateRuntime(details.Runtime);
            return details.Runtime.Minutes;
        }

        var series = await GetAssociationSearchJsonAsync<TmdbTvDetail>(
            $"tv/{result.TmdbId}?language={Uri.EscapeDataString(language)}",
            token, cancellationToken, searchProgress);
        return series.EpisodeRunTime.FirstOrDefault(value => value > 0) is var runtime && runtime > 0
            ? runtime : null;
    }

    private static bool IsAnimeSearchResult(TmdbMediaSearchResult result) =>
        result.GenreIds.Contains(16);

    private static string GetSearchKey(TmdbMediaSearchResult result) =>
        $"{result.MediaType}:{result.TmdbId}";

    private static int ScoreSearchResult(TmdbMediaSearchResult result, string query, int? year)
    {
        var names = new[] { result.Title, result.OriginalTitle }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(NormalizeTitle)
            .ToArray();
        var score = names.Select(name => ScoreNameMatch(name, query)).DefaultIfEmpty().Max();
        if (year is not null && result.Year == year)
            score += 25;
        return score;
    }

    private async Task<TmdbMediaMetadata?> MatchMovieAsync(ParsedFileName parsed, string file,
        string language, string token, CancellationToken cancellationToken,
        TmdbSearchResult? preferredResult = null, bool includeCastImages = true,
        string? certificationCountry = null, string? preferredArtworkLanguage = null,
        Action? onConfirmationRequired = null)
    {
        var result = preferredResult ??
            await FindAutomaticMovieAsync(file, language, token, cancellationToken, onConfirmationRequired).ConfigureAwait(false);
        if (result is null)
            return null;
        var detail = await GetAsync<TmdbMovieDetail>(
            $"movie/{result.Id}?language={Uri.EscapeDataString(language)}&append_to_response=release_dates,credits,videos",
            token, cancellationToken);
        if (detail.Id != result.Id) throw new JsonException("TMDB movie response identity mismatch.");
        var saga = await ResolveMovieSagaFactsAsync(result.Id, detail, language, token, cancellationToken);
        var title = FirstNonEmpty(detail.Title, result.Title, result.OriginalTitle, parsed.Query);
        var releaseYear = GetYear(FirstNonEmpty(detail.ReleaseDate, result.ReleaseDate));
        var secondary = releaseYear is null ? string.Empty : releaseYear.Value.ToString();
        var defaultPosterPath = FirstNonEmpty(detail.PosterPath, result.PosterPath);
        var overview = await ResolveOverviewFallbackAsync(
            FirstNonEmpty(detail.Overview, result.Overview), language,
            detail.OriginalLanguage,
            async fallbackLanguage =>
            {
                var localized = await GetAsync<TmdbMovieDetail>(
                    $"movie/{result.Id}?language={Uri.EscapeDataString(fallbackLanguage)}",
                    token, cancellationToken);
                return localized.Overview;
            }, cancellationToken);
        var preferredPosterPath = await ResolvePreferredPosterPathAsync(
            "movie", result.Id, defaultPosterPath, token, cancellationToken,
            preferredArtworkLanguage);
        var poster = await CachePreferredPosterAsync(preferredPosterPath,
            defaultPosterPath, "movie", result.Id, token, cancellationToken);
        var backdrop = await CacheImageAsync(FirstNonEmpty(detail.BackdropPath, result.BackdropPath),
            "backdrop-movie", result.Id, token, cancellationToken);
        var cast = includeCastImages
            ? await CacheCastImagesAsync(detail.Credits, token, cancellationToken)
            : [];

        return new TmdbMediaMetadata
        {
            MediaType = "movie",
            SourceData = new()
            {
                ["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(preferredPosterPath) || !string.IsNullOrWhiteSpace(defaultPosterPath)),
                ["Backdrop"] = SourceData.Verified(!string.IsNullOrWhiteSpace(detail.BackdropPath) || !string.IsNullOrWhiteSpace(result.BackdropPath)),
                ["Synopsis"] = SourceData.Verified(!string.IsNullOrWhiteSpace(overview)),
                ["Trailer"] = SourceData.Verified(!string.IsNullOrWhiteSpace(FindTrailerUrl(detail.Videos)))
            },
            MetadataSchemaVersion = CurrentMetadataSchemaVersion,
            TmdbId = result.Id,
            DisplayTitle = title,
            OriginalTitle = FirstNonEmpty(detail.OriginalTitle,
                result.OriginalTitle),
            SecondaryText = secondary,
            ReleaseYear = secondary,
            ContentRating = ResolveMovieContentRating(detail.ReleaseDates, language,
                certificationCountry),
            CertificationRatingsByCountry = BuildMovieCertificationRatings(
                detail.ReleaseDates),
            Genres = BuildGenres(detail.Genres),
            Directors = BuildCrewNames(detail.Credits, "Director"),
            Writers = BuildCrewNames(detail.Credits, "Writer", "Screenplay", "Story"),
            Producers = BuildCrewNames(detail.Credits, "Producer", "Executive Producer", "Co-Producer"),
            Countries = BuildNames(detail.ProductionCountries),
            Studios = BuildNames(detail.ProductionCompanies),
            CollectionName = saga?.CollectionName ?? string.Empty,
            CollectionId = saga?.CollectionId,
            MovieCollectionLoaded = saga is not null,
            MovieReleaseDate = saga?.ReleaseDate ?? string.Empty,
            TmdbRating = NormalizeRating(detail.VoteAverage),
            Overview = overview,
            PosterLocalPath = poster,
            BackdropLocalPath = backdrop,
            RuntimeMinutes = detail.Runtime > 0 ? detail.Runtime : null,
            Budget = detail.Budget > 0 ? detail.Budget : null,
            Revenue = detail.Revenue > 0 ? detail.Revenue : null,
            TrailerUrl = FindTrailerUrl(detail.Videos),
            Cast = cast,
            CastDataVersion = includeCastImages && detail.Credits is not null ? 1 : 0
        };
    }

    private async Task<TmdbMediaMetadata?> MatchEpisodeOrSeriesAsync(ParsedFileName parsed,
        string language, string token, CancellationToken cancellationToken,
        TmdbSearchResult? preferredResult = null, bool includeCastImages = true,
        string? certificationCountry = null, string? preferredArtworkLanguage = null,
        bool allowSeriesFallback = false)
    {
        IReadOnlyList<TmdbSearchResult> candidates;
        if (preferredResult is not null)
        {
            candidates = [preferredResult];
        }
        else
        {
            var url = $"search/tv?query={Uri.EscapeDataString(parsed.Query)}&language={Uri.EscapeDataString(language)}&include_adult=false";
            var search = await GetAsync<TmdbSearchResponse>(url, token, cancellationToken);
            // Le titre local peut être partagé par plusieurs séries (par
            // exemple « La Recrue »). Garder les candidats dans leur ordre de
            // pertinence permet de vérifier la saison demandée plutôt que de
            // s'arrêter sur un résultat homonyme qui n'a pas cette saison.
            candidates = (search.Results ?? [])
                .Where(result => result.Id > 0)
                .OrderByDescending(result => ScoreResult(result, parsed.Query, parsed.Year))
                .ThenByDescending(result => result.Popularity)
                .ThenBy(result => result.Id)
                .Take(30)
                .ToArray();
        }

        foreach (var result in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TmdbTvDetail series;
            try
            {
                series = await GetAsync<TmdbTvDetail>($"tv/{result.Id}?language={Uri.EscapeDataString(language)}&append_to_response=content_ratings,credits,aggregate_credits,videos",
                    token, cancellationToken);
            }
            catch (HttpRequestException exception) when (exception.StatusCode ==
                                                        HttpStatusCode.NotFound)
            {
                continue;
            }

            // La synchronisation est la seule étape autorisée à enrichir le
            // cache réseau. Conserver ici les résumés et affiches des saisons
            // rend ensuite la fiche entièrement disponible hors connexion.
            await CacheSeriesSeasonSummariesAsync(result.Id, series.Seasons,
                language, token, cancellationToken);
            var seriesTitle = FirstNonEmpty(series.Name, result.Name, result.OriginalName, parsed.Query);
            if (parsed.Season is null || parsed.Episode is null)
                return await BuildSeriesMetadataAsync(result, series, seriesTitle,
                    language, token, cancellationToken, includeCastImages,
                    certificationCountry, preferredArtworkLanguage);

            TmdbEpisodeDetail? episode = null;
            try
            {
                episode = await GetAsync<TmdbEpisodeDetail>(
                    $"tv/{result.Id}/season/{parsed.Season.Value}/episode/{parsed.Episode.Value}?language={Uri.EscapeDataString(language)}",
                    token, cancellationToken);
            }
            catch (HttpRequestException exception) when (exception.StatusCode ==
                                                        HttpStatusCode.NotFound)
            {
                // Une association manuelle sélectionne une fiche de série,
                // même si la numérotation locale (par exemple S10) ne
                // correspond pas à la numérotation TMDB (Bleach expose ses
                // épisodes dans les saisons 1 et 2). Ne pas bloquer la fiche
                // choisie sur l'absence d'un épisode précis. La synchronisation
                // automatique conserve, elle, son comportement strict et
                // essaie les autres candidats homonymes.
                if (!allowSeriesFallback)
                    continue;
            }
            catch (JsonException) when (allowSeriesFallback)
            {
                // Une réponse d'épisode incomplète ne doit pas invalider une
                // association manuelle dont la fiche de série a déjà été
                // chargée et vérifiée.
            }

            if (episode is null)
                return await BuildSeriesMetadataAsync(result, series, seriesTitle,
                    language, token, cancellationToken, includeCastImages,
                    certificationCountry, preferredArtworkLanguage);

            var episodeCode = $"S{parsed.Season:00}E{parsed.Episode:00}";
            var episodeTitle = FirstNonEmpty(episode.Name, episodeCode);
        var episodeOverview = await ResolveOverviewFallbackAsync(
                episode.Overview, language, series.OriginalLanguage,
                async fallbackLanguage =>
                {
                    var localized = await GetAsync<TmdbEpisodeDetail>(
                        $"tv/{result.Id}/season/{parsed.Season.Value}/episode/{parsed.Episode.Value}?language={Uri.EscapeDataString(fallbackLanguage)}",
                        token, cancellationToken);
                    return localized.Overview;
                }, cancellationToken);
            var seriesOverview = await ResolveOverviewFallbackAsync(
                FirstNonEmpty(series.Overview, result.Overview), language,
                series.OriginalLanguage,
                async fallbackLanguage =>
                {
                    var localized = await GetAsync<TmdbTvDetail>(
                        $"tv/{result.Id}?language={Uri.EscapeDataString(fallbackLanguage)}",
                        token, cancellationToken);
                    return localized.Overview;
                }, cancellationToken);
            var episodeBackdrop = await CacheImageAsync(FirstNonEmpty(series.BackdropPath, result.BackdropPath),
                "backdrop-tv", result.Id, token, cancellationToken);
            var episodeCast = includeCastImages
                ? await CacheCastImagesAsync(series.Credits, token, cancellationToken,
                    series.AggregateCredits)
                : [];
            // Une affiche de série est verticale et convient aux cartes de la
            // médiathèque. L'image propre à l'épisode reste une solution de repli.
            var episodeId = episode.Id > 0 ? episode.Id : result.Id;
            var episodeDefaultSeriesPosterPath = FirstNonEmpty(series.PosterPath,
                result.PosterPath);
            var episodePreferredSeriesPosterPath =
                await ResolvePreferredPosterPathAsync("tv", result.Id,
                    episodeDefaultSeriesPosterPath, token, cancellationToken,
                    preferredArtworkLanguage);
            var episodePoster = await CachePreferredPosterAsync(
                FirstNonEmpty(episodePreferredSeriesPosterPath, episode.StillPath),
                episodePreferredSeriesPosterPath, "episode", episodeId,
                token, cancellationToken);
            var episodeStill = await CacheImageAsync(episode.StillPath,
                "episode-still", episodeId, token, cancellationToken, verifyExisting: true);
            return new TmdbMediaMetadata
            {
                MediaType = "episode",
                SourceData = new()
                {
                    ["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(episodePreferredSeriesPosterPath) || !string.IsNullOrWhiteSpace(episode.StillPath)),
                    ["Backdrop"] = SourceData.Verified(!string.IsNullOrWhiteSpace(series.BackdropPath) || !string.IsNullOrWhiteSpace(result.BackdropPath)),
                    ["Synopsis"] = SourceData.Verified(!string.IsNullOrWhiteSpace(episodeOverview)),
                    ["Episode"] = SourceData.Verified(true),
                    ["EpisodeTitle"] = SourceData.Verified(SourceData.HasDescriptiveEpisodeTitle(episode.Name, parsed.Episode)),
                    ["EpisodeStill"] = SourceData.Verified(!string.IsNullOrWhiteSpace(episode.StillPath)),
                    ["Trailer"] = SourceData.Verified(!string.IsNullOrWhiteSpace(FindTrailerUrl(series.Videos)))
                },
                MetadataSchemaVersion = CurrentMetadataSchemaVersion,
                TmdbId = episodeId,
                SeriesTmdbId = result.Id,
                SeasonNumber = parsed.Season,
                EpisodeNumber = parsed.Episode,
                EpisodeAssociationVersion = 1,
                EpisodeAirDate = episode.AirDate ?? "",
                EpisodeStillLocalPath = episodeStill,
                EpisodeStillResolved = string.IsNullOrWhiteSpace(episode.StillPath) ||
                    !string.IsNullOrWhiteSpace(episodeStill),
                SpecialEpisodeCount = CountSpecialEpisodes(series.Seasons),
                SpecialEpisodeCountLoaded = series.Seasons.Any(season =>
                    season.SeasonNumber == 0),
                SeriesStatus = series.Status ?? string.Empty,
                SeriesStatusLoaded = true,
                DisplayTitle = $"{seriesTitle} — {episodeCode}",
                OriginalTitle = FirstNonEmpty(series.OriginalName,
                    result.OriginalName),
                SecondaryText = episodeTitle,
                ReleaseYear = GetYear(FirstNonEmpty(series.FirstAirDate, result.FirstAirDate))?.ToString() ?? string.Empty,
                ContentRating = ResolveTvContentRating(series.ContentRatings, language,
                    certificationCountry),
                CertificationRatingsByCountry = BuildTvCertificationRatings(
                    series.ContentRatings),
                Genres = BuildGenres(series.Genres),
                Directors = BuildCrewNames(series.Credits, "Director"),
                Writers = BuildCrewNames(series.Credits, "Writer", "Screenplay", "Story"),
                Producers = BuildCrewNames(series.Credits, "Producer", "Executive Producer", "Co-Producer"),
                Countries = BuildNames(series.ProductionCountries),
                Studios = BuildNames(series.ProductionCompanies),
                TmdbRating = NormalizeRating(series.VoteAverage),
                Overview = episodeOverview,
                SeriesOverview = seriesOverview,
                SeriesOverviewLoaded = true,
                PosterLocalPath = episodePoster,
                BackdropLocalPath = episodeBackdrop,
                RuntimeMinutes = episode.Runtime > 0 ? episode.Runtime : series.EpisodeRunTime.FirstOrDefault(value => value > 0) is var episodeRuntime && episodeRuntime > 0
                    ? episodeRuntime
                    : null,
                TrailerUrl = FindTrailerUrl(series.Videos),
                Cast = episodeCast,
                 CastDataVersion = 2
            };
        }

        return null;
    }

    private async Task<TmdbMediaMetadata> BuildSeriesMetadataAsync(
        TmdbSearchResult result, TmdbTvDetail series, string seriesTitle,
        string language, string token, CancellationToken cancellationToken,
        bool includeCastImages, string? certificationCountry,
        string? preferredArtworkLanguage)
    {
        var seriesBackdrop = await CacheImageAsync(
            FirstNonEmpty(series.BackdropPath, result.BackdropPath),
            "backdrop-tv", result.Id, token, cancellationToken);
        var cast = includeCastImages
            ? await CacheCastImagesAsync(series.Credits, token, cancellationToken,
                series.AggregateCredits)
            : [];
        var defaultSeriesPosterPath = FirstNonEmpty(series.PosterPath,
            result.PosterPath);
        var preferredSeriesPosterPath =
            await ResolvePreferredPosterPathAsync("tv", result.Id,
                defaultSeriesPosterPath, token, cancellationToken,
                preferredArtworkLanguage);
        var seriesPoster = await CachePreferredPosterAsync(
            preferredSeriesPosterPath, defaultSeriesPosterPath, "tv",
            result.Id, token, cancellationToken);
        var overview = await ResolveOverviewFallbackAsync(
            FirstNonEmpty(series.Overview, result.Overview), language,
            series.OriginalLanguage,
            async fallbackLanguage =>
            {
                var localized = await GetAsync<TmdbTvDetail>(
                    $"tv/{result.Id}?language={Uri.EscapeDataString(fallbackLanguage)}",
                    token, cancellationToken);
                return localized.Overview;
            }, cancellationToken);
        return new TmdbMediaMetadata
        {
            MediaType = "tv",
            SourceData = new()
            {
                ["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(preferredSeriesPosterPath) || !string.IsNullOrWhiteSpace(defaultSeriesPosterPath)),
                ["Backdrop"] = SourceData.Verified(!string.IsNullOrWhiteSpace(series.BackdropPath) || !string.IsNullOrWhiteSpace(result.BackdropPath)),
                ["Synopsis"] = SourceData.Verified(!string.IsNullOrWhiteSpace(overview)),
                ["Trailer"] = SourceData.Verified(!string.IsNullOrWhiteSpace(FindTrailerUrl(series.Videos)))
            },
            MetadataSchemaVersion = CurrentMetadataSchemaVersion,
            TmdbId = result.Id,
            SeriesTmdbId = result.Id,
            SpecialEpisodeCount = CountSpecialEpisodes(series.Seasons),
            SpecialEpisodeCountLoaded = series.Seasons.Any(season =>
                season.SeasonNumber == 0),
            SeriesStatus = series.Status ?? string.Empty,
            SeriesStatusLoaded = true,
            DisplayTitle = seriesTitle,
            OriginalTitle = FirstNonEmpty(series.OriginalName,
                result.OriginalName),
            SecondaryText = GetYear(FirstNonEmpty(series.FirstAirDate,
                result.FirstAirDate))?.ToString() ?? string.Empty,
            ReleaseYear = GetYear(FirstNonEmpty(series.FirstAirDate,
                result.FirstAirDate))?.ToString() ?? string.Empty,
            ContentRating = ResolveTvContentRating(series.ContentRatings, language,
                certificationCountry),
            CertificationRatingsByCountry = BuildTvCertificationRatings(
                series.ContentRatings),
            Genres = BuildGenres(series.Genres),
            Directors = BuildCrewNames(series.Credits, "Director"),
            Writers = BuildCrewNames(series.Credits, "Writer", "Screenplay", "Story"),
            Producers = BuildCrewNames(series.Credits, "Producer", "Executive Producer", "Co-Producer"),
            Countries = BuildNames(series.ProductionCountries),
            Studios = BuildNames(series.ProductionCompanies),
            TmdbRating = NormalizeRating(series.VoteAverage),
            Overview = overview,
            SeriesOverview = overview,
            SeriesOverviewLoaded = true,
            PosterLocalPath = seriesPoster,
            BackdropLocalPath = seriesBackdrop,
            RuntimeMinutes = series.EpisodeRunTime.FirstOrDefault(value => value > 0) is var tvRuntime && tvRuntime > 0
                ? tvRuntime
                : null,
            TrailerUrl = FindTrailerUrl(series.Videos),
            Cast = cast,
            CastDataVersion = 2
        };
    }

    private async Task CacheSeriesSeasonSummariesAsync(int seriesId,
        IReadOnlyList<TmdbSeasonSummary>? source, string language, string token,
        CancellationToken cancellationToken)
    {
        if (seriesId <= 0 || source is null)
            return;

        // Le résumé de /tv/{id} ne contient pas toujours un `episode_count`
        // fiable pour la saison 0. La route dédiée est la source de vérité
        // pour les spéciaux et permet aussi de récupérer le nombre lorsqu'un
        // ancien cache ne possédait pas encore cette saison.
        var specialEpisodeCount = await LoadSpecialEpisodeCountAsync(
            seriesId, language, token, cancellationToken);
        TmdbSeasonSummary? generatedSpecialSummary = null;
        if (specialEpisodeCount is int verifiedSpecialCount)
        {
            var specialSummary = source.FirstOrDefault(item =>
                item.SeasonNumber == 0);
            if (specialSummary is not null)
            {
                specialSummary.EpisodeCount = verifiedSpecialCount;
            }
            else if (verifiedSpecialCount >= 0 &&
                     source is List<TmdbSeasonSummary> mutableSource)
            {
                generatedSpecialSummary = new TmdbSeasonSummary
                {
                    SeasonNumber = 0,
                    Name = GeneratedSeasonName(0, language),
                    Overview = string.Empty,
                    EpisodeCount = verifiedSpecialCount
                };
                mutableSource.Add(generatedSpecialSummary);
            }
        }

        var seasons = new List<TmdbSeriesSeasonMetadata>();
        foreach (var season in source.Where(item => item.SeasonNumber >= 0)
                     .OrderBy(item => item.SeasonNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var imageId = season.Id > 0
                ? season.Id : (seriesId * 1000) + season.SeasonNumber;
            var poster = await CacheImageAsync(season.PosterPath, "season", imageId,
                token, cancellationToken, verifyExisting: true);
            var generatedName = GeneratedSeasonName(season.SeasonNumber, language);
            seasons.Add(new TmdbSeriesSeasonMetadata
            {
                SeriesTmdbId = seriesId,
                SeasonNumber = season.SeasonNumber,
                Name = FirstNonEmpty(season.Name, generatedName),
                SortTitle = FirstNonEmpty(season.Name, generatedName),
                HasGeneratedName = ReferenceEquals(season, generatedSpecialSummary) ||
                    string.IsNullOrWhiteSpace(season.Name),
                Overview = season.Overview ?? string.Empty,
                AirDate = season.AirDate ?? string.Empty,
                EpisodeCount = season.EpisodeCount,
                PosterLocalPath = poster,
                SynchronizedPosterLocalPath = poster,
                PosterRemotePath = season.PosterPath,
                PosterSource = SeasonPosterSource.SeasonMetadata,
                IsPosterUserEdited = false,
                SourceData = new() { ["Poster"] = SourceData.Verified(!string.IsNullOrWhiteSpace(season.PosterPath)) with
                    { SynchronizationFailed = !string.IsNullOrWhiteSpace(season.PosterPath) && poster is null } }
            });
        }

        if (seasons.Count > 0)
            _repository.SaveSeriesSeasons(seriesId, language, seasons);
    }

    private async Task<int?> LoadSpecialEpisodeCountAsync(int seriesId,
        string language, string token, CancellationToken cancellationToken)
    {
        try
        {
            var detail = await GetAsync<TmdbTvSeasonDetail>(
                $"tv/{seriesId}/season/0?language={Uri.EscapeDataString(language)}",
                token, cancellationToken);
            return detail.Episodes?.Count ?? 0;
        }
        catch (HttpRequestException exception) when (
            exception.StatusCode == HttpStatusCode.NotFound)
        {
            // Une série sans Saison 0 possède simplement zéro spécial.
            return 0;
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested &&
            (exception is HttpRequestException or JsonException or TaskCanceledException))
        {
            // Une indisponibilité momentanée ne doit pas écraser une valeur
            // déjà fiable dans le cache. null signifie « non vérifié ».
            return null;
        }
    }

    private async Task<string?> LoadSeriesOverviewAsync(int seriesId,
        string language, string token, CancellationToken cancellationToken)
    {
        try
        {
            var detail = await GetAsync<TmdbTvDetail>(
                $"tv/{seriesId}?language={Uri.EscapeDataString(language)}",
                token, cancellationToken);
            return await ResolveOverviewFallbackAsync(detail.Overview, language,
                detail.OriginalLanguage, async fallbackLanguage =>
                {
                    var localized = await GetAsync<TmdbTvDetail>(
                        $"tv/{seriesId}?language={Uri.EscapeDataString(fallbackLanguage)}",
                        token, cancellationToken);
                    return localized.Overview;
                }, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                          (exception is HttpRequestException or
                                              JsonException or TaskCanceledException))
        {
            // Conserver la valeur locale si TMDB est temporairement
            // inaccessible. null signifie « vérification non effectuée ».
            return null;
        }
    }

    private async Task<string?> LoadSeriesStatusAsync(int seriesId,
        string language, string token, CancellationToken cancellationToken)
    {
        try
        {
            var detail = await GetAsync<TmdbTvDetail>(
                $"tv/{seriesId}?language={Uri.EscapeDataString(language)}",
                token, cancellationToken);
            return string.IsNullOrWhiteSpace(detail.Status)
                ? null
                : detail.Status.Trim();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                          (exception is HttpRequestException or
                                              JsonException or TaskCanceledException))
        {
            // Une panne ponctuelle conserve la valeur locale et laissera la
            // prochaine synchronisation retenter cette migration.
            return null;
        }
    }

    private static bool ApplySeriesOverview(TmdbMediaMetadata metadata,
        string seriesOverview)
    {
        var isSeries = string.Equals(metadata.MediaType, "tv",
            StringComparison.OrdinalIgnoreCase);
        // La personnalisation du synopsis principal reste prioritaire.
        var customizedSeriesOverview =
            (metadata.UserEditedFields & TmdbMediaEditedFields.SeriesOverview) != 0 &&
            !string.IsNullOrWhiteSpace(metadata.SeriesOverview);
        var legacyCustomizedSeriesOverview = isSeries &&
            (metadata.UserEditedFields & TmdbMediaEditedFields.Overview) != 0 &&
            !string.IsNullOrWhiteSpace(metadata.Overview);
        var effectiveOverview = customizedSeriesOverview
            ? metadata.SeriesOverview
            : legacyCustomizedSeriesOverview ? metadata.Overview : seriesOverview;
        var changed = !metadata.SeriesOverviewLoaded ||
            !string.Equals(metadata.SeriesOverview, effectiveOverview,
                StringComparison.Ordinal) ||
            (isSeries && !legacyCustomizedSeriesOverview &&
             !string.Equals(metadata.Overview, effectiveOverview,
                 StringComparison.Ordinal));
        metadata.SeriesOverview = effectiveOverview;
        metadata.SeriesOverviewLoaded = true;
        if (isSeries && !legacyCustomizedSeriesOverview)
            metadata.Overview = effectiveOverview;
        return changed;
    }

    private void SaveVerifiedSpecialEpisodeCount(int seriesId,
        string? language, int specialCount)
    {
        var seasons = _repository.LoadSeriesSeasons(seriesId, language).ToList();
        var special = seasons.FirstOrDefault(season => season.SeasonNumber == 0);
        if (special is null)
        {
            seasons.Add(new TmdbSeriesSeasonMetadata
            {
                SeriesTmdbId = seriesId,
                SeasonNumber = 0,
                Name = GeneratedSeasonName(0, language),
                SortTitle = GeneratedSeasonName(0, language),
                HasGeneratedName = true,
                EpisodeCount = Math.Max(0, specialCount)
            });
        }
        else
        {
            special.EpisodeCount = Math.Max(0, specialCount);
        }

        _repository.SaveSeriesSeasons(seriesId, language,
            seasons.Where(season => season.SeasonNumber == 0));
    }

    // This string is persisted for consumers outside the Windows UI. It follows
    // the metadata request; Windows uses its own locale for generated labels.
    private static string GeneratedSeasonName(int number, string? language)
    {
        var french = ResolveLanguage(language).StartsWith("fr", StringComparison.OrdinalIgnoreCase);
        return number == 0 ? (french ? "Épisodes spéciaux" : "Specials")
            : (french ? $"Saison {number}" : $"Season {number}");
    }

    private static int CountSpecialEpisodes(
        IEnumerable<TmdbSeasonSummary>? seasons) =>
        seasons is null
            ? 0
            : seasons.Where(season => season.SeasonNumber == 0)
                .Sum(season => Math.Max(0, season.EpisodeCount));

    private async Task<T> GetAsync<T>(string pathAndQuery, string token,
        CancellationToken cancellationToken, bool allowMissingSource = false,
        BackgroundWorkPriority? workPriority = null, Action<string, string?>? requestProgress = null,
        bool captureCollection = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = $"tmdb-json:{typeof(T).FullName}:{pathAndQuery}:{token.GetHashCode()}";
        if (allowMissingSource) key += ":source-availability";
        // Only this explicit bulk operation shares successful source responses.
        // Local entries are still independently validated by their Fuse IDs.
        var cache = typeof(T) == typeof(TmdbMovieDetail) || typeof(T) == typeof(TmdbTvDetail) || typeof(T) == typeof(TmdbEpisodeDetail) ||
            typeof(T) == typeof(TmdbPersonDetail) || typeof(T) == typeof(TmdbTvSeasonDetail)
            ? _targetedResponses.Value : null;
        if (cache?.TryGetValue(key, out var cached) == true && cached is T value)
        {
            if (captureCollection)
                await CaptureRegularCollectionFactsAsync(pathAndQuery, value, cancellationToken, workPriority).ConfigureAwait(false);
            return value;
        }
        requestProgress?.Invoke("NetworkQueued", null);
        var result = await BackgroundTaskScheduler.Shared.ScheduleAsync("tmdb.json",
            workPriority ?? BackgroundTaskScheduler.CurrentPriority, BackgroundResource.Network,
            async scheduledToken =>
            {
                await BackgroundTaskScheduler.Shared.WaitForPlaybackBudgetAsync(scheduledToken).ConfigureAwait(false);
                try { return await FetchJsonAsync<T>(pathAndQuery, token, scheduledToken, requestProgress).ConfigureAwait(false); }
                catch (HttpRequestException error) when (allowMissingSource && error.StatusCode == HttpStatusCode.NotFound &&
                    !scheduledToken.IsCancellationRequested)
                {
                    // A verified missing optional person sheet is a normal
                    // source result, not a failed scheduler work item. Keep
                    // 401/429/5xx and malformed responses as genuine failures.
                    return default!;
                }
            },
            key: key,
            cancellationToken: cancellationToken,
            awaitCancellationCompletion: _targetedResponses.Value is not null);
        if (result is not null && cache is not null)
        {
            // A bounded bulk cache must roll forward, not stop accepting every
            // new person after its first 256 responses.
            if (cache.Count >= 256) cache.Clear();
            cache.TryAdd(key, result);
        }
        if (result is TmdbImagesResponse images) RememberArtworkResponse(pathAndQuery, images, cancellationToken);
        if (captureCollection)
            await CaptureRegularCollectionFactsAsync(pathAndQuery, result, cancellationToken, workPriority).ConfigureAwait(false);
        return result;
    }

    private static async Task<T> FetchJsonAsync<T>(string pathAndQuery,
        string token, CancellationToken cancellationToken, Action<string, string?>? progress = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        cancellationToken = deadline.Token;
        progress?.Invoke("HttpRequest", null);
        using var response = await TmdbHttpTransport.SendAsync(HttpClient, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(ApiBaseUrl), pathAndQuery));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }, cancellationToken).ConfigureAwait(false);
        progress?.Invoke("DeserializeResponse", $"HTTP {(int)response.StatusCode}");
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("TMDB credentials were rejected.", null, response.StatusCode);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var result = (await JsonSerializer.DeserializeAsync<T>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, cancellationToken))
            ?? throw new JsonException("TMDB returned an empty response.");
        progress?.Invoke("ResponseParsed", null);
        return result;
    }

    private async Task<T> GetAssociationSearchJsonAsync<T>(string route, string token,
        CancellationToken cancellation, Action<string, string?>? progress)
    {
        try
        {
            // A user-visible editor is not an automatic sync. It must not sit
            // indefinitely in a playback-deferred UserSynchronization queue.
            return await GetAsync<T>(route, token, cancellation, workPriority: BackgroundWorkPriority.Interaction,
                requestProgress: progress).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            progress?.Invoke("NetworkFailure", error.StatusCode is { } status ? $"HTTP {(int)status}" : "NetworkError");
            throw;
        }
    }

    private static bool AreCastMembersEquivalent(
        IReadOnlyList<TmdbCastMemberMetadata>? first,
        IReadOnlyList<TmdbCastMemberMetadata>? second)
    {
        if (first is null || first.Count == 0)
            return second is null || second.Count == 0;
        if (second is null || first.Count != second.Count)
            return false;

        for (var index = 0; index < first.Count; index++)
        {
            var left = first[index];
            var right = second[index];
            if (left.TmdbId != right.TmdbId ||
                !string.Equals(left.Name, right.Name, StringComparison.Ordinal) ||
                !string.Equals(left.Character, right.Character,
                    StringComparison.Ordinal) ||
                !string.Equals(left.ProfileLocalPath, right.ProfileLocalPath,
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private async Task<List<TmdbCastMemberMetadata>> CacheCastImagesAsync(
        TmdbCredits? credits, string token, CancellationToken cancellationToken,
        TmdbAggregateCredits? aggregateCredits = null)
    {
        var result = new List<TmdbCastMemberMetadata>();
        // Garder une rangée suffisamment complète pour que la barre horizontale
        // reflète réellement le nombre d'acteurs disponibles, sans télécharger
        // une distribution illimitée.
        var cast = aggregateCredits?.Cast is { Count: > 0 }
            ? aggregateCredits.Cast
                .Where(member => member.Id > 0)
                .DistinctBy(member => member.Id)
                .Select(member => new TmdbCastEntry
                {
                    Id = member.Id,
                    Name = member.Name,
                    ProfilePath = member.ProfilePath,
                    Character = string.Join(" / ", (member.Roles ?? [])
                        .Select(role => role.Character)
                        .Where(character => !string.IsNullOrWhiteSpace(character))
                        .Distinct(StringComparer.OrdinalIgnoreCase))
                })
            : (credits?.Cast ?? [])
                .Where(member => member.Id > 0)
                .DistinctBy(member => member.Id);

        // Les séries peuvent contenir plusieurs centaines de personnes. Les
        // images restent dans le cache local, mais les télécharger une par
        // une rendait une association apparemment inactive. Une concurrence
        // limitée garde le débit raisonnable tout en laissant la fenêtre
        // afficher rapidement la distribution complète.
        using var gate = new SemaphoreSlim(8, 8);
        var cachedMembers = await Task.WhenAll(cast.Select(async member =>
        {
            using var elementScope = BackgroundTaskScheduler.EnterElementScope(
                BackgroundTaskElementResolver.Person(member.Id, member.Name, "Portrait"));
            await gate.WaitAsync(cancellationToken);
            try
            {
                var profile = await CacheImageAsync(member.ProfilePath, "person", member.Id,
                    token, cancellationToken, downloadIfMissing: !_deferCastPortraitDownloads.Value);
                return new TmdbCastMemberMetadata
                {
                    TmdbId = member.Id,
                    Name = member.Name ?? string.Empty,
                    Character = member.Character ?? string.Empty,
                    ProfileLocalPath = profile
                };
            }
            finally
            {
                gate.Release();
            }
        }));

        result.AddRange(cachedMembers);
        return result;
    }

    private async Task<List<TmdbCastMemberMetadata>> LoadSeriesCastAsync(
        int seriesId, string language, string token,
        CancellationToken cancellationToken)
    {
        if (seriesId <= 0)
            return [];

        var resolvedLanguage = ResolveLanguage(language);
        var detail = await GetAsync<TmdbTvDetail>(
            $"tv/{seriesId}?language={Uri.EscapeDataString(resolvedLanguage)}&append_to_response=credits,aggregate_credits",
            token, cancellationToken);
        var cast = await CacheCastImagesAsync(detail.Credits, token,
            cancellationToken, detail.AggregateCredits);
        if (cast.Count > 0)
            return cast;

        // Certains retours de détails omettent les crédits agrégés inclus.
        // La route dédiée permet de récupérer tout de même la distribution
        // TMDB complète avant d'abandonner sur un cache historique vide.
        var aggregate = await GetAsync<TmdbAggregateCredits>(
            $"tv/{seriesId}/aggregate_credits", token, cancellationToken);
        return await CacheCastImagesAsync(null, token, cancellationToken,
            aggregate);
    }

    private static string? FindTrailerUrl(TmdbVideos? videos)
    {
        var trailer = (videos?.Results ?? [])
            .Where(video => string.Equals(video.Site, "YouTube", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(video.Key))
            .OrderByDescending(video => string.Equals(video.Type, "Trailer",
                StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(video => video.Official)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(trailer?.Key)
            ? null
            : $"https://www.youtube.com/watch?v={trailer.Key}";
    }

    private async Task<string?> CacheImageAsync(string? imagePath, string kind, int identifier,
        string token, CancellationToken cancellationToken, bool verifyExisting = false,
        bool downloadIfMissing = true)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || identifier <= 0)
            return null;

        var extension = Path.GetExtension(imagePath);
        if (string.IsNullOrWhiteSpace(extension) || extension.Length > 5)
            extension = ".jpg";
        // Le suffixe distingue le nouveau cache haute résolution des anciennes
        // images w780/w342. La version de schéma force une resynchronisation
        // qui remplace progressivement les anciens chemins dans les métadonnées.
        // Person images must be keyed by the authoritative TMDB person ID,
        // profile version/path and size. A changed TMDB portrait cannot be
        // mistaken for the old cached photo, and callers in different pages
        // converge on the same file rather than producing parallel copies.
        var version = kind is "person" or "season"
            ? "-" + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(imagePath))).Substring(0, 16)
            : string.Empty;
        var variant = CacheProfileService.Current.KeepOriginalImages
            ? "w1280" : "w780";
        var destination = Path.Combine(_repository.ImagesDirectory,
            $"{kind}-{identifier}{version}-{variant}{extension}");
        if (ValidCachedPortrait(destination))
        {
            if (!verifyExisting || LibraryThumbnailStore.IsImageReadable(destination)) return destination;
            TryDelete(destination); // Explicit repair of a corrupt reconstructible cache image.
        }
        var otherVariant = variant == "w1280" ? "w780" : "w1280";
        var existingVariant = Path.Combine(_repository.ImagesDirectory,
            $"{kind}-{identifier}{version}-{otherVariant}{extension}");
        var alternateAvailable = ValidCachedPortrait(existingVariant) &&
            (!verifyExisting || LibraryThumbnailStore.IsImageReadable(existingVariant));
        if (alternateAvailable && variant != "w1280")
            return existingVariant;
        if (!downloadIfMissing)
            return alternateAvailable ? existingVariant : null;

        var propagateImageErrors = _targetedResponses.Value is not null;
        var downloaded = await BackgroundTaskScheduler.Shared.ScheduleAsync(
            "tmdb.image-download", BackgroundTaskScheduler.CurrentPriority,
            BackgroundResource.Network,
            scheduledToken => DownloadImageAsync(imagePath, destination, variant,
                kind, token,
                scheduledToken, propagateImageErrors),
            key: $"tmdb-image:{destination}",
            cancellationToken: cancellationToken,
            awaitCancellationCompletion: _targetedResponses.Value is not null);
        if (verifyExisting && downloaded is not null && !LibraryThumbnailStore.IsImageReadable(downloaded))
        { TryDelete(downloaded); downloaded = null; }
        return downloaded ?? (alternateAvailable ? existingVariant : null);
    }

    private async Task<string?> DownloadImageAsync(string imagePath,
        string destination, string variant, string kind, string token,
        CancellationToken cancellationToken, bool propagateErrors = false, bool validateExisting = false)
    {
        await BackgroundTaskScheduler.Shared.WaitForPlaybackBudgetAsync(cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        cancellationToken = deadline.Token;
        if (ValidCachedPortrait(destination) && (!validateExisting || LibraryThumbnailStore.IsImageReadable(destination)))
            return destination;
        try
        {
            Directory.CreateDirectory(_repository.ImagesDirectory);
            var transferStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await TmdbHttpTransport.SendAsync(HttpClient, () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, $"{ImageBaseUrl}{variant}{imagePath}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return request;
            }, cancellationToken).ConfigureAwait(false);
            var headersMs = System.Diagnostics.Stopwatch.GetElapsedTime(transferStarted).TotalMilliseconds;
            response.EnsureSuccessStatusCode();
            var protectedArtwork = kind is "movie" or "tv" or "season" or
                "episode";
            if (!CacheQuotaService.CanWrite(response.Content.Headers.ContentLength ??
                    2L * 1024 * 1024, protectedArtwork))
                return null;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            var written = await LocalArtworkFileWriter.PublishAsync(source, destination,
                bytes => CacheQuotaService.CanWrite(bytes, protectedArtwork), cancellationToken).ConfigureAwait(false);
            CacheQuotaService.RecordWrite(written);
            if (kind == "gallery-choice")
                BackgroundSchedulerTrace.Event("ARTWORK_GALLERY_TRANSFER",
                    $"file={Path.GetFileName(destination)} variant={variant} headers_ms={headersMs:F1} body_publish_ms={System.Diagnostics.Stopwatch.GetElapsedTime(transferStarted).TotalMilliseconds - headersMs:F1} bytes={written}");
            return destination;
        }
        catch (Exception exception) when (exception is HttpRequestException or
                                          TaskCanceledException or IOException or
                                          UnauthorizedAccessException)
        {
            // Nettoyer aussi les fichiers temporaires fixes laissés par une
            // version précédente du cache.
            TryDelete(destination + ".tmp");
            BackgroundSchedulerTrace.Event("ARTWORK_DOWNLOAD_FAILED", $"kind={kind} id={Path.GetFileName(destination)} cause={exception.GetType().Name} message={exception.Message}");
            if (cancellationToken.IsCancellationRequested || propagateErrors) throw;
            return null;
        }
    }

    private static ParsedFileName ParseFileName(MediaLibraryData library, string file)
    {
        var rawName = Path.GetFileNameWithoutExtension(file);
        if (library.Type == MixedSeriesContext) rawName = rawName.Replace('_', ' ');
        var episodeMatch = EpisodePattern().Match(rawName);
        int? season = null;
        int? episode = null;
        if (episodeMatch.Success)
        {
            season = ParseLocalNumber(episodeMatch.Groups["season"].Value);
            episode = ParseLocalNumber(episodeMatch.Groups["episode"].Value);
        }

        var directories = GetParentDirectories(file, library.Folders);
        // The same local structure is used by the UI and the worker. In
        // particular a Specials folder overrides an embedded S01 token.
        if (IsSeriesLibrary(library.Type) && LocalEpisodeStructure.TryNumbers(file,
                out var folderSeason, out var localEpisodeNumber))
        {
            season = folderSeason;
            episode = localEpisodeNumber;
        }
        if (season is null)
        {
            var seasonDirectory = directories.FirstOrDefault(directory => LocalEpisodeStructure.TrySeasonName(directory, out _));
            if (!string.IsNullOrWhiteSpace(seasonDirectory))
                season = LocalEpisodeStructure.TrySeasonName(seasonDirectory, out var localSeason) ? localSeason : null;
        }

        if (episode is null && season is not null)
            episode = LocalEpisodeStructure.TryEpisodeName(rawName, out var localEpisode) ? localEpisode : null;

        var nameWithoutEpisode = episodeMatch.Success
            ? rawName[..episodeMatch.Index]
            : rawName;
        // Dans une arborescence Plex (« La Recrue\Saison 6\E01.mkv »), le
        // dossier de la série est plus fiable que le nom parfois générique de
        // l'épisode. Le choisir dès qu'il est disponible évite que la
        // synchronisation automatique interroge TMDB avec « Episode 1 » ou
        // « 06 - titre ».
        var seriesDirectory = directories.FirstOrDefault(directory =>
            !LocalEpisodeStructure.TrySeasonName(directory, out _));
        if (library.Type == MixedSeriesContext && episodeMatch.Success &&
            !string.IsNullOrWhiteSpace(NormalizeTitle(nameWithoutEpisode)))
        {
            // A generic directory like "Downloads" can contain several shows.
            // A title preceding S01E02 or 1x02 identifies this particular show.
            nameWithoutEpisode = nameWithoutEpisode.TrimEnd(' ', '-', '.', '_');
        }
        else if (IsSeriesLibrary(library.Type) &&
            !string.IsNullOrWhiteSpace(seriesDirectory))
        {
            nameWithoutEpisode = seriesDirectory;
        }
        else if ((season is not null || IsSeriesLibrary(library.Type)) &&
                 (string.IsNullOrWhiteSpace(nameWithoutEpisode) ||
                  LeadingEpisodePattern().IsMatch(nameWithoutEpisode)))
        {
            if (string.IsNullOrWhiteSpace(seriesDirectory))
            {
                // Lorsque l'utilisateur ajoute directement le dossier d'une
                // série (Série\S1\E01.mkv), GetParentDirectories s'arrête
                // volontairement à cette racine. Son nom est alors le titre
                // de la série et doit servir de requête TMDB.
                var containingRoot = library.Folders
                    .Where(root => !string.IsNullOrWhiteSpace(root) &&
                                   file.StartsWith(Path.GetFullPath(root).TrimEnd(
                                       Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                                       StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(root => root.Length)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(containingRoot))
                    seriesDirectory = Path.GetFileName(
                        containingRoot.TrimEnd(Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar));
            }
            if (!string.IsNullOrWhiteSpace(seriesDirectory))
                nameWithoutEpisode = seriesDirectory;
        }

        var yearMatch = YearPattern().Match(nameWithoutEpisode);
        var year = yearMatch.Success ? ParsePositiveInt(yearMatch.Value) : null;
        var query = NormalizeTitle(nameWithoutEpisode);
        if (string.IsNullOrWhiteSpace(query))
            query = NormalizeTitle(rawName);

        return new ParsedFileName(query, year, season, episode);
    }

    private static string BuildSeriesCacheKey(string query, string scope)
    {
        var normalizedQuery = NormalizeTitle(query);
        if (string.IsNullOrWhiteSpace(scope))
            return normalizedQuery;

        return $"{normalizedQuery}|scope:{scope}";
    }

    private static Dictionary<string, TmdbMediaMetadata>
        BuildAssociatedSeriesTemplatesByScope(
            IEnumerable<TmdbMediaMetadata> entries, MediaLibraryData library)
    {
        var result = new Dictionary<string, TmdbMediaMetadata>(
            StringComparer.OrdinalIgnoreCase);
        var scopedEntries = entries
            .Where(entry => !LocalEpisodeStructure.IsOtherFile(entry.FilePath))
            .Select(entry => new
            {
                Entry = entry,
                Scope = !string.IsNullOrWhiteSpace(entry.AssociationScope)
                    ? NormalizePathScope(entry.AssociationScope)
                    : GetSeriesAssociationScope(library, entry.FilePath)
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Scope) &&
                           GetAssociatedSeriesId(item.Entry) > 0)
            .ToArray();
        foreach (var scopeGroup in scopedEntries
                     .GroupBy(item => item.Scope,
                         StringComparer.OrdinalIgnoreCase))
        {
            // Si un ancien cache contient deux associations pour la même
            // portée, conserver l'ID explicitement choisi par l'utilisateur;
            // sinon retenir l'association majoritaire pour ne pas propager une
            // entrée isolée et contaminée.
            var candidate = scopeGroup
                .GroupBy(item => GetAssociatedSeriesId(item.Entry))
                .Where(group => group.Key > 0)
                .OrderByDescending(group => group.Count(item =>
                    item.Entry.IsManualAssociation))
                .ThenByDescending(group => group.Count())
                .ThenBy(group => group.Key)
                .Select(group => group
                    .OrderByDescending(item => item.Entry.IsManualAssociation)
                    .ThenByDescending(item =>
                        string.Equals(item.Entry.MediaType, "tv",
                            StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(item => item.Entry.CastDataVersion)
                    .Select(item => item.Entry)
                    .First())
                .FirstOrDefault();
            if (candidate is not null)
                result[scopeGroup.Key] = candidate;
        }
        return result;
    }

    private static int GetAssociatedSeriesId(TmdbMediaMetadata metadata) =>
        metadata.SeriesTmdbId is > 0
            ? metadata.SeriesTmdbId.Value
            : string.Equals(metadata.MediaType, "tv",
                StringComparison.OrdinalIgnoreCase) && metadata.TmdbId > 0
                ? metadata.TmdbId
                : 0;

    private static string NormalizeFilePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (ArgumentException)
        {
            return path.Trim();
        }
    }

    private static bool IsPathUnderAnyRoot(string path,
        IReadOnlyCollection<string> roots)
    {
        var fullPath = NormalizeFilePath(path);
        return roots.Any(root =>
            string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
    }

    private static TmdbMediaMetadata RebindSeriesMetadataToCanonical(
        TmdbMediaMetadata current, TmdbMediaMetadata canonical,
        MediaLibraryData library, string scope)
    {
        var parsed = ParseFileName(library, current.FilePath);
        var season = parsed.Season ?? current.SeasonNumber;
        var episode = parsed.Episode ?? current.EpisodeNumber;
        var hasEpisode = season is >= 0 && episode is >= 0;
        var canonicalSeriesId = GetAssociatedSeriesId(canonical);
        var currentSeriesId = GetAssociatedSeriesId(current);
        var copy = CloneCachedSeriesEpisode(canonical, current.FilePath,
            new ParsedFileName(parsed.Query, parsed.Year, season, episode),
            includeCast: current.Cast is { Count: > 0 });

        copy.AssociationScope = scope;
        copy.SeriesTmdbId = canonicalSeriesId;
        copy.MediaType = hasEpisode ? "episode" : "tv";
        // Un identifiant d'épisode ne doit pas être remplacé par celui d'un
        // autre épisode. Le SeriesTmdbId suffit à établir la correspondance;
        // on conserve l'ID local seulement lorsqu'il appartenait déjà à la
        // série canonique.
        copy.TmdbId = hasEpisode
            ? currentSeriesId == canonicalSeriesId && current.TmdbId > 0
                ? current.TmdbId : 0
            : canonical.TmdbId;
        copy.SeasonNumber = season;
        copy.EpisodeNumber = episode;
        copy.MatchedQuery = string.IsNullOrWhiteSpace(current.MatchedQuery)
            ? canonical.MatchedQuery
            : current.MatchedQuery;

        // Les champs édités manuellement restent prioritaires. Les valeurs
        // automatiques de l'ancien doublon, elles, ne doivent jamais
        // contaminer l'association canonique.
        var edited = current.UserEditedFields;
        if ((edited & TmdbMediaEditedFields.DisplayTitle) != 0 &&
            !string.IsNullOrWhiteSpace(current.DisplayTitle))
            copy.DisplayTitle = current.DisplayTitle;
        if ((edited & TmdbMediaEditedFields.SortTitle) != 0 &&
            !string.IsNullOrWhiteSpace(current.SortTitle))
            copy.SortTitle = current.SortTitle;
        if ((edited & TmdbMediaEditedFields.Overview) != 0 &&
            !string.IsNullOrWhiteSpace(current.Overview))
            copy.Overview = current.Overview;
        if ((edited & TmdbMediaEditedFields.SeriesOverview) != 0 &&
            !string.IsNullOrWhiteSpace(current.SeriesOverview))
        {
            copy.SeriesOverview = current.SeriesOverview;
            copy.SeriesOverviewLoaded = current.SeriesOverviewLoaded;
            if (!hasEpisode)
                copy.Overview = current.SeriesOverview;
        }
        if ((edited & TmdbMediaEditedFields.Poster) != 0 &&
            !string.IsNullOrWhiteSpace(current.PosterLocalPath))
            copy.PosterLocalPath = current.PosterLocalPath;
        if ((edited & TmdbMediaEditedFields.Backdrop) != 0 &&
            !string.IsNullOrWhiteSpace(current.BackdropLocalPath))
            copy.BackdropLocalPath = current.BackdropLocalPath;

        // Un titre d'épisode déjà récupéré reste utile, même si l'association
        // parent change. Les détails TMDB de la bonne série pourront ensuite
        // le remplacer lors du chargement de la saison.
        if (hasEpisode && currentSeriesId == canonicalSeriesId && current.SeasonNumber == season && current.EpisodeNumber == episode)
        {
            copy.EpisodeAssociationVersion = current.EpisodeAssociationVersion;
            copy.EpisodeAirDate = current.EpisodeAirDate;
            copy.EpisodeStillLocalPath = current.EpisodeStillLocalPath;
            copy.EpisodeStillResolved = current.EpisodeStillResolved;
            if (!string.IsNullOrWhiteSpace(current.SecondaryText))
                copy.SecondaryText = current.SecondaryText;
            if (!string.IsNullOrWhiteSpace(current.Overview))
                copy.Overview = current.Overview;
            copy.RuntimeMinutes ??= current.RuntimeMinutes;
        }

        copy.IsManualAssociation = canonical.IsManualAssociation ||
                                   current.IsManualAssociation;
        copy.UserEditedFields = canonical.UserEditedFields | edited;
        copy.MatchedUtc = DateTime.UtcNow;
        return copy;
    }

    internal static void BindPortableAssociationToDestination(MediaLibraryData library, TmdbMediaMetadata metadata)
    {
        metadata.MatchedQuery = ParseFileName(library, metadata.FilePath).Query;
        metadata.AssociationScope = metadata.MediaType == "movie"
            ? string.Empty : GetSeriesAssociationScope(library, metadata.FilePath);
    }

    private static string GetSeriesAssociationScope(MediaLibraryData library,
        string file)
    {
        if (!IsSeriesLibrary(library.Type))
            return string.Empty;

        try
        {
            var fullFile = Path.GetFullPath(file);
            if (library.Type == MixedSeriesContext)
            {
                var raw = Path.GetFileNameWithoutExtension(fullFile).Replace('_', ' ');
                var marker = EpisodePattern().Match(raw);
                if (marker.Success)
                {
                    var title = NormalizeTitle(raw[..marker.Index]);
                    if (title.Length > 0)
                    {
                        var parent = Directory.GetParent(fullFile);
                        if (parent is not null && LocalEpisodeStructure.TrySeasonName(parent.Name, out _))
                            parent = parent.Parent;
                        if (parent is not null)
                            return $"{NormalizePathScope(parent.FullName)}|flat:{title.ToLowerInvariant()}";
                    }
                }
            }
            var current = Directory.GetParent(fullFile);
            var roots = (library.Folders ?? [])
                .Where(folder => !string.IsNullOrWhiteSpace(folder))
                .Select(folder =>
                {
                    try
                    {
                        return Path.GetFullPath(folder).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                    catch (ArgumentException)
                    {
                        return string.Empty;
                    }
                })
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .ToArray();

            while (current is not null &&
                   !roots.Any(root => string.Equals(root, current.FullName.TrimEnd(
                       Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                       StringComparison.OrdinalIgnoreCase)))
            {
                if (LocalEpisodeStructure.TrySeasonName(current.Name, out _))
                {
                    current = current.Parent;
                    break;
                }

                // Pour une série plate (fichiers directement sous le dossier
                // de la série), le premier dossier rencontré est sa portée.
                if (current.Parent is not null && roots.Any(root =>
                        string.Equals(root, current.Parent.FullName.TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                            StringComparison.OrdinalIgnoreCase)))
                    break;

                current = current.Parent;
            }

            if (current is not null)
            {
                var currentPath = current.FullName.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!roots.Any(root => string.Equals(root, currentPath,
                        StringComparison.OrdinalIgnoreCase)))
                    return NormalizePathScope(currentPath);

                // Une médiathèque peut pointer directement vers le dossier
                // d'une série. Dans ce cas, remonter jusqu'à la racine de la
                // médiathèque effaçait auparavant la portée et permettait à
                // une ancienne fiche locale de recréer un doublon. Pour une
                // organisation plate, conserver aussi le préfixe du fichier
                // avant SxxExx afin de ne pas fusionner des séries voisines.
                var embedded = Regex.Match(
                    Path.GetFileNameWithoutExtension(fullFile),
                    @"^(?<title>.+?)\s*[-._ ]*\bS\d{1,3}E\d{1,4}\b",
                    RegexOptions.IgnoreCase);
                if (embedded.Success)
                {
                    var title = NormalizeTitle(embedded.Groups["title"].Value);
                    if (!string.IsNullOrWhiteSpace(title))
                        return $"{NormalizePathScope(currentPath)}|flat:{title.ToLowerInvariant()}";
                }

                return NormalizePathScope(currentPath);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or
                                          IOException or UnauthorizedAccessException)
        {
            // La requête locale reste un repli utilisable pour un chemin
            // temporairement inaccessible.
        }

        return string.Empty;
    }

    private static string NormalizePathScope(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace(Path.AltDirectorySeparatorChar,
                    Path.DirectorySeparatorChar)
                .ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return path.Trim().ToLowerInvariant();
        }
    }

    private static bool IsCachedMetadataCompatibleWithFile(
        MediaLibraryData library, string file, TmdbMediaMetadata metadata)
    {
        if (!IsSeriesLibrary(library.Type))
            return true;

        if (!string.IsNullOrWhiteSpace(metadata.AssociationScope))
        {
            var expectedScope = GetSeriesAssociationScope(library, file);
            if (!string.IsNullOrWhiteSpace(expectedScope) &&
                !string.Equals(metadata.AssociationScope, expectedScope,
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var parsed = ParseFileName(library, file);
        if (parsed.Season is >= 0 && parsed.Episode is >= 0 &&
            (metadata.SeasonNumber != parsed.Season || metadata.EpisodeNumber != parsed.Episode ||
             metadata.EpisodeAssociationVersion < 1))
            return false;
        var expected = NormalizeTitle(parsed.Query);
        if (string.IsNullOrWhiteSpace(expected))
            return true;

        // Une correspondance peut être valide même si le titre TMDB est
        // traduit (« La Recrue » -> « The Rookie »). La requête conservée au
        // moment de l'association est donc prioritaire; les anciennes entrées
        // sans ce champ retombent sur leur titre affiché.
        var actualTitle = string.IsNullOrWhiteSpace(metadata.MatchedQuery)
            ? metadata.DisplayTitle ?? string.Empty
            : metadata.MatchedQuery;
        var separator = actualTitle.IndexOf(" — S",
            StringComparison.OrdinalIgnoreCase);
        if (separator > 0)
            actualTitle = actualTitle[..separator];
        var actual = NormalizeTitle(actualTitle);
        if (string.IsNullOrWhiteSpace(actual))
            return true;

        return ScoreNameMatch(actual, expected) >= 65;
    }

    private static IReadOnlyList<string> GetParentDirectories(string file, IReadOnlyList<string> roots)
    {
        var directories = new List<string>();
        var current = Directory.GetParent(file);
        while (current is not null)
        {
            if (roots.Any(root => string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
                    current.FullName.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)))
                break;
            directories.Add(current.Name);
            current = current.Parent;
        }
        return directories;
    }

    private static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var withoutTags = BracketTagPattern().Replace(title, " ");
        withoutTags = TechnicalTagPattern().Replace(withoutTags, " ");
        withoutTags = LeadingOrderPattern().Replace(withoutTags, string.Empty);
        withoutTags = YearPattern().Replace(withoutTags, " ");
        withoutTags = Regex.Replace(withoutTags, "[._]+", " ");
        withoutTags = Regex.Replace(withoutTags, "\\s+", " ").Trim(' ', '-', '–', '—');
        return withoutTags;
    }

    private static bool IsSeriesLibrary(string? type) =>
        type == MixedSeriesContext || LibraryMediaTypePolicy.ContentKinds(type) == LibraryContentKinds.Series;

    private static async Task<string> ResolveOverviewFallbackAsync(
        string? currentOverview,
        string primaryLanguage,
        string? originalLanguage,
        Func<string, Task<string?>> loadOverview,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(currentOverview))
            return currentOverview.Trim();

        var primary = ResolveLanguage(primaryLanguage);
        var candidates = new[]
        {
            originalLanguage,
            "en-US"
        }
        .Where(language => !string.IsNullOrWhiteSpace(language))
        .Select(language => language!.Trim())
        .Where(language => !SameLanguage(language, primary))
        .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var language in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var overview = await loadOverview(language);
                if (!string.IsNullOrWhiteSpace(overview))
                    return overview.Trim();
            }
            catch (Exception exception) when (exception is HttpRequestException or
                                              JsonException or IOException or
                                              TaskCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;
            }
        }

        return string.Empty;
    }

    private static bool SameLanguage(string first, string second)
    {
        var firstBase = first.Split('-', 2)[0].Split('_', 2)[0];
        var secondBase = second.Split('-', 2)[0].Split('_', 2)[0];
        return string.Equals(firstBase, secondBase,
            StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveLanguage(string? libraryLanguage)
    {
        if (string.IsNullOrWhiteSpace(libraryLanguage) ||
            string.Equals(libraryLanguage, "system", StringComparison.OrdinalIgnoreCase))
            return CultureInfo.CurrentUICulture.Name.StartsWith("fr", StringComparison.OrdinalIgnoreCase)
                ? "fr-FR" : "en-US";
        return libraryLanguage;
    }

    private static TmdbSearchResult? PickBestResult(IEnumerable<TmdbSearchResult>? results,
        string query, int? year)
    {
        return results?
            .Select(result => new { Result = result, Score = ScoreResult(result, query, year) })
            .OrderByDescending(item => item.Score)
            // À score de titre égal, la popularité évite de choisir un titre
            // secondaire (« Super Dave: Daredevil… ») avant la série connue
            // (« Marvel's Daredevil »).
            .ThenByDescending(item => item.Result.Popularity)
            .ThenBy(item => item.Result.Id)
            .FirstOrDefault()?.Result;
    }

    private static int ScoreResult(TmdbSearchResult result, string query, int? year)
    {
        var normalizedQuery = NormalizeTitle(query);
        var names = new[] { result.Title, result.Name, result.OriginalTitle, result.OriginalName }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(NormalizeTitle)
            .ToArray();
        var score = names.Select(name => ScoreNameMatch(name, normalizedQuery))
            .DefaultIfEmpty().Max();
        if (year is not null && GetYear(FirstNonEmpty(result.ReleaseDate, result.FirstAirDate)) == year)
            score += 25;
        return score;
    }

    private static int ScoreNameMatch(string name, string query)
    {
        var normalizedName = NormalizeTitle(name);
        var normalizedQuery = NormalizeTitle(query);
        if (string.IsNullOrWhiteSpace(normalizedName) ||
            string.IsNullOrWhiteSpace(normalizedQuery))
            return 0;
        if (string.Equals(normalizedName, normalizedQuery,
                StringComparison.OrdinalIgnoreCase))
            return 100;

        // Un titre composé qui contient le titre recherché comme un groupe de
        // mots est une meilleure correspondance qu'un simple sous-titre ou
        // qu'un titre qui contient la chaîne au milieu d'un mot.
        var wholeWordPattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normalizedQuery)}(?![\p{{L}}\p{{N}}])";
        if (Regex.IsMatch(normalizedName, wholeWordPattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return 80;

        return normalizedName.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
               normalizedQuery.Contains(normalizedName, StringComparison.OrdinalIgnoreCase)
            ? 65
            : 0;
    }

    private static int? GetYear(string? value) =>
        DateTime.TryParse(value, out var date) ? date.Year : null;

    private static int? ParseLocalNumber(string? value) =>
        int.TryParse(value, out var result) && result >= 0 ? result : null;

    private static int? ParsePositiveInt(string? value) =>
        int.TryParse(value, out var parsed) && parsed > 0 ? parsed : null;

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private static string BuildGenres(IEnumerable<TmdbGenre>? genres) => string.Join(", ", genres?
        .Select(genre => genre.Name)
        .Where(name => !string.IsNullOrWhiteSpace(name))
        .Select(name => name!.Trim())
        .Take(3) ?? []);

    private static string BuildCrewNames(TmdbCredits? credits, params string[] jobs) => string.Join(", ",
        (credits?.Crew ?? [])
            .Where(member => !string.IsNullOrWhiteSpace(member.Name) &&
                             jobs.Any(job => string.Equals(job, member.Job,
                                 StringComparison.OrdinalIgnoreCase)))
            .Select(member => member.Name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, NaturalTextComparer.Instance));

    private static string BuildNames<T>(IEnumerable<T>? values) where T : TmdbNamedValue => string.Join(", ",
        (values ?? [])
            .Select(value => value.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, NaturalTextComparer.Instance));

    private static string ResolveMovieContentRating(TmdbMovieReleaseDates? releaseDates,
        string language, string? certificationCountry = null) =>
        ResolveContentRating(releaseDates?.Results?.Select(region => new TmdbRatingRegion
        {
            CountryCode = region.CountryCode,
            Ratings = region.ReleaseDates?.Select(date => date.Certification) ?? []
        }), language, certificationCountry);

    private static Dictionary<string, string> BuildMovieCertificationRatings(
        TmdbMovieReleaseDates? releaseDates) =>
        BuildCertificationRatings(releaseDates?.Results?.Select(region =>
            (region.CountryCode, region.ReleaseDates?.Select(date => date.Certification))));

    private static string ResolveTvContentRating(TmdbContentRatings? contentRatings,
        string language, string? certificationCountry = null) =>
        ResolveContentRating(contentRatings?.Results?.Select(region => new TmdbRatingRegion
        {
            CountryCode = region.CountryCode,
            Ratings = [region.Rating]
        }), language, certificationCountry);

    private static Dictionary<string, string> BuildTvCertificationRatings(
        TmdbContentRatings? contentRatings) =>
        BuildCertificationRatings(contentRatings?.Results?.Select(region =>
            ((string?)region.CountryCode,
                (IEnumerable<string?>?)new string?[] { region.Rating })));

    private static Dictionary<string, string> BuildCertificationRatings(
        IEnumerable<(string? CountryCode, IEnumerable<string?>? Ratings)>? regions)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var region in regions ?? [])
        {
            var country = region.CountryCode?.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(country))
                continue;
            var rating = region.Ratings?.FirstOrDefault(value =>
                !string.IsNullOrWhiteSpace(value))?.Trim();
            if (!string.IsNullOrWhiteSpace(rating) && !result.ContainsKey(country))
                result[country] = rating;
        }
        return result;
    }

    private static string ResolveContentRating(IEnumerable<TmdbRatingRegion>? regions,
        string language, string? certificationCountry = null)
    {
        var values = regions?.Where(region => !string.IsNullOrWhiteSpace(region.CountryCode)).ToList() ?? [];
        var languageCountries = language.StartsWith("fr", StringComparison.OrdinalIgnoreCase)
            ? new[] { "CA", "FR", "US" }
            : new[] { "US", "CA", "GB" };
        var selectedCountry = certificationCountry?.Trim().ToUpperInvariant();
        var preferredCountries = string.IsNullOrWhiteSpace(selectedCountry)
            ? languageCountries
            : new[] { selectedCountry }.Concat(languageCountries
                .Where(country => !string.Equals(country, selectedCountry,
                    StringComparison.OrdinalIgnoreCase))).ToArray();

        foreach (var country in preferredCountries)
        {
            var rating = values
                .Where(region => string.Equals(region.CountryCode, country, StringComparison.OrdinalIgnoreCase))
                .SelectMany(region => region.Ratings)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (!string.IsNullOrWhiteSpace(rating))
                return rating.Trim();
        }

        return values.SelectMany(region => region.Ratings)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
    }

    private static double? NormalizeRating(double rating) => rating > 0d
        ? Math.Round(rating, 1)
        : null;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Nettoyage opportuniste uniquement.
        }
    }

    private sealed record ParsedFileName(string Query, int? Year, int? Season, int? Episode);

    private sealed class TmdbSearchResponse
    {
        public List<TmdbSearchResult> Results { get; set; } = [];
    }

    private sealed class TmdbMediaListResponse
    {
        public List<TmdbMediaListEntry> Results { get; set; } = [];
    }

    private sealed class TmdbCollectionDetail
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public List<TmdbMediaListEntry> Parts { get; set; } = [];
    }

    private sealed class TmdbMediaListEntry
    {
        public int Id { get; set; }
        public string? Title { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("original_title")]
        public string? OriginalTitle { get; set; }
        [JsonPropertyName("original_name")]
        public string? OriginalName { get; set; }
        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get; set; }
        [JsonPropertyName("first_air_date")]
        public string? FirstAirDate { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
        public double Popularity { get; set; }
    }

    private sealed class TmdbSearchResult
    {
        public int Id { get; set; }
        public string? Title { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("original_title")]
        public string? OriginalTitle { get; set; }
        [JsonPropertyName("original_name")]
        public string? OriginalName { get; set; }
        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get; set; }
        [JsonPropertyName("first_air_date")]
        public string? FirstAirDate { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
        [JsonPropertyName("backdrop_path")]
        public string? BackdropPath { get; set; }
        public string? Overview { get; set; }
        [JsonPropertyName("media_type")]
        public string? MediaType { get; set; }
        public double Popularity { get; set; }
        [JsonPropertyName("genre_ids")]
        public List<int> GenreIds { get; set; } = [];
    }

    private sealed class TmdbImagesResponse
    {
        public List<TmdbImageEntry> Posters { get; set; } = [];
        public List<TmdbImageEntry> Backdrops { get; set; } = [];
    }

    private sealed class TmdbImageEntry
    {
        [JsonPropertyName("file_path")]
        public string? FilePath { get; set; }

        [JsonPropertyName("iso_639_1")]
        public string? Iso6391 { get; set; }
    }

    private sealed class TmdbMovieDetail
    {
        public int Id { get; set; }
        private string? _releaseDate;
        private TmdbCollectionSummary? _collection;
        [JsonIgnore] public bool ReleaseDateProvided { get; private set; }
        [JsonIgnore] public bool CollectionProvided { get; private set; }
        public string? Title { get; set; }
        [JsonPropertyName("original_title")]
        public string? OriginalTitle { get; set; }
        [JsonPropertyName("original_language")]
        public string? OriginalLanguage { get; set; }
        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get => _releaseDate; set { _releaseDate = value; ReleaseDateProvided = true; } }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
        [JsonPropertyName("backdrop_path")]
        public string? BackdropPath { get; set; }
        [JsonPropertyName("vote_average")]
        public double VoteAverage { get; set; }
        public List<TmdbGenre> Genres { get; set; } = [];
        [JsonPropertyName("runtime")]
        public int? RawRuntime { get; set; }
        [JsonIgnore]
        public int Runtime => RawRuntime.GetValueOrDefault();
        public long Budget { get; set; }
        public long Revenue { get; set; }
        [JsonPropertyName("belongs_to_collection")]
        public TmdbCollectionSummary? BelongsToCollection { get => _collection; set { _collection = value; CollectionProvided = true; } }
        [JsonPropertyName("alternative_titles")]
        public TmdbMovieAlternativeTitles? AlternativeTitles { get; set; }
        public TmdbMovieTranslations? Translations { get; set; }
        [JsonPropertyName("production_countries")]
        public List<TmdbProductionCountry> ProductionCountries { get; set; } = [];
        [JsonPropertyName("production_companies")]
        public List<TmdbProductionCompany> ProductionCompanies { get; set; } = [];
        public TmdbCredits? Credits { get; set; }
        public TmdbVideos? Videos { get; set; }
        [JsonPropertyName("release_dates")]
        public TmdbMovieReleaseDates? ReleaseDates { get; set; }
        public string? Overview { get; set; }
    }

    private sealed class TmdbCollectionSummary
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    private sealed class TmdbTvDetail
    {
        public int Id { get; set; }
        [JsonPropertyName("number_of_seasons")]
        public int? NumberOfSeasons { get; set; }
        [JsonPropertyName("number_of_episodes")]
        public int? NumberOfEpisodes { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("original_name")]
        public string? OriginalName { get; set; }
        public string? Status { get; set; }
        [JsonPropertyName("original_language")]
        public string? OriginalLanguage { get; set; }
        [JsonPropertyName("first_air_date")]
        public string? FirstAirDate { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
        [JsonPropertyName("backdrop_path")]
        public string? BackdropPath { get; set; }
        [JsonPropertyName("vote_average")]
        public double VoteAverage { get; set; }
        public List<TmdbGenre> Genres { get; set; } = [];
        private List<TmdbSeasonSummary> _seasons = [];
        public List<TmdbSeasonSummary> Seasons
        {
            get => _seasons;
            set { _seasons = value ?? []; SeasonsProvided = value is not null; }
        }
        [JsonIgnore]
        public bool SeasonsProvided { get; private set; }
        [JsonPropertyName("episode_run_time")]
        public List<int> EpisodeRunTime { get; set; } = [];
        [JsonPropertyName("production_countries")]
        public List<TmdbProductionCountry> ProductionCountries { get; set; } = [];
        [JsonPropertyName("production_companies")]
        public List<TmdbProductionCompany> ProductionCompanies { get; set; } = [];
        public TmdbCredits? Credits { get; set; }
        public TmdbVideos? Videos { get; set; }
        [JsonPropertyName("content_ratings")]
        public TmdbContentRatings? ContentRatings { get; set; }
        [JsonPropertyName("aggregate_credits")]
        public TmdbAggregateCredits? AggregateCredits { get; set; }
        public string? Overview { get; set; }
    }

    private sealed class TmdbSeasonSummary
    {
        public int Id { get; set; }
        [JsonPropertyName("season_number")]
        public int SeasonNumber { get; set; }
        public string? Name { get; set; }
        public string? Overview { get; set; }
        [JsonPropertyName("air_date")]
        public string? AirDate { get; set; }
        [JsonPropertyName("episode_count")]
        public int EpisodeCount { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
    }

    private sealed class TmdbTvSeasonDetail
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
        public string? Overview { get; set; }
        private List<TmdbSeasonEpisode> _episodes = [];
        public List<TmdbSeasonEpisode> Episodes
        {
            get => _episodes;
            set { _episodes = value ?? []; EpisodesProvided = value is not null; }
        }
        [JsonIgnore]
        public bool EpisodesProvided { get; private set; }
    }

    private sealed class TmdbSeasonEpisode
    {
        public int Id { get; set; }
        [JsonPropertyName("episode_number")]
        public int EpisodeNumber { get; set; }
        public string? Name { get; set; }
        public string? Overview { get; set; }
        [JsonPropertyName("air_date")]
        public string? AirDate { get; set; }
        // TMDB peut renvoyer null pour un épisode encore sans durée.
        // Cela ne doit pas invalider les noms de toute la saison.
        public int? Runtime { get; set; }
        [JsonPropertyName("still_path")]
        public string? StillPath { get; set; }
    }

    private sealed class TmdbMovieReleaseDates
    {
        public List<TmdbMovieReleaseDateRegion> Results { get; set; } = [];
    }

    private sealed class TmdbMovieReleaseDateRegion
    {
        [JsonPropertyName("iso_3166_1")]
        public string? CountryCode { get; set; }
        [JsonPropertyName("release_dates")]
        public List<TmdbMovieReleaseDate> ReleaseDates { get; set; } = [];
    }

    private sealed class TmdbMovieReleaseDate
    {
        public string? Certification { get; set; }
    }

    private sealed class TmdbContentRatings
    {
        public List<TmdbContentRatingRegion> Results { get; set; } = [];
    }

    private sealed class TmdbContentRatingRegion
    {
        [JsonPropertyName("iso_3166_1")]
        public string? CountryCode { get; set; }
        public string? Rating { get; set; }
    }

    private sealed class TmdbRatingRegion
    {
        public string? CountryCode { get; init; }
        public IEnumerable<string?> Ratings { get; init; } = [];
    }

    private sealed class TmdbGenre
    {
        public string? Name { get; set; }
    }

    private sealed class TmdbCredits
    {
        public List<TmdbCastEntry> Cast { get; set; } = [];
        public List<TmdbCrewEntry> Crew { get; set; } = [];
    }

    private sealed class TmdbAggregateCredits
    {
        public List<TmdbAggregateCastEntry> Cast { get; set; } = [];
    }

    private sealed class TmdbAggregateCastEntry
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("profile_path")]
        public string? ProfilePath { get; set; }
        public List<TmdbAggregateCastRole> Roles { get; set; } = [];
    }

    private sealed class TmdbAggregateCastRole
    {
        public string? Character { get; set; }
    }

    private interface TmdbNamedValue
    {
        string? Name { get; }
    }

    private sealed class TmdbProductionCountry : TmdbNamedValue
    {
        [JsonPropertyName("iso_3166_1")]
        public string? CountryCode { get; set; }
        public string? Name { get; set; }
    }

    private sealed class TmdbProductionCompany : TmdbNamedValue
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    private sealed class TmdbCrewEntry
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Job { get; set; }
        public string? Department { get; set; }
    }

    private sealed class TmdbCastEntry
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Character { get; set; }
        [JsonPropertyName("profile_path")]
        public string? ProfilePath { get; set; }
    }

    private sealed class TmdbVideos
    {
        public List<TmdbVideo> Results { get; set; } = [];
    }

    private sealed class TmdbVideo
    {
        public string? Key { get; set; }
        public string? Site { get; set; }
        public string? Type { get; set; }
        public bool Official { get; set; }
    }

    private sealed class TmdbPersonSearchResponse
    {
        public List<TmdbPersonSearchResult> Results { get; set; } = [];
        [JsonPropertyName("total_pages")]
        public int TotalPages { get; set; } = 1;
    }

    private sealed class TmdbPersonSearchResult
    {
        public int Id { get; set; }
        [JsonPropertyName("known_for")]
        public List<TmdbPersonKnownFor> KnownFor { get; set; } = [];
    }

    private sealed class TmdbPersonKnownFor
    {
        public int Id { get; set; }
        public string? Title { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("original_title")]
        public string? OriginalTitle { get; set; }
        [JsonPropertyName("original_name")]
        public string? OriginalName { get; set; }
        [JsonPropertyName("media_type")]
        public string? MediaType { get; set; }
        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get; set; }
        [JsonPropertyName("first_air_date")]
        public string? FirstAirDate { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
    }

    private sealed class TmdbPersonDetail
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("stage_name")]
        public string? StageName { get; set; }
        [JsonPropertyName("also_known_as")]
        public List<string> AlsoKnownAs { get; set; } = [];
        public string? Biography { get; set; }
        [JsonPropertyName("known_for_department")]
        public string? KnownForDepartment { get; set; }
        public int Gender { get; set; }
        public string? Birthday { get; set; }
        [JsonPropertyName("place_of_birth")]
        public string? PlaceOfBirth { get; set; }
        [JsonPropertyName("profile_path")]
        public string? ProfilePath { get; set; }
        [JsonPropertyName("combined_credits")]
        public TmdbCombinedCredits? CombinedCredits { get; set; }
        [JsonPropertyName("external_ids")]
        public TmdbExternalIds? ExternalIds { get; set; }
    }

    private sealed class TmdbPersonProfileDetail
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("profile_path")]
        public string? ProfilePath { get; set; }
    }

    private sealed class TmdbCombinedCredits
    {
        public List<TmdbPersonCredit> Cast { get; set; } = [];
        public List<TmdbPersonCredit> Crew { get; set; } = [];
    }

    private sealed class TmdbPersonCredit
    {
        public int Id { get; set; }
        public string? Title { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("original_title")]
        public string? OriginalTitle { get; set; }
        [JsonPropertyName("original_name")]
        public string? OriginalName { get; set; }
        [JsonPropertyName("media_type")]
        public string? MediaType { get; set; }
        [JsonPropertyName("character")]
        public string? Character { get; set; }
        [JsonPropertyName("job")]
        public string? Job { get; set; }
        public string? Department { get; set; }
        [JsonPropertyName("episode_count")]
        public int? EpisodeCount { get; set; }
        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get; set; }
        [JsonPropertyName("first_air_date")]
        public string? FirstAirDate { get; set; }
        [JsonPropertyName("poster_path")]
        public string? PosterPath { get; set; }
        public double Popularity { get; set; }
    }

    private sealed class TmdbExternalIds
    {
        [JsonPropertyName("instagram_id")]
        public string? InstagramId { get; set; }
        [JsonPropertyName("facebook_id")]
        public string? FacebookId { get; set; }
        [JsonPropertyName("twitter_id")]
        public string? TwitterId { get; set; }
        [JsonPropertyName("tiktok_id")]
        public string? TikTokId { get; set; }
        [JsonPropertyName("youtube_id")]
        public string? YouTubeId { get; set; }
    }

    private sealed class TmdbEpisodeDetail
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Overview { get; set; }
        [JsonPropertyName("air_date")]
        public string? AirDate { get; set; }
        public int? Runtime { get; set; }
        [JsonPropertyName("still_path")]
        public string? StillPath { get; set; }
    }

    [GeneratedRegex(@"(?ix)(?:\bS(?<season>\d{1,2})[ ._-]*E(?<episode>\d{1,3})\b|\b(?<season>\d{1,2})x(?<episode>\d{1,3})\b)")]
    private static partial Regex EpisodePattern();

    [GeneratedRegex(@"(?ix)\b(?:season|saison|s)\s*(?<season>\d{1,2})\b")]
    private static partial Regex SeasonPattern();

    // Les médiathèques de séries utilisent souvent une arborescence de type
    // Série\S1\E01.mkv. Le préfixe E/Épisode doit donc être reconnu comme le
    // numéro d'épisode, au même titre que 01 ou 01 - Titre.
    [GeneratedRegex(@"^\s*(?:E(?:pisode)?\s*)?(?<episode>\d{1,3})(?:\s*[-._])?", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingEpisodePattern();

    [GeneratedRegex(@"\b(?:18|19|20)\d{2}\b")]
    private static partial Regex YearPattern();

    [GeneratedRegex(@"\[[^\]]*\]|\([^\)]*(?:1080p|720p|2160p|x264|x265|hevc|web[- ]?dl|bluray)[^\)]*\)")]
    private static partial Regex BracketTagPattern();

    [GeneratedRegex(@"(?ix)\b(?:2160p|1080p|720p|576p|480p|4k|8k|hdr10?\+?|dv|dolby[ .-]?vision|web[- .]?dl|web[- .]?rip|blu[- .]?ray|bdrip|dvdrip|remux|proper|repack|extended|unrated|x26[45]|h\.26[45]|hevc|av1|aac|dts(?:-hd)?|truehd|atmos|5\.1|7\.1|10bit)\b")]
    private static partial Regex TechnicalTagPattern();

    [GeneratedRegex(@"^\s*\d{1,4}\s*[-._]+\s*")]
    private static partial Regex LeadingOrderPattern();
}
