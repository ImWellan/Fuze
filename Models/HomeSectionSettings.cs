namespace FusePlayer.Models;

/// <summary>Configuration d'affichage de l'Accueil. Les données média restent dans le catalogue.</summary>
public sealed class HomeSectionSettings
{
    public string Id { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public int MaxItems { get; set; } = 20;
    public string CardSize { get; set; } = "Normale";
    public string ContentType { get; set; } = "Both";
    // Empty means all eligible libraries. These are stable home library keys.
    public List<string> LibraryKeys { get; set; } = [];
    // Editor memory only: LibraryKeys remains the sole effective source filter.
    // Keep the last specific selection when "all libraries" disables its editor.
    public List<string> SpecificLibraryKeys { get; set; } = [];
    public string SortCriterion { get; set; } = "Default";
    public bool SortDescending { get; set; }
    public bool HideWatched { get; set; }
    public string PlaylistId { get; set; } = string.Empty;

    public HomeSectionSettings Clone() => new()
    {
        Id = Id, Enabled = Enabled, MaxItems = MaxItems,
        CardSize = CardSize, ContentType = ContentType,
        LibraryKeys = [.. (LibraryKeys ?? [])], SpecificLibraryKeys = [.. (SpecificLibraryKeys ?? [])], SortCriterion = SortCriterion,
        SortDescending = SortDescending, HideWatched = HideWatched,
        PlaylistId = PlaylistId
    };
}

public static class HomeSectionSettingsCatalog
{
    public const int MaxAllowedItems = 200;
    public static readonly (string Id, string Title, bool InitiallyEnabled)[] Sections =
    [
        ("Watchlist", "À regarder", true),
        ("Continue", "Continuer à regarder", true),
        ("RecentlyWatched", "Récemment vus", true),
        ("Recent", "Récemment ajoutés", true),
        ("NextEpisodes", "Prochains épisodes", false),
        ("SeriesStarted", "Séries commencées", false),
        ("Unwatched", "Non vus", false),
        ("TopRated", "Mieux notés", false),
        ("Playlist", "Playlist choisie", false),
        ("Random", "Sélection aléatoire", false),
        ("ThisWeek", "Ajoutés cette semaine", false)
    ];

    public static string Title(string id) => Sections.FirstOrDefault(section =>
        section.Id == id).Title ?? id;

    public static List<HomeSectionSettings> Normalize(IEnumerable<HomeSectionSettings>? values)
    {
        var result = new List<HomeSectionSettings>();
        foreach (var value in values ?? [])
        {
            if (value is null || result.Any(existing => existing.Id == value.Id) ||
                !Sections.Any(section => section.Id == value.Id))
                continue;
            result.Add(NormalizeOne(value));
        }
        foreach (var section in Sections)
            if (!result.Any(value => value.Id == section.Id))
                result.Add(new HomeSectionSettings { Id = section.Id,
                    Enabled = section.InitiallyEnabled,
                    SortCriterion = section.Id switch
                    {
                        "Continue" or "RecentlyWatched" or "SeriesStarted" => "Dernière lecture",
                        "Recent" or "ThisWeek" => "Date d’ajout",
                        "TopRated" => "Note TMDB",
                        "Playlist" => "Ordre de playlist",
                        _ => "Alphanumérique"
                    },
                    SortDescending = section.Id is "Continue" or "RecentlyWatched" or
                        "SeriesStarted" or "Recent" or "ThisWeek" or "TopRated" });
        return result;
    }

    private static HomeSectionSettings NormalizeOne(HomeSectionSettings source)
    {
        var value = source.Clone();
        value.MaxItems = Math.Clamp(value.MaxItems, 1, MaxAllowedItems);
        if (value.CardSize is not ("Petite" or "Normale" or "Grande"))
            value.CardSize = "Normale";
        if (value.ContentType is not ("Films" or "Séries" or "Both"))
            value.ContentType = "Both";
        value.LibraryKeys = (value.LibraryKeys ?? []).Where(key =>
                !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        value.SpecificLibraryKeys = (value.SpecificLibraryKeys.Count > 0 ? value.SpecificLibraryKeys : value.LibraryKeys)
            .Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        value.SortCriterion ??= "Default";
        value.PlaylistId ??= string.Empty;
        return value;
    }
}
