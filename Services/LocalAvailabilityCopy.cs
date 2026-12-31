namespace FusePlayer.Services;

/// <summary>Formats the user-facing copy without changing the cached diagnostic values.</summary>
internal static class LocalAvailabilityCopy
{
    internal static string Name(string name)
    {
        // Names generated for individual actors and episodes contain a UI
        // label followed by an unmodified actor name or episode code.
        var actor = name.IndexOf(" — ", StringComparison.Ordinal);
        var label = actor >= 0 ? name[..actor] : name;
        var suffix = actor >= 0 ? name[actor..] : "";
        var episode = label.LastIndexOf(" S", StringComparison.Ordinal);
        if (episode >= 0 && System.Text.RegularExpressions.Regex.IsMatch(label[(episode + 1)..], @"^S[0-9]+E[0-9]+$"))
        {
            suffix = label[episode..] + suffix;
            label = label[..episode];
        }
        const string seasonPoster = "Image saison ";
        const string seasonOriginal = "Image haute résolution saison ";
        const string seasonThumbnails = "Miniatures saison ";
        if (label.StartsWith(seasonPoster, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.Field.SeasonPoster", label[seasonPoster.Length..]) + suffix;
        if (label.StartsWith(seasonOriginal, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.Field.SeasonOriginal", label[seasonOriginal.Length..]) + suffix;
        if (label.StartsWith(seasonThumbnails, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.Field.SeasonThumbnails", label[seasonThumbnails.Length..]) + suffix;

        return (label switch
        {
            "Association TMDB" => LocalizationService.GetKey("Library.Availability.Field.Association"),
            "Titre" => LocalizationService.GetKey("Library.Availability.Field.Title"),
            "Titre local" => LocalizationService.GetKey("Library.Availability.Field.LocalTitle"),
            "Synopsis" => LocalizationService.GetKey("Library.Availability.Field.Synopsis"),
            "Métadonnées" => LocalizationService.GetKey("Library.Availability.Field.Metadata"),
            "Affiche" => LocalizationService.GetKey("Library.Availability.Field.Poster"),
            "Affiche haute résolution" => LocalizationService.GetKey("Library.Availability.Field.HighResolutionPoster"),
            "Fond" => LocalizationService.GetKey("Library.Availability.Field.Backdrop"),
            "Fond haute résolution" => LocalizationService.GetKey("Library.Availability.Field.HighResolutionBackdrop"),
            "Miniatures d’affiche" => LocalizationService.GetKey("Library.Availability.Field.PosterThumbnails"),
            "Miniatures de fond" => LocalizationService.GetKey("Library.Availability.Field.BackdropThumbnails"),
            "Distribution" => LocalizationService.GetKey("Library.Availability.Field.Cast"),
            "Fiches d’acteurs" => LocalizationService.GetKey("Library.Availability.Field.PersonProfiles"),
            "Portraits d’acteurs" => LocalizationService.GetKey("Library.Availability.Field.PersonPortraits"),
            "Portraits haute résolution" => LocalizationService.GetKey("Library.Availability.Field.HighResolutionPortraits"),
            "Miniatures de portraits" => LocalizationService.GetKey("Library.Availability.Field.PortraitThumbnails"),
            "Biographies" => LocalizationService.GetKey("Library.Availability.Field.Biographies"),
            "Filmographies" => LocalizationService.GetKey("Library.Availability.Field.Filmographies"),
            "Saisons" => LocalizationService.GetKey("Library.Availability.Field.Seasons"),
            "Images des saisons" => LocalizationService.GetKey("Library.Availability.Field.SeasonImages"),
            "Titres d’épisodes" => LocalizationService.GetKey("Library.Availability.Field.EpisodeTitles"),
            "Images d’épisodes" => LocalizationService.GetKey("Library.Availability.Field.EpisodeImages"),
            "Fiche" => LocalizationService.GetKey("Library.Availability.Field.Profile"),
            "Portrait" => LocalizationService.GetKey("Library.Availability.Field.Portrait"),
            "Référence locale du portrait" => LocalizationService.GetKey("Library.Availability.Field.PortraitLocalReference"),
            "Portrait haute résolution" => LocalizationService.GetKey("Library.Availability.Field.HighResolutionPortrait"),
            "Miniatures du portrait" => LocalizationService.GetKey("Library.Availability.Field.PortraitThumbnailVariants"),
            "Biographie" => LocalizationService.GetKey("Library.Availability.Field.Biography"),
            "Filmographie" => LocalizationService.GetKey("Library.Availability.Field.Filmography"),
            "Synchronisation" => LocalizationService.GetKey("Library.Availability.Field.Sync"),
            "Image" => LocalizationService.GetKey("Library.Availability.Field.Image"),
            "Image haute résolution" => LocalizationService.GetKey("Library.Availability.Field.HighResolutionImage"),
            "Miniatures" => LocalizationService.GetKey("Library.Availability.Field.Thumbnails"),
            _ => label
        }) + suffix;
    }

    internal static string Detail(string value)
    {
        const string missing = " non disponible(s)";
        var summary = value.LastIndexOf(" · ", StringComparison.Ordinal);
        if (summary >= 0 && value.EndsWith(missing, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.AggregateWithUnavailable",
                value[..summary], value[(summary + 3)..^missing.Length]);
        if (value == "Une association doit être choisie avant la synchronisation.")
            return LocalizationService.GetKey("Library.Availability.AssociationRequired");
        return LocalizationService.Get(value);
    }

    internal static string Explanation(string value) =>
        string.Join("\n", value.Split('\n').Select(ExplanationLine));

    private static string ExplanationLine(string value)
    {
        if (value == "Synchronisation ciblée en cours. Les données déjà présentes sont conservées.")
            return LocalizationService.GetKey("Library.Availability.SyncInProgress");
        const string canSync = " donnée(s) récupérable(s) à synchroniser.";
        const string unavailable = " élément(s) non disponible(s) à la source — ce n’est pas une erreur.";
        const string verify = " disponibilité(s) à vérifier sur demande, sans requête automatique à l’ouverture.";
        if (value.EndsWith(canSync, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.CanSyncCount", value[..^canSync.Length]);
        if (value.EndsWith(unavailable, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.UnavailableCount", value[..^unavailable.Length]);
        if (value.EndsWith(verify, StringComparison.Ordinal))
            return LocalizationService.FormatKey("Library.Availability.VerifyCount", value[..^verify.Length]);
        return LocalizationService.Get(value);
    }
}
