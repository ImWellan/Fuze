using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly HashSet<MediaLibraryData> _organizationTrackingDirty = [];
    private readonly Dictionary<string, string> _organizationTrackingSignatures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _organizationTrackingRetry = new(StringComparer.Ordinal);
    private DispatcherTimer? _organizationTrackingTimer;
    private bool _organizationTrackingRunning;

    private sealed record OrganizationLibrarySnapshot(string[] Paths, IReadOnlyDictionary<string, string> Ids,
        IReadOnlyDictionary<string, TmdbMediaMetadata> Metadata, Dictionary<string, string?> Groups);

    private async Task<SeriesOrganizationOptions> TrackApprovedOrganizationAsync(SeriesOrganizationPlan plan,
        SeriesOrganizationSource[] sources, MediaLibraryData library)
    {
        var ids = await ScheduleOrganizationWork(() => _mediaRepository.FindMediaIds(sources.Select(item => item.Path)),
            BackgroundResource.Sql, BackgroundWorkPriority.Interaction, ApplicationStartup.Cancellation);
        GetLibraryCardSnapshot(library, out _, out var metadata);
        var groups = sources.Select(item => GetLibrarySeriesDisplayGroupKey(item.Path,
                metadata.GetValueOrDefault(item.Path), true, library)).Where(group => group is not null).Cast<string>().Distinct().ToArray();
        var id = plan.Options.Reference?.SeriesId ?? sources.Select(item => item.TmdbSeries).FirstOrDefault(value => value > 0) ?? 0;
        return id <= 0 ? plan.Options : WithOrganizationTracking(plan, sources, ids, library.NavigationId,
            LibraryIndexStore.GetLibraryKey(library), id, groups, []);
    }

    private static SeriesOrganizationOptions WithOrganizationTracking(SeriesOrganizationPlan plan,
        SeriesOrganizationSource[] sources, IReadOnlyDictionary<string, string> ids, string libraryId,
        string libraryKey, int seriesId, string[] groups, IEnumerable<SeriesOrganizationMember> previous)
    {
        var retained = previous.ToDictionary(item => item.MediaId, StringComparer.OrdinalIgnoreCase);
        var byPath = sources.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var official = plan.Options.Reference?.Episodes.ToDictionary(item => (item.Season, item.Episode));
        foreach (var entry in plan.Entries)
            if (ids.TryGetValue(entry.Path, out var mediaId) && byPath.TryGetValue(entry.Path, out var source))
            {
                var targetId = official?.GetValueOrDefault((entry.Season, entry.Episode))?.TmdbId ?? source.TmdbEpisodeId;
                retained[mediaId] = new(mediaId, source with { ViewSeason = null, ViewEpisode = null }, entry, targetId);
            }
        return plan.Options with { Tracking = new(libraryId, libraryKey, seriesId, groups, retained.Values.ToArray()) };
    }

    private void QueueOrganizationTracking(MediaLibraryData? library = null)
    {
        if (IsStartupStopping || SeriesOrganizationStore.Snapshot().Length == 0 ||
            !_safeMode.IsEnabled(SafeModeComponent.Synchronization)) return;
        foreach (var candidate in library is null ? _mediaLibraries.ToArray() : [library]) _organizationTrackingDirty.Add(candidate);
        if (_organizationTrackingTimer is null)
        {
            _organizationTrackingTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _organizationTrackingTimer.Tick += (_, _) =>
            {
                _organizationTrackingTimer.Stop();
                if (!_organizationTrackingRunning) ApplicationStartup.ObserveDiagnosticTask(ReconcileOrganizationTrackingAsync());
            };
        }
        _organizationTrackingTimer.Stop(); _organizationTrackingTimer.Start();
    }

    private void QueueDueOrganizationTracking()
    {
        foreach (var key in _organizationTrackingRetry.Keys.Where(key => SeriesOrganizationStore.Get(key) is null).ToArray())
        { _organizationTrackingRetry.Remove(key); _organizationTrackingSignatures.Remove(key); }
        if (_organizationTrackingRetry.Values.Any(due => due <= DateTime.UtcNow)) QueueOrganizationTracking();
    }

    private async Task ReconcileOrganizationTrackingAsync()
    {
        if (IsStartupStopping || _organizationTrackingRunning) return;
        if (_seriesOrganizationBusy) { QueueOrganizationTracking(); return; }
        _organizationTrackingRunning = true;
        try
        {
            foreach (var library in _organizationTrackingDirty.ToArray())
            {
                _organizationTrackingDirty.Remove(library);
                if (IsStartupStopping) return;
                if (!_mediaLibraries.Contains(library)) continue;
                var libraryKey = LibraryIndexStore.GetLibraryKey(library);
                var libraryId = library.NavigationId;
                var profiles = SeriesOrganizationStore.Snapshot().Where(pair => pair.Value.Tracking is { } tracking
                    ? tracking.LibraryId.Length > 0 ? tracking.LibraryId == libraryId : tracking.LibraryKey == libraryKey
                    : pair.Key.StartsWith(libraryKey + "\n", StringComparison.Ordinal)).ToArray();
                if (profiles.Length == 0) continue;
                var frozen = CloneMediaLibrary(library);
                var snapshot = await ScheduleOrganizationWork(() =>
                {
                    if (!_mediaRepository.TryLoadLibraryFast(frozen, out var paths)) return null;
                    var metadata = _mediaRepository.LoadSummariesForFiles(paths);
                    var ids = _mediaRepository.FindMediaIds(paths);
                    var groups = paths.ToDictionary(path => path, path => GetLibrarySeriesDisplayGroupKey(path,
                        metadata.GetValueOrDefault(path), true, frozen), StringComparer.OrdinalIgnoreCase);
                    return new OrganizationLibrarySnapshot(paths, ids, metadata, groups);
                }, BackgroundResource.Sql, BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
                if (snapshot is null || IsStartupStopping) continue;
                foreach (var profile in profiles)
                    try { await ReconcileOrganizationProfileAsync(profile.Key, profile.Value, library, libraryKey, snapshot); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        _organizationTrackingRetry[profile.Key] = DateTime.UtcNow.AddMinutes(5);
                        UiPerformanceTrace.Event("SERIES_ORGANIZATION_TRACKING_PROFILE_FAILED", $"profile={SeriesOrganizationDetailsStore.KeyHash(profile.Key)} {error}");
                    }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { UiPerformanceTrace.Event("SERIES_ORGANIZATION_TRACKING_FAILED", error.ToString()); }
        finally
        {
            _organizationTrackingRunning = false;
            if (!IsStartupStopping && _organizationTrackingDirty.Count > 0) QueueOrganizationTracking();
        }
    }

    private async Task ReconcileOrganizationProfileAsync(string key, SeriesOrganizationOptions owner,
        MediaLibraryData library, string libraryKey, OrganizationLibrarySnapshot snapshot)
    {
        if (IsStartupStopping || !ReferenceEquals(SeriesOrganizationStore.Get(key), owner)) return;
        var seriesId = owner.Tracking?.SeriesId ?? owner.Reference?.SeriesId ?? 0;
        if (seriesId <= 0) return;
        var byId = snapshot.Ids.GroupBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First().Key, StringComparer.OrdinalIgnoreCase);
        var rebound = (owner.Tracking?.Members ?? []).Select(member =>
        {
            if (!byId.TryGetValue(member.MediaId, out var path)) return member with { Present = false };
            var source = member.Source with { Path = path };
            // The catalogue may reparse folder-derived numbering after a proven
            // move. A placeholder is not a new episode association.
            if (!string.Equals(path, member.Source.Path, StringComparison.OrdinalIgnoreCase) &&
                snapshot.Metadata.GetValueOrDefault(path) is { IsManualAssociation: false } current &&
                GetSeriesTmdbId(current) == member.Source.TmdbSeries &&
                (current.TmdbId <= 0 || current.TmdbId == seriesId) &&
                (source.TmdbEpisodeId <= 0 || source.TmdbEpisodeId == seriesId) &&
                source.LocalSpecial == (SeriesPlaybackPolicy.Season(path, current.SeasonNumber) == 0))
                source = source with { TmdbSeason = current.SeasonNumber, TmdbEpisode = current.EpisodeNumber,
                    TmdbEpisodeId = current.MediaType == "episode" ? current.TmdbId : 0 };
            return member with { Source = source, Assignment = member.Assignment with { Path = path }, Present = true };
        }).ToArray();
        var groups = rebound.Where(member => byId.ContainsKey(member.MediaId) &&
                GetSeriesTmdbId(snapshot.Metadata.GetValueOrDefault(member.Source.Path)) == seriesId)
            .Select(member => snapshot.Groups.GetValueOrDefault(member.Source.Path)).Where(group => group is not null).Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (groups.Count == 0)
            groups.UnionWith(owner.Tracking?.Groups ?? [key[(key.IndexOf('\n') + 1)..]]);
        var known = rebound.Where(member => member.Present).Select(member => member.Source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = snapshot.Paths.Where(path => !IsOtherSeasonFile(path)).Where(path => known.Contains(path) ||
            snapshot.Groups.GetValueOrDefault(path) is { } group && groups.Contains(group) &&
            (GetSeriesTmdbId(snapshot.Metadata.GetValueOrDefault(path)) is var id && (id == 0 || id == seriesId)) &&
            (SeriesOrganizationStore.ResolveKey(library.NavigationId, libraryKey, group, path, id) is var addressed &&
                (addressed == key || SeriesOrganizationStore.Get(addressed) is null))).ToArray();
        if (paths.Length == 0) return; // Offline roots never mean "forget the user's choice".
        var sources = paths.Select(path =>
        {
            snapshot.Metadata.TryGetValue(path, out var metadata);
            metadata ??= CreateLocalSeriesMetadata(path, library, false);
            return new SeriesOrganizationSource(path, GetSeriesTmdbId(metadata), metadata?.SeasonNumber, metadata?.EpisodeNumber,
                SeriesPlaybackPolicy.Season(path, metadata?.SeasonNumber) == 0, metadata?.MediaType == "episode" ? metadata.TmdbId : 0);
        }).ToArray();
        var signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', sources.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(item => $"{item.Path}|{snapshot.Ids.GetValueOrDefault(item.Path)}|{item.TmdbSeries}|{item.TmdbSeason}|{item.TmdbEpisode}|{item.TmdbEpisodeId}|{item.LocalSpecial}")))));
        if (owner.Tracking is not null && _organizationTrackingSignatures.GetValueOrDefault(key) == signature &&
            (!_organizationTrackingRetry.TryGetValue(key, out var due) || due > DateTime.UtcNow)) return;
        var options = owner with { Tracking = new(library.NavigationId, libraryKey, seriesId, groups.ToArray(), rebound) };
        var referenceDeferred = false;
        if (options.Reference is { } reference && _tmdbMetadataService.IsConfigured)
        {
            var previousIds = owner.Tracking?.Members.Select(member => member.MediaId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var knownEpisodes = reference.Episodes.Select(item => item.TmdbId).ToHashSet();
            var retryReference = _organizationTrackingRetry.TryGetValue(key, out var retryAt) && retryAt <= DateTime.UtcNow;
            var needsReference = retryReference || sources.Any(item => previousIds?.Contains(snapshot.Ids.GetValueOrDefault(item.Path) ?? string.Empty) != true ||
                item.TmdbEpisodeId > 0 && item.TmdbEpisodeId != seriesId && !knownEpisodes.Contains(item.TmdbEpisodeId));
            if (needsReference)
                try
                {
                    var forceSeasons = sources.Where(item => item.TmdbEpisodeId > 0 && item.TmdbEpisodeId != seriesId &&
                            !knownEpisodes.Contains(item.TmdbEpisodeId) && item.TmdbSeason > 0)
                        .Select(item => item.TmdbSeason!.Value).ToHashSet();
                    var refreshedRemotely = await _tmdbMetadataService.RefreshOrganizationStructureAsync(seriesId, library.Language, ApplicationStartup.Cancellation,
                        refreshKnownSeasons: false, forceSeasons: forceSeasons);
                    var facts = await ScheduleOrganizationWork(() => SeriesCollectionStore.Load(seriesId), BackgroundResource.Disk,
                        BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
                    var refreshed = SeriesOrganization.VerifiedReference(facts, seriesId);
                    referenceDeferred = !refreshedRemotely || refreshed is null;
                    if (refreshed is not null && (!reference.Episodes.SequenceEqual(refreshed.Episodes) ||
                        !(reference.BroadcastBlocks ?? []).SequenceEqual(refreshed.BroadcastBlocks ?? [])))
                    {
                        var refreshedIds = refreshed.Episodes.Select(item => item.TmdbId).ToHashSet();
                        var conflict = rebound.Any(member => member.Present && member.Assignment.Season > 0 &&
                            member.TargetEpisodeId > 0 && !refreshedIds.Contains(member.TargetEpisodeId));
                        referenceDeferred |= conflict;
                        if (!conflict) options = options with { Reference = refreshed };
                        else UiPerformanceTrace.Event("SERIES_ORGANIZATION_TRACKING_REFERENCE_CONFLICT", $"series={seriesId} previous_mapping_preserved=true");
                    }
                }
                catch (Exception error) when (error is System.Net.Http.HttpRequestException or IOException or System.Text.Json.JsonException)
                { referenceDeferred = true; UiPerformanceTrace.Event("SERIES_ORGANIZATION_TRACKING_REMOTE_DEFERRED", $"series={seriesId} {error}"); }
        }
        if (options.Reference is null)
        {
            var rules = new Dictionary<string, SeriesOrganizationRule>(options.Folders, StringComparer.OrdinalIgnoreCase);
            foreach (var group in rebound.Where(member => byId.ContainsKey(member.MediaId)).GroupBy(member => SeriesOrganization.FolderKey(member.Source)))
                if (group.Select(member => (member.Assignment.Season, member.Assignment.SeasonName)).Distinct().Count() == 1)
                    rules[group.Key] = new(group.First().Assignment.Season, group.First().Assignment.SeasonName);
            options = options with { Folders = rules };
        }
        var plan = await ScheduleOrganizationWork(() => SeriesOrganization.Build(sources, options, allowUnpinned: true), BackgroundResource.Cpu,
            BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
        if (plan.Error is not null)
        {
            _organizationTrackingSignatures[key] = signature;
            _organizationTrackingRetry[key] = DateTime.UtcNow.AddMinutes(5);
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_TRACKING_PENDING", $"profile={SeriesOrganizationDetailsStore.KeyHash(key)} reason={plan.Error}");
            return;
        }
        var updated = WithOrganizationTracking(plan, sources, snapshot.Ids, library.NavigationId, libraryKey, seriesId, groups.ToArray(), rebound);
        var valid = await ScheduleOrganizationWork(() =>
        {
            if (!_mediaRepository.TryLoadLibraryFast(library, out var currentPaths) ||
                !currentPaths.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(snapshot.Paths)) return false;
            var currentIds = _mediaRepository.FindMediaIds(paths);
            var currentMetadata = _mediaRepository.LoadSummariesForFiles(paths);
            return paths.All(path => currentIds.GetValueOrDefault(path) == snapshot.Ids.GetValueOrDefault(path) &&
                SeriesOrganizationDetailsStore.SourceIdentity(currentMetadata.GetValueOrDefault(path) ?? new()) ==
                SeriesOrganizationDetailsStore.SourceIdentity(snapshot.Metadata.GetValueOrDefault(path) ?? new()));
        }, BackgroundResource.Sql, BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
        if (!valid || IsStartupStopping || !_mediaLibraries.Contains(library) || LibraryIndexStore.GetLibraryKey(library) != libraryKey)
        { QueueOrganizationTracking(library); return; }
        if (await TryRetireAlignedOrganizationAsync(key, owner, updated, plan, library, snapshot, paths, seriesId))
            return;
        var moves = (owner.Tracking?.Members ?? []).Where(member => byId.TryGetValue(member.MediaId, out var path) &&
                !string.Equals(path, member.Source.Path, StringComparison.OrdinalIgnoreCase))
            .GroupBy(member => member.Source.Path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => byId[group.First().MediaId], StringComparer.OrdinalIgnoreCase);
        var identities = plan.Entries.ToDictionary(entry => entry.Path, entry => SeriesOrganizationDetailsStore.SourceIdentity(
            snapshot.Metadata.GetValueOrDefault(entry.Path) ?? CreateLocalSeriesMetadata(entry.Path, library, false)), StringComparer.OrdinalIgnoreCase);
        var unchanged = owner.Tracking is { } old && updated.Tracking is { } next &&
            old.LibraryId == next.LibraryId && old.LibraryKey == next.LibraryKey && old.SeriesId == next.SeriesId &&
            old.Groups.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(next.Groups) &&
            old.Members.SequenceEqual(next.Members) && ReferenceEquals(owner.Reference, updated.Reference) &&
            owner.Folders.Count == updated.Folders.Count && owner.Folders.All(pair => updated.Folders.GetValueOrDefault(pair.Key) == pair.Value);
        var saved = unchanged || await ScheduleOrganizationWork(() =>
        {
            if (!SeriesOrganizationStore.SaveIfCurrent(key, owner, updated)) return false;
            SeriesOrganizationDetailsStore.Rebind(key, owner, SeriesOrganizationStore.Get(key)!, moves, identities);
            return true;
        }, BackgroundResource.Disk, BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
        if (!saved || IsStartupStopping || SeriesOrganizationStore.Get(key) is null) return;
        var changedInput = _organizationTrackingSignatures.GetValueOrDefault(key) != signature;
        _organizationTrackingSignatures[key] = signature;
        if (plan.PendingPaths is { Length: > 0 } || referenceDeferred)
        {
            _organizationTrackingRetry[key] = DateTime.UtcNow.AddMinutes(5);
            if (owner.Tracking is not null && changedInput)
                ShowToast("La collection est partielle ou ses correspondances sont ambiguës. Une adaptation automatique fiable est impossible ; aucune association ne sera devinée.");
        }
        else _organizationTrackingRetry.Remove(key);
        if (unchanged && !changedInput) return;
        _localSeriesProjections.Clear();
        InvalidateLibraryPresentationCache(library);
        if (!unchanged) InvalidateSeriesCollectionOrganization(library);
        UiPerformanceTrace.Event("SERIES_ORGANIZATION_TRACKING_APPLIED", $"profile={SeriesOrganizationDetailsStore.KeyHash(key)} files={sources.Length} moved={moves.Count} pending={plan.PendingPaths?.Length ?? 0}");
        if (_libraryDetailMediaPath is { } shown && SeriesOrganizationKey(shown, _libraryDetailMetadata, _selectedMediaLibrary) == key)
            RefreshOrganizedSeriesCards(seriesId);
        QueueOrganizationDetailsRefresh(key);
        // The index may have advanced before the visible library snapshot has.
        // Synchronize the validated repository set, not an older on-screen list.
        var prepared = ProjectLocalSeriesEntries(paths, snapshot.Metadata, library, snapshot.Groups.GetValueOrDefault(paths[0]), readFileStamps: false);
        QueueOrganizationDetailsSync(key, paths[0], library, seriesId, quiet: true, prepared: prepared);
    }

    private async Task<bool> TryRetireAlignedOrganizationAsync(string key, SeriesOrganizationOptions owner,
        SeriesOrganizationOptions updated, SeriesOrganizationPlan plan, MediaLibraryData library,
        OrganizationLibrarySnapshot snapshot, string[] paths, int seriesId)
    {
        if (updated.Tracking is not { } tracking || tracking.Members.Any(member => !member.Present) ||
            plan.Entries.Length != paths.Length || plan.PendingPaths is { Length: > 0 }) return false;
        var show = ReferenceEquals(library, _selectedMediaLibrary) && _libraryDetailMediaPath is { } shown &&
            SeriesOrganizationKey(shown, _libraryDetailMetadata, library) == key;
        var saved = await ScheduleOrganizationWork(() =>
        {
            var targets = plan.Entries.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
            if (paths.Any(path => !targets.TryGetValue(path, out var target) ||
                !LocalEpisodeStructure.MatchesNumberedPath(path, target.Season, target.Episode))) return false;
            var facts = SeriesCollectionStore.Load(seriesId);
            var reference = SeriesOrganization.VerifiedReference(facts, seriesId);
            if (reference is null) return false;
            var episodes = reference.Episodes.ToDictionary(item => (item.Season, item.Episode));
            if (facts?.SpecialSeason is { CompleteResponse: true, RemoteSeasonId: > 0 } specials && specials.SourceSeriesId == seriesId)
                foreach (var special in SeriesOfficialCounts.UniqueEpisodes(specials).Where(item => item.TmdbId > 0))
                    episodes.TryAdd((0, special.Number), new(0, special.Number, special.TmdbId));
            var known = SeriesOrganizationDetailsStore.Read(key, owner).ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
            var previous = (owner.Tracking?.Members ?? []).ToDictionary(item => item.MediaId, StringComparer.OrdinalIgnoreCase);
            var ids = new HashSet<int>();
            var alignment = new List<OrganizationAlignmentEpisode>(paths.Length);
            foreach (var path in paths)
            {
                var assignment = targets[path];
                if (!snapshot.Ids.TryGetValue(path, out var id) ||
                    !snapshot.Metadata.TryGetValue(path, out var canonical) || GetSeriesTmdbId(canonical) != seriesId ||
                    !episodes.TryGetValue((assignment.Season, assignment.Episode), out var episode) || !ids.Add(episode.TmdbId))
                    return false;
                var prior = previous.GetValueOrDefault(id);
                if (owner.Reference is not null && assignment.Season > 0 && (prior is null || prior.TargetEpisodeId != episode.TmdbId))
                    return false;
                var beforeMove = prior is null ? null : known.GetValueOrDefault(prior.Source.Path);
                var details = beforeMove?.TmdbId == episode.TmdbId ? beforeMove : known.GetValueOrDefault(path);
                alignment.Add(new(id, path, SeriesOrganizationDetailsStore.SourceIdentity(canonical), seriesId, episode, details));
            }
            var retired = false;
            SeriesOrganizationStore.WhileCurrent(key, owner, () =>
            {
                if (_mediaRepository.TryFinalizeOrganizationEpisodes(alignment))
                    retired = SeriesOrganizationStore.SaveIfCurrent(key, owner, null);
            });
            return retired;
        }, BackgroundResource.Sql, BackgroundWorkPriority.Offscreen, ApplicationStartup.Cancellation);
        if (!saved || IsStartupStopping) return saved;
        _organizationTrackingRetry.Remove(key);
        _organizationTrackingSignatures.Remove(key);
        _localSeriesProjections.Clear();
        InvalidateLibraryPresentationCache(library);
        InvalidateSeriesCollectionOrganization(library);
        QueueOrganizationDetailsCleanup(key);
        if (show && ReferenceEquals(_selectedMediaLibrary, library) && GetSeriesTmdbId(_libraryDetailMetadata) == seriesId)
            RefreshOrganizedSeriesCards(seriesId);
        UiPerformanceTrace.Event("SERIES_ORGANIZATION_RETIRED_ALIGNED",
            $"series={seriesId} profile={SeriesOrganizationDetailsStore.KeyHash(key)} files={paths.Length}");
        return true;
    }
}
