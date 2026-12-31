using System.Globalization;
using System.IO;
using System.Collections.Concurrent;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Evaluates structured playlist rules against the local repository. Results
/// are an accelerator only: neither membership nor generated paths are saved.
/// </summary>
internal sealed class SmartPlaylistService(MediaRepository repository,
    BackgroundTaskScheduler scheduler)
{
    internal sealed record Field(string Key, string Label, string Kind);
    internal static readonly Field[] Fields =
    [
        new("Type", "Type", "List"),
        new("Library", "Médiathèque", "List"),
        new("NormalPlaylist", "Playlist normale", "List"),
        new("WatchState", "État de lecture", "List"),
        new("NeverStarted", "Jamais commencé", "Boolean"),
        new("Progress", "Progression (%)", "Number"),
        new("LastWatched", "Dernier visionnement", "Date"),
        new("TmdbAssociation", "Association TMDB", "Boolean"),
        new("TmdbRating", "Note TMDB", "Number"),
        new("SeriesStatus", "Statut de série", "Text"),
        new("Genre", "Genre", "List"),
        new("Runtime", "Durée (minutes)", "Number"),
        new("Year", "Année", "Number"),
        new("Added", "Date d’ajout", "Date"),
        new("Actor", "Acteur (ID TMDB)", "Number"),
        new("Title", "Titre", "Text"),
        new("Certification", "Classification", "Text"),
        new("Poster", "Affiche présente", "Boolean"),
        new("Backdrop", "Fond présent", "Boolean"),
        new("LocalComplete", "Données locales complètes", "Boolean"),
        new("LocalIncomplete", "Données locales incomplètes", "Boolean"),
        new("LocalError", "Erreur de données locales", "Boolean"),
        new("Watchlist", "À regarder", "Boolean"),
        new("Hidden", "Masqué", "Boolean"),
        new("Season", "Numéro de saison", "Number"),
        new("Episode", "Numéro d’épisode", "Number"),
        new("SeriesStarted", "Série commencée", "Boolean"),
        new("UnwatchedStartedEpisode", "Épisode non vu d’une série commencée", "Boolean")
    ];

    internal static string[] Operators(string field) =>
        field is "Type" or "WatchState" ? ["Is", "IsNot"] :
        Fields.FirstOrDefault(item => item.Key == field)?.Kind switch
        {
            "Number" => ["Is", "IsNot", "Greater", "GreaterOrEqual",
                "Less", "LessOrEqual", "Between"],
            "Date" => ["Before", "After", "Between", "LastDays", "OlderDays"],
            "Boolean" => ["Is", "IsNot"],
            "List" => ["Is", "IsNot", "Contains", "NotContains",
                "ContainsAny", "ContainsAll"],
            "Text" => ["Is", "IsNot", "Contains", "NotContains", "StartsWith"],
            _ => []
        };

    internal static bool Validate(SmartPlaylistRuleGroup? group,
        out string error, int depth = 0)
    {
        if (group is null || group.Version != 1 || depth > 6 ||
            group.Join is not ("And" or "Or") ||
            group.Rules is null || group.Groups is null ||
            group.Rules.Count + group.Groups.Count == 0 ||
            group.Rules.Count + group.Groups.Count > 64)
        {
            error = "Groupe de règles vide, trop profond ou incompatible.";
            return false;
        }
        foreach (var rule in group.Rules)
        {
            if (rule is not null && !Fields.Any(field => field.Key == rule.Field))
            {
                error = LocalizationService.Get("Cette playlist utilise un critère qui n’est plus disponible. Modifiez ou retirez cette condition.");
                return false; // Do not drop a predicate and silently broaden an old playlist.
            }
            if (rule is null || !Operators(rule.Field).Contains(rule.Operator) ||
                string.IsNullOrWhiteSpace(rule.Value) ||
                (rule.Operator == "Between" &&
                 string.IsNullOrWhiteSpace(rule.SecondValue)))
            {
                error = LocalizationService.Format("Règle invalide : {0}.", FieldLabel(rule?.Field));
                return false;
            }
            var kind = Fields.First(field => field.Key == rule.Field).Kind;
            if (kind == "Number" && (!Number(rule.Value, out _) ||
                (rule.Operator == "Between" && !Number(rule.SecondValue, out _))) ||
                kind == "Boolean" && !bool.TryParse(rule.Value, out _) ||
                rule.Field == "Actor" &&
                    (!int.TryParse(rule.Value, out var personId) || personId <= 0) ||
                kind == "Date" && rule.Operator is "Before" or "After" or "Between" &&
                (!DateTime.TryParse(rule.Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out _) ||
                 rule.Operator == "Between" && !DateTime.TryParse(
                    rule.SecondValue, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out _)) ||
                kind == "Date" && rule.Operator is "LastDays" or "OlderDays" &&
                    (!Number(rule.Value, out var days) || days < 0))
            {
                error = LocalizationService.Format("Valeur invalide pour {0}.", FieldLabel(rule.Field));
                return false;
            }
        }
        foreach (var child in group.Groups)
            if (!Validate(child, out error, depth + 1)) return false;
        error = string.Empty;
        return true;
    }

    private static string FieldLabel(string? key) =>
        LocalizationService.Get(Fields.FirstOrDefault(field => field.Key == key)?.Label ?? key ?? "?");

    private sealed record Candidate(string Path, TmdbMediaMetadata? Metadata,
        MediaWatchProgressData? Progress, HashSet<string> Libraries,
        DateTime? AddedUtc, HashSet<string> NormalPlaylists,
        bool SeriesStarted, MediaUserState UserState, bool Synthetic = false,
        string TypeFallback = "Autre");
    private sealed class Result
    {
        public required SmartPlaylistRuleGroup Rules;
        public required Dictionary<string, CustomPlaylistMediaData> Members;
    }

    private sealed record DisplayResult(int Generation,
        SmartPlaylistRuleGroup Rules, CustomPlaylistMediaData[] Items,
        DateTime BuiltUtc);

    private readonly object _gate = new();
    private readonly Dictionary<string, Result> _results = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DisplayResult> _display =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Generation,
        SmartPlaylistRuleGroup Rules)> _failed =
        new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Candidate>? _catalog;
    private DateTime _catalogStamp;
    private long _catalogLength;
    private int _generation;
    private int _catalogGeneration = -1;
    internal Action<string, string>? Trace { get; set; }
    internal event Action? Updated;
    internal Func<MediaWatchProgressData, bool> IsStarted { get; set; } =
        progress => progress.IsWatched || progress.PositionMilliseconds > 0;

    internal bool IsPending(string id) => _pending.ContainsKey(id);
    internal static bool HasHiddenRule(CustomPlaylistData playlist) =>
        playlist.Kind == "SmartPlaylist" && DependsOn(playlist.SmartRules,
            "Hidden");
    internal static bool HasRelativeDateRules(CustomPlaylistData playlist) =>
        playlist.Kind == "SmartPlaylist" && UsesRelativeDate(playlist.SmartRules);

    internal IReadOnlyList<CustomPlaylistMediaData> GetItems(
        CustomPlaylistData playlist, IReadOnlyCollection<MediaLibraryData> libraries,
        IReadOnlyCollection<CustomPlaylistData> playlists)
    {
        if (playlist.Kind != "SmartPlaylist") return playlist.MediaItems;
        if (!Validate(playlist.SmartRules, out var error))
        {
            Trace?.Invoke("SMART_PLAYLIST_RULE_INVALID",
                $"id={playlist.Id} reason={error}");
            return [];
        }
        var generation = Volatile.Read(ref _generation);
        _display.TryGetValue(playlist.Id, out var current);
        var relativeDateExpired = current is not null &&
            DateTime.UtcNow - current.BuiltUtc > TimeSpan.FromMinutes(5) &&
            UsesRelativeDate(playlist.SmartRules);
        if (current is not null &&
            current.Generation == generation &&
            ReferenceEquals(current.Rules, playlist.SmartRules) &&
            !relativeDateExpired)
            return current.Items;
        if (_failed.TryGetValue(playlist.Id, out var failed) &&
            failed.Generation == generation &&
            ReferenceEquals(failed.Rules, playlist.SmartRules))
            return current?.Items ?? [];
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (_pending.TryAdd(playlist.Id, completion))
        {
            var progress = repository.LiveProgress.ToDictionary(pair => pair.Key,
                pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            _ = BuildAsync(playlist, libraries.ToArray(), playlists.ToArray(),
                progress, generation, completion, relativeDateExpired);
        }
        return current?.Items ?? [];
    }

    internal async Task<IReadOnlyList<CustomPlaylistMediaData>> GetItemsAsync(
        CustomPlaylistData playlist, IReadOnlyCollection<MediaLibraryData> libraries,
        IReadOnlyCollection<CustomPlaylistData> playlists)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var items = GetItems(playlist, libraries, playlists);
            if (!_pending.TryGetValue(playlist.Id, out var pending))
                return items;
            await pending.Task.ConfigureAwait(true);
        }
        return GetItems(playlist, libraries, playlists);
    }

    private async Task BuildAsync(CustomPlaylistData playlist,
        MediaLibraryData[] libraries, CustomPlaylistData[] playlists,
        IReadOnlyDictionary<string, MediaWatchProgressData> progress,
        int generation, TaskCompletionSource<bool> completion,
        bool forceRuleRefresh)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Playlist(playlist.Id, playlist.Name));
        try
        {
            await scheduler.Schedule("smart-playlist.rebuild",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                token =>
            {
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_catalogGeneration != generation)
                    {
                        _catalog = null;
                        _results.Clear();
                        _catalogGeneration = generation;
                    }
                    EnsureCatalog(libraries, playlists, progress);
                    if (forceRuleRefresh)
                        _results.Remove(playlist.Id);
                    if (!_results.TryGetValue(playlist.Id, out var result) ||
                        !ReferenceEquals(result.Rules, playlist.SmartRules))
                    {
                        var members = new Dictionary<string,
                            CustomPlaylistMediaData>(StringComparer.OrdinalIgnoreCase);
                        foreach (var candidate in _catalog!.Values)
                        {
                            token.ThrowIfCancellationRequested();
                            if ((!candidate.Synthetic ||
                                 IncludesHierarchy(playlist.SmartRules!)) &&
                                (!IsEffectivelyHidden(candidate) ||
                                 DependsOn(playlist.SmartRules, "Hidden")) &&
                                TryMatches(playlist.SmartRules!, candidate))
                                members[candidate.Path] = new CustomPlaylistMediaData
                                {
                                    Path = candidate.Path,
                                    AddedUtc = candidate.AddedUtc ??
                                        playlist.CreatedUtc
                                };
                        }
                        result = new Result
                        {
                            Rules = playlist.SmartRules!, Members = members
                        };
                        _results[playlist.Id] = result;
                        Trace?.Invoke("SMART_PLAYLIST_FULL_REBUILD",
                            $"id={playlist.Id} count={members.Count}");
                        Trace?.Invoke("SMART_PLAYLIST_EVALUATED",
                            $"id={playlist.Id} count={members.Count}");
                    }
                    if (generation == Volatile.Read(ref _generation))
                        _display[playlist.Id] = new DisplayResult(generation,
                            playlist.SmartRules!, result.Members.Values.ToArray(),
                            DateTime.UtcNow);
                }
            }, key: $"smart-playlist:{playlist.Id}:{generation}");
        }
        catch (Exception exception)
        {
            _failed[playlist.Id] = (generation, playlist.SmartRules!);
            Trace?.Invoke("SMART_PLAYLIST_EVALUATION_FAILED",
                $"id={playlist.Id} error={exception}");
        }
        finally
        {
            _pending.TryRemove(playlist.Id, out _);
            completion.TrySetResult(true);
            Updated?.Invoke();
        }
    }

    internal void InvalidateCatalog() => Interlocked.Increment(ref _generation);

    internal void InvalidateAvailability(
        IReadOnlyCollection<CustomPlaylistData> playlists)
    {
        if (playlists.Any(item => item.Kind == "SmartPlaylist" &&
            (DependsOn(item.SmartRules, "LocalComplete") ||
             DependsOn(item.SmartRules, "LocalIncomplete") ||
             DependsOn(item.SmartRules, "LocalError"))))
            InvalidateCatalog();
    }

    internal void InvalidateMedia(string path, string changedField,
        IReadOnlyCollection<MediaLibraryData> libraries,
        IReadOnlyCollection<CustomPlaylistData> playlists)
    {
        if (!Monitor.TryEnter(_gate))
        {
            InvalidateCatalog();
            return;
        }
        var membershipChanged = false;
        try
        {
            if (_catalog is null || _catalogGeneration !=
                Volatile.Read(ref _generation)) return;
            var candidate = CreateCandidate(path, _catalog, playlists,
                changedField is "WatchState" or "Watchlist" or
                    "Hidden");
            if (candidate is null) _catalog.Remove(path);
            else _catalog[path] = candidate;
            if (changedField is not ("WatchState" or
                "Watchlist" or "Hidden"))
            {
                var stamp = repository.GetMetadataFileStamp();
                _catalogStamp = stamp.LastWriteUtc;
                _catalogLength = stamp.Length;
            }
            foreach (var playlist in playlists.Where(item =>
                         item.Kind == "SmartPlaylist" &&
                         _results.ContainsKey(item.Id) &&
                         (changedField is "All" or "Hidden" ||
                          DependsOn(item.SmartRules,
                             changedField))))
            {
                membershipChanged |= RefreshMember(playlist, candidate, path,
                    changedField);
                PublishDisplay(playlist);
            }
            if (changedField == "Hidden" && Directory.Exists(path))
            {
                var prefix = path.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var descendant in _catalog.Values.Where(item =>
                             item.Path.StartsWith(prefix,
                                 StringComparison.OrdinalIgnoreCase)).ToArray())
                    foreach (var playlist in playlists.Where(item =>
                                 item.Kind == "SmartPlaylist" &&
                                 _results.ContainsKey(item.Id)))
                    {
                        membershipChanged |= RefreshMember(playlist,
                            descendant, descendant.Path, changedField);
                        PublishDisplay(playlist);
                    }
            }
            if (changedField == "WatchState" &&
                candidate?.Metadata?.SeriesTmdbId is > 0 and var seriesId)
            {
                var started = _catalog.Values.Any(item =>
                    item.Metadata?.SeriesTmdbId == seriesId &&
                    item.Progress is not null && IsStarted(item.Progress));
                foreach (var sibling in _catalog.Values.Where(item =>
                             item.Path != path &&
                             item.Metadata?.SeriesTmdbId == seriesId &&
                             item.SeriesStarted != started).ToArray())
                {
                    var updated = sibling with { SeriesStarted = started };
                    _catalog[sibling.Path] = updated;
                    foreach (var playlist in playlists.Where(item =>
                                 item.Kind == "SmartPlaylist" &&
                                 _results.ContainsKey(item.Id) &&
                                 DependsOn(item.SmartRules, "WatchState")))
                    {
                        membershipChanged |= RefreshMember(playlist, updated,
                            sibling.Path, "SeriesStarted");
                        PublishDisplay(playlist);
                    }
                }
            }
        }
        finally { Monitor.Exit(_gate); }
        if (membershipChanged) Updated?.Invoke();
    }

    private void PublishDisplay(CustomPlaylistData playlist)
    {
        var result = _results[playlist.Id];
        _display[playlist.Id] = new DisplayResult(
            Volatile.Read(ref _generation), result.Rules,
            result.Members.Values.ToArray(), DateTime.UtcNow);
    }

    private bool RefreshMember(CustomPlaylistData playlist,
        Candidate? candidate, string path, string changedField)
    {
        var members = _results[playlist.Id].Members;
        var had = members.Remove(path);
        var match = candidate is not null &&
            Validate(playlist.SmartRules, out _) &&
            (!candidate.Synthetic ||
             IncludesHierarchy(playlist.SmartRules!)) &&
            (!IsEffectivelyHidden(candidate) ||
             DependsOn(playlist.SmartRules, "Hidden")) &&
            TryMatches(playlist.SmartRules!, candidate);
        if (match)
            members[path] = new CustomPlaylistMediaData
            {
                Path = path, AddedUtc = candidate!.AddedUtc ??
                    playlist.CreatedUtc
            };
        if (had != match)
            Trace?.Invoke(match ? "SMART_PLAYLIST_MEDIA_ADDED" :
                "SMART_PLAYLIST_MEDIA_REMOVED",
                $"id={playlist.Id} path={path}");
        Trace?.Invoke("SMART_PLAYLIST_INCREMENTAL_REFRESH",
            $"id={playlist.Id} field={changedField} path={path}");
        return had != match;
    }

    private static bool DependsOn(SmartPlaylistRuleGroup? group, string field) =>
        group is not null &&
        (group.Rules.Any(rule => rule.Field == field ||
            field == "WatchState" && rule.Field is
                "Progress" or "LastWatched" or "NeverStarted" or
                    "SeriesStarted" or
                    "UnwatchedStartedEpisode") ||
         group.Groups.Any(child => DependsOn(child, field)));

    private static bool IncludesHierarchy(SmartPlaylistRuleGroup group) =>
        group.Rules.Any(rule => rule.Field == "Type" &&
            rule.Value is "Série" or "Saison" ||
            rule.Field == "SeriesStatus") ||
        group.Groups.Any(IncludesHierarchy);

    private static bool UsesRelativeDate(SmartPlaylistRuleGroup? group) =>
        group is not null &&
        (group.Rules.Any(rule => rule.Operator is "LastDays" or "OlderDays") ||
         group.Groups.Any(UsesRelativeDate));

    private void EnsureCatalog(IReadOnlyCollection<MediaLibraryData> libraries,
        IReadOnlyCollection<CustomPlaylistData> playlists,
        IReadOnlyDictionary<string, MediaWatchProgressData> progressSnapshot)
    {
        var stamp = repository.GetMetadataFileStamp();
        if (_catalog is not null && _catalogStamp == stamp.LastWriteUtc &&
            _catalogLength == stamp.Length) return;
        var metadata = repository.Load();
        // Only paths belonging to a current library may become members. The
        // metadata cache can legitimately retain removed media for recovery.
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var memberships = new Dictionary<string, HashSet<string>>(
            StringComparer.OrdinalIgnoreCase);
        var libraryTypes = libraries
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Type,
                StringComparer.OrdinalIgnoreCase);
        var added = new Dictionary<string, DateTime>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries)
        {
            if (!repository.TryLoadLibraryFast(library, out var files) &&
                !repository.TryLoadLibrary(library, out files))
                files = [.. library.Files];
            foreach (var path in files.Concat(library.Files))
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                paths.Add(path);
                if (!memberships.TryGetValue(path, out var names))
                    memberships[path] = names = new HashSet<string>(
                        StringComparer.OrdinalIgnoreCase);
                names.Add(library.Name);
            }
            foreach (var recent in library.RecentlyAdded ?? [])
                if (!string.IsNullOrWhiteSpace(recent.Path) &&
                    (!added.TryGetValue(recent.Path, out var old) ||
                     recent.AddedUtc < old))
                    added[recent.Path] = recent.AddedUtc;
            if (repository.TryLoadRecentBaseline(library, out var baseline))
                foreach (var entry in baseline)
                    if (entry.AddedUtcTicks > 0 &&
                        entry.AddedUtcTicks <= DateTime.MaxValue.Ticks &&
                        !string.IsNullOrWhiteSpace(entry.FilePath))
                        added[entry.FilePath] = new DateTime(
                            entry.AddedUtcTicks, DateTimeKind.Utc);
        }
        var normal = new Dictionary<string, HashSet<string>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var playlist in playlists.Where(item => item.Kind != "SmartPlaylist"))
            foreach (var path in playlist.MediaItems.Select(item => item.Path)
                         .Concat(playlist.MediaPaths))
            {
                if (!normal.TryGetValue(path, out var names))
                    normal[path] = names = new HashSet<string>(
                        StringComparer.OrdinalIgnoreCase);
                names.Add(playlist.Id);
            }
        var startedSeries = metadata.Values
            .Where(item => item.SeriesTmdbId is > 0 &&
                progressSnapshot.TryGetValue(item.FilePath, out var progress) &&
                IsStarted(progress))
            .Select(item => item.SeriesTmdbId!.Value).ToHashSet();
        _catalog = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            metadata.TryGetValue(path, out var info);
            if (repository.GetMovieWork(path)?.Canonical is { } canonical &&
                metadata.TryGetValue(canonical.Path, out var common))
            {
                info = common.CreateSynchronizationSnapshot();
                info.FilePath = path;
            }
            progressSnapshot.TryGetValue(path, out var progress);
            memberships.TryGetValue(path, out var names);
            normal.TryGetValue(path, out var playlistIds);
            added.TryGetValue(path, out var addedUtc);
            _catalog[path] = new Candidate(path, info, progress,
                names ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                addedUtc == default ? null : addedUtc,
                playlistIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                info?.SeriesTmdbId is > 0 &&
                startedSeries.Contains(info.SeriesTmdbId.Value),
                repository.GetUserState(path),
                TypeFallback: InferLocalType(path, names, libraryTypes));
        }
        // A series is represented by its existing folder, not by a second
        // persisted media entity or an arbitrary episode file.
        foreach (var entry in _catalog.Values.ToArray())
        {
            var info = entry.Metadata;
            if (info?.EpisodeNumber is not >= 0 || info.SeriesTmdbId is not > 0)
                continue;
            var folder = Path.GetDirectoryName(entry.Path);
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var isSeasonFolder = System.Text.RegularExpressions.Regex.IsMatch(
                Path.GetFileName(folder),
                @"^(?:saison|season|s)\s*\d+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (isSeasonFolder && !_catalog.ContainsKey(folder))
            {
                var season = info.CreateSynchronizationSnapshot();
                season.FilePath = folder;
                season.EpisodeNumber = null;
                season.DisplayTitle = Path.GetFileName(folder);
                _catalog[folder] = entry with
                {
                    Path = folder, Metadata = season, Progress = null,
                    UserState = repository.GetUserState(folder), Synthetic = true
                };
            }
            if (isSeasonFolder)
                folder = Path.GetDirectoryName(folder);
            if (string.IsNullOrWhiteSpace(folder) ||
                libraries.Any(library => library.Folders.Any(root =>
                    string.Equals(root.TrimEnd(Path.DirectorySeparatorChar),
                        folder, StringComparison.OrdinalIgnoreCase))) ||
                _catalog.ContainsKey(folder)) continue;
            var summary = info.CreateSynchronizationSnapshot();
            summary.FilePath = folder;
            summary.MediaType = "tv";
            summary.TmdbId = info.SeriesTmdbId.Value;
            summary.EpisodeNumber = null;
            summary.SeasonNumber = null;
            summary.DisplayTitle = Path.GetFileName(folder);
            _catalog[folder] = entry with
            {
                Path = folder, Metadata = summary, Progress = null,
                UserState = repository.GetUserState(folder), Synthetic = true
            };
        }
        _catalogStamp = stamp.LastWriteUtc;
        _catalogLength = stamp.Length;
        _results.Clear();
    }

    private Candidate? CreateCandidate(string path,
        IReadOnlyDictionary<string, Candidate> previous,
        IReadOnlyCollection<CustomPlaylistData> playlists,
        bool progressOnly)
    {
        var old = previous.GetValueOrDefault(path);
        TmdbMediaMetadata? info;
        if (progressOnly) info = old?.Metadata;
        else
        {
            var metadata = repository.LoadForFiles([path]);
            metadata.TryGetValue(path, out info);
            if (repository.GetMovieWork(path)?.Canonical is { } canonical &&
                !string.Equals(canonical.Path, path,
                    StringComparison.OrdinalIgnoreCase))
            {
                var common = repository.LoadForFiles([canonical.Path]);
                if (common.TryGetValue(canonical.Path, out var shared))
                {
                    info = shared.CreateSynchronizationSnapshot();
                    info.FilePath = path;
                }
            }
        }
        repository.LiveProgress.TryGetValue(path, out var progress);
        if (old is null && info is null &&
            progress is null) return null;
        var names = old?.Libraries ?? new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        var playlistIds = playlists.Where(item => item.Kind != "SmartPlaylist" &&
                (item.MediaPaths.Contains(path, StringComparer.OrdinalIgnoreCase) ||
                 item.MediaItems.Any(member => string.Equals(member.Path, path,
                     StringComparison.OrdinalIgnoreCase))))
            .Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var started = info?.SeriesTmdbId is > 0 &&
            (progress is not null && IsStarted(progress) ||
             !progressOnly && old?.SeriesStarted == true);
        return new Candidate(path, info, progress, names, old?.AddedUtc,
            playlistIds, started, repository.GetUserState(path),
            old?.Synthetic == true,
            old?.TypeFallback ?? "Autre");
    }

    private bool IsEffectivelyHidden(Candidate candidate)
    {
        if (candidate.UserState.Hidden) return true;
        var parent = Path.GetDirectoryName(candidate.Path);
        while (!string.IsNullOrWhiteSpace(parent))
        {
            if (repository.GetUserState(parent).Hidden)
                return true;
            parent = Path.GetDirectoryName(parent);
        }
        return false;
    }

    private bool Matches(SmartPlaylistRuleGroup group, Candidate candidate)
    {
        var values = group.Rules.Select(rule => Evaluate(rule, candidate))
            .Concat(group.Groups.Select(child => Matches(child, candidate)));
        return group.Join == "Or" ? values.Any(value => value) :
            values.All(value => value);
    }

    private bool TryMatches(SmartPlaylistRuleGroup group, Candidate candidate)
    {
        try { return Matches(group, candidate); }
        catch (Exception exception)
        {
            Trace?.Invoke("SMART_PLAYLIST_EVALUATION_FAILED",
                $"path={candidate.Path} error={exception.GetType().Name}");
            return false;
        }
    }

    private bool Evaluate(SmartPlaylistRule rule, Candidate candidate)
    {
        var info = candidate.Metadata;
        var progress = candidate.Progress;
        var value = rule.Field switch
        {
            "Type" => info?.EpisodeNumber is >= 0 ? "Épisode" :
                info?.SeasonNumber is >= 0 ? "Saison" :
                info?.MediaType == "tv" ? "Série" :
                info?.MediaType == "movie" ? "Film" :
                    candidate.TypeFallback,
            "WatchState" => progress?.IsWatched == true ? "Vu" :
                progress is not null && IsStarted(progress) ? "En cours" :
                    "Non vu",
            "NeverStarted" => (progress is null ||
                !IsStarted(progress)).ToString(),
            "Progress" => progress?.DurationMilliseconds > 0 ?
                (100d * progress.PositionMilliseconds /
                 progress.DurationMilliseconds).ToString(CultureInfo.InvariantCulture) : null,
            "LastWatched" => progress is not null &&
                (progress.IsWatched || progress.PositionMilliseconds > 0) ?
                progress.UpdatedUtc.ToString("O") : null,
            "TmdbAssociation" => (info?.TmdbId > 0 || info?.SeriesTmdbId > 0)
                .ToString(),
            "TmdbRating" => info?.TmdbRating?.ToString(CultureInfo.InvariantCulture),
            "SeriesStatus" => info?.SeriesStatus,
            "Genre" => info?.Genres,
            "Runtime" => info?.RuntimeMinutes?.ToString(CultureInfo.InvariantCulture),
            "Year" => info?.ReleaseYear,
            "Added" => candidate.AddedUtc?.ToString("O"),
            "Actor" => info?.Cast is { Count: > 0 }
                ? string.Join(',', info.Cast.Select(actor => actor.TmdbId)) : null,
            "Title" => info?.DisplayTitle ?? Path.GetFileNameWithoutExtension(candidate.Path),
            "Certification" => info?.ContentRating,
            "Poster" => (!string.IsNullOrWhiteSpace(info?.PosterLocalPath) &&
                File.Exists(info.PosterLocalPath)).ToString(),
            "Backdrop" => (!string.IsNullOrWhiteSpace(info?.BackdropLocalPath) &&
                File.Exists(info.BackdropLocalPath)).ToString(),
            "LocalComplete" or "LocalIncomplete" or "LocalError" =>
                LocalAvailabilityValue(rule.Field, candidate, info),
            "Watchlist" => candidate.UserState.Watchlist.ToString(),
            "Hidden" => candidate.UserState.Hidden.ToString(),
            "Season" => info?.SeasonNumber?.ToString(CultureInfo.InvariantCulture),
            "Episode" => info?.EpisodeNumber?.ToString(CultureInfo.InvariantCulture),
            "SeriesStarted" => candidate.SeriesStarted.ToString(),
            "UnwatchedStartedEpisode" => (info?.EpisodeNumber is >= 0 &&
                candidate.SeriesStarted && progress?.IsWatched != true).ToString(),
            _ => null
        };
        if (rule.Field == "Library")
            return CompareList(candidate.Libraries, rule);
        if (rule.Field == "NormalPlaylist")
            return CompareList(candidate.NormalPlaylists, rule);
        if (rule.Field == "Actor")
            return CompareList(value?.Split(',') ?? [], rule);
        if (rule.Field == "Genre")
            return CompareList(value?.Split([',', '|', '/'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                ?? [], rule);
        if (value is null || string.IsNullOrWhiteSpace(value)) return false;
        var kind = Fields.First(field => field.Key == rule.Field).Kind;
        if (kind == "Date")
        {
            if (!DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date)) return false;
            if (rule.Operator is "LastDays" or "OlderDays")
            {
                if (!Number(rule.Value, out var days)) return false;
                return rule.Operator == "LastDays"
                    ? date >= DateTime.UtcNow.AddDays(-days)
                    : date < DateTime.UtcNow.AddDays(-days);
            }
            if (!DateTime.TryParse(rule.Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var target)) return false;
            return rule.Operator switch
            {
                "Before" => date < target,
                "After" => date > target,
                "Between" => DateTime.TryParse(rule.SecondValue,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var end) && date >= target && date <= end,
                _ => false
            };
        }
        if (kind == "Number")
        {
            if (!Number(value, out var current) ||
                !Number(rule.Value, out var target)) return false;
            return rule.Operator switch
            {
                "Is" => current == target,
                "IsNot" => current != target,
                "Greater" => current > target,
                "GreaterOrEqual" => current >= target,
                "Less" => current < target,
                "LessOrEqual" => current <= target,
                "Between" => Number(rule.SecondValue, out var end) &&
                    current >= target && current <= end,
                _ => false
            };
        }
        return rule.Operator switch
        {
            "Is" => string.Equals(value, rule.Value,
                StringComparison.OrdinalIgnoreCase),
            "IsNot" => !string.Equals(value, rule.Value,
                StringComparison.OrdinalIgnoreCase),
            "Contains" => value.Contains(rule.Value,
                StringComparison.OrdinalIgnoreCase),
            "NotContains" => !value.Contains(rule.Value,
                StringComparison.OrdinalIgnoreCase),
            "StartsWith" => value.StartsWith(rule.Value,
                StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool CompareList(IEnumerable<string> source,
        SmartPlaylistRule rule)
    {
        var values = source.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = rule.Value.Split([',', '|'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return rule.Operator switch
        {
            "Is" or "Contains" or "ContainsAny" =>
                targets.Any(values.Contains),
            "IsNot" or "NotContains" => !targets.Any(values.Contains),
            "ContainsAll" => targets.All(values.Contains),
            _ => false
        };
    }

    private static bool Number(string? value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
            out number) || double.TryParse(value, NumberStyles.Float,
            CultureInfo.CurrentCulture, out number);

    private static string InferLocalType(string path,
        HashSet<string>? names, IReadOnlyDictionary<string, string> types)
    {
        if (names is null) return "Autre";
        foreach (var name in names)
        {
            if (!types.TryGetValue(name, out var type)) continue;
            type = type?.Trim().ToLowerInvariant() ?? string.Empty;
            if (type is "tv" or "television" or "series" or "anime" or
                "other-series")
                return System.Text.RegularExpressions.Regex.IsMatch(
                    Path.GetFileNameWithoutExtension(path),
                    @"\bS\d{1,3}E\d{1,4}\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    ? "Épisode" : "Série";
            if (type is "movie" or "film" or "films" or "animated-movie" or
                "documentary")
                return "Film";
        }
        return "Autre";
    }

    private static string LocalAvailabilityValue(string field,
        Candidate candidate, TmdbMediaMetadata? metadata)
    {
        var status = LocalAvailabilityService.Shared.EvaluateMedia(metadata,
            candidate.Path);
        return (field switch
        {
            "LocalComplete" => status.IsComplete,
            "LocalError" => status.State == LocalAvailabilityState.Error,
            _ => !status.IsComplete
        }).ToString();
    }
}
