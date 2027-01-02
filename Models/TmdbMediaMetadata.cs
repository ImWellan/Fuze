namespace FusePlayer.Models;

// Source evidence is persisted with the object, not inferred from a missing
// local file. Unknown optional legacy data is not proof of source availability.
public enum SourceDataAvailability { Unknown, Available, Unavailable, Failed }
public enum SourceFailureKind { None, Network, RateLimited, SourceTemporary, LocalFile, Authentication, InternalConsistency }
public sealed record SourceDataEvidence(SourceDataAvailability Availability,
    DateTime VerifiedUtc, string Source = "TMDB", int Version = 1, bool SynchronizationFailed = false,
    SourceFailureKind FailureKind = SourceFailureKind.None, string FailureMessage = "", int? HttpStatus = null,
    string? Language = null);
public static class SourceData
{
    public static bool IsVerified(SourceDataEvidence? evidence) => evidence is { Version: 1, Source: "TMDB" } &&
        evidence.VerifiedUtc > DateTime.MinValue && evidence.VerifiedUtc <= DateTime.UtcNow.AddMinutes(5);
    public static bool IsAvailable(IReadOnlyDictionary<string, SourceDataEvidence>? data, string key) =>
        data?.TryGetValue(key, out var evidence) == true && IsVerified(evidence) && evidence!.Availability == SourceDataAvailability.Available;
    public static bool IsUnavailable(IReadOnlyDictionary<string, SourceDataEvidence>? data, string key) =>
        data?.TryGetValue(key, out var evidence) == true && evidence is not null && evidence.Version == 1 &&
        evidence.Source == "TMDB" && evidence.VerifiedUtc > DateTime.MinValue && evidence.VerifiedUtc <= DateTime.UtcNow.AddMinutes(5) &&
        evidence.Availability == SourceDataAvailability.Unavailable;
    public static SourceDataEvidence Verified(bool available) => new(
        available ? SourceDataAvailability.Available : SourceDataAvailability.Unavailable, DateTime.UtcNow);
    // An episode may exist at TMDB without a descriptive title. Its generic
    // label must not be mistaken for an endlessly repairable missing download.
    public static bool HasDescriptiveEpisodeTitle(string? title, int? number)
    {
        var value = title?.Trim();
        return !string.IsNullOrWhiteSpace(value) &&
            !value.Equals($"Épisode {number}", StringComparison.OrdinalIgnoreCase) &&
            !value.Equals($"Episode {number}", StringComparison.OrdinalIgnoreCase);
    }
    public static bool IsRevalidationDue(SourceDataEvidence? evidence) => IsVerified(evidence) &&
        evidence!.Availability == SourceDataAvailability.Unavailable && DateTime.UtcNow - evidence.VerifiedUtc > TimeSpan.FromDays(30);
}

[Flags]
public enum TmdbMediaEditedFields
{
    None = 0,
    DisplayTitle = 1 << 0,
    SortTitle = 1 << 1,
    Overview = 1 << 2,
    ReleaseYear = 1 << 3,
    ContentRating = 1 << 4,
    Poster = 1 << 5,
    Backdrop = 1 << 6,
    SeriesOverview = 1 << 7
}

/// <summary>
/// Correspondance locale entre un fichier de la médiathèque et une fiche TMDB.
/// Les données sont un cache : elles restent disponibles sans connexion après
/// une synchronisation et ne modifient jamais le fichier d'origine.
/// </summary>
public sealed class TmdbMediaMetadata
{
    public Dictionary<string, SourceDataEvidence> SourceData { get; set; } = [];
    // Les propriétés de la fiche sont remplacées lors des mises à jour; une
    // copie superficielle suffit à figer son état avant la synchronisation.
    // Elle permet de comparer la fiche persistée à la fin de la passe sans
    // confondre une mutation temporaire du cache avec une modification réelle.
    public TmdbMediaMetadata CreateSynchronizationSnapshot() =>
        (TmdbMediaMetadata)MemberwiseClone();

