using System.IO;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

/// <summary>Presentation context only; never a scheduling, deduplication or checkpoint key.</summary>
internal sealed record BackgroundTaskElement(string Type, string Identity, string Label, string Detail = "")
{
    internal BackgroundTaskElement WithDetail(string detail) => this with { Detail = detail };
}

/// <summary>Pure, shared by the UI, host and worker. No repository/IO under scheduler locks.</summary>
internal static class BackgroundTaskElementResolver
{
    private static readonly ConcurrentDictionary<(string Type, string Identity), string> Names = new();
    private static BackgroundTaskElement Named(BackgroundTaskElement target, string? name)
    {
        if (target.Identity.Length > 0 && Clean(name) is not null)
        {
            if (Names.Count >= 8192)
                foreach (var key in Names.Keys.Take(1024)) Names.TryRemove(key, out _);
            Names[(target.Type, target.Identity)] = target.Label;
        }
        return target;
    }
    internal static BackgroundTaskElement System(string identity, string label) => new("system", identity, label);
    internal static BackgroundTaskElement AllLibraries => new("libraries", "all", "Toutes les médiathèques");
    internal static BackgroundTaskElement Health => System("health", "Centre de santé");
    internal static BackgroundTaskElement Library(string identity, string? name) => Named(new("library", identity, Clean(name) ?? "Médiathèque"), name);
    internal static BackgroundTaskElement Person(int id, string? name, string detail = "") =>
        Named(new("person", id.ToString(global::System.Globalization.CultureInfo.InvariantCulture), Clean(name) ?? "Acteur", detail), name);
    internal static BackgroundTaskElement Playlist(string id, string? name) => Named(new("playlist", id, Clean(name) ?? "Playlist"), name);
    internal static BackgroundTaskElement Media(string id, string? title, string? path = null,
        int? season = null, int? episode = null, string? episodeTitle = null)
    {
        var label = Clean(title) ?? Clean(path) ?? "Média";
        if (season is >= 0)
        {
            var suffix = episode is >= 0 ? $"S{season:00}E{episode:00}" : $"Saison {season}";
            if (!label.Contains(suffix, StringComparison.OrdinalIgnoreCase)) label += " — " + suffix;
            if (episode is >= 0 && Clean(episodeTitle) is { } name && !label.Contains(name, StringComparison.OrdinalIgnoreCase))
                label += " — " + name;
        }
        return Named(new(episode.HasValue ? "episode" : season.HasValue ? "season" : "media", id, label), title);
    }

    internal static BackgroundTaskElement Fallback(string kind)
    {
        if (kind.StartsWith("health.", StringComparison.Ordinal)) return Health;
        if (kind.Contains("thumbnail", StringComparison.Ordinal)) return System("thumbnails", "Miniatures");
        if (kind.Contains("actor", StringComparison.Ordinal) || kind.StartsWith("person.", StringComparison.Ordinal))
            return System("actors", "Cache acteurs");
        if (kind.StartsWith("artwork.", StringComparison.Ordinal) || kind == "tmdb.image-download")
            return System("artwork", "Cache d’illustrations");
        if (kind.StartsWith("sql.", StringComparison.Ordinal)) return System("database", "Base de données");
        if (kind.StartsWith("search.", StringComparison.Ordinal)) return System("search", "Index de recherche");
        if (kind.StartsWith("diagnostic.", StringComparison.Ordinal)) return System("diagnostics", "Diagnostic Fuze");
        if (kind == "dialog.folder-size") return System("folders", "Dossiers des médias");
        if (kind.StartsWith("movie.version.", StringComparison.Ordinal)) return System("versions", "Versions des médias");
        if (kind.StartsWith("storage.", StringComparison.Ordinal)) return System("storage", "Gestion du stockage");
        if (kind.StartsWith("cache.", StringComparison.Ordinal)) return System("cache", "Cache");
        if (kind.StartsWith("backup.", StringComparison.Ordinal)) return System("backup", "Sauvegardes Fuze");
        if (kind.StartsWith("player.", StringComparison.Ordinal) || kind.Contains("lecture", StringComparison.OrdinalIgnoreCase))
            return System("player", "Lecteur média");
        if (kind.StartsWith("home.", StringComparison.Ordinal)) return System("home", "Accueil");
        if (kind.StartsWith("settings.", StringComparison.Ordinal) || kind.StartsWith("Préférences", StringComparison.Ordinal))
            return System("settings", "Paramètres Fuze");
        if (kind.StartsWith("smart-playlist.", StringComparison.Ordinal)) return System("playlists", "Playlists intelligentes");
        if (kind.Contains("statistique", StringComparison.OrdinalIgnoreCase)) return System("statistics", "Statistiques locales");
        if (kind.StartsWith("tmdb.", StringComparison.Ordinal) || kind.StartsWith("library.", StringComparison.Ordinal) || kind == "watcher")
            return AllLibraries;
        if (kind.StartsWith("catalog.", StringComparison.Ordinal) || kind.StartsWith("worker.", StringComparison.Ordinal) ||
            kind.StartsWith("local-", StringComparison.Ordinal) || kind.StartsWith("duplicate.", StringComparison.Ordinal) ||
            kind.StartsWith("rename.", StringComparison.Ordinal) || kind == "main-window") return System("catalog", "Catalogue Fuze");
        return System("fuse", "Tâche système Fuze");
    }

