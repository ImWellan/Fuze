using System.Windows;
using FusePlayer.Dialogs;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _seriesOrganizationBusy;

    private static string? SeriesOrganizationKey(string path, TmdbMediaMetadata? metadata, MediaLibraryData? library)
    {
        if (library is null) return null;
        var group = GetLibrarySeriesDisplayGroupKey(path, metadata, true, library);
        return SeriesOrganizationStore.ResolveKey(library.NavigationId,
            LibraryIndexStore.GetLibraryKey(library), group ?? "file:" + path, path, GetSeriesTmdbId(metadata));
    }

    private static bool HasSeriesOrganization(string path, TmdbMediaMetadata? metadata, MediaLibraryData? library) =>
        SeriesOrganizationKey(path, metadata, library) is { } key && SeriesOrganizationStore.Get(key) is not null;

    private static int? AdaptedPlaybackSeason(string path, TmdbMediaMetadata? metadata, MediaLibraryData? library)
    {
        if (IsOtherSeasonFile(path) || SeriesOrganizationKey(path, metadata, library) is not { } key || SeriesOrganizationStore.Get(key) is not { } options)
            return null;
        var source = new SeriesOrganizationSource(path, GetSeriesTmdbId(metadata),
            metadata?.SeasonNumber, metadata?.EpisodeNumber, SeriesPlaybackPolicy.Season(path, metadata?.SeasonNumber) == 0);
        return options.Folders.GetValueOrDefault(SeriesOrganization.FolderKey(source))?.Season;
    }

    private PlaybackMediaContext ApplyOrganizationPlaybackTitle(PlaybackMediaContext context)
    {
        TryGetKnownPlaybackMetadata(context.FilePath, out var metadata);
        var library = FindOwningMediaLibrary(context.FilePath, metadata);
        if (FindApprovedPlaybackOrganization(context, library, metadata) is { } approved)
        {
            var assignment = approved.Member.Assignment;
            var name = context.HasEditedEpisodeTitle ? context.EpisodeTitle :
                SeriesOrganizationDetailsStore.ApprovedPlaybackName(approved.Key, approved.Owner, approved.Member,
                    context.CatalogEpisodeIdentity!, context.SeriesId!.Value);
            // Only borrow the canonical name if it describes the same episode.
            if (name is null && assignment.Season == approved.Member.Source.TmdbSeason &&
                assignment.Episode == approved.Member.Source.TmdbEpisode) name = context.EpisodeTitle;
            return context with
            {
                EpisodeTitle = name ?? string.Empty,
                DisplayTitle = EpisodeTitleResolver.Format(assignment.Episode, name, EpisodeDisplayFormat),
                TitleSource = context.TitleSource + "+local_organization_approved"
            };
        }
        if (!HasSeriesOrganization(context.FilePath, metadata, library)) return context;
        var local = GetLocalSeriesEntries(context.SeriesId ?? 0, context.FilePath, library)
            .FirstOrDefault(item => string.Equals(item.Path, context.FilePath, StringComparison.OrdinalIgnoreCase));
        return local is not { Adapted: true } ? context : context with
        {
            EpisodeTitle = local.PresentationMetadata is not null ? EpisodeTitleResolver.ResolveName(local.DisplayMetadata, local.EpisodeNumber) ?? string.Empty : context.EpisodeTitle,
            DisplayTitle = EpisodeTitleResolver.Format(local.EpisodeNumber,
                local.PresentationMetadata is not null ? EpisodeTitleResolver.ResolveName(local.DisplayMetadata, local.EpisodeNumber) : context.EpisodeTitle, EpisodeDisplayFormat),
            TitleSource = context.TitleSource + "+local_organization"
        };
    }

    private sealed record ApprovedPlaybackOrganization(string Key, SeriesOrganizationOptions Owner,
        SeriesOrganizationTracking Tracking, SeriesOrganizationMember Member);

    private static ApprovedPlaybackOrganization? FindApprovedPlaybackOrganization(PlaybackMediaContext context,
        MediaLibraryData? library, TmdbMediaMetadata? metadata)
    {
        if (library is null || !context.LocalLookupSucceeded || context.SeriesId is not > 0 ||
            context.CatalogEpisodeIdentity is not { } identity || string.IsNullOrWhiteSpace(context.MediaId)) return null;
        int series = context.SeriesId.Value;
        var group = GetLibrarySeriesDisplayGroupKey(context.FilePath, metadata, true, library);
        var key = SeriesOrganizationStore.ResolveKey(library.NavigationId, LibraryIndexStore.GetLibraryKey(library),
            group ?? "file:" + context.FilePath, context.FilePath, series);
        if (SeriesOrganizationStore.Get(key) is not { Reference: { } reference, Tracking: { } tracking } owner ||
            reference.SeriesId != series || tracking.SeriesId != series) return null;
        var member = tracking.Members.FirstOrDefault(candidate => candidate.Present &&
            string.Equals(candidate.MediaId, context.MediaId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Source.Path, context.FilePath, StringComparison.OrdinalIgnoreCase));
        if (member is null || member.Source.LocalSpecial ||
            !reference.Episodes.Any(target => target.TmdbId == member.TargetEpisodeId &&
                target.Season == member.Assignment.Season && target.Episode == member.Assignment.Episode) ||
            SeriesOrganizationDetailsStore.SourceIdentity("episode", member.Source.TmdbSeries, member.Source.TmdbEpisodeId,
                member.Source.TmdbSeason, member.Source.TmdbEpisode) != identity) return null;
        return new(key, owner, tracking, member);
    }

    private bool CurrentSeriesOrganizationActive => _libraryDetailMediaPath is { } path &&
        HasSeriesOrganization(path, _libraryDetailMetadata, _selectedMediaLibrary);

    private static SeriesOrganizationSource OrganizationSource(LocalSeriesEntry item) => new(item.Path,
        GetSeriesTmdbId(item.Metadata), item.Metadata.SeasonNumber, item.Metadata.EpisodeNumber,
        SeriesPlaybackPolicy.Season(item.Path, item.Metadata.SeasonNumber) == 0,
        item.Metadata.MediaType == "episode" ? item.Metadata.TmdbId : 0, item.SeasonNumber, item.EpisodeNumber);

    private static TmdbMediaMetadata? OrganizationDisplayMetadata(string key, SeriesOrganizationOptions owner,
        string path, TmdbMediaMetadata original, int season, int episode)
    {
        var synchronized = SeriesOrganizationDetailsStore.Apply(key, owner, path, original, season, episode);
        if (synchronized is not null) return synchronized;
        if (owner.Reference is null || original.SeasonNumber == season && original.EpisodeNumber == episode) return null;
        // Until the approved new episode is loaded, don't present an old episode's
        // title/still as if it belonged to the new correspondence.
        var pending = original.CreateSynchronizationSnapshot();
        if (!original.UserEditedFields.HasFlag(TmdbMediaEditedFields.DisplayTitle))
        { pending.SecondaryText = string.Empty; pending.DisplayTitle = string.Empty; }
        if (!original.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview)) pending.Overview = string.Empty;
        pending.EpisodeStillLocalPath = null;
        pending.EpisodeStillResolved = false;
        return pending;
    }

    private async Task<SeriesOrganizationPlan> AnalyzeSeriesOrganizationAsync(SeriesOrganizationSource[] sources,
        MediaLibraryData library, SeriesOrganizationOptions? options = null, bool refresh = false)
    {
        if (options is not null && !refresh) return SeriesOrganization.Build(sources, options);
        var ids = sources.Select(item => item.TmdbSeries).Distinct().ToArray();
        var id = ids.Length == 1 && ids[0] is > 0 ? ids[0]!.Value : 0;
        var facts = await _backgroundTaskScheduler.Schedule("series.organization.reference",
            BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ => SeriesCollectionStore.Load(id));
        if (id > 0 && (refresh || facts is null || facts.DefinitionObservedUtc < DateTime.UtcNow.AddDays(-1) ||
            SeriesOfficialCounts.Calculate(facts, id).NeedsValidation))
        {
            ShowToast(refresh ? "Revérification de l’organisation en cours…" : "Vérification de la structure TMDB…");
            var refreshed = await _tmdbMetadataService.RefreshOrganizationStructureAsync(id, library.Language, ApplicationStartup.Cancellation);
            if (refresh && !refreshed) throw new System.IO.IOException("TMDB credentials unavailable for explicit structure recheck.");
            facts = await _backgroundTaskScheduler.Schedule("series.organization.reference-refreshed",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ => SeriesCollectionStore.Load(id));
        }
        var plan = await _backgroundTaskScheduler.Schedule("series.organization.preview",
            BackgroundWorkPriority.Interaction, BackgroundResource.Sql, _ => SeriesOrganization.BuildAutomatic(sources, facts));
        var display = plan.Entries.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var changes = sources.Where(item => display.TryGetValue(item.Path, out var target) &&
            (item.ViewSeason != target.Season || item.ViewEpisode != target.Episode)).ToArray();
        UiPerformanceTrace.Event("SERIES_ORGANIZATION_ANALYSIS",
            $"series={id} files={sources.Length} reference_utc={facts?.DefinitionObservedUtc:O} source={facts?.DefinitionSource ?? "Unknown"} " +
            $"official_seasons={plan.Options.Reference?.Episodes.Select(item => item.Season).Distinct().Count()} " +
            $"official_episodes={plan.Options.Reference?.Episodes.Length} changed={changes.Length} error={plan.Error ?? "none"} warnings={plan.Warnings.Length}");
        foreach (var item in changes.Take(8))
        {
            var target = display[item.Path];
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_MAPPING", $"series={id} path={item.Path} episode_id={item.TmdbEpisodeId} " +
                $"stored=S{item.TmdbSeason}E{item.TmdbEpisode} displayed=S{item.ViewSeason}E{item.ViewEpisode} target=S{target.Season}E{target.Episode}");
        }
        return plan;
    }

    private void ShowOrganizationResult(string question, string details)
    {
        var report = new ConfirmCloseDialog("Résultat de la revérification", question, details,
            "Fermer", expandForLongDescription: true, requireExplicitConfirmation: true);
        report.UseCloseOnly();
        report.EnableAutoDismiss(5, "Fermer");
        ShowModalDialog(() => SecondaryWindowService.ShowDialog(report, this));
    }

    private static IEnumerable<SeriesOrganizationSource> OrganizationSources(IEnumerable<LocalSeriesEntry> entries) =>
        entries.Where(item => item.SeasonNumber != OtherSeasonId).Select(OrganizationSource);

    private static LocalSeriesEntry[] ApplySeriesOrganizationProjection(LocalSeriesEntry[] entries,
        MediaLibraryData? library, string? group)
    {
        if (library is null || entries.Length == 0 ||
            SeriesOrganizationKey(entries[0].Path, entries[0].Metadata, library) is not { } key ||
            SeriesOrganizationStore.Get(key) is not { } options) return entries;
        var plan = SeriesOrganization.Build(OrganizationSources(entries), options);
        if (plan.Error is not null) return entries;
        var assigned = plan.Entries.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        return entries.Select(item => assigned.TryGetValue(item.Path, out var local) ? item with
        {
            SeasonNumber = local.Season, EpisodeNumber = local.Episode, SeasonName = local.SeasonName,
            CustomSeason = false, LocalOnly = true, Adapted = true,
            PresentationMetadata = OrganizationDisplayMetadata(key, options, item.Path, item.Metadata, local.Season, local.Episode)
        } : item).OrderBy(item => item.SeasonNumber).ThenBy(item => item.EpisodeNumber)
            .ThenBy(item => item.Path, NaturalPathComparer.Instance).ToArray();
    }

    private async Task AdaptSeriesOrganizationAsync(string path, MediaLibraryData library,
        TmdbMediaMetadata? metadata, bool cancel = false)
    {
        if (_isClosing || _seriesOrganizationBusy || SeriesOrganizationKey(path, metadata, library) is not { } key) return;
        _seriesOrganizationBusy = true;
        try
        {
            var sources = OrganizationSources(GetLocalSeriesEntries(GetSeriesTmdbId(metadata), path, library)).ToArray();
            var expected = SeriesOrganizationStore.Get(key);
            SeriesOrganizationOptions? options = null;
            if (!cancel)
            {
                var current = expected;
                var plan = await AnalyzeSeriesOrganizationAsync(sources, library, current);
                if (_isClosing) return;
                if (current is null && SeriesOrganization.IsAlreadyOrganized(sources, plan))
                {
                    UiPerformanceTrace.Event("SERIES_ORGANIZATION_ALREADY_COHERENT", $"files={sources.Length} source=verified_tmdb_structure saved=false");
                    var notice = new ConfirmCloseDialog("Organisation de la série",
                        "Cette série semble déjà bien organisée.",
                        "Il ne semble pas nécessaire de faire une adaptation.", "Revérifier", requireExplicitConfirmation: true);
                    notice.EnableAutoDismiss(5, "Fermer");
                    if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(notice, this)) == true && !_isClosing)
                        await RecheckSeriesOrganizationAsync(path, library, metadata);
                    return; // Closing/expiration/recheck never activates an unnecessary preference.
                }
                if (plan.Error is { } automaticError)
                {
                    var manual = new ConfirmCloseDialog("Vérifier l’adaptation", "Des points sont à vérifier.",
                        LocalizationService.Get(automaticError), "Configurer manuellement", requireExplicitConfirmation: true);
                    if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(manual, this)) != true) return;
                    var settings = new SeriesOrganizationDialog(SeriesOrganization.Build(sources));
                    if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(settings, this)) != true) return;
                    plan = SeriesOrganization.Build(sources, settings.Options);
                }
                if (plan.Error is { } error) { ShowToast(LocalizationService.Get(error)); return; }
                if (plan.Warnings.Length > 0)
                {
                    var confirmation = new ConfirmCloseDialog("Vérifier l’adaptation",
                        "Organisation proposée",
                        string.Join("\n\n", plan.Warnings) + "\n\n" + LocalizationService.Get(
                            "Seul l’affichage dans Fuze change. Les fichiers, fiches TMDB et états de visionnement sont conservés."),
                        "Appliquer l’adaptation", requireExplicitConfirmation: true);
                    confirmation.SetStructuredDetails(SeriesOrganizationConfirmationDetails.Create(plan), width: 640, maxHeight: 620);
                    if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(confirmation, this)) != true) return;
                }
                options = await TrackApprovedOrganizationAsync(plan, sources, library);
            }
            var latest = OrganizationSources(GetLocalSeriesEntries(GetSeriesTmdbId(metadata), path, library)).ToArray();
            if (!ReferenceEquals(expected, SeriesOrganizationStore.Get(key)) || !sources.SequenceEqual(latest))
            { ShowToast("La série a changé. Relancez l’adaptation pour vérifier son organisation."); return; }
            var saved = await _backgroundTaskScheduler.Schedule("series.organization.save",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ => SeriesOrganizationStore.SaveIfCurrent(key, expected, options));
            if (_isClosing) return;
            if (!saved) { ShowToast("L’organisation n’a pas pu être enregistrée. Aucune modification n’a été appliquée."); return; }
            if (cancel) QueueOrganizationDetailsCleanup(key);
            else QueueOrganizationDetailsSync(key, path, library, GetSeriesTmdbId(metadata));
            _localSeriesProjections.Clear();
            _librarySeriesDetailGeneration++; _librarySeriesEpisodeGeneration++;
            if (ReferenceEquals(_selectedMediaLibrary, library) && _libraryDetailMediaPath is { } shown &&
                SeriesOrganizationKey(shown, _libraryDetailMetadata, library) == key)
            {
                _libraryDetailEpisodesBySeason.Clear();
                ShowLibraryMediaDetailsCore(shown, _libraryDetailMetadata);
            }
            InvalidateSeriesCollectionOrganization(library);
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_APPLIED", $"active={!cancel} files={sources.Length}");
            ShowToast(cancel ? "L’adaptation de la série a été annulée." : "L’organisation de la série a été adaptée.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException)
        {
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_FAILED", error.GetType().Name);
            ShowToast("L’adaptation est indisponible. Aucune fiche ni aucun fichier n’a été modifié.");
        }
        finally { _seriesOrganizationBusy = false; }
    }

    private async Task RecheckSeriesOrganizationAsync(string path, MediaLibraryData library, TmdbMediaMetadata? metadata)
    {
        _localSeriesProjections.Clear();
        var previous = OrganizationSources(GetLocalSeriesEntries(GetSeriesTmdbId(metadata), path, library)).ToArray();
        var paths = previous.Select(item => item.Path).ToArray();
        var fresh = await _backgroundTaskScheduler.Schedule("series.organization.recheck",
            BackgroundWorkPriority.Interaction, BackgroundResource.Sql, _ =>
            {
                // Direct store read includes the actual episode ID, not just the
                // local season tuple that caused the false-positive diagnosis.
                var metadataByFile = new TmdbMetadataStore().LoadForFiles(paths);
                return previous.Select(item =>
                {
                    metadataByFile.TryGetValue(item.Path, out var current);
                    return item with { TmdbSeries = GetSeriesTmdbId(current), TmdbSeason = current?.SeasonNumber,
                        TmdbEpisode = current?.EpisodeNumber, TmdbEpisodeId = current?.MediaType == "episode" ? current.TmdbId : 0,
                        LocalSpecial = SeriesPlaybackPolicy.Season(item.Path, current?.SeasonNumber) == 0 };
                }).ToArray();
            });
        SeriesOrganizationPlan plan;
        try { plan = await AnalyzeSeriesOrganizationAsync(fresh, library, refresh: true); }
        catch (OperationCanceledException) when (!ApplicationStartup.Cancellation.IsCancellationRequested)
        {
            if (!_isClosing) ShowOrganizationResult("La revérification n’a pas pu être terminée.", "TMDB n’a pas répondu. Aucune modification n’a été appliquée.");
            return;
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.IO.IOException or System.Text.Json.JsonException)
        {
            UiPerformanceTrace.Event("SERIES_ORGANIZATION_RECHECK_FAILED", error.ToString());
            if (!_isClosing) ShowOrganizationResult("La revérification n’a pas pu être terminée.", "TMDB n’a pas répondu. Aucune modification n’a été appliquée.");
            return;
        }
        if (_isClosing) return;
        var alreadyOrganized = SeriesOrganization.IsAlreadyOrganized(fresh, plan);
        UiPerformanceTrace.Event("SERIES_ORGANIZATION_RECHECK", $"files={paths.Length} already_organized={alreadyOrganized} warnings={plan.Warnings.Length} error={plan.Error ?? "none"}");
        if (alreadyOrganized)
        {
            ShowOrganizationResult("Revérification terminée.", "La structure TMDB et l’affichage local concordent. Aucune adaptation n’est nécessaire et rien n’a été modifié.");
            return;
        }
        var details = plan.Error is { } problem ? LocalizationService.Get(problem) : string.Join("\n\n", plan.Warnings);
        if (string.IsNullOrWhiteSpace(details)) details = LocalizationService.Get("Une différence avec l’organisation TMDB a été détectée.");
        ShowOrganizationResult("Revérification terminée : adaptation à examiner.",
            details + "\n\n" + LocalizationService.Get("Aucune modification n’a été appliquée. Relancez l’adaptation pour examiner la nouvelle organisation."));
    }

    private void RefreshOrganizedSeriesCards(int seriesId)
    {
        RefreshLocalSeasonCards(seriesId);
        foreach (var season in _libraryDetailEpisodesBySeason.Keys.ToArray())
            _libraryDetailEpisodesBySeason[season] = BuildCachedOfficialEpisodeCards(seriesId, season);
        if (_librarySeriesEpisodesPageVisible && _librarySelectedSeasonNumber is { } selected)
        {
            BuildLibrarySeriesEpisodeCards(seriesId, selected);
            return;
        }
        BuildLibrarySeriesSeasonCards();
    }
}
