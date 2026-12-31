using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private static FuzeHealthIssue IntegrityIssue(string rule, FuzeHealthCategory category,
        string title, string details, string owner, string path = "", string? evidence = null,
        string language = "")
    {
        var signature = string.Join('|', RuleVersion, rule, owner, path, "", evidence ?? details);
        return new FuzeHealthIssue(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))),
            rule, category, FuzeHealthSeverity.Warning, title, details, owner, path,
            PersonLanguage: language);
    }

    // Shared by a deep scan and the small post-synchronization verification.
    // Only the owner's referenced image is examined; nothing is downloaded.
    private static FuzeHealthIssue? InspectHealthImage(string? path, string label, string owner)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!File.Exists(path))
            return IntegrityIssue("image-missing", FuzeHealthCategory.Images, $"{label} manquant(e)",
                "La référence locale existe, mais le fichier image est absent.", owner, path, owner + label + path);
        try
        {
            if (new FileInfo(path).Length == 0)
                return IntegrityIssue("image-empty", FuzeHealthCategory.Images, $"{label} vide",
                    "Le fichier image fait 0 octet.", owner, path, owner + label + path);
            if (ArtworkCacheService.DecodeImage(path, 64) is null)
                return IntegrityIssue("image-corrupt", FuzeHealthCategory.Images, $"{label} illisible",
                    "Le décodeur d’images de Fuze n’a pas pu lire le fichier.", owner, path, owner + label + path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return IntegrityIssue("image-unreadable", FuzeHealthCategory.Images, $"{label} inaccessible", error.Message, owner, path);
        }
        return null;
    }

    private static IReadOnlyList<FuzeHealthIssue> BuildActorIntegrityDiagnostics(
        HealthRepositorySnapshot data, CancellationToken token, IProgress<FuzeHealthScanProgress>? progress = null,
        AnalysisJournal? journal = null, Action? playbackCheckpoint = null)
    {
        var issues = new List<FuzeHealthIssue>();
        var completed = data.Metadata.Count;
        var total = completed + data.People.Count;
        var peopleById = data.People.ToLookup(row => row.PersonId);
        var sourcesById = (data.PersonSources ?? []).ToLookup(row => row.PersonId);
        foreach (var person in data.People)
        {
            token.ThrowIfCancellationRequested();
            playbackCheckpoint?.Invoke();
            var evidence = PersonEvidence(data with { People = peopleById[person.PersonId].ToArray(),
                PersonSources = sourcesById[person.PersonId].ToArray() }, person.PersonId, person.Language);
            using var unit = journal?.Unit("portrait:" + person.PersonId + ":" + person.Language,
                new { ActionableDiagnosticsVersion, person, Evidence = evidence, Asset = PersonAssetStamp([person]) }, issues, total);
            if (unit?.IsCached == true) continue;
            if (journal is null && (++completed % 100 == 0 || completed == total))
                progress?.Report(new FuzeHealthScanProgress("Images et métadonnées détaillées", completed, total));
            try
            {
                if (SourceData.IsUnavailable(evidence, "Profile")) continue;
                var profile = JsonSerializer.Deserialize<TmdbPersonMetadata>(person.Payload);
                if (profile is null || profile.TmdbId != person.PersonId)
                {
                    if (SourceData.IsAvailable(evidence, "Profile")) issues.Add(IntegrityIssue("person-payload-conflict", FuzeHealthCategory.Actors,
                        "Fiche acteur incohérente", "Le Person ID de la fiche ne correspond pas à sa clé persistante.",
                        person.PersonId.ToString(), language: person.Language) with { SourceVerifiedAvailable = true });
                }
                else if (SourceData.IsAvailable(evidence, "Portrait") &&
                    InspectHealthImage(profile.ProfileLocalPath, "photo d’acteur", person.PersonId.ToString()) is { } image)
                    issues.Add(image with { PersonLanguage = person.Language, SourceVerifiedAvailable = true });
            }
            catch (Exception error) when (error is JsonException or NotSupportedException)
            {
                if (SourceData.IsAvailable(evidence, "Profile")) issues.Add(IntegrityIssue("person-payload-invalid", FuzeHealthCategory.Actors,
                    "Fiche acteur illisible", error.Message, person.PersonId.ToString(), language: person.Language) with { SourceVerifiedAvailable = true });
            }
        }
        return issues.DistinctBy(issue => issue.Id).ToArray();
    }

    private static bool IsActorIntegrityRule(string rule) => rule is
        "person-payload-conflict" or "person-payload-invalid" or "image-missing" or
        "image-empty" or "image-corrupt" or "image-unreadable";

    private static FuzeHealthScanResult ApplyActorCorrection(FuzeHealthScanResult result,
        int personId, IReadOnlyList<FuzeHealthIssue> refreshed) => result with
    {
        // An intact portrait is not proof that an orphaned credit or a second
        // language's malformed profile was repaired. Replace only rules that
        // the targeted repository snapshot has actually reevaluated.
        Issues = result.Issues.Where(issue => issue.PersonId != personId ||
                !(issue.Rule == "actor-local-state" || result.Deep && IsActorIntegrityRule(issue.Rule)))
            .Concat(refreshed.Where(issue => result.Deep || issue.Rule == "actor-local-state"))
            .DistinctBy(issue => issue.Id).ToArray()
    };
}