    internal static string Display(string kind, BackgroundTaskElement? element, string? item = null)
    {
        var context = element ?? Fallback(kind);
        // Explicit business targets take priority over transport paths/hashes.
        var label = Names.GetValueOrDefault((context.Type, context.Identity)) ?? Clean(context.Label) ?? Fallback(kind).Label;
        if (element is null && Clean(item, technical: true) is { } current) label = current;
        var detail = Clean(context.Detail);
        return detail is null || label.EndsWith(" — " + detail, StringComparison.OrdinalIgnoreCase)
            ? label : label + " — " + detail;
    }

    internal static string Field(string field) => field switch
    {
        "Portrait" or "PortraitOriginal" or "PortraitReference" => "Portrait",
        "PortraitThumbnails" => "Miniatures du portrait",
        "Synopsis" => "Synopsis", "Biography" => "Biographie", "Filmography" or "KnownFor" => "Filmographie",
        "Poster" or "PosterOriginal" or "SeasonPoster" => "Affiche",
        "Backdrop" or "BackdropOriginal" => "Fond", "EpisodeStill" or "EpisodeStillOriginal" => "Image",
        "EpisodeTitle" or "Title" => "Titre", "Metadata" => "Métadonnées", "Cast" => "Distribution",
        "Profile" => "Fiche acteur",
        _ => field.EndsWith("Thumbnails", StringComparison.Ordinal) ? "Miniatures" : "Données locales"
    };

    internal static BackgroundTaskElement Stage(BackgroundTaskElement? element, string kind, string stage)
    {
        var target = element ?? Fallback(kind);
        var detail = stage.Contains("acteur", StringComparison.OrdinalIgnoreCase) ? "Acteurs" :
            stage.Contains("épisode", StringComparison.OrdinalIgnoreCase) ? "Épisodes" :
            stage.Contains("miniature", StringComparison.OrdinalIgnoreCase) ? "Miniatures" :
            stage.Contains("image", StringComparison.OrdinalIgnoreCase) || stage.Contains("affiche", StringComparison.OrdinalIgnoreCase) ? "Illustrations" : "";
        return detail.Length == 0 || target.Detail.Length > 0 ? target : target.WithDetail(detail);
    }

    internal static BackgroundTaskElement? ForWork(string kind, BackgroundTaskElement? inherited)
    {
        if (inherited is null || inherited.Detail.Length > 0) return inherited;
        var detail = kind.Contains("thumbnail", StringComparison.Ordinal) ? "Miniatures" :
            kind.Contains("actor", StringComparison.Ordinal) && inherited.Type != "person" ? "Acteurs" :
            kind.Contains("episode", StringComparison.Ordinal) && inherited.Type is not ("episode" or "season") ? "Épisodes" :
            kind == "tmdb.image-download" ? inherited.Type == "person" ? "Portrait" : "Illustrations" : "";
        return detail.Length == 0 || inherited.Label == detail ? inherited : inherited.WithDetail(detail);
    }

    internal static BackgroundTaskElement? FromArguments(string[] arguments)
    {
        string? Option(string option)
        {
            var index = Array.IndexOf(arguments, option);
            return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
        }
        if (Option("--task-element-name") is { } name)
            return new(Option("--task-element-type") ?? "library",
                Option("--task-element-id") ?? Option("--sync-key") ?? "", name);
        var files = arguments.Select((value, index) => (value, index))
            .Where(pair => pair.value == "--file" && pair.index + 1 < arguments.Length)
            .Select(pair => arguments[pair.index + 1]).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return files.Length == 1 ? Media(files[0], null, files[0]) : null;
    }

    internal static BackgroundTaskElement Resolved(string kind, BackgroundTaskElement? element, string? item = null)
    {
        var target = element ?? Fallback(kind);
        var label = element is null ? Display(kind, null, item) : Display(kind, target with { Detail = "" });
        return target with { Label = label };
    }

    private static string? Clean(string? value, bool technical = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text is "—" or "Inconnu" || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (Path.IsPathRooted(text) || text.Contains('\\') || text.Contains('/') &&
            Regex.IsMatch(text, @"\.[a-zA-Z0-9]{2,5}\z", RegexOptions.CultureInvariant))
        {
            text = text.Replace('\\', '/').TrimEnd('/');
            text = text[(text.LastIndexOf('/') + 1)..];
            if (Path.HasExtension(text)) text = Path.GetFileNameWithoutExtension(text);
        }
        if (text.Length == 0 || Guid.TryParse(text, out _) ||
            Regex.IsMatch(text, @"(?:\A|[-_])[a-fA-F0-9]{16,}(?:[-_.]|\z)", RegexOptions.CultureInvariant) ||
            technical && Regex.IsMatch(text, @"\A(?:\d+|(?:person|media|tmdb|task|request):.*)\z", RegexOptions.CultureInvariant)) return null;
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }
}
