using FusePlayer.Models;

namespace FusePlayer.Services;

public static class ContextActionIds
{
    public const string Play = "Play";
    public const string ResumePlaylist = "ResumePlaylist";
    public const string WatchStateToggle = "WatchStateToggle";
    public const string WatchlistToggle = "WatchlistToggle";
    public const string HiddenToggle = "HiddenToggle";
    public const string EditDetails = "EditDetails";
    public const string ManageMovieVersions = "ManageMovieVersions";
    public const string OpenTmdb = "OpenTmdb";
    public const string ChangeAssociation = "ChangeAssociation";
    public const string AdaptSeriesOrganization = "AdaptSeriesOrganization";
    public const string CreateOtherSeason = "CreateOtherSeason";
    public const string EpisodeOrder = "EpisodeOrder";
    public const string IncompleteCollectionToggle = "IncompleteCollectionToggle";
    public const string ChapterSkip = "ChapterSkip";
    public const string Synchronize = "Synchronize";
    public const string Rename = "Rename";
    public const string AdvancedRename = "AdvancedRename";
    public const string OpenLocation = "OpenLocation";
    public const string MediaInformation = "MediaInformation";
    public const string OpenEpisodes = "OpenEpisodes";
    public const string EditPlaylist = "EditPlaylist";
    public const string DeletePlaylist = "DeletePlaylist";
    public const string ReorderLibraries = "ReorderLibraries";
    public const string AddFile = "AddFile";
    public const string Desynchronize = "Desynchronize";
    public const string EditLibrary = "EditLibrary";
    public const string AdvancedSettings = "AdvancedSettings";
    public const string DeleteLibrary = "DeleteLibrary";
}

public sealed record ContextMenuActionDefinition(string Id, string Label,
    int DefaultOrder, bool IsProtected = false, string Group = "Actions",
    bool DefaultVisible = true, bool DefaultPrimary = false)
{
    public CardActionIcon Icon => ResolveIcon();
    public CardActionIcon IconKey => ResolveIcon();
    public CardActionIcon ResolveIcon(bool active = false) => ContextMenuCatalog.ResolveIcon(Id, active);
}

/// <summary>An applicable instance of an action for one object. Commands remain
/// the existing handlers supplied by the context builder, never serialized preferences.</summary>
public sealed record ContextMenuActionBinding(string ActionId, string Label, Action Command,
    bool IsActive = false, bool IsAvailable = true)
{
    public CardActionIcon IconKey => ContextMenuCatalog.ResolveIcon(ActionId, IsActive);
}

/// <summary>
/// Single presentation catalog. Builders supply only applicable action bindings;
/// defaults, protection, compatibility and ordering belong here, not to a page.
/// Destructive safeguards remain in the existing action handlers.
/// </summary>
public static class ContextMenuCatalog
{
    internal const string PlaylistResumeLabel = "Reprendre la playlist";

    public static CardActionIcon ResolveIcon(string actionId, bool active = false)
    {
        var icon = CardActionIconCatalog.Resolve(actionId, active);
        return icon == CardActionIcon.None ? CardActionIcon.Information : icon;
    }
    public static bool IsDestructive(string actionId) =>
        actionId is ContextActionIds.DeleteLibrary or ContextActionIds.DeletePlaylist;

    public static string DisplayName(ContextMenuContext context) => context switch
    {
        ContextMenuContext.Film => "Film", ContextMenuContext.Series => "Série",
        ContextMenuContext.Season => "Saison", ContextMenuContext.Episode => "Épisode",
        ContextMenuContext.Actor => "Acteur", ContextMenuContext.Playlist => "Playlist",
        ContextMenuContext.Library => "Médiathèque", _ => "Film"
    };

    private static readonly IReadOnlyDictionary<ContextMenuContext, IReadOnlyList<ContextMenuActionDefinition>> Catalog =
        new Dictionary<ContextMenuContext, IReadOnlyList<ContextMenuActionDefinition>>
        {
            [ContextMenuContext.Film] = MediaActions(includeInformation: true, includeChapterSkip: true, includeMovieVersions: true),
            [ContextMenuContext.Series] = MediaActions(includeInformation: false, includeOrganization: true, includeChapterSkip: true),
            // Both the file menu and the episode card use this same context;
            // unavailable bindings are omitted, never manufactured by the catalog.
            [ContextMenuContext.Episode] = Ordered(MediaActions(includeInformation: true)
                .Append(A(ContextActionIds.EpisodeOrder, "Library.EpisodeOrder.Title")).ToArray()),
            [ContextMenuContext.Season] = SeasonActions(),
            [ContextMenuContext.Actor] = Ordered(
                A(ContextActionIds.OpenTmdb, "Voir la fiche sur TMDB"),
                A(ContextActionIds.Synchronize, "Synchroniser le média associé")),
            [ContextMenuContext.Playlist] = Ordered(
                A(ContextActionIds.Play, "Lire", true),
                A(ContextActionIds.ResumePlaylist, PlaylistResumeLabel),
                A(ContextActionIds.EditPlaylist, "Modifier la playlist"),
                A(ContextActionIds.DeletePlaylist, "Supprimer la playlist")),
            [ContextMenuContext.Library] = Ordered(
                A(ContextActionIds.ReorderLibraries, "Réorganiser"),
                A(ContextActionIds.AddFile, "Ajouter un fichier à cette médiathèque"),
                A(ContextActionIds.Synchronize, "Synchroniser les fichiers de cette médiathèque"),
                A(ContextActionIds.AdvancedRename, "Gestionnaire de renommage…"),
                A(ContextActionIds.Desynchronize, "Désynchroniser la médiathèque"),
                A(ContextActionIds.EditLibrary, "Modifier cette médiathèque", true),
                A(ContextActionIds.AdvancedSettings, "Paramètres supplémentaires"),
                A(ContextActionIds.DeleteLibrary, "Supprimer", group: "Actions sensibles"))
        };

