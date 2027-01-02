namespace FusePlayer.Services;

public enum CardActionIcon
{
    None, Selection, Selected, Menu, MarkWatched, MarkUnwatched, AddToPlaylist,
    Watchlist = 9, WatchlistActive, Hide, Show, Play, OpenLocation, Synchronize,
    Rename, Delete, Settings,
    EditDetails, OpenExternal, Reassociate, Information, Episodes, EditPlaylist,
    Reorder, AddFile, Desynchronize, EditLibrary, AdvancedRename
}

/// <summary>One icon identity for the selector, preview, cards and existing commands.</summary>
public static class CardActionIconCatalog
{
    // Existing Fuse glyphs, shared by their original controls and all menus.
    // These are the application's Segoe Fluent Icons, not text approximations.
    public const string RenameGlyph = "\uE8AC";
    public const string DeleteGlyph = "\uE74D";
    public const string SettingsGlyph = "\uE713";

    public static string Glyph(CardActionIcon icon) => icon switch
    {
        CardActionIcon.MarkWatched => "\uE7B3",
        CardActionIcon.MarkUnwatched => "\uED1A",
        CardActionIcon.Hide => "\uED1A",
        CardActionIcon.Show => "\uE890",
        CardActionIcon.OpenLocation => "\uE8B7",
        CardActionIcon.Rename => RenameGlyph,
        CardActionIcon.Delete => DeleteGlyph,
        CardActionIcon.Settings => SettingsGlyph,
        _ => ""
    };

    public static CardActionIcon Resolve(string? actionId, bool active = false) => actionId switch
    {
        CardQuickActionCatalog.Selection => active ? CardActionIcon.Selected : CardActionIcon.Selection,
        CardQuickActionCatalog.Menu => CardActionIcon.Menu,
        ContextActionIds.WatchStateToggle => active ? CardActionIcon.MarkUnwatched : CardActionIcon.MarkWatched,
        CardQuickActionCatalog.AddToPlaylist => CardActionIcon.AddToPlaylist,
        ContextActionIds.WatchlistToggle => active ? CardActionIcon.WatchlistActive : CardActionIcon.Watchlist,
        ContextActionIds.HiddenToggle => active ? CardActionIcon.Show : CardActionIcon.Hide,
        ContextActionIds.Play or ContextActionIds.ResumePlaylist => CardActionIcon.Play,
        ContextActionIds.OpenLocation => CardActionIcon.OpenLocation,
        ContextActionIds.Synchronize => CardActionIcon.Synchronize,
        ContextActionIds.Rename => CardActionIcon.Rename,
        ContextActionIds.AdvancedRename => CardActionIcon.AdvancedRename,
        ContextActionIds.DeletePlaylist or ContextActionIds.DeleteLibrary => CardActionIcon.Delete,
        ContextActionIds.AdvancedSettings => CardActionIcon.Settings,
        ContextActionIds.EditDetails => CardActionIcon.EditDetails,
        ContextActionIds.OpenTmdb => CardActionIcon.OpenExternal,
        ContextActionIds.ChangeAssociation => CardActionIcon.Reassociate,
        ContextActionIds.AdaptSeriesOrganization => CardActionIcon.Reorder,
        ContextActionIds.IncompleteCollectionToggle => active ? CardActionIcon.Show : CardActionIcon.Hide,
        ContextActionIds.MediaInformation => CardActionIcon.Information,
        ContextActionIds.OpenEpisodes or ContextActionIds.ManageMovieVersions or ContextActionIds.EpisodeOrder => CardActionIcon.Episodes,
        ContextActionIds.EditPlaylist => CardActionIcon.EditPlaylist,
        ContextActionIds.ReorderLibraries => CardActionIcon.Reorder,
        ContextActionIds.AddFile or ContextActionIds.CreateOtherSeason => CardActionIcon.AddFile,
        ContextActionIds.Desynchronize => CardActionIcon.Desynchronize,
        ContextActionIds.EditLibrary => CardActionIcon.EditLibrary,
        _ => CardActionIcon.None
    };
}