    public string FilePath { get; set; } = string.Empty;
    public DateTime FileLastWriteTimeUtc { get; set; }
    public int MetadataSchemaVersion { get; set; }
    public string MediaType { get; set; } = string.Empty;
    public int TmdbId { get; set; }
    public int? SeriesTmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    // Version 1 proves that this exact series/season/episode tuple, not an
    // arbitrary series template, was checked against the season response.
    public int EpisodeAssociationVersion { get; set; }
    public string EpisodeAirDate { get; set; } = string.Empty;
    // Nombre d'épisodes de la saison TMDB 0 (spéciaux) pour la série
    // représentée par cette fiche. Ce champ est conservé avec la fiche afin
    // que la barre d'informations puisse afficher les spéciaux même lorsque
    // le résumé des saisons n'est pas encore chargé en mémoire.
    public int SpecialEpisodeCount { get; set; }
    // Distingue une valeur TMDB vérifiée (y compris zéro) d'une ancienne fiche
    // créée avant la conservation du compteur des épisodes spéciaux.
    public bool SpecialEpisodeCountLoaded { get; set; }
    public string DisplayTitle { get; set; } = string.Empty;
    // Retained separately so local rename templates can use the work's
    // original-language title without fetching TMDB during preview.
    public string OriginalTitle { get; set; } = string.Empty;
    // Statut global de la série fourni par TMDB (Ended, Returning Series, etc.).
    // Il reste attaché aux entrées de la série et de ses épisodes pour que la
    // fiche puisse l'afficher hors ligne.
    public string SeriesStatus { get; set; } = string.Empty;
    public bool SeriesStatusLoaded { get; set; }
    // Titre facultatif utilisé uniquement pour le classement dans la liste.
    // Le titre affiché dans la fiche reste DisplayTitle.
    public string SortTitle { get; set; } = string.Empty;
    // Requête locale ayant produit la correspondance. Elle conserve le nom
    // du dossier (qui peut être traduit) afin de distinguer un alias TMDB
    // valide d'une ancienne fiche appartenant à une autre série.
    public string MatchedQuery { get; set; } = string.Empty;
    // Identité locale du dossier de série qui a produit l'association.
    // Cette portée empêche un cache de synchronisation de réutiliser la fiche
    // d'une autre série portant un titre proche. Les anciennes entrées peuvent
    // rester vides et utilisent alors la validation historique par titre.
    public string AssociationScope { get; set; } = string.Empty;
    // Une association choisie explicitement par l'utilisateur est
    // prioritaire sur les correspondances automatiques. Elle ne doit jamais
    // être remplacée par une synchronisation qui se termine plus tard.
    public bool IsManualAssociation { get; set; }
    // Champs modifiés dans « Modifier la fiche ». La synchronisation peut
    // actualiser les autres métadonnées TMDB, mais ne doit jamais remplacer
    // une valeur protégée par l'utilisateur.
    public TmdbMediaEditedFields UserEditedFields { get; set; }
    public string SecondaryText { get; set; } = string.Empty;
    // Image fixe de l'épisode, distincte de l'affiche de la série. Persistée
    // avec l'association locale pour peindre les cartes de saison au premier
    // rendu, sans téléchargement ni attente du chargement de la fiche.
    public string? EpisodeStillLocalPath { get; set; }
    // Vrai si TMDB a confirmé que l'épisode ne possède pas d'image fixe.
    // Cela évite de refaire une requête chaque fois pour les épisodes sans image.
    public bool EpisodeStillResolved { get; set; }
    public string ReleaseYear { get; set; } = string.Empty;
    public string ContentRating { get; set; } = string.Empty;
    // Toutes les certifications renvoyées par TMDB sont conservées localement
    // pour permettre au pays d’affichage global de changer sans resynchroniser.
    public Dictionary<string, string> CertificationRatingsByCountry { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public string Genres { get; set; } = string.Empty;
    public string Directors { get; set; } = string.Empty;
    public string Writers { get; set; } = string.Empty;
    public string Producers { get; set; } = string.Empty;
    public string Countries { get; set; } = string.Empty;
    public string Studios { get; set; } = string.Empty;
    // Nom de la collection TMDB (pour les films qui en appartiennent à une).
    // Ce champ est facultatif afin de rester compatible avec les anciens
    // caches qui ne le contiennent pas encore.
    public string CollectionName { get; set; } = string.Empty;
    // Official membership, never inferred from a title. Null is compatible
    // with legacy sheets; Loaded distinguishes "no collection" from not fetched.
    public int? CollectionId { get; set; }
    public bool MovieCollectionLoaded { get; set; }
    // Full official movie release date, distinct from the editable release year.
    public string MovieReleaseDate { get; set; } = string.Empty;
    public double? TmdbRating { get; set; }
    public string Overview { get; set; } = string.Empty;
    // Pour une entrée locale correspondant à un épisode, Overview reste le
    // synopsis de cet épisode. La fiche de série utilise ce champ séparé.
    public string SeriesOverview { get; set; } = string.Empty;
    // Distingue un synopsis global vérifié (même absent sur TMDB) d'une
    // ancienne entrée qui ne l'avait jamais récupéré.
    public bool SeriesOverviewLoaded { get; set; }
    public string? PosterLocalPath { get; set; }
    public string? BackdropLocalPath { get; set; }
    public int? RuntimeMinutes { get; set; }
    public long? Budget { get; set; }
    public long? Revenue { get; set; }
    public string? TrailerUrl { get; set; }
    public List<TmdbCastMemberMetadata> Cast { get; set; } = [];
    // Version du chargement des crédits acteurs. La valeur 2 identifie les
    // crédits agrégés des séries (`aggregate_credits`); la valeur 3 marque
    // une distribution réactualisée depuis TMDB lors d'une synchronisation.
    // Les versions permettent de préférer la fiche de cast la plus récente.
    public int CastDataVersion { get; set; }
    public DateTime MatchedUtc { get; set; } = DateTime.UtcNow;
}

public enum SeasonPosterSource { Unknown, SeasonMetadata, SeriesFallback, UserSelection }

/// <summary>
/// Résumé d'une saison TMDB affichable dans la fiche d'une série.
/// Les images sont mises en cache localement par le service TMDB.
/// </summary>
public sealed class TmdbSeriesSeasonMetadata
{
    public Dictionary<string, SourceDataEvidence> SourceData { get; set; } = [];
    // Presentation-only local season (numbered or custom); not a TMDB season.
    public bool IsLocalCustomSeason { get; set; }
    public int SeriesTmdbId { get; set; }
    // Season 0 is a valid local/official specials season and is displayed
    // whenever indexed media belong to it, with or without a TMDB counterpart.
    public int SeasonNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    // No source title was supplied: the Windows interface can localize the fallback on display.
    public bool HasGeneratedName { get; set; }
    // Libellé facultatif utilisé uniquement sur la carte de saison. Le nom
    // principal reste disponible séparément dans la fiche.
    public string SortTitle { get; set; } = string.Empty;
    public string Overview { get; set; } = string.Empty;
    public string AirDate { get; set; } = string.Empty;
    public int EpisodeCount { get; set; }
    public string? PosterLocalPath { get; set; }
    public bool IsUserEdited { get; set; }
    // Null preserves legacy manual choices conservatively. New text-only edits
    // explicitly set false, so they cannot freeze an automatic series fallback.
    public bool? IsPosterUserEdited { get; set; }
    public DateTime PosterSelectionUtc { get; set; }
    public SeasonPosterSource PosterSource { get; set; }
    public string? PosterRemotePath { get; set; }
    public string? SynchronizedPosterLocalPath { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasManualPoster => IsPosterUserEdited ?? IsUserEdited;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSeasonPoster => HasManualPoster ||
        (PosterSource != SeasonPosterSource.SeriesFallback && !string.IsNullOrWhiteSpace(PosterLocalPath) &&
         !System.IO.Path.GetFileName(PosterLocalPath).StartsWith("tv-", StringComparison.OrdinalIgnoreCase));

    public TmdbSeriesSeasonMetadata CreateSnapshot()
    {
        var copy = (TmdbSeriesSeasonMetadata)MemberwiseClone();
        copy.SourceData = new(SourceData ?? []);
        return copy;
    }
}

internal sealed record OtherSeasonMatch(string Type, int Id, int? SeriesId, int? Season,
    int? Episode, string Title, string Subtitle, string Overview, string? Artwork,
    string AirDate, int? RuntimeMinutes, string? ImageReference = null);

/// <summary>
/// Épisode TMDB et, lorsqu'il existe dans la médiathèque, son chemin local.
/// </summary>
public sealed class TmdbSeriesEpisodeMetadata
{
    // View only. Never copied into the official episode table.
    internal string? InsertedAfter { get; init; }
    internal string? LinkedLabel { get; init; }
    internal OtherSeasonMatch? OtherMatch { get; set; }
    // An official row with no verified playback path must not guess one from
    // the original catalogue tuple (which may be superseded by adaptation).
    internal bool IsOfficialListEntry { get; set; }
    // An inferred position/custom folder cannot be matched by TMDB index.
    public bool IsLocalOnly { get; set; }
    public int SeriesTmdbId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public int TmdbId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Overview { get; set; } = string.Empty;
    public string AirDate { get; set; } = string.Empty;
    public int? RuntimeMinutes { get; set; }
    public string? StillLocalPath { get; set; }
    public string? LocalFilePath { get; set; }
}

/// <summary>
/// Résultat léger d'une recherche TMDB. Les détails complets sont chargés
/// seulement lorsque l'utilisateur confirme une association.
/// </summary>
public enum TmdbMovieRuntimeSource { Network, VerifiedCache, Unavailable }

public sealed record TmdbMovieRuntime(int MovieId, int? RawMinutes, TmdbMovieRuntimeSource Source)
{
    public int? Minutes => Source != TmdbMovieRuntimeSource.Unavailable && RawMinutes is > 0 ? RawMinutes : null;
}

public sealed class TmdbMediaSearchResult : System.ComponentModel.INotifyPropertyChanged
{
    private int? _runtimeMinutes;
    private string _matchExplanation = string.Empty;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    internal FusePlayer.Services.MovieAssociationMatchingService.Evidence? MovieMatchEvidence { get; set; }
    public string MatchExplanation
    {
        get => _matchExplanation;
        set
        {
            if (_matchExplanation == value) return;
            _matchExplanation = value;
            PropertyChanged?.Invoke(this, new(nameof(MatchExplanation)));
        }
    }
    public int TmdbId { get; set; }
    public string MediaType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string OriginalTitle { get; set; } = string.Empty;
    public string Overview { get; set; } = string.Empty;
    public int? Year { get; set; }
    public TmdbMovieRuntime? TmdbCandidateRuntime { get; private set; }
    internal bool SetTmdbCandidateRuntime(TmdbMovieRuntime runtime)
    {
        if (MediaType != "movie" || TmdbId <= 0 || TmdbId != runtime.MovieId) return false;
        TmdbCandidateRuntime = runtime;
        PropertyChanged?.Invoke(this, new(nameof(TmdbCandidateRuntime)));
        return true;
    }
    public int? RuntimeMinutes
    {
        get => _runtimeMinutes;
        set
        {
            if (_runtimeMinutes == value) return;
            _runtimeMinutes = value;
            PropertyChanged?.Invoke(this, new(nameof(RuntimeMinutes)));
        }
    }
    public double Popularity { get; set; }
    public string? PosterPath { get; set; }
    public string? PosterUrl { get; set; }
    public List<int> GenreIds { get; set; } = [];
    public string TypeLabel { get; set; } = string.Empty;
}

public sealed class TmdbCastMemberMetadata
{
    public int TmdbId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Character { get; set; } = string.Empty;
    public string? ProfileLocalPath { get; set; }
}

public sealed class TmdbPersonMetadata
{
    public Dictionary<string, SourceDataEvidence> SourceData { get; set; } = [];
    public int DataVersion { get; set; }
    // Older records were fetched in full. A profile-prefetched record can
    // deliberately omit biography (bit 1) or filmography (bit 2), then the
    // actor page upgrades it on demand without treating it as complete.
    public int CachedDetailFlags { get; set; } = 3;
    public int TmdbId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string StageName { get; set; } = string.Empty;
    public List<string> AlsoKnownAs { get; set; } = [];
    public string Biography { get; set; } = string.Empty;
    public string? BiographyLanguage { get; set; }
    // Presence facts in a lightweight health projection are not empty content.
    // Null on full authoritative sheets; never write projections back to SQL.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasCachedBiography { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasCachedFilmography { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLocalBiography => HasCachedBiography ?? !string.IsNullOrWhiteSpace(Biography);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLocalFilmography => HasCachedFilmography ?? Credits is { Count: > 0 };
    public string KnownForDepartment { get; set; } = string.Empty;
    public string Gender { get; set; } = string.Empty;
    public DateTime? Birthday { get; set; }
    public string PlaceOfBirth { get; set; } = string.Empty;
    public string? ProfileLocalPath { get; set; }
    public string? Instagram { get; set; }
    public string? Facebook { get; set; }
    public string? Twitter { get; set; }
    public string? TikTok { get; set; }
    public string? YouTube { get; set; }
    public List<TmdbKnownForMetadata> KnownFor { get; set; } = [];
    public List<TmdbPersonCreditMetadata> Credits { get; set; } = [];
}

public sealed class TmdbKnownForMetadata
{
    public int TmdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public string Year { get; set; } = string.Empty;
    public string? PosterLocalPath { get; set; }
}

public sealed class TmdbPersonCreditMetadata
{
    public int TmdbId { get; set; }
    public string MediaType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public List<TmdbPersonCreditRoleMetadata> Roles { get; set; } = [];
}

public sealed class TmdbPersonCreditRoleMetadata
{
    public string Department { get; set; } = string.Empty;
    public string Job { get; set; } = string.Empty;
    public string Character { get; set; } = string.Empty;
    public int? EpisodeCount { get; set; }
}

/// <summary>
/// Média appartenant à la même collection TMDB qu'un film. L'interface ne le
/// présente que lorsqu'un fichier correspondant existe dans la médiathèque
/// actuellement ouverte.
/// </summary>
public sealed class TmdbRelatedMediaMetadata
{
    public int TmdbId { get; set; }
    public string MediaType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Year { get; set; } = string.Empty;
    public double Popularity { get; set; }
    public string? PosterLocalPath { get; set; }
}

/// <summary>
/// Variante d'affiche ou de fond fournie par la galerie d'images TMDB.
/// Remote descriptor only. Thumbnails and final-size choices load independently.
/// </summary>
public sealed class TmdbArtworkOption
{
    public string RemotePath { get; set; } = string.Empty;
    public bool IsBackdrop { get; set; }
}

/// <summary>
/// Lot atomique utilisé par Fuze Library pour enregistrer une modification de
/// fiche de saison sans effectuer l’écriture du cache sur le thread WPF.
/// </summary>
public sealed class TmdbSeasonEditRequest
{
    public int SeriesTmdbId { get; set; }
    public string Language { get; set; } = string.Empty;
    public List<TmdbSeriesSeasonMetadata> Seasons { get; set; } = [];
}

public sealed class TmdbMetadataCache
{
    public List<TmdbMediaMetadata> Entries { get; set; } = [];
}

public sealed record TmdbSynchronizationReport(
    int Matched,
    int Cached,
    int Unmatched,
    int Skipped,
    int Failed,
    int Inspected = 0,
    int NewFiles = 0,
    int Modified = 0,
    TmdbSynchronizationProblem[]? Problems = null);

/// <summary>
/// Problème concret rencontré pendant une inspection TMDB. Le chemin local
/// reste l'identifiant stable utilisé pour naviguer et relancer une vérification
/// ciblée sans rescanner la médiathèque entière.
/// </summary>
public sealed class TmdbSynchronizationProblem
{
    public string LibraryName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string MediaTitle { get; set; } = string.Empty;
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string ProblemType { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public DateTime DetectedUtc { get; set; } = DateTime.UtcNow;

    public string StableKey =>
        $"{LibraryName}|{FilePath}|{ProblemType}";
}

public sealed class TmdbNotConfiguredException : InvalidOperationException
{
    public TmdbNotConfiguredException()
        : base("TMDB is not configured.")
    {
    }
}
