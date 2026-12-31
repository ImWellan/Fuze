using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Presentation policy only; execution remains in existing media commands.</summary>
public static class CardQuickActionCatalog
{
    public const string Selection = "SelectionMode", Menu = "ContextMenu", AddToPlaylist = "AddToPlaylist";
    public sealed record Choice(string Id, string Label)
    {
        public CardActionIcon Icon => CardActionIconCatalog.Resolve(Id);
    }
    public static IReadOnlyList<CardQuickActionCorner> Corners { get; } = Array.AsReadOnly(
        new[] { CardQuickActionCorner.TopLeft, CardQuickActionCorner.TopRight, CardQuickActionCorner.BottomLeft, CardQuickActionCorner.BottomRight });
    public static string CornerLabel(CardQuickActionCorner corner) => corner switch
    {
        CardQuickActionCorner.TopLeft => "En haut à gauche",
        CardQuickActionCorner.TopRight => "En haut à droite",
        CardQuickActionCorner.BottomLeft => "En bas à gauche",
        _ => "En bas à droite"
    };
    public static IReadOnlyList<Choice> Optional { get; } = Array.AsReadOnly(new[]
    {
        new Choice("", "Aucune"),
        new Choice(ContextActionIds.WatchStateToggle, "Vu / Non vu"),
        new Choice(AddToPlaylist, "Ajouter à une playlist"),
        new Choice(ContextActionIds.WatchlistToggle, "À regarder"),
        new Choice(ContextActionIds.HiddenToggle, "Masquer / Afficher de nouveau"),
        new Choice(ContextActionIds.Play, "Lecture directe"),
        new Choice(ContextActionIds.OpenLocation, "Ouvrir l’emplacement")
    });
    public static IReadOnlyList<Choice> Choices { get; } = Array.AsReadOnly(new[]
    {
        new Choice(Selection, "Mode sélection"), new Choice(Menu, "Trois petits points")
    }.Concat(Optional).ToArray());
    public static bool IsMandatory(string id) => id is Selection or Menu;
    public static string Label(string id) => id switch
    {
        Selection => "Mode sélection", Menu => "Trois petits points",
        _ => Optional.FirstOrDefault(choice => choice.Id == id)?.Label ?? "Aucune"
    };
    public static bool Supports(string id, ContextMenuContext context) => IsMandatory(id) ||
        ((context is ContextMenuContext.Film or ContextMenuContext.Series or ContextMenuContext.Season or ContextMenuContext.Episode) &&
            Optional.Any(choice => choice.Id == id && id.Length > 0)) ||
        (context == ContextMenuContext.Playlist && id == ContextActionIds.Play);

    public static CardQuickActionSettings Normalize(CardQuickActionSettings? settings)
    {
        settings ??= new();
        var known = Optional.Select(choice => choice.Id).Append(Selection).Append(Menu).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var named = settings.TopLeft is not null || settings.TopRight is not null ||
            settings.BottomLeft is not null || settings.BottomRight is not null;
        var source = named ? Corners.Select(settings.ActionAt) : (settings.Actions ?? new CardQuickActionSettings().Actions).Take(4);
        var slots = source.Select(id => id is not null && known.Contains(id) &&
            (id.Length == 0 || used.Add(id)) ? id : "").ToList();
        // v1 rendered non-empty actions consecutively. Preserve that actual
        // left/right ordering once; v2 never compacts empty/inapplicable corners.
        if (!named && settings.Version < 2) slots = slots.Where(id => id.Length > 0).ToList();
        while (slots.Count < 4) slots.Add("");
        foreach (var required in new[] { Selection, Menu })
        {
            if (slots.Contains(required)) continue;
            var index = slots.FindIndex(string.IsNullOrEmpty);
            if (index < 0) index = slots.FindLastIndex(id => !IsMandatory(id));
            slots[index] = required;
        }
        return new() { Version = 2, Actions = slots, TopLeft = slots[0], TopRight = slots[1], BottomLeft = slots[2], BottomRight = slots[3] };
    }

    public static bool IsDefault(CardQuickActionSettings settings) => Corners.Select(settings.ActionAt).SequenceEqual(new CardQuickActionSettings().Actions);
}
