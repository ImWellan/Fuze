using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum LocalAvailabilityState
{
    Complete,
    MetadataReady,
    PartialImages,
    IncompleteActors,
    Downloading,
    Error,
    Stale,
    Incomplete
}

internal enum SynchronizationDataState { Synchronized, MissingLocally, Failed, UnavailableAtSource, Stale, Unknown, Synchronizing }
internal enum LocalDataFileState { None, Missing, Empty, Corrupt, Unreadable, InvalidPath }
// Identity is a Fuse Media ID or TMDB Person ID, never a display name.
internal sealed record LocalAvailabilityTarget(string Identity, string Field, string Language,
    int PersonId = 0, string MediaPath = "", int SeriesId = 0, int? SeasonNumber = null)
{
    internal string ObjectKey => $"{(PersonId > 0 ? "person" : SeasonNumber.HasValue ? "season" : "media")}:{Identity}:" +
        (PersonId > 0 && Field is "Portrait" or "PortraitOriginal" or "PortraitReference" or "PortraitThumbnails" ? "*" :
            PersonId > 0 ? TmdbPersonStore.NormalizeLanguage(Language) : Language);
    internal string Key => ObjectKey + ":" + Field;
}
internal sealed record LocalAvailabilityItem(string Name, bool Ready,
    string Detail = "", SynchronizationDataState? SynchronizationState = null,
    LocalAvailabilityTarget? Target = null, bool SourceVerifiedAvailable = false,
    SourceFailureKind FailureKind = SourceFailureKind.None, string ResourcePath = "",
    LocalDataFileState FileState = LocalDataFileState.None, bool RequiredAtSource = false)
{
    public bool IsUnavailableAtSource => SynchronizationState == SynchronizationDataState.UnavailableAtSource;
    [JsonIgnore]
    public string DisplayName => LocalAvailabilityCopy.Name(Name);
    [JsonIgnore]
    public string DisplayDetail => LocalAvailabilityCopy.Detail(Detail);
    public string StatusLabel => SynchronizationState switch
    {
        SynchronizationDataState.UnavailableAtSource => "Non disponible",
        SynchronizationDataState.Failed => FailureKind switch
        {
            SourceFailureKind.RateLimited => "Limitation de requêtes — à réessayer",
            SourceFailureKind.Network or SourceFailureKind.SourceTemporary => "Erreur temporaire — à réessayer",
            SourceFailureKind.LocalFile => "Erreur locale",
            SourceFailureKind.Authentication => "Accès TMDB refusé",
            _ => "Erreur"
        },
        SynchronizationDataState.Stale => "Obsolète",
        SynchronizationDataState.Unknown => "À vérifier",
        SynchronizationDataState.Synchronizing => "Synchronisation en cours…",
        _ => Ready ? "Disponible localement" : "Manquant"
    };
    [JsonIgnore]
    public string DisplayStatusLabel => SynchronizationState switch
    {
        SynchronizationDataState.UnavailableAtSource => LocalizationService.GetKey("Library.Availability.Status.Unavailable"),
        SynchronizationDataState.Failed => FailureKind switch
        {
            SourceFailureKind.RateLimited => LocalizationService.GetKey("Library.Availability.Status.RateLimited"),
            SourceFailureKind.Network or SourceFailureKind.SourceTemporary => LocalizationService.GetKey("Library.Availability.Status.TemporaryError"),
            SourceFailureKind.LocalFile => LocalizationService.GetKey("Library.Availability.Status.LocalError"),
            SourceFailureKind.Authentication => LocalizationService.GetKey("Library.Availability.Status.AccessDenied"),
            _ => LocalizationService.GetKey("Library.Availability.Status.Error")
        },
        SynchronizationDataState.Stale => LocalizationService.GetKey("Library.Availability.Status.Stale"),
        SynchronizationDataState.Unknown => LocalizationService.GetKey("Library.Availability.Status.ToCheck"),
        SynchronizationDataState.Synchronizing => LocalizationService.GetKey("Library.Availability.Status.Synchronizing"),
        _ => Ready ? LocalizationService.GetKey("Library.Availability.Status.Available")
            : LocalizationService.GetKey("Library.Availability.Status.Missing")
    };
    internal bool CanSynchronize => Target is not null && SourceVerifiedAvailable && SynchronizationState is
        SynchronizationDataState.MissingLocally or SynchronizationDataState.Failed or SynchronizationDataState.Stale;
}

internal sealed record LocalAvailabilityResult(LocalAvailabilityState State,
    IReadOnlyList<LocalAvailabilityItem> Items, string Explanation = "",
    IReadOnlyList<int>? FailedPersonIds = null,
    IReadOnlyList<LocalAvailabilityTarget>? SynchronizationTargets = null,
    IReadOnlyList<LocalAvailabilityTarget>? VerificationTargets = null, int UnavailableCount = 0,
    IReadOnlyList<LocalAvailabilityItem>? BlockingItems = null)
{
    // Runtime-only leaf observations for exact post-write verification. Never
    // serialize all ready leaves into the persistent validation cache.
    internal IReadOnlyList<LocalAvailabilityItem>? ObservedItems { get; init; }
    internal int SynchronizableCount => SynchronizationTargets?.Count ?? 0;
    internal bool IsComplete => State == LocalAvailabilityState.Complete;
    internal string DisplayExplanation => LocalAvailabilityCopy.Explanation(Explanation);
    internal string Label => State switch
    {
        LocalAvailabilityState.Complete => LocalizationService.GetKey("Library.Availability.Complete"),
        LocalAvailabilityState.MetadataReady => LocalizationService.GetKey("Library.Availability.MetadataReady"),
        LocalAvailabilityState.PartialImages => LocalizationService.GetKey("Library.Availability.PartialImages"),
        LocalAvailabilityState.IncompleteActors => LocalizationService.GetKey("Library.Availability.IncompleteActors"),
        LocalAvailabilityState.Downloading => LocalizationService.GetKey("Library.Availability.Downloading"),
        LocalAvailabilityState.Error => LocalizationService.GetKey("Library.Availability.Error"),
        LocalAvailabilityState.Stale => LocalizationService.GetKey("Library.Availability.Stale"),
        _ => LocalizationService.GetKey("Library.Availability.Incomplete")
    };
    internal string Details => string.Join(Environment.NewLine,
        new[] { Label, LocalizationService.GetKey("Library.Availability.DataOnly"),
                DisplayExplanation }.Where(value => !string.IsNullOrWhiteSpace(value))
            .Concat(Items.Select(item => LocalizationService.FormatKey("Library.Availability.FieldStatus",
                item.DisplayName, item.DisplayStatusLabel) +
                (string.IsNullOrWhiteSpace(item.Detail) ? "" : " — " + item.DisplayDetail))));
}

