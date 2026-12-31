using System.Globalization;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

/// <summary>Presents journal entries without changing the stored descriptions or undo data.</summary>
internal static class OperationJournalDisplay
{
    internal static string Type(string type) => type switch
    {
        "FileRename" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.FileRename"),
        "PlaylistCreate" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.PlaylistCreate"),
        "PlaylistDelete" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.PlaylistDelete"),
        "PlaylistEdit" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.PlaylistEdit"),
        "LibraryDelete" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.LibraryDelete"),
        "AutomaticRepair" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.AutomaticRepair"),
        "WatchState" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.WatchState"),
        "TmdbAssociation" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.TmdbAssociation"),
        "MediaEdit" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.MediaEdit"),
        "MediaUserState" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.MediaUserState"),
        "HealthPlaylistPathRepair" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.HealthPlaylistPathRepair"),
        "SqlIndexRepair" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.SqlIndexRepair"),
        "PlaylistAssociation" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.PlaylistAssociation"),
        "Undo" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.Undo"),
        "MovieVersionGroup" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.MovieVersionGroup"),
        "MovieVersionDetach" => LocalizationService.GetKey("Settings.Diagnostics.Journal.Type.MovieVersionDetach"),
        _ => type
    };

    internal static string Description(FuzeJournalEntry entry)
    {
        var description = entry.Description;
        // Older journal entries store the formatted French text. Only parse
        // the known wrapper for that operation's type; never translate the captured name/path.
        switch (entry.Type)
        {
            case "FileRename" when TryCount(description, "Renommage de ", " élément(s)", out var files):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.Renamed", files);
            case "PlaylistCreate" when TryBetween(description, "Playlist « ", " » créée", out var playlist):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistCreated", playlist);
            case "PlaylistEdit" when TryBetween(description, "Playlist « ", " » modifiée", out var edited):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistEdited", edited);
            case "PlaylistDelete" when TryBetween(description, "Playlist « ", " » supprimée", out var deleted):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistDeleted", deleted);
            case "PlaylistDelete" when TryCount(description, "", " playlists supprimées", out var playlists):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistsDeleted", playlists);
            case "LibraryDelete" when TryBetween(description, "Médiathèque « ", " » retirée de Fuze", out var library):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.LibraryRemoved", library);
            case "AutomaticRepair" when TryBetween(description, "Réparation automatique de « ", " »", out var repaired):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.LibraryRepaired", repaired);
            case "TmdbAssociation" when TryBetween(description, "Association TMDB modifiée : ", "", out var tmdb):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.TmdbChanged", tmdb);
            case "MediaEdit" when TryBetween(description, "Image modifiée : ", "", out var artwork):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.ArtworkChanged", artwork);
            case "MediaEdit" when TryBetween(description, "Fiche modifiée : ", "", out var media):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.MediaEdited", media);
            case "MediaUserState" when TryBetween(description, "Watchlist : ", "", out var watchlist):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.WatchlistChanged", watchlist);
            case "MediaUserState" when TryBetween(description, "Hidden : ", "", out var hidden):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.HiddenChanged", hidden);
            case "WatchState":
                return WatchDescription(description);
            case "HealthPlaylistPathRepair" when TryBetween(description, "Chemin de playlist réparé : ", "", out var path):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistPathRepaired", path);
            case "SqlIndexRepair" when TryBetween(description, "Index SQLite reconstruit : ", "", out var index):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.IndexRebuilt", index);
            case "PlaylistAssociation" when TryCount(description, "", " playlists associées à une médiathèque", out var linked):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistsLinked", linked);
            case "PlaylistAssociation":
                var link = Regex.Match(description, @"^Playlist « (?<playlist>.+?) » associée à (?<library>.*)$",
                    RegexOptions.CultureInvariant);
                if (link.Success && !link.Groups["library"].Value.Contains(" » associée à ", StringComparison.Ordinal))
                    return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.PlaylistLinked",
                        link.Groups["playlist"].Value, link.Groups["library"].Value);
                break;
            case "MovieVersionDetach" when TryBetween(description, "Détacher ", "", out var version):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.VersionDetached", version);
            case "MovieVersionGroup":
                var grouping = Regex.Match(description, @"^Regrouper (?<count>[0-9]+) versions de (?<title>.+)$",
                    RegexOptions.CultureInvariant);
                if (grouping.Success && int.TryParse(grouping.Groups["count"].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var versions))
                    return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.VersionsGrouped",
                        versions, grouping.Groups["title"].Value);
                break;
            case "Undo" when TryBetween(description, "Annuler : ", "", out var undo):
                return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.UndoApplied", undo);
        }
        return description;
    }

    private static string WatchDescription(string description)
    {
        if (description == "État de visionnement modifié depuis Fuze Mobile")
            return LocalizationService.GetKey("Settings.Diagnostics.Journal.Description.MobileWatchState");
        if (TryCount(description, "", " médias marqués vus", out var watched))
            return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.MarkedWatchedCount", watched);
        if (TryCount(description, "", " médias marqués non vus", out var unwatched))
            return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.MarkedUnwatchedCount", unwatched);
        if (TryBetween(description, "", " marqué vu", out var file))
            return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.MarkedWatched", file);
        if (TryBetween(description, "", " marqué non vu", out file))
            return LocalizationService.FormatKey("Settings.Diagnostics.Journal.Description.MarkedUnwatched", file);
        return description;
    }

    private static bool TryCount(string source, string prefix, string suffix, out int count)
    {
        count = 0;
        return TryBetween(source, prefix, suffix, out var value) &&
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count);
    }

    private static bool TryBetween(string source, string prefix, string suffix, out string value)
    {
        value = "";
        if (source.Length <= prefix.Length + suffix.Length ||
            !source.StartsWith(prefix, StringComparison.Ordinal) ||
            !source.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        value = source.Substring(prefix.Length, source.Length - prefix.Length - suffix.Length);
        return true;
    }
}
