using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private long _mediaSyncGeneration;
    private readonly Dictionary<string, (long Generation, FuzeHealthIssue[] Issues)> _mediaSyncCorrections = [];

    private async Task SynchronizeMediaDataAsync(SyncTarget target, IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        var data = await scheduler.Schedule("health.media-context", BackgroundWorkPriority.UserSynchronization,
            BackgroundResource.Sql, ct => repository.CaptureHealthSnapshot(true, ct, mediaId: target.MediaId),
            cancellationToken: token, awaitCancellationCompletion: true);
        var scoped = HealthLibraryScope.Build(data, libraries, token).Data;
        var entity = scoped.Entities.SingleOrDefault(entity => entity.MediaId == target.MediaId)
            ?? throw new IOException("Le média n’appartient plus à une médiathèque actuelle.");
        var row = scoped.Metadata.SingleOrDefault(row => row.Path.Equals(entity.Path, StringComparison.OrdinalIgnoreCase));
        var metadata = row is null ? null : JsonSerializer.Deserialize<TmdbMediaMetadata>(row.Payload);
        if (metadata is null || metadata.TmdbId <= 0) throw new IOException("Une association TMDB valide doit être choisie avant la synchronisation.");
        var language = new DiagnosticContext(scoped, libraries).LibrariesFor(entity.Path)
            .Select(name => libraries.FirstOrDefault(library => library.Name == name)?.Language)
            .FirstOrDefault(language => !string.IsNullOrWhiteSpace(language)) ?? target.Language;
        // The service schedules the actual bounded TMDB/image requests. An
        // orchestration wrapper must not reserve their network capacity.
        await metadataService.EnrichMediaAsync(metadata, language, token, persist: false).ConfigureAwait(false);
        await scheduler.Schedule("health.media-save", BackgroundWorkPriority.UserSynchronization, BackgroundResource.Sql, ct =>
        {
            ct.ThrowIfCancellationRequested();
            if (!repository.Merge([metadata], expectedMediaId: target.MediaId))
                throw new IOException("L’identité ou l’association du média a changé pendant la synchronisation. Aucune ancienne réponse n’a été appliquée.");
            return true;
        }, cancellationToken: token, awaitCancellationCompletion: true);
    }

    private static IReadOnlyList<FuzeHealthIssue> BuildMediaSourceDiagnostics(HealthRepositorySnapshot data, CancellationToken token,
        AnalysisJournal? journal = null)
    {
        var issues = new List<FuzeHealthIssue>();
        var identities = data.Entities.ToLookup(entity => entity.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var row in data.Metadata)
        {
            token.ThrowIfCancellationRequested();
            var id = identities[row.Path].FirstOrDefault()?.MediaId;
            if (id is null || row.TmdbId <= 0) continue;
            using var unit = journal?.Unit("source:" + id,
                new { id, row, Poster = AssetStamp(row.PosterPath, "poster"), Backdrop = AssetStamp(row.BackdropPath, "backdrop") },
                issues, data.Metadata.Count * 2);
            if (unit?.IsCached == true) continue;
            TmdbMediaMetadata? metadata;
            try { metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(row.Payload); }
            catch (JsonException) { continue; } // Existing payload-integrity rules own this error.
            if (metadata?.SourceData is null) continue;
            var missing = new List<string>();
            foreach (var (key, evidence) in metadata.SourceData)
            {
                if (evidence is null || evidence.Availability is SourceDataAvailability.Unknown or SourceDataAvailability.Unavailable) continue;
                var ready = key switch
                {
                    "Poster" => !string.IsNullOrWhiteSpace(metadata.PosterLocalPath) && File.Exists(metadata.PosterLocalPath),
                    "Backdrop" => !string.IsNullOrWhiteSpace(metadata.BackdropLocalPath) && File.Exists(metadata.BackdropLocalPath),
                    "Synopsis" => !string.IsNullOrWhiteSpace(metadata.Overview),
                    _ => true // Trailer/classification are optional, not offline cache requirements.
                };
                if (!ready) missing.Add(key switch { "Poster" => "Affiche", "Backdrop" => "Fond", _ => "Synopsis" });
            }
            if (missing.Count == 0) continue;
            issues.Add(IntegrityIssue("media-source-state", FuzeHealthCategory.Images,
                "Données disponibles à synchroniser — " + string.Join(" + ", missing),
                "TMDB fournit ces données, mais leur copie locale est manquante ou n’a pas pu être enregistrée.", id, row.Path, id)
                with { ReferenceMediaId = id, MissingData = missing });
        }
        return issues;
    }

    private static FuzeHealthScanResult ApplyMediaSyncCorrection(FuzeHealthScanResult result, string mediaId,
        IReadOnlyList<FuzeHealthIssue> issues) => result with
    {
        Issues = result.Issues.Where(issue => issue.ReferenceMediaId != mediaId || issue.PersonId is > 0 ||
                !(issue.Rule == "media-source-state" || result.Deep && IsActorIntegrityRule(issue.Rule)))
            .Concat(issues.Where(issue => result.Deep || issue.Rule == "media-source-state")).DistinctBy(issue => issue.Id).ToArray()
    };

    private async Task<FuzeHealthIssue[]> RefreshMediaDiagnosticAsync(string mediaId, IReadOnlyList<MediaLibraryData> libraries, CancellationToken token,
        BackgroundWorkPriority priority = BackgroundWorkPriority.UserSynchronization)
    {
        var data = await scheduler.Schedule("health.media-context", priority,
            BackgroundResource.Sql, ct => repository.CaptureHealthSnapshot(true, ct, mediaId: mediaId),
            cancellationToken: token, awaitCancellationCompletion: true);
        var issues = await scheduler.Schedule("health.media-diagnostic", priority, BackgroundResource.Disk, ct =>
        {
            var scoped = HealthLibraryScope.Build(data, libraries, ct).Data;
            var result = BuildMediaSourceDiagnostics(scoped, ct).ToList();
            foreach (var row in scoped.Metadata)
            {
                ct.ThrowIfCancellationRequested();
                var metadata = JsonSerializer.Deserialize<TmdbMediaMetadata>(row.Payload);
                if (metadata is null) continue;
                foreach (var (path, label, key) in new[] { (metadata.PosterLocalPath, "affiche", "Poster"),
                             (metadata.BackdropLocalPath, "fond", "Backdrop"), (metadata.EpisodeStillLocalPath, "image d’épisode", "EpisodeStill") })
                    if (!SourceData.IsUnavailable(metadata.SourceData, key) && InspectHealthImage(path, label, row.Path) is { } issue) result.Add(issue);
            }
            var context = new DiagnosticContext(scoped, libraries);
            return result.Select(context.Enrich).DistinctBy(issue => issue.Id).ToArray();
        }, cancellationToken: token, awaitCancellationCompletion: true);
        issues = issues.Select(issue => issue with { VerifiedUtc = DateTime.UtcNow,
            CheckStage = LegacyIssueStage(issue.Rule), CheckUnit = issue.Rule == "media-source-state" ? "source:" + mediaId :
                "image:" + issue.EntityId }).ToArray();
        await scheduler.Schedule("health.media-result", priority, BackgroundResource.Disk, ct =>
        {
            ct.ThrowIfCancellationRequested();
            lock (_resultGate)
            {
                _mediaSyncCorrections[mediaId] = (Interlocked.Increment(ref _mediaSyncGeneration), issues);
                var current = LoadLastScanLocked();
                if (current is null) return;
                var result = ApplyMediaSyncCorrection(current, mediaId, issues);
                foreach (var issue in current.Issues.Where(issue => issue.ReferenceMediaId == mediaId && !result.Issues.Any(item => item.Id == issue.Id)))
                    UiPerformanceTrace.Event("HEALTH_ISSUE_RESOLVED", $"media={mediaId} issue={issue.Id}");
                StoreResultLocked(result, persist: DateTime.UtcNow - _lastResultWrittenUtc >= TimeSpan.FromSeconds(2));
            }
        }, cancellationToken: token, awaitCancellationCompletion: true);
        NotifyHealthCorrection();
        return issues;
    }
}
