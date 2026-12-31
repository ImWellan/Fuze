using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private sealed partial class DiagnosticContext
    {
        private readonly Dictionary<string, FuzeHealthIssue?> _validated = new(StringComparer.Ordinal);

        // Runs only on a scheduler worker with an authoritative, current
        // repository snapshot. No remote requests, disk scan, or business
        // writes. Old deep findings are retained only while their ownership,
        // source availability, and original condition still hold.
        internal FuzeHealthScanResult Revalidate(FuzeHealthScanResult scan)
        {
            var issues = new List<FuzeHealthIssue>(scan.Issues.Count);
            foreach (var issue in scan.Issues)
            {
                if (!_validated.TryGetValue(issue.Id, out var current))
                {
                    current = RevalidateIssue(issue);
                    _validated[issue.Id] = current;
                    if (current is null)
                        UiPerformanceTrace.Event("HEALTH_ISSUE_NOT_APPLICABLE",
                            $"issue={issue.Id} rule={issue.Rule} reason=current-local-source");
                }
                if (current is not null) issues.Add(current with
                { VerifiedUtc = issue.VerifiedUtc, CheckStage = issue.CheckStage, CheckUnit = issue.CheckUnit });
            }
            return scan with { Issues = issues.DistinctBy(issue => issue.Id).ToArray() };
        }

        private string? IdentityPath(string mediaId)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (mediaId.Length > 0 && visited.Add(mediaId))
            {
                if (_identities.TryGetValue(mediaId, out var path)) return path;
                if (!_aliases.TryGetValue(mediaId, out mediaId!)) break;
            }
            return null;
        }

        private FuzeHealthIssue? RevalidateIssue(FuzeHealthIssue issue)
        {
            // A confirmed rename removes the old metadata row. Do not retain
            // a finding about its former path/identity from a persisted scan.
            if (issue.Rule is "metadata-without-identity" or "tmdb-unassociated" or "episode-scope-multiple-series" &&
                !string.IsNullOrWhiteSpace(issue.Path) && !_metadata.ContainsKey(issue.Path)) return null;
            if (issue.Rule.StartsWith("episode-", StringComparison.Ordinal) &&
                IdentityPath(issue.EntityId) is { } currentEpisodePath &&
                !string.IsNullOrWhiteSpace(issue.Path) &&
                !currentEpisodePath.Equals(issue.Path, StringComparison.OrdinalIgnoreCase) &&
                !_metadata.ContainsKey(issue.Path)) return null;
            // Command 291 permits local structures not present in TMDB.
            if (issue.Rule == "episode-number-invalid")
                return _metadata.TryGetValue(PathFor(issue), out var numbered) &&
                    (numbered.EpisodeNumber is < 0 || numbered.SeasonNumber is < 0) ? issue : null;
            if (issue.Rule == "episode-series-missing") return null;
            if (issue.Rule == "episode-title-missing")
                return _metadata.TryGetValue(PathFor(issue), out var titled) &&
                    titled.TmdbId > 0 && titled.SeriesTmdbId is > 0 && titled.TmdbId != titled.SeriesTmdbId &&
                    (string.IsNullOrWhiteSpace(titled.Title) || titled.Title.Trim().Equals(
                        $"Épisode {titled.EpisodeNumber}", StringComparison.OrdinalIgnoreCase)) ? issue : null;
            if (issue.PersonId is > 0 and var actorId && IsActorIntegrityRule(issue.Rule))
            {
                var evidence = EvidenceFor(actorId, issue.PersonLanguage);
                if (SourceData.IsUnavailable(evidence, "Profile") ||
                    !SourceData.IsAvailable(evidence, issue.Rule.StartsWith("person-payload", StringComparison.Ordinal) ? "Profile" : "Portrait")) return null;
            }
            if (IsRelocationIssue(issue))
            {
                var currentPath = IdentityPath(issue.EntityId);
                return currentPath is not null && currentPath.Equals(issue.Path, StringComparison.OrdinalIgnoreCase) &&
                    !File.Exists(currentPath) && !Directory.Exists(currentPath) ? issue : null;
            }
            if (issue.Rule == "actor-local-state" &&
                (issue.PersonId ?? (int.TryParse(issue.EntityId, out var person) ? person : 0)) is > 0 and var personId)
                return ActorIssueFor(personId) is { } current ? current with
                { VerifiedUtc = issue.VerifiedUtc, CheckStage = issue.CheckStage, CheckUnit = issue.CheckUnit } : null;

            if (issue.Rule == "actor-cache-duplicate")
            {
                if (!int.TryParse(issue.EntityId, out var actor) || !Cast.ContainsKey(actor)) return null;
                var paths = issue.Details.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return ActorArtworkCacheDeduplicator.SameLogicalVariant(paths) && paths.All(File.Exists) ? issue : null;
            }
            if (issue.Rule == "duplicate-group" && issue.ProblemLabel == "Plusieurs versions d’une même œuvre")
            {
                // New findings carry stable IDs; migrate old ones from their
                // labelled technical field, never their title or old TMDB ID.
                var ids = issue.RelatedMediaIds ?? issue.TechnicalDetails.Split('\n')
                    .Where(line => line.StartsWith("Media ID : ", StringComparison.Ordinal))
                    .Select(line => line[11..].Trim()).Where(id => id.Length > 0).ToArray();
                var paths = ids.Select(IdentityPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (paths.Length < 2 || paths.Any(path => path is null || !File.Exists(path))) return null;
                var rows = paths.Select(path => _metadata.GetValueOrDefault(path!)).ToArray();
                return rows.All(row => row is { TmdbId: > 0, MediaType: "movie" }) &&
                    rows.Select(row => row!.TmdbId).Distinct().Count() == 1 ? issue : null;
            }
            if (issue.Rule is not ("image-missing" or "image-empty" or "image-corrupt" or "image-unreadable")) return issue;
            try
            {
                string? referencedImage;
                var id = issue.PersonId ?? (int.TryParse(issue.EntityId, out var parsed) ? parsed : 0);
                if (id > 0)
                {
                    if (!Cast.ContainsKey(id) || !People.TryGetValue(id, out var people)) return null;
                    var personRow = people.FirstOrDefault(row => issue.PersonLanguage.Length == 0 || row.Language == issue.PersonLanguage);
                    if (personRow is null) return null;
                    var profile = JsonSerializer.Deserialize<TmdbPersonMetadata>(personRow.Payload);
                    if (profile?.TmdbId != id) return issue; // Payload rule owns this, don't invent availability.
                    if (!SourceData.IsAvailable(EvidenceFor(id, issue.PersonLanguage, profile), "Portrait")) return null;
                    referencedImage = profile.ProfileLocalPath;
                }
                else
                {
                    if (!_metadata.TryGetValue(PathFor(issue), out var row)) return null;
                    var media = JsonSerializer.Deserialize<TmdbMediaMetadata>(row.Payload);
                    if (media is null) return issue;
                    var reference = new[] { (media.PosterLocalPath, "Poster"), (media.BackdropLocalPath, "Backdrop"),
                        (media.EpisodeStillLocalPath, "EpisodeStill") }.FirstOrDefault(item =>
                            string.Equals(item.Item1, issue.Path, StringComparison.OrdinalIgnoreCase));
                    if (SourceData.IsUnavailable(media.SourceData, reference.Item2 ?? "")) return null;
                    referencedImage = reference.Item1;
                }
                if (string.IsNullOrWhiteSpace(referencedImage) || !referencedImage.Equals(issue.Path, StringComparison.OrdinalIgnoreCase)) return null;
                // Same read-only decoder as the deep scan, restricted to the
                // previously reported image, cached once per diagnostic/job.
                var actual = InspectHealthImage(referencedImage, "image locale", issue.EntityId);
                return actual is null ? null : actual.Rule == issue.Rule ? issue : actual with
                { SourceVerifiedAvailable = issue.SourceVerifiedAvailable, PersonId = issue.PersonId, PersonLanguage = issue.PersonLanguage, ReferenceMediaId = issue.ReferenceMediaId,
                    ActorName = issue.ActorName, EntityLabel = issue.EntityLabel, LibraryNames = issue.LibraryNames,
                    Association = issue.Association, TechnicalDetails = issue.TechnicalDetails };
            }
            catch (Exception error) when (error is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("HEALTH_TARGET_RECHECK_FAILED", $"issue={issue.Id} error={error.Message}");
                return issue; // Inability to verify is not proof of recovery.
            }
        }
    }

    private async Task RefreshReportedCacheDuplicatesAsync(IReadOnlySet<int> people, CancellationToken token)
    {
        if (people.Count == 0) return;
        await scheduler.Schedule("health.cache-duplicates-recheck", BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, ct =>
            {
                var refreshed = ActorArtworkCacheDeduplicator.FindConfirmedDuplicates(
                    new TmdbMetadataStore().ImagesDirectory, ct, people).Select(duplicate =>
                    IntegrityIssue("actor-cache-duplicate", FuzeHealthCategory.Cache,
                        "Doublon réel du cache d’acteur", string.Join("\n", duplicate.Paths),
                        duplicate.PersonId, duplicate.Paths[0], string.Join('|', duplicate.Paths.Order(StringComparer.OrdinalIgnoreCase))) with
                    { Severity = FuzeHealthSeverity.Information, PersonId = int.Parse(duplicate.PersonId),
                        VerifiedUtc = DateTime.UtcNow, CheckStage = "Doublons de photos d’acteurs" }).ToArray();
                ct.ThrowIfCancellationRequested();
                FuzeHealthScanResult? next = null;
                lock (_resultGate)
                {
                    var current = LoadLastScanLocked();
                    if (current is null) return;
                    var labels = current.Issues.Where(issue => issue.PersonId is > 0).GroupBy(issue => issue.PersonId!.Value)
                        .ToDictionary(group => group.Key, group => group.First());
                    next = current with { Issues = current.Issues.Where(issue => issue.Rule != "actor-cache-duplicate" ||
                            !int.TryParse(issue.EntityId, out var person) || !people.Contains(person))
                        .Concat(refreshed.Select(issue => labels.TryGetValue(issue.PersonId!.Value, out var label) ? issue with
                        { ActorName = label.ActorName, EntityLabel = label.EntityLabel, LibraryNames = label.LibraryNames,
                            Association = label.Association, TechnicalDetails = label.TechnicalDetails } : issue)).ToArray() };
                    next = StoreResultLocked(next);
                }
                if (next is not null) NotifyResults(next);
            }, cancellationToken: token, awaitCancellationCompletion: true).ConfigureAwait(false);
    }
}
