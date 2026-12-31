using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed record LocalDataProblem(FuzeHealthCategory Category, string Type,
    FuzeHealthSeverity Severity, string Action, string Source, string Cause);

/// <summary>Classify the evidence, never infer a remote absence from a local
/// missing file, nor classify every episode/actor field by its owner type.</summary>
internal static class LocalDataProblemClassifier
{
    internal static LocalDataProblem Classify(LocalAvailabilityItem item)
    {
        var field = item.Target?.Field ?? "";
        var action = field.EndsWith("Thumbnails", StringComparison.Ordinal) ? "Reconstruire les miniatures" :
            item.Target is null ? "Revérifier les données locales" : "Réessayer la donnée ciblée";
        var detail = item.Detail.Length > 0 ? item.Detail : item.StatusLabel;
        LocalDataProblem Problem(FuzeHealthCategory category, string type, string source, string cause,
            FuzeHealthSeverity severity = FuzeHealthSeverity.Warning, string? repair = null) =>
            new(category, type, severity, repair ?? action, source, cause);
        if (item.IsUnavailableAtSource)
            return Problem(FuzeHealthCategory.RemoteSource, "Donnée obligatoire non disponible à la source", "TMDB",
                detail, FuzeHealthSeverity.Information, "Consulter la source / revérifier ultérieurement");
        if (item.FailureKind == SourceFailureKind.InternalConsistency ||
            item.Target is null && (item.Name.Contains("Vérification", StringComparison.Ordinal) ||
                item.Name.Contains("incohérent", StringComparison.Ordinal)))
            return Problem(FuzeHealthCategory.InternalConsistency, "État de données locales incohérent", "Validation / DB / cache", detail);
        if (item.FailureKind is SourceFailureKind.Network or SourceFailureKind.SourceTemporary or
            SourceFailureKind.RateLimited or SourceFailureKind.Authentication)
            return Problem(FuzeHealthCategory.RemoteSource, item.FailureKind switch
            {
                SourceFailureKind.RateLimited => "Limitation de requêtes TMDB",
                SourceFailureKind.Authentication => "Accès TMDB refusé",
                SourceFailureKind.Network => "Erreur réseau temporaire",
                _ => "Erreur TMDB temporaire"
            }, "TMDB / réseau", detail, repair: item.FailureKind == SourceFailureKind.Authentication
                ? "Vérifier les accès TMDB" : "Réessayer après le délai de reprise");
        if (item.FileState != LocalDataFileState.None || item.FailureKind == SourceFailureKind.LocalFile)
            return Problem(FuzeHealthCategory.Files, item.FileState switch
            {
                LocalDataFileState.Corrupt => "Image locale corrompue",
                LocalDataFileState.Empty => "Fichier cache vide",
                LocalDataFileState.InvalidPath => "Chemin local invalide",
                LocalDataFileState.Unreadable => "Fichier cache inaccessible",
                LocalDataFileState.Missing => "Fichier cache absent",
                _ => "Erreur de fichier local"
            }, "Fichier / cache local", detail + (item.ResourcePath.Length > 0 ? " — " + item.ResourcePath : ""));
        if (item.Name == "Association TMDB")
            return Problem(FuzeHealthCategory.Associations, "Association TMDB requise", "Catalogue local", detail,
                repair: "Choisir une association");
        if (item.Target is null)
            return Problem(FuzeHealthCategory.Metadata, "Donnée locale à compléter manuellement", "Choix manuel / catalogue local",
                detail, FuzeHealthSeverity.Information, "Vérifier le champ manuel sans écraser son contenu");
        if (item.SynchronizationState == SynchronizationDataState.Synchronizing)
            return Problem(FuzeHealthCategory.Synchronization, "Synchronisation en cours", "Synchronisation ciblée", detail,
                FuzeHealthSeverity.Information, "Attendre puis revérifier");
        if (item.SynchronizationState == SynchronizationDataState.Failed)
            return Problem(FuzeHealthCategory.Synchronization, "Synchronisation ciblée incomplète", "Synchronisation ciblée", detail);
        var type = field switch
        {
            "Portrait" or "PortraitOriginal" => "Portrait acteur",
            "PortraitReference" => "Référence du portrait incohérente",
            "Biography" => "Biographie",
            "EpisodeTitle" => "Titre descriptif d’épisode",
            "Poster" or "PosterOriginal" or "SeasonPoster" or "SeasonPosterOriginal" => "Affiche",
            "Backdrop" or "BackdropOriginal" => "Arrière-plan",
            "EpisodeStill" or "EpisodeStillOriginal" => "Image d’épisode",
            _ when field.EndsWith("Thumbnails", StringComparison.Ordinal) => "Miniatures",
            _ => "Métadonnée"
        };
        var category = field == "PortraitReference" ? FuzeHealthCategory.InternalConsistency :
            field.Contains("Poster", StringComparison.Ordinal) || field.Contains("Backdrop", StringComparison.Ordinal) ||
            field.StartsWith("Portrait", StringComparison.Ordinal) || field.StartsWith("EpisodeStill", StringComparison.Ordinal) ||
            field.EndsWith("Thumbnails", StringComparison.Ordinal) ? FuzeHealthCategory.Images : FuzeHealthCategory.Metadata;
        return Problem(category, type + (item.SynchronizationState == SynchronizationDataState.Unknown
                ? " — disponibilité à vérifier" : item.SynchronizationState == SynchronizationDataState.Stale
                    ? " — donnée obsolète" : " — donnée manquante"),
            item.SourceVerifiedAvailable ? "TMDB confirmé / stockage local" : "Source non vérifiée",
            item.Detail.Length > 0 ? item.Detail : item.SynchronizationState == SynchronizationDataState.Unknown
                ? "Aucune preuve spécifique ne confirme encore la disponibilité de ce champ ; son absence chez TMDB n’est pas présumée."
                : "Le champ requis par le profil de cache n’est pas valide localement.", FuzeHealthSeverity.Information);
    }
}

internal sealed class LocalDataRepairVerificationException(string message, LocalAvailabilityItem? item) : System.IO.IOException(message)
{
    internal SourceFailureKind Kind => item?.FileState is not null and not LocalDataFileState.None
        ? SourceFailureKind.LocalFile : SourceFailureKind.InternalConsistency;
}
