using System.Collections.Concurrent;
using System.ComponentModel;

namespace FusePlayer.Services;

internal sealed record BackgroundTaskTechnicalDefinition(
    string Id, string Label, string Description, string TechnicalDescription = "")
{
    public bool HasTechnicalDescription => TechnicalDescription.Length > 0;
}

/// <summary>Presentation-only documentation and ordered projection. No scheduler
/// state, serialization format or task control depends on this catalogue.</summary>
internal static class BackgroundTaskTechnicalFieldCatalog
{
    private static readonly IReadOnlyDictionary<string, BackgroundTaskTechnicalDefinition> Definitions =
        new Dictionary<string, BackgroundTaskTechnicalDefinition>(StringComparer.Ordinal)
        {
            ["task.id"] = new("task.id", "Task ID",
                "Identifiant unique de cette tâche dans Fuze.",
                "Il permet de retrouver la même opération dans les journaux de diagnostic."),
            ["task.parent"] = new("task.parent", "ParentTaskId",
                "Tâche parente à laquelle cette tâche est rattachée.",
                "Le tiret signifie qu'aucune tâche parente n'est renseignée. Les sous-tâches sont regroupées sous leur parent."),
            ["task.internal_name"] = new("task.internal_name", "Nom interne",
                "Nom technique utilisé par Fuze pour identifier le type d'opération.",
                "Il peut différer du nom lisible affiché en haut de la tâche."),
            ["task.request_id"] = new("task.request_id", "Request ID",
                "Clé de la demande de travail associée à cette tâche.",
                "Lorsqu'elle est renseignée, cette clé sert notamment à reconnaître et regrouper des demandes identiques. Ce n'est pas un second Task ID."),
            ["task.worker"] = new("task.worker", "Worker",
                "Processus ou fil d'exécution qui prend en charge le travail.",
                "Un fil d'exécution est une unité de travail d'un processus. Ce champ peut rester vide tant que la tâche n'a pas commencé."),
            ["task.role"] = new("task.role", "Rôle",
                "Indique si le travail est requis pour l'opération ou s'il s'agit d'une maintenance secondaire.",
                "Required : travail requis. PostSyncMaintenance : optimisation secondaire après synchronisation."),
            ["task.last_activity"] = new("task.last_activity", "Dernière activité",
                "Dernier moment où la tâche a signalé une activité à Fuze.",
                "Une activité ne signifie pas forcément que le nombre d'éléments traités a augmenté. L'heure est affichée dans votre fuseau local."),
            ["task.last_progress"] = new("task.last_progress", "Dernière progression",
                "Dernier moment où la tâche a signalé une progression ou un changement d'étape.",
                "Fuze utilise cette information pour repérer une opération qui semble bloquée. L'heure est affichée dans votre fuseau local."),
            ["task.current_item"] = new("task.current_item", "Élément",
                "Élément que la tâche indique être en train de traiter.",
                "Nom de la médiathèque, du média, de la personne ou du système concerné. Une donnée ciblée peut être précisée après le nom. Les identifiants restent dans les détails techniques."),
            ["task.critical"] = new("task.critical", "Étape critique",
                "Indique si la tâche se trouve dans une étape protégée qui ne doit pas être interrompue par les commandes habituelles.",
                "Pendant cette étape, Fuze peut ne pas proposer la pause, l'annulation ou la relance pour protéger la cohérence des données."),
            ["task.force_requested"] = new("task.force_requested", "Priorité forcée",
                "Indique qu'un démarrage prioritaire a été demandé pour cette tâche.",
                "Cette demande ne contourne pas les verrous, transactions ou ressources déjà occupées."),
            ["task.wait_reason"] = new("task.wait_reason", "Raison d’attente", "Condition empêchant actuellement la progression."),
            ["task.wait_code"] = new("task.wait_code", "Code d’attente", "Identifiant technique de la condition d’attente."),
            ["task.attempt"] = new("task.attempt", "Tentative", "Numéro de la tentative réseau en cours."),
            ["task.next_attempt"] = new("task.next_attempt", "Prochaine tentative", "Échéance indicative ; le délai utilise une horloge monotone."),
            ["task.error"] = new("task.error", "Erreur",
                "Message d'erreur ou d'avertissement remonté par l'opération.",
                "Le texte original est conservé pour aider au diagnostic ; cette aide ne modifie pas l'état de la tâche."),
            ["task.presentation_error"] = new("task.presentation_error", "Erreur de présentation",
                "Détail d'un problème rencontré lors de l'affichage d'une sous-tâche.",
                "Il concerne la présentation de la tâche dans cette fenêtre et ne remplace pas le résultat du moteur de travail.")
        };
    private static readonly ConcurrentDictionary<string, byte> MissingDescriptions = new(StringComparer.Ordinal);