    private static ContextMenuActionDefinition A(string id, string label,
        bool isProtected = false, string group = "Actions") => new(id, label, 0, isProtected, group);

    private static IReadOnlyList<ContextMenuActionDefinition> Ordered(params ContextMenuActionDefinition[] actions) =>
        Array.AsReadOnly(actions.Select((action, index) => action with { DefaultOrder = index }).ToArray());

    private static IReadOnlyList<ContextMenuActionDefinition> MediaActions(bool includeInformation, bool includeOrganization = false,
        bool includeChapterSkip = false, bool includeMovieVersions = false)
    {
        var actions = new List<ContextMenuActionDefinition>
        {
            A(ContextActionIds.Play, "Lire", true),
            A(ContextActionIds.WatchStateToggle, "Marquer Vu / Non vu"),
            A(ContextActionIds.WatchlistToggle, "Ajouter / Retirer de À regarder"),
            A(ContextActionIds.HiddenToggle, "Masquer / Afficher de nouveau"),
            A(ContextActionIds.EditDetails, "Modifier la fiche"),
            A(ContextActionIds.OpenTmdb, "Voir la fiche sur TMDB"),
            A(ContextActionIds.ChangeAssociation, "Modifier l’association du fichier"),
            A(ContextActionIds.Synchronize, "Synchroniser le média"),
            A(ContextActionIds.Rename, "Renommer"),
            A(ContextActionIds.OpenLocation, "Ouvrir l’emplacement")
        };
        if (includeOrganization)
        {
            actions.Insert(5, A(ContextActionIds.AdaptSeriesOrganization, "Adapter / Annuler l’organisation de la série"));
            actions.Insert(6, A(ContextActionIds.IncompleteCollectionToggle, "Library.IncompleteCollection.ExclusionAction"));
            actions.Insert(6, A(ContextActionIds.CreateOtherSeason, "Library.OtherSeason.Create"));
            actions.Insert(7, A(ContextActionIds.EpisodeOrder, "Library.EpisodeOrder.Title"));
        }
        if (includeChapterSkip)
            actions.Insert(includeOrganization ? 8 : 5, A(ContextActionIds.ChapterSkip, "Settings.ChapterSkip.Title"));
        if (includeMovieVersions)
            actions.Insert(5, A(ContextActionIds.ManageMovieVersions, "Gérer les versions"));
        if (includeInformation) actions.Add(A(ContextActionIds.MediaInformation, "Informations"));
        return Ordered(actions.ToArray());
    }

    private static IReadOnlyList<ContextMenuActionDefinition> SeasonActions() => Ordered(
        // Playlist cards can represent a local season folder and bind file
        // actions as well. The ordinary season card supplies only its subset.
        // This shared order preserves both existing subsets without borrowing
        // the Series preferences for a Season.
        MediaActions(includeInformation: false).Select(action => action.Id == ContextActionIds.WatchStateToggle
                ? action with { Label = "Marquer la saison Vue / Non vue" } : action)
            .Append(A(ContextActionIds.OpenEpisodes, "Afficher les épisodes", true)).ToArray());

    public static IReadOnlyList<ContextMenuActionDefinition> For(ContextMenuContext context) =>
        Catalog.TryGetValue(context, out var actions) ? actions : [];

    public static ContextMenuProfile Defaults(ContextMenuContext context) => new()
    {
        Context = context,
        Actions = For(context).Select(action => new ContextMenuActionSettings
        {
            ActionId = action.Id, Order = action.DefaultOrder,
            IsVisible = action.DefaultVisible, IsPrimary = action.DefaultPrimary
        }).ToList()
    };

    public static ContextMenuSettings Normalize(ContextMenuSettings? settings)
    {
        var normalized = new ContextMenuSettings();
        foreach (var context in Enum.GetValues<ContextMenuContext>())
        {
            var definitions = For(context);
            var known = definitions.ToDictionary(action => action.Id, StringComparer.Ordinal);
            var previous = settings?.Profiles?.FirstOrDefault(profile => profile?.Context == context);
            var actions = (previous?.Actions ?? []).Where(action => action is not null &&
                    action.ActionId is not null && known.ContainsKey(action.ActionId))
                .OrderBy(action => action.Order).DistinctBy(action => action.ActionId, StringComparer.Ordinal)
                .Select(action => action.Clone()).ToList();
            // Insert future actions near their default successor while retaining
            // the relative order and flags of every surviving personalized action.
            foreach (var definition in definitions)
            {
                if (actions.Any(action => action.ActionId == definition.Id)) continue;
                var successor = definitions.Skip(definition.DefaultOrder + 1)
                    .Select(next => actions.FindIndex(action => action.ActionId == next.Id))
                    .FirstOrDefault(index => index >= 0, -1);
                var added = new ContextMenuActionSettings
                {
                    ActionId = definition.Id, IsVisible = definition.DefaultVisible,
                    IsPrimary = definition.DefaultPrimary
                };
                actions.Insert(successor < 0 ? actions.Count : successor, added);
            }
            for (var index = 0; index < actions.Count; index++)
            {
                actions[index].Order = index;
                if (known[actions[index].ActionId].IsProtected) actions[index].IsVisible = true;
            }
            normalized.Profiles.Add(new ContextMenuProfile { Context = context, Actions = actions });
        }
        return normalized;
    }
}