internal sealed record LibraryAvailabilitySummary(int Complete, int Total,
    int Errors, int Stale, int Incomplete)
{
    internal string Label => LocalizationService.FormatKey("Library.Availability.Summary", Complete, Total);
    internal string Details => LocalizationService.FormatKey("Library.Availability.SummaryDetails", Incomplete, Errors, Stale);
}

internal sealed record LibraryAvailabilityEvaluation(
    LibraryAvailabilitySummary Summary, IReadOnlyList<string> IncompletePaths,
    IReadOnlyList<LocalAvailabilityTarget> Targets, LocalAvailabilityResult? MediaResult = null);

/// <summary>
/// Describes verified local availability; it never downloads or edits a media.
/// Only the detail view and scheduled library aggregation call the evaluators.
/// UI cards read the small in-memory snapshot, never the filesystem.
/// </summary>
internal sealed partial class LocalAvailabilityService
{
    internal static LocalAvailabilityService Shared { get; } = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Revision, int SeriesCount,
        DateTime CheckedUtc, string Language, string Scope,
        LocalAvailabilityResult Value)> _media =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int, string), (long Revision, DateTime CheckedUtc,
        LocalAvailabilityResult Value)> _people = [];
    private readonly HashSet<string> _targetSynchronizations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _targetObjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Message, SourceFailureKind Kind)> _targetErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Length, DateTime WrittenUtc,
        bool Valid)> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LocalDataFileState> _imageIssues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Completed, long Total, string Stage)>
        _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _actorErrors = [];
    private long _evaluationLogCounter;
    private long _revision;
    private FileSystemWatcher? _imagesWatcher;
    private FileSystemWatcher? _thumbnailsWatcher;

    internal event Action? Changed;
    internal event Action<string>? CacheFileChanged;

    private LocalAvailabilityService()
    {
        CacheProfileService.Changed += Invalidate;
        MediaRepository.Shared.Changed += (_, change) => InvalidateValidation(change);
        MediaRepository.Shared.PersonChanged += id =>
        {
            _dirtyValidationPeople[id] = DateTime.UtcNow.Ticks;
            lock (_gate) _actorErrors.Remove(id);
            Invalidate();
        };
        MediaRepository.Shared.SeriesChanged += id => { _dirtyValidationSeries[id] = DateTime.UtcNow.Ticks; Invalidate(); };
        Watch(FuzeStoragePaths.ImagesDirectory, ref _imagesWatcher);
        Watch(FuzeStoragePaths.ThumbnailsDirectory, ref _thumbnailsWatcher);
    }

    private void Watch(string directory, ref FileSystemWatcher? watcher)
    {
        try
        {
            Directory.CreateDirectory(directory);
            watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size |
                    NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            watcher.Changed += (_, e) => InvalidateFile(e.FullPath);
            watcher.Created += (_, e) => InvalidateFile(e.FullPath);
            watcher.Deleted += (_, e) => InvalidateFile(e.FullPath);
            watcher.Renamed += (_, e) => { InvalidateFile(e.OldFullPath); InvalidateFile(e.FullPath); };
            watcher.Error += (_, e) =>
            {
                BackgroundSchedulerTrace.Event("LOCAL_DATA_ERROR",
                    $"watcher={directory} error={e.GetException().Message}");
                Invalidate();
            };
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            BackgroundSchedulerTrace.Event("LOCAL_DATA_ERROR",
                $"watcher={directory} error={error.Message}");
        }
    }

    private void EnsureWatchingCurrentCache()
    {
        lock (_gate)
        {
            var images = FuzeStoragePaths.ImagesDirectory;
            if (!string.Equals(_imagesWatcher?.Path, images,
                    StringComparison.OrdinalIgnoreCase))
            {
                _imagesWatcher?.Dispose();
                _imagesWatcher = null;
                Watch(images, ref _imagesWatcher);
                _images.Clear();
                _media.Clear();
                _people.Clear();
            }
            var thumbnails = FuzeStoragePaths.ThumbnailsDirectory;
            if (!string.Equals(_thumbnailsWatcher?.Path, thumbnails,
                    StringComparison.OrdinalIgnoreCase))
            {
                _thumbnailsWatcher?.Dispose();
                _thumbnailsWatcher = null;
                Watch(thumbnails, ref _thumbnailsWatcher);
                _media.Clear();
            }
        }
    }

    private void InvalidateFile(string path)
    {
        if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
        _dirtyValidationArtifacts[path] = DateTime.UtcNow.Ticks;
        lock (_gate) _images.Remove(path);
        Invalidate();
        CacheFileChanged?.Invoke(path);
    }

    internal void Invalidate()
    {
        lock (_gate)
        {
            _revision++;
            _media.Clear();
            _people.Clear();
        }
        Changed?.Invoke();
    }

    internal LocalAvailabilityResult? PeekMedia(string path,
        int? seriesCount = null, string? language = null, string? scope = null)
    {
        lock (_gate)
            return _media.TryGetValue(path, out var item) &&
                item.Revision == _revision &&
                (language is null || item.Language == ValidationLanguage(language)) &&
                (scope is null || item.Scope == scope) &&
                (seriesCount is null || item.SeriesCount == seriesCount.Value) &&
                DateTime.UtcNow - item.CheckedUtc < TimeSpan.FromMinutes(2)
                ? item.Value : null;
    }

    internal LocalAvailabilityResult? PeekPerson(int personId, string? language = null)
    {
        lock (_gate)
            return _people.TryGetValue((personId, TmdbPersonStore.NormalizeLanguage(TmdbMetadataService.ResolveLanguage(language))), out var item) &&
                item.Revision == _revision &&
                DateTime.UtcNow - item.CheckedUtc < TimeSpan.FromMinutes(2)
                ? item.Value : null;
    }

    internal void Begin(string path, long completed, long total, string stage)
    {
        lock (_gate) _active[path] = (completed, total, stage);
        Invalidate();
    }

    internal void BeginBatch(IEnumerable<string> paths, long total,
        string stage)
    {
        lock (_gate)
            foreach (var path in paths)
                _active[path] = (0, total, stage);
        Invalidate();
    }

    internal void End(string path, string? error = null)
    {
        lock (_gate)
        {
            _active.Remove(path);
            if (string.IsNullOrWhiteSpace(error)) _errors.Remove(path);
            else _errors[path] = error;
        }
        Invalidate();
    }

    internal void EndBatch(IEnumerable<string> paths, string? error = null)
    {
        lock (_gate)
            foreach (var path in paths)
            {
                _active.Remove(path);
                if (string.IsNullOrWhiteSpace(error)) _errors.Remove(path);
                else _errors[path] = error;
            }
        Invalidate();
    }

    internal void RecordPersonFailure(int personId, string reason)
    {
        lock (_gate) _actorErrors[personId] = reason;
        Invalidate();
    }

    internal void ClearMediaError(string path)
    {
        lock (_gate) _errors.Remove(path);
        Invalidate();
    }

    internal LocalAvailabilityTarget[] BeginTargetedSynchronization(IEnumerable<LocalAvailabilityTarget> targets)
    {
        LocalAvailabilityTarget[] claimed;
        lock (_gate)
        {
            claimed = targets.DistinctBy(target => target.Key).GroupBy(target => target.ObjectKey)
                .Where(group => !_targetObjects.Contains(group.Key)).SelectMany(group => group).ToArray();
            foreach (var target in claimed)
            { _targetSynchronizations.Add(target.Key); _targetObjects.Add(target.ObjectKey); _targetErrors.Remove(target.Key); }
        }
        if (claimed.Length > 0) Invalidate();
        return claimed;
    }

    private TaskCompletionSource _targetSynchronizationChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task TargetSynchronizationChanged { get { lock (_gate) return _targetSynchronizationChanged.Task; } }

    internal void CompleteTargetedItem(LocalAvailabilityTarget target, string? error = null, SourceFailureKind failureKind = SourceFailureKind.None)
    {
        lock (_gate)
        {
            _targetSynchronizations.Remove(target.Key);
            if (error is not null) _targetErrors[target.Key] = (error, failureKind);
            else { _targetErrors.Remove(target.Key); _actorErrors.Remove(target.PersonId); _errors.Remove(target.MediaPath); }
        }
        Invalidate();
    }

    internal void EndTargetedSynchronization(IEnumerable<LocalAvailabilityTarget> targets)
    {
        lock (_gate)
        {
            foreach (var target in targets) { _targetSynchronizations.Remove(target.Key); _targetObjects.Remove(target.ObjectKey); }
            var previous = _targetSynchronizationChanged;
            _targetSynchronizationChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
        Invalidate();
    }

    private LocalAvailabilityItem DataItem(string name, bool ready, string key,
        IReadOnlyDictionary<string, SourceDataEvidence>? evidence, LocalAvailabilityTarget? target,
        string detail = "", bool knownAvailable = false, bool obsolete = false, bool unavailableObject = false,
        string? resourcePath = null)
    {
        var absentAtSource = unavailableObject || SourceData.IsUnavailable(evidence, key);
        if (absentAtSource) obsolete = false; // Retained valid local data need no impossible refresh.
        var unavailable = !ready && absentAtSource;
        var source = evidence?.GetValueOrDefault(key);
        if (!ready && detail.Length == 0 && source?.FailureMessage is { Length: > 0 } message)
            detail = message;
        var failed = SourceData.IsVerified(source) &&
            (source!.SynchronizationFailed || source.Availability == SourceDataAvailability.Failed);
        var state = unavailable ? SynchronizationDataState.UnavailableAtSource
            : ready && !obsolete ? SynchronizationDataState.Synchronized
            : obsolete && (knownAvailable || SourceData.IsAvailable(evidence, key)) ? SynchronizationDataState.Stale
            : failed ? SynchronizationDataState.Failed
            : knownAvailable || SourceData.IsAvailable(evidence, key) ? SynchronizationDataState.MissingLocally
            : SynchronizationDataState.Unknown;
        var failureKind = source?.FailureKind ?? SourceFailureKind.None;
        lock (_gate)
        {
            if (!unavailable && target is not null && (!ready || obsolete))
            {
                if (_targetSynchronizations.Contains(target.Key)) state = SynchronizationDataState.Synchronizing;
                else if (_targetErrors.TryGetValue(target.Key, out var error))
                {
                    state = SynchronizationDataState.Failed; detail = error.Message;
                    if (error.Kind != SourceFailureKind.None) failureKind = error.Kind;
                }
            }
        }
        var required = target?.Field is "Title" or "Metadata";
        var fileState = LocalDataFileState.None;
        if (!ready && !string.IsNullOrWhiteSpace(resourcePath))
            lock (_gate) fileState = _imageIssues.GetValueOrDefault(resourcePath);
        return new(name, unavailable && !required || ready && !obsolete, detail, state, target,
            !unavailable && (knownAvailable || SourceData.IsAvailable(evidence, key)), failureKind,
            resourcePath ?? "", fileState, required);
    }

    private LocalAvailabilityResult BuildResult(IReadOnlyList<LocalAvailabilityItem> items,
        IReadOnlyList<LocalAvailabilityItem>? allData = null, string legacyError = "")
    {
        var data = allData ?? items;
        var missing = data.Any(item => !item.Ready);
        var running = data.Any(item => item.SynchronizationState == SynchronizationDataState.Synchronizing);
        lock (_gate) running |= data.Any(item => item.Target is not null && _targetSynchronizations.Contains(item.Target.Key));
        var state = !missing ? LocalAvailabilityState.Complete
            : running ? LocalAvailabilityState.Downloading
            : data.Any(item => item.SynchronizationState == SynchronizationDataState.Failed) || legacyError.Length > 0 ? LocalAvailabilityState.Error
            : data.Any(item => item.SynchronizationState == SynchronizationDataState.Stale) ? LocalAvailabilityState.Stale
            : data.Any(item => !item.Ready && item.Target?.Field is "Portrait" or "PortraitOriginal" or "PortraitThumbnails" or
                "Poster" or "PosterOriginal" or "PosterThumbnails" or "Backdrop" or "BackdropOriginal" or "BackdropThumbnails" or
                "SeasonPoster" or "SeasonThumbnails" or "EpisodeStill" or "EpisodeThumbnails") ? LocalAvailabilityState.PartialImages
            : data.Any(item => !item.Ready && (item.Target?.PersonId > 0 || item.Target?.Field == "Cast")) ? LocalAvailabilityState.IncompleteActors
            : items.Take(3).All(item => item.Ready) ? LocalAvailabilityState.MetadataReady : LocalAvailabilityState.Incomplete;
        var targets = data.Where(item => item.CanSynchronize).Select(item => item.Target!).DistinctBy(target => target.Key).ToArray();
        var verification = data.Where(item => !item.Ready && item.Target is not null &&
            (item.SynchronizationState == SynchronizationDataState.Unknown ||
                item.SynchronizationState == SynchronizationDataState.Failed && !item.SourceVerifiedAvailable))
            .Select(item => item.Target!).DistinctBy(target => target.Key).ToArray();
        var unavailable = data.Count(item => item.IsUnavailableAtSource);
        var notes = new List<string>();
        if (running) notes.Add("Synchronisation ciblée en cours. Les données déjà présentes sont conservées.");
        if (legacyError.Length > 0 && missing) notes.Add(legacyError);
        if (targets.Length > 0) notes.Add($"{targets.Length:N0} donnée(s) récupérable(s) à synchroniser.");
        if (unavailable > 0) notes.Add($"{unavailable:N0} élément(s) non disponible(s) à la source — ce n’est pas une erreur.");
        if (verification.Length > 0) notes.Add($"{verification.Length:N0} disponibilité(s) à vérifier sur demande, sans requête automatique à l’ouverture.");
        return new(state, items, string.Join("\n", notes),
            data.Where(item => item.SynchronizationState == SynchronizationDataState.Failed && item.Target?.PersonId > 0)
                .Select(item => item.Target!.PersonId).Distinct().ToArray(), targets, verification, unavailable,
            data.Where(item => !item.Ready).ToArray())
        { ObservedItems = data };
    }

    private static LocalAvailabilityItem Aggregate(string name, IReadOnlyList<LocalAvailabilityItem> children)
    {
        var unavailable = children.Count(item => item.IsUnavailableAtSource);
        var required = children.Count - unavailable;
        var ready = children.Count(item => item.Ready && !item.IsUnavailableAtSource);
        var state = children.Any(item => item.SynchronizationState == SynchronizationDataState.Synchronizing) ? SynchronizationDataState.Synchronizing
            : children.Any(item => item.SynchronizationState == SynchronizationDataState.Failed) ? SynchronizationDataState.Failed
            : children.Any(item => item.SynchronizationState == SynchronizationDataState.Stale) ? SynchronizationDataState.Stale
            : children.All(item => item.Ready) ? required == 0 && unavailable > 0 ? SynchronizationDataState.UnavailableAtSource : SynchronizationDataState.Synchronized
            : children.Any(item => item.SynchronizationState == SynchronizationDataState.MissingLocally) ? SynchronizationDataState.MissingLocally
            : SynchronizationDataState.Unknown;
        return new(name, children.All(item => item.Ready),
            $"{ready:N0} / {required:N0}" + (unavailable > 0 ? $" · {unavailable:N0} non disponible(s)" : ""), state);
    }

    internal LocalAvailabilityResult EvaluateMedia(TmdbMediaMetadata? metadata,
        string path, string? language = null, IReadOnlyList<TmdbMediaMetadata>? seriesEpisodes = null)
    {
        var mediaScope = MediaValidationScope(seriesEpisodes);
        var key = path + "|" + ValidationLanguage(language) + "|" + mediaScope;
        lock (_mediaValidationLocks.GetOrAdd(key, _ => new object()))
        {
            var parent = _artifactObservation.Value;
            var parentPeople = _personObservation.Value;
            var cached = PeekMedia(path, seriesEpisodes?.Count ?? 0, language, mediaScope);
            if (cached is not null && _mediaObservations.TryGetValue(key, out var known))
            {
                if (parent is not null) foreach (var item in known.Artifacts) parent[item.Path] = item;
                if (parentPeople is not null) parentPeople.UnionWith(known.People);
                return cached;
            }
            // A cached result without dependency observations cannot authorize
            // durable reuse. Rebuild it once through the same evaluator.
            if (cached is not null) lock (_gate) _media.Remove(path);
            var observation = new Dictionary<string, LocalDataArtifact>(StringComparer.OrdinalIgnoreCase);
            var people = new HashSet<int>();
            _artifactObservation.Value = observation; _personObservation.Value = people;
            try
            {
                var result = EvaluateMediaCore(metadata, path, language, seriesEpisodes);
                if (_mediaObservations.Count >= 2048) _mediaObservations.Clear();
                _mediaObservations[key] = (observation.Values.ToArray(), people.ToArray());
                return result;
            }
            finally
            {
                _artifactObservation.Value = parent; _personObservation.Value = parentPeople;
                if (parent is not null) foreach (var pair in observation) parent[pair.Key] = pair.Value;
                if (parentPeople is not null) parentPeople.UnionWith(people);
            }
        }
    }

    private LocalAvailabilityResult EvaluateMediaCore(TmdbMediaMetadata? metadata,
        string path, string? language, IReadOnlyList<TmdbMediaMetadata>? seriesEpisodes)
    {
        EnsureWatchingCurrentCache();
        var seriesCount = seriesEpisodes?.Count ?? 0;
        var cached = PeekMedia(path, seriesCount, language, MediaValidationScope(seriesEpisodes));
        if (cached is not null) return cached;
        long revision;
        lock (_gate) revision = _revision;
        var policy = CacheProfileService.Current;
        var resolvedLanguage = TmdbMetadataService.ResolveLanguage(language);
        if (metadata is not null && (metadata.Cast?.Count ?? 0) == 0 && seriesEpisodes is { Count: > 0 } &&
            seriesEpisodes.FirstOrDefault(item => (item.Cast?.Count ?? 0) > 0) is { } castOwner)
        {
            metadata = metadata.CreateSynchronizationSnapshot();
            metadata.Cast = castOwner.Cast;
            metadata.CastDataVersion = castOwner.CastDataVersion;
            metadata.SourceData = new(metadata.SourceData ?? []);
            if (castOwner.SourceData.TryGetValue("Cast", out var castEvidence)) metadata.SourceData["Cast"] = castEvidence;
        }
        var identities = MediaRepository.Shared.FindMediaIds(new[] { path }.Concat((seriesEpisodes ?? []).Select(item => item.FilePath)));
        var identity = identities.GetValueOrDefault(path) ?? "";
        var associated = metadata is { TmdbId: > 0 } || metadata?.SeriesTmdbId is > 0;
        var items = new List<LocalAvailabilityItem>();
        var data = new List<LocalAvailabilityItem>();
        LocalAvailabilityTarget? Target(string field)
        {
            var edited = field switch
            {
                "Title" => TmdbMediaEditedFields.DisplayTitle,
                "Synopsis" => TmdbMediaEditedFields.Overview,
                "Poster" or "PosterOriginal" => TmdbMediaEditedFields.Poster,
                "Backdrop" or "BackdropOriginal" => TmdbMediaEditedFields.Backdrop,
                _ => TmdbMediaEditedFields.None
            };
            return associated && identity.Length > 0 && (edited == TmdbMediaEditedFields.None ||
                metadata?.UserEditedFields.HasFlag(edited) != true) ? new(identity, field, resolvedLanguage, MediaPath: path) : null;
        }
        void Add(string name, string field, string sourceKey, bool ready, bool known = false, bool obsolete = false, string detail = "", string? resourcePath = null)
        {
            var item = DataItem(name, ready, sourceKey, metadata?.SourceData, Target(field), detail, known, obsolete,
                metadata?.MediaType == "episode" && sourceKey == "Synopsis" && SourceData.IsUnavailable(metadata.SourceData, "Episode"),
                resourcePath ?? (field.StartsWith("Poster", StringComparison.Ordinal) ? metadata?.PosterLocalPath :
                    field.StartsWith("Backdrop", StringComparison.Ordinal) ? metadata?.BackdropLocalPath : null));
            items.Add(item); data.Add(item);
        }
        items.Add(new("Association TMDB", associated, associated ? "" : "Une association doit être choisie avant la synchronisation.",
            associated ? SynchronizationDataState.Synchronized : SynchronizationDataState.Unknown));
        data.Add(items[^1]);
        Add("Titre", "Title", "Title", !string.IsNullOrWhiteSpace(metadata?.DisplayTitle), associated);
        Add("Synopsis", "Synopsis", "Synopsis", !string.IsNullOrWhiteSpace(metadata?.Overview));
        if (metadata is { MetadataSchemaVersion: < 6 } && associated)
            Add("Métadonnées", "Metadata", "Metadata", true, true, obsolete: true);
        var posterReady = ImageValid(metadata?.PosterLocalPath);
        Add("Affiche", "Poster", "Poster", posterReady);
        if (posterReady && !SourceData.IsUnavailable(metadata?.SourceData, "Poster") && policy.KeepOriginalImages)
            Add("Affiche haute résolution", "PosterOriginal", "Poster", TmdbMetadataService.IsPreferredArtworkVariantReady(metadata?.PosterLocalPath), true);
        var requireBackdrop = CacheProfileService.ActiveProfile is CacheProfile.LocalIntegral or CacheProfile.LocalIntelligent ||
            CacheProfileService.ActiveProfile == CacheProfile.Custom && policy.KeepOriginalImages;
        var backdropReady = ImageValid(metadata?.BackdropLocalPath);
        if (requireBackdrop) Add("Fond", "Backdrop", "Backdrop", backdropReady);
        if (backdropReady && !SourceData.IsUnavailable(metadata?.SourceData, "Backdrop") && policy.KeepOriginalImages)
            Add("Fond haute résolution", "BackdropOriginal", "Backdrop", TmdbMetadataService.IsPreferredArtworkVariantReady(metadata?.BackdropLocalPath), true);
        if (posterReady && !SourceData.IsUnavailable(metadata?.SourceData, "Poster") && policy.PrepareMultipleThumbnailSizes)
        {
            var variants = LibraryThumbnailStore.CountPreparedVariants(metadata?.PosterLocalPath, "poster", true, ImageValid);
            Add("Miniatures d’affiche", "PosterThumbnails", "Poster", variants.Total > 0 && variants.Ready == variants.Total, true, detail: $"{variants.Ready} / {variants.Total}", resourcePath: variants.ProblemPath);
        }
        if (backdropReady && !SourceData.IsUnavailable(metadata?.SourceData, "Backdrop") && policy.PrepareMultipleThumbnailSizes)
        {
            var variants = LibraryThumbnailStore.CountPreparedVariants(metadata?.BackdropLocalPath, "backdrop", true, ImageValid);
            Add("Miniatures de fond", "BackdropThumbnails", "Backdrop", variants.Total > 0 && variants.Ready == variants.Total, true, detail: $"{variants.Ready} / {variants.Total}", resourcePath: variants.ProblemPath);
        }

        if (policy.ActorPreloadDepth > 0 && metadata is not null)
        {
            Add("Distribution", "Cast", "Cast", metadata.CastDataVersion > 0);
            var actors = (metadata.Cast ?? []).Where(actor => actor.TmdbId > 0).DistinctBy(actor => actor.TmdbId).ToArray();
            var people = actors.Select(actor =>
            {
                var person = MediaRepository.Shared.LoadPerson(actor.TmdbId, resolvedLanguage)?.Person;
                var result = EvaluatePerson(actor.TmdbId, person, language: resolvedLanguage,
                    fallbackPortrait: ImageValid(person?.ProfileLocalPath) ? null : actor.ProfileLocalPath);
                return (Actor: actor, Result: result);
            }).ToArray();
            foreach (var group in people.SelectMany(person => person.Result.Items).GroupBy(item => item.Name))
                items.Add(Aggregate(group.Key switch
                {
                    "Fiche" => "Fiches d’acteurs",
                    "Portrait" => "Portraits d’acteurs",
                    "Portrait haute résolution" => "Portraits haute résolution",
                    "Miniatures du portrait" => "Miniatures de portraits",
                    "Biographie" => "Biographies",
                    "Filmographie" => "Filmographies",
                    _ => group.Key
                }, group.ToArray()));
            foreach (var person in people)
            {
                data.AddRange(person.Result.Items.Select(item => item with
                { Name = item.Name + " — " + person.Actor.Name })); // Uncapped diagnostic provenance.
                foreach (var item in person.Result.Items.Where(item => !item.Ready || item.IsUnavailableAtSource))
                    if (items.Count < 220)
                        items.Add(item with { Name = item.Name + " — " + person.Actor.Name });
            }
        }

        var seriesId = metadata?.SeriesTmdbId ?? (metadata?.MediaType == "tv" ? metadata.TmdbId : 0);
        if (seriesId > 0 && seriesEpisodes is { Count: > 0 })
        {
            var localSeasons = seriesEpisodes.Select(item => item.SeasonNumber).Where(number => number is >= 0)
                .Select(number => number!.Value).ToHashSet();
            items.Add(new("Saisons", true, $"{localSeasons.Count} / {localSeasons.Count}", SynchronizationDataState.Synchronized));
            var seasons = MediaRepository.Shared.LoadSeriesSeasons(seriesId, resolvedLanguage)
                    .Where(item => localSeasons.Contains(item.SeasonNumber) && !item.IsLocalCustomSeason).ToArray();
            // A missing JSON reference is not proof that a local season does
            // not exist. Probe only seasons actually indexed in this library.
            seasons = seasons.Concat(localSeasons.Where(number => !seasons.Any(s => s.SeasonNumber == number))
                .Select(number => new TmdbSeriesSeasonMetadata { SeasonNumber = number })).ToArray();
            var seasonData = new List<LocalAvailabilityItem>();
            // Season posters are primary artwork, not an optional backdrop tier.
            {
                foreach (var season in seasons)
                {
                    var seasonTarget = new LocalAvailabilityTarget($"{seriesId}:{season.SeasonNumber}", "SeasonPoster", resolvedLanguage,
                        MediaPath: path, SeriesId: seriesId, SeasonNumber: season.SeasonNumber);
                    var item = DataItem($"Image saison {season.SeasonNumber}", season.HasSeasonPoster && ImageValid(season.PosterLocalPath), "Poster", season.SourceData, seasonTarget, resourcePath: season.PosterLocalPath);
                    seasonData.Add(item); data.Add(item);
                    if (!item.Ready || item.IsUnavailableAtSource) items.Add(item);
                    if (item.Ready && !item.IsUnavailableAtSource && policy.KeepOriginalImages)
                    {
                        var original = DataItem($"Image haute résolution saison {season.SeasonNumber}",
                            TmdbMetadataService.IsPreferredArtworkVariantReady(season.PosterLocalPath), "Poster", season.SourceData,
                            seasonTarget with { Field = "SeasonPosterOriginal" }, knownAvailable: true, resourcePath: season.PosterLocalPath);
                        data.Add(original); if (!original.Ready) items.Add(original);
                    }
                    if (item.Ready && !item.IsUnavailableAtSource && policy.PrepareMultipleThumbnailSizes)
                    {
                        var variants = LibraryThumbnailStore.CountPreparedVariants(season.PosterLocalPath, "poster", true, ImageValid);
                        var thumbs = DataItem($"Miniatures saison {season.SeasonNumber}", variants.Total > 0 && variants.Ready == variants.Total, "Poster", season.SourceData,
                            seasonTarget with { Field = "SeasonThumbnails" }, $"{variants.Ready} / {variants.Total}", knownAvailable: true, resourcePath: variants.ProblemPath);
                        data.Add(thumbs); if (!thumbs.Ready) items.Add(thumbs);
                    }
                }
                items.Add(Aggregate("Images des saisons", seasonData));
            }
            var titles = new List<LocalAvailabilityItem>();
            var images = new List<LocalAvailabilityItem>();
            foreach (var episode in seriesEpisodes.Where(item => item.SeasonNumber is >= 0 && item.EpisodeNumber is >= 0 &&
                item.TmdbId > 0 && !SourceData.IsUnavailable(item.SourceData, "Episode")))
            {
                var episodeId = identities.GetValueOrDefault(episode.FilePath);
                var episodeTarget = episodeId is null ? null : new LocalAvailabilityTarget(episodeId, "EpisodeTitle", resolvedLanguage, MediaPath: episode.FilePath);
                // Each physical entry has its own SQL references. A good poster
                // on the representative episode cannot validate every sibling.
                void EpisodeData(string name, string field, string key, bool ready, bool known = false, bool obsolete = false, string? resourcePath = null)
                {
                    var edited = field switch
                    {
                        "Title" => TmdbMediaEditedFields.DisplayTitle,
                        "Poster" or "PosterOriginal" => TmdbMediaEditedFields.Poster,
                        "Backdrop" or "BackdropOriginal" => TmdbMediaEditedFields.Backdrop,
                        _ => TmdbMediaEditedFields.None
                    };
                    var target = episode.UserEditedFields.HasFlag(edited) && edited != TmdbMediaEditedFields.None
                        ? null : episodeTarget is null ? null : episodeTarget with { Field = field };
                    var value = DataItem($"{name} S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}", ready,
                        key, episode.SourceData, target, knownAvailable: known, obsolete: obsolete,
                        resourcePath: resourcePath ?? (field.StartsWith("Poster", StringComparison.Ordinal) ? episode.PosterLocalPath :
                            field.StartsWith("Backdrop", StringComparison.Ordinal) ? episode.BackdropLocalPath : null));
                    data.Add(value); if (!value.Ready && items.Count < 300) items.Add(value);
                }
                EpisodeData("Titre local", "Title", "Title", !string.IsNullOrWhiteSpace(episode.DisplayTitle), true);
                if (episode.MetadataSchemaVersion < 6) EpisodeData("Métadonnées", "Metadata", "Metadata", true, true, true);
                EpisodeData("Affiche", "Poster", "Poster", ImageValid(episode.PosterLocalPath));
                if (requireBackdrop) EpisodeData("Fond", "Backdrop", "Backdrop", ImageValid(episode.BackdropLocalPath));
                foreach (var image in new[] { (Path: episode.PosterLocalPath, Field: "Poster", Kind: "poster"),
                    (Path: requireBackdrop ? episode.BackdropLocalPath : null, Field: "Backdrop", Kind: "backdrop") })
                {
                    if (!ImageValid(image.Path)) continue;
                    if (policy.KeepOriginalImages) EpisodeData("Image haute résolution", image.Field + "Original", image.Field,
                        TmdbMetadataService.IsPreferredArtworkVariantReady(image.Path), true);
                    if (policy.PrepareMultipleThumbnailSizes)
                    {
                        var variants = LibraryThumbnailStore.CountPreparedVariants(image.Path, image.Kind, true, ImageValid);
                        EpisodeData("Miniatures", image.Field + "Thumbnails", image.Field, variants.Total > 0 && variants.Ready == variants.Total, true, resourcePath: variants.ProblemPath);
                    }
                }
                var title = DataItem($"Titre S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}",
                    !string.IsNullOrWhiteSpace(episode.SecondaryText) && !IsFallbackEpisodeTitle(episode),
                    "EpisodeTitle", episode.SourceData, episodeTarget,
                    knownAvailable: SourceData.IsAvailable(episode.SourceData, "EpisodeTitle"));
                titles.Add(title); data.Add(title);
                if (!title.Ready && items.Count < 280) items.Add(title);
                var synopsis = DataItem($"Synopsis S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}",
                    !string.IsNullOrWhiteSpace(episode.Overview), "Synopsis", episode.SourceData,
                    episode.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview) ? null : episodeTarget is null ? null : episodeTarget with { Field = "Synopsis" });
                data.Add(synopsis);
                if ((!synopsis.Ready || synopsis.IsUnavailableAtSource) && items.Count < 300) items.Add(synopsis);
                if (!requireBackdrop) continue;
                var still = DataItem($"Image S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}",
                    ImageValid(episode.EpisodeStillLocalPath), "EpisodeStill", episode.SourceData,
                    episodeTarget is null ? null : episodeTarget with { Field = "EpisodeStill" },
                    unavailableObject: episode.EpisodeStillResolved && string.IsNullOrWhiteSpace(episode.EpisodeStillLocalPath) &&
                        !SourceData.IsAvailable(episode.SourceData, "EpisodeStill"), resourcePath: episode.EpisodeStillLocalPath);
                images.Add(still); data.Add(still);
                if ((!still.Ready || still.IsUnavailableAtSource) && items.Count < 320) items.Add(still);
                if (still.Ready && !still.IsUnavailableAtSource && policy.KeepOriginalImages)
                {
                    var original = DataItem($"Image haute résolution S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}",
                        TmdbMetadataService.IsPreferredArtworkVariantReady(episode.EpisodeStillLocalPath), "EpisodeStill", episode.SourceData,
                        episodeTarget is null ? null : episodeTarget with { Field = "EpisodeStillOriginal" }, knownAvailable: true, resourcePath: episode.EpisodeStillLocalPath);
                    data.Add(original); if (!original.Ready && items.Count < 340) items.Add(original);
                }
                if (still.Ready && !still.IsUnavailableAtSource && policy.PrepareMultipleThumbnailSizes)
                {
                    var variants = LibraryThumbnailStore.CountPreparedVariants(episode.EpisodeStillLocalPath, "poster", true, ImageValid);
                    var thumbs = DataItem($"Miniatures S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}", variants.Total > 0 && variants.Ready == variants.Total,
                        "EpisodeStill", episode.SourceData, episodeTarget is null ? null : episodeTarget with { Field = "EpisodeThumbnails" },
                        $"{variants.Ready} / {variants.Total}", knownAvailable: true, resourcePath: variants.ProblemPath);
                    data.Add(thumbs); if (!thumbs.Ready && items.Count < 340) items.Add(thumbs);
                }
            }
            items.Add(Aggregate("Titres d’épisodes", titles));
            if (requireBackdrop) items.Add(Aggregate("Images d’épisodes", images));
        }
        string error = "";
        lock (_gate)
        {
            if (_errors.TryGetValue(path, out var recorded)) error = recorded;
            if (_active.TryGetValue(path, out var active))
                data.Add(new("Synchronisation", false, $"{active.Stage} {active.Completed:N0} / {active.Total:N0}", SynchronizationDataState.Synchronizing));
        }
        var result = BuildResult(items, data, error);
        lock (_gate) if (revision == _revision) _media[path] = (revision, seriesCount, DateTime.UtcNow, ValidationLanguage(language), MediaValidationScope(seriesEpisodes), result);
        var logIndex = Interlocked.Increment(ref _evaluationLogCounter);
        if (logIndex <= 100 || logIndex % 100 == 0 || result.State == LocalAvailabilityState.Error)
            BackgroundSchedulerTrace.Event("LOCAL_AVAILABILITY_EVALUATED",
                $"path={Path.GetFileName(path)} state={result.State} recoverable={result.SynchronizableCount} unavailable={result.UnavailableCount} verify={result.VerificationTargets?.Count ?? 0}");
        return result;
    }

    internal LocalAvailabilityResult EvaluatePerson(int personId, TmdbPersonMetadata? person, bool refresh = false,
        string? language = null, IReadOnlyDictionary<string, SourceDataEvidence>? evidence = null, string? fallbackPortrait = null)
    {
        _personObservation.Value?.Add(personId);
        var requestedUtc = DateTime.UtcNow;
        var key = (personId, ValidationLanguage(language));
        lock (_personValidationLocks.GetOrAdd(personId, _ => new object()))
        {
            var parent = _artifactObservation.Value;
            var cached = fallbackPortrait is null ? PeekPerson(personId, language) : null;
            bool justVerified;
            lock (_gate) justVerified = _people.TryGetValue(key, out var known) && known.CheckedUtc >= requestedUtc;
            if (cached is not null && (!refresh || justVerified))
            {
                if (parent is not null && _personArtifacts.TryGetValue(key, out var artifacts))
                    foreach (var artifact in artifacts) parent[artifact.Path] = artifact;
                return cached;
            }
            CheckValidationBudget();
            var observation = new Dictionary<string, LocalDataArtifact>(StringComparer.OrdinalIgnoreCase);
            _artifactObservation.Value = observation;
            try
            {
                var result = EvaluatePersonCore(personId, person, refresh, language, evidence, fallbackPortrait);
                _personArtifacts[key] = observation.Values.ToArray();
                return result;
            }
            finally
            {
                _artifactObservation.Value = parent;
                if (parent is not null) foreach (var pair in observation) parent[pair.Key] = pair.Value;
            }
        }
    }

    private LocalAvailabilityResult EvaluatePersonCore(int personId, TmdbPersonMetadata? person, bool refresh,
        string? language, IReadOnlyDictionary<string, SourceDataEvidence>? evidence, string? fallbackPortrait)
    {
        EnsureWatchingCurrentCache();
        var resolvedLanguage = TmdbPersonStore.NormalizeLanguage(TmdbMetadataService.ResolveLanguage(language));
        // A cast-provided portrait is scoped to this evaluation, not cached as a full sheet.
        var cached = refresh || fallbackPortrait is not null ? null : PeekPerson(personId, resolvedLanguage);
        if (cached is not null) return cached;
        long revision;
        lock (_gate) revision = _revision;
        evidence ??= MediaRepository.Shared.LoadPersonSourceEvidenceSet(personId, resolvedLanguage, person);
        var unavailableProfile = SourceData.IsUnavailable(evidence, "Profile");
        var policy = CacheProfileService.Current;
        person ??= MediaRepository.Shared.LoadPerson(personId, resolvedLanguage)?.Person;
        var resolution = MediaRepository.Shared.ResolvePersonPortrait(personId, resolvedLanguage, fallbackPortrait, path => ImageValid(path));
        var portrait = resolution.Path;
        string referenceError = "";
        if (portrait is not null)
        {
            try
            {
                if (MediaRepository.Shared.SavePersonProfileImagePath(personId, resolvedLanguage, portrait))
                    UiPerformanceTrace.Event("PERSON_PORTRAIT_RECONCILED", $"person={personId} language={resolvedLanguage} source={resolution.Source} path={portrait}");
                if (person is not null) person.ProfileLocalPath = portrait;
            }
            catch (Exception referenceException) when (referenceException is Microsoft.Data.Sqlite.SqliteException or IOException or System.Text.Json.JsonException)
            { referenceError = "La référence du portrait ne peut pas être enregistrée : " + referenceException.Message; }
        }
        LocalAvailabilityItem Item(string name, string field, bool ready, string key, bool known = false, bool obsolete = false, string detail = "", string? resourcePath = null) =>
            DataItem(name, ready, key, evidence, new(personId.ToString(), field, resolvedLanguage, PersonId: personId),
                detail, known, obsolete, unavailableProfile, resourcePath ?? (field.StartsWith("Portrait", StringComparison.Ordinal) ? portrait : null));
        var items = new List<LocalAvailabilityItem>
        {
            Item("Fiche", "Profile", person is { TmdbId: > 0 } && !string.IsNullOrWhiteSpace(person.Name), "Profile"),
            Item("Portrait", "Portrait", ImageValid(portrait), "Portrait")
        };
        if (referenceError.Length > 0)
            items.Add(new("Référence locale du portrait", false, referenceError, SynchronizationDataState.Failed,
                new(personId.ToString(), "PortraitReference", resolvedLanguage, PersonId: personId), true));
        if (portrait is not null)
        {
            if (policy.KeepOriginalImages)
                items.Add(Item("Portrait haute résolution", "PortraitOriginal", !resolution.IsThumbnail && TmdbMetadataService.IsPreferredArtworkVariantReady(portrait), "Portrait", true));
            if (policy.PrepareMultipleThumbnailSizes)
            {
                var variants = LibraryThumbnailStore.CountPreparedVariants(portrait, "person", true, ImageValid);
                items.Add(Item("Miniatures du portrait", "PortraitThumbnails", variants.Total > 0 && variants.Ready == variants.Total, "Portrait", true,
                    detail: $"{variants.Ready} / {variants.Total}", resourcePath: variants.ProblemPath));
            }
        }
        if (policy.DownloadBiographies)
            items.Add(Item("Biographie", "Biography", person is not null && person.HasLocalBiography &&
                (person.CachedDetailFlags & 1) != 0, "Biography"));
        if (policy.DownloadFilmographies)
            items.Add(Item("Filmographie", "Filmography", person is not null && person.HasLocalFilmography &&
                (person.CachedDetailFlags & 2) != 0, "Filmography", obsolete: person is { DataVersion: > 0 and < 8 }));
        string error = "";
        lock (_gate) if (_actorErrors.TryGetValue(personId, out var recorded)) error = recorded;
        var result = BuildResult(items, legacyError: error);
        if (UiPerformanceTrace.IsEnabled && (refresh || items.Any(item => !item.Ready && item.Target?.Field.StartsWith("Portrait", StringComparison.Ordinal) == true)))
        {
            var variants = LibraryThumbnailStore.CountPreparedVariants(portrait, "person", policy.PrepareMultipleThumbnailSizes, path => ImageValid(path));
            UiPerformanceTrace.Event("PERSON_PORTRAIT_AVAILABILITY",
                $"person={personId} name={person?.Name} requested={resolvedLanguage} source={resolution.Source} sourceLanguage={resolution.Language} physical={portrait ?? "none"} thumbnail={resolution.IsThumbnail} derivatives={variants.Ready}/{variants.Total} tmdb={evidence.GetValueOrDefault("Portrait")} profile={evidence.GetValueOrDefault("Profile")} reason={string.Join("|", items.Where(i => !i.Ready).Select(i => i.Name + ":" + i.StatusLabel + ":" + i.Detail))} {resolution.Diagnostics}");
        }
        lock (_gate) if (revision == _revision && fallbackPortrait is null) _people[(personId, resolvedLanguage)] = (revision, DateTime.UtcNow, result);
        return result;
    }


    private string[] GetCompletionPathsForUnit(string representative,
        IReadOnlyList<TmdbMediaMetadata> episodes,
        LocalAvailabilityResult result)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingEpisodeTitles = result.Items.Any(item =>
            !item.Ready && item.Name == "Titres d’épisodes");
        var missingEpisodeImages = result.Items.Any(item =>
            !item.Ready && item.Name == "Images d’épisodes");
        foreach (var episode in episodes)
        {
            if (episode.SeasonNumber is not >= 0 ||
                episode.EpisodeNumber is not >= 0 || episode.TmdbId <= 0 || episode.TmdbId == episode.SeriesTmdbId) continue;
            if (SourceData.IsUnavailable(episode.SourceData, "Episode")) continue;
            var titleMissing = missingEpisodeTitles &&
                (string.IsNullOrWhiteSpace(episode.SecondaryText) ||
                 IsFallbackEpisodeTitle(episode));
            var imageMissing = missingEpisodeImages &&
                (!episode.EpisodeStillResolved ||
                 !string.IsNullOrWhiteSpace(episode.EpisodeStillLocalPath) &&
                 !ImageValid(episode.EpisodeStillLocalPath));
            if ((titleMissing || imageMissing) &&
                !string.IsNullOrWhiteSpace(episode.FilePath))
                selected.Add(episode.FilePath);
        }
        var globalMissing = result.Items.Any(item => !item.Ready &&
            item.Name is not ("Titres d’épisodes" or "Images d’épisodes") &&
            !item.Name.StartsWith("Titre S", StringComparison.Ordinal) &&
            !item.Name.StartsWith("Image S", StringComparison.Ordinal));
        if (globalMissing || selected.Count == 0) selected.Add(representative);
        return selected.ToArray();
    }

    internal bool ImageValid(string? path)
    {
        CheckValidationBudget();
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _imageIssues[path] = LocalDataFileState.InvalidPath;
            return false;
        }
        try
        {
            var file = new FileInfo(path);
            ObserveArtifact(file);
            if (!file.Exists || file.Length <= 0)
            {
                lock (_gate) _imageIssues[path] = file.Exists ? LocalDataFileState.Empty : LocalDataFileState.Missing;
                return false;
            }
            lock (_gate)
                if (_images.TryGetValue(path, out var cached) &&
                    cached.Length == file.Length &&
                    cached.WrittenUtc == file.LastWriteTimeUtc)
                {
                    if (cached.Valid) _imageIssues.Remove(path);
                    return cached.Valid;
                }
            // Use the exact, bounded decoder used to display cards. The raw
            // BitmapDecoder/PreservePixelFormat path rejects some valid TMDB
            // JPEGs which BitmapImage successfully renders (E_INVALIDARG).
            var image = ArtworkCacheService.DecodeImage(file.FullName, 64);
            var valid = image is { PixelWidth: > 0, PixelHeight: > 0 };
            lock (_gate)
            {
                _images[path] = (file.Length, file.LastWriteTimeUtc, valid);
                if (valid) _imageIssues.Remove(path); else _imageIssues[path] = LocalDataFileState.Corrupt;
            }
            return valid;
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or
                                      ArgumentException or FormatException or
                                      NotSupportedException or
                                      InvalidOperationException or
                                      System.Runtime.InteropServices.COMException)
        {
            lock (_gate) _imageIssues[path] = error is ArgumentException or NotSupportedException
                ? LocalDataFileState.InvalidPath : error is UnauthorizedAccessException or IOException
                    ? LocalDataFileState.Unreadable : LocalDataFileState.Corrupt;
            return false;
        }
    }

    private static bool IsFallbackEpisodeTitle(TmdbMediaMetadata item)
        => !SourceData.HasDescriptiveEpisodeTitle(item.SecondaryText, item.EpisodeNumber);
}