    internal static BackgroundTaskTechnicalDefinition Describe(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) id = "unknown";
        if (Definitions.TryGetValue(id, out var definition)) return definition;
        // One diagnostic per unknown field type, never once per progress tick.
        if (MissingDescriptions.TryAdd(id, 0))
        {
            try { UiPerformanceTrace.Event("TASK_TECHNICAL_HELP_UNDOCUMENTED", $"field={id}"); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { /* Missing documentation, including its diagnostic, is non-fatal. */ }
        }
        return new(id, "Champ technique (" + id + ")",
            "Information technique interne de Fuze.",
            "Description non encore documentée.");
    }

    internal static IEnumerable<(string Id, string Value)> Read(
        BackgroundTaskView view, string presentationError)
    {
        // Same values and order as the original TechnicalDetails text.
        // New fields need only an entry here and documentation above, not UI code.
        yield return ("task.id", view.Id);
        yield return ("task.parent", view.ParentTaskId ?? "—");
        yield return ("task.internal_name", view.InternalName);
        yield return ("task.request_id", view.RequestId);
        yield return ("task.worker", view.Worker);
        yield return ("task.role", view.Role);
        yield return ("task.last_activity", view.LastActivityUtc?.ToLocalTime().ToString("G") ?? "");
        yield return ("task.last_progress", view.LastProgressUtc?.ToLocalTime().ToString("G") ?? "");
        yield return ("task.current_item", view.CurrentItem);
        yield return ("task.critical", view.IsCritical ? "Oui" : "Non");
        yield return ("task.force_requested", view.ForceStartRequested ? "Oui" : "Non");
        yield return ("task.wait_reason", view.WaitReason);
        yield return ("task.wait_code", view.WaitReasonCode);
        yield return ("task.attempt", view.Attempt.ToString());
        yield return ("task.next_attempt", view.NextAttemptUtc?.ToLocalTime().ToString("G") ?? "");
        if (!string.IsNullOrEmpty(view.Error)) yield return ("task.error", view.Error);
        if (presentationError.Length > 0) yield return ("task.presentation_error", presentationError);
    }
}

/// <summary>A stable row per field; progress updates change only its value.</summary>
internal sealed class BackgroundTaskTechnicalField(string id, string value) : INotifyPropertyChanged
{
    public BackgroundTaskTechnicalDefinition Definition { get; } = BackgroundTaskTechnicalFieldCatalog.Describe(id);
    public BackgroundTaskTechnicalDefinition Presentation => Definition with
    {
        Label = LocalizationService.Get(Definition.Label),
        Description = LocalizationService.Get(Definition.Description),
        TechnicalDescription = LocalizationService.Get(Definition.TechnicalDescription)
    };
    public string HelpName => LocalizationService.Format("Aide : {0}", LocalizationService.Get(Definition.Label));
    public string Id => Definition.Id;
    private string _value = value;
    public string Value => _value;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Update(string value)
    {
        if (_value == value) return;
        _value = value;
        PropertyChanged?.Invoke(this, new(nameof(Value)));
    }
}
