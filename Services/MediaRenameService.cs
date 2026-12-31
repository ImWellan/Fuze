using System.IO;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

internal enum MediaRenamePreset
{
    Movie,
    Series,
    AnimeSeasons,
    AnimeAbsolute,
    Custom
}

internal sealed record MediaRenameCandidate(
    string Path, string MediaId, string LibraryRoot, string MediaType,
    string Title, string OriginalTitle, string Year, string Series,
    int? Season, int? Episode, int? EpisodeEnd, int? AbsoluteNumber,
    string EpisodeTitle, string Resolution, string Edition,
    string Version, string Language, bool IsDirectory = false,
    bool IsAssociated = false, string ParentPath = "", bool MissingSource = false);

internal sealed class MediaRenameRow
{
    public required MediaRenameCandidate Source { get; init; }
    public string CurrentPath => Source.Path;
    public string CurrentName => Path.GetFileName(CurrentPath);
    public string ProposedName => Path.GetFileName(ProposedPath);
    public string ProposedPath { get; set; } = string.Empty;
    public bool Included { get; set; } = true;
    public string Status { get; set; } = string.Empty;
    public string StatusLabel => LocalizationService.Get(Status);
    public bool CanApply { get; set; }
    public int Order { get; set; }
    public string Kind => LocalizationService.Get(Source.IsDirectory ? "Dossier" : Source.IsAssociated ? "Sous-titre" : "Vidéo");
    public long ExpectedLength { get; set; } = -1;
    public long ExpectedWrittenTicks { get; set; }
    public string AssociatedParentTarget { get; set; } = "";
    public IReadOnlyList<MediaRenameFolderMember> FolderMembers { get; set; } = [];
}

internal sealed record MediaRenameFolderMember(string SourcePath, string DestinationPath, bool IsDirectory,
    long Length, long WrittenTicks);

internal sealed record MediaRenameFormatToken(string Key, string Syntax, int? Digits);

/// <summary>Canonical planning, validation and physical rename engine. Previews
/// never mutate files. The caller journals before execution and commits IDs.</summary>
internal static partial class MediaRenameService
{
    private static readonly Regex TokenPattern = new(@"\{([A-Za-zÀ-ÿ]+)(?::(0+))?\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AnyBrace = new(@"[{}]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PercentToken = new(@"%([A-Za-zÀ-ÿ]+)(?::(0+))?%",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UnresolvedPercentToken = new(@"%[^%]*%|%(?=[A-Za-zÀ-ÿ])|(?<=[A-Za-zÀ-ÿ])%",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Tokens = new(
        ["Titre", "TitreOriginal", "Annee", "Serie", "Saison", "Episode",
         "NumeroAbsolu", "TitreEpisode", "Resolution", "Edition",
         "Version", "Langue", "Extension", "Année", "Série", "Épisode", "Nom"],
        StringComparer.OrdinalIgnoreCase);

    public static string TemplateFor(MediaRenamePreset preset) => preset switch
    {
        MediaRenamePreset.Movie => "{Titre} ({Annee}).{Extension}",
        MediaRenamePreset.Series or MediaRenamePreset.AnimeSeasons =>
            "{Serie}\\Saison {Saison:00}\\S{Saison:00}E{Episode:00} - {TitreEpisode}.{Extension}",
        MediaRenamePreset.AnimeAbsolute =>
            "{Serie}\\{NumeroAbsolu:000} - {TitreEpisode}.{Extension}",
        _ => "{Titre}.{Extension}"
    };

    public static string? ValidateTemplate(string template)
    {
        if (string.IsNullOrWhiteSpace(template)) return "Le modèle est vide.";
        template = NormalizePercentTemplate(template);
        var stripped = TokenPattern.Replace(template, match =>
            Tokens.Contains(match.Groups[1].Value) ? "X" : match.Value);
        if (AnyBrace.IsMatch(stripped) || UnresolvedPercentToken.IsMatch(stripped))
            return "Le modèle contient une variable inconnue ou mal formée.";
        if (Path.IsPathRooted(template) || template.Split('\\', '/')
                .Any(part => part is "." or ".."))
            return "Le modèle doit produire un chemin relatif sans ..";
        return null;
    }

    // Convert only the user's format, never substituted metadata or custom text.
    // Both syntaxes feed the same historical token renderer and validations.
    private static string NormalizePercentTemplate(string template) => PercentToken.Replace(template, match =>
    {
        var key = match.Groups[1].Value;
        if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) key = "Nom";
        if (!Tokens.Contains(key)) return match.Value;
        return "{" + key + (match.Groups[2].Success ? ":" + match.Groups[2].Value : "") + "}";
    });

    internal static string DisplayTemplate(string template) => TokenPattern.Replace(template,
        match => "%" + match.Groups[1].Value + (match.Groups[2].Success ? ":" + match.Groups[2].Value : "") + "%");

    internal static string NameOnlyTemplate(string template) => Regex.Replace(DisplayTemplate(template),
        @"\.%extension%$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static IReadOnlyList<MediaRenameFormatToken> TemplateTokens(string template) => TokenPattern.Matches(NormalizePercentTemplate(template))
        .Select(match => new MediaRenameFormatToken(NormalizeToken(match.Groups[1].Value), DisplayTemplate(match.Value),
            match.Groups[2].Success ? match.Groups[2].Value.Length : null)).ToArray();

    internal static bool CanFormatNumber(string key) => NormalizeToken(key) is "saison" or "episode" or "numeroabsolu";

    internal static string WithoutNumericFormat(string template, string key) => TokenPattern.Replace(NormalizePercentTemplate(template), match =>
        NormalizeToken(match.Groups[1].Value) == key ? "%" + match.Groups[1].Value + "%" : DisplayTemplate(match.Value));

    internal static bool ValidNumberPrefix(string key, string? value) => CanFormatNumber(key) && value is { Length: <= 64 }
        && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && value.IndexOfAny(['%', '{', '}']) < 0;

    internal static string CaptureNumberPresentation(string template, IReadOnlyDictionary<string, int> digits,
        IReadOnlyDictionary<string, string>? prefixes = null) =>
        TokenPattern.Replace(NormalizePercentTemplate(template), match =>
        {
            var key = NormalizeToken(match.Groups[1].Value);
            if (!CanFormatNumber(key)) return DisplayTemplate(match.Value);
            var prefix = prefixes?.GetValueOrDefault(key) ?? "";
            if (!ValidNumberPrefix(key, prefix)) throw new ArgumentException("Le libellé numérique contient un caractère réservé ou dépasse 64 caractères.");
            if (match.Groups[2].Success || !digits.TryGetValue(key, out var count))
                return prefix + DisplayTemplate(match.Value);
            if (count is < 1 or > 12) throw new ArgumentException("La présentation numérique doit contenir de 1 à 12 chiffres.");
            return prefix + "%" + match.Groups[1].Value + ":" + new string('0', count) + "%";
        });

    public static List<MediaRenameRow> CreatePreview(
        IEnumerable<MediaRenameCandidate> candidates, string template,
        string? overrideRoot, bool keepLocation = false, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? tokenTextOverrides = null,
        IReadOnlyDictionary<string, int>? tokenNumberDigits = null,
        IReadOnlyDictionary<string, string>? tokenNumberPrefixes = null)
    {
        var error = ValidateTemplate(template);
        if (error is not null) throw new InvalidOperationException(error);
        template = NormalizePercentTemplate(template);
        if (tokenTextOverrides?.Keys.Any(key => !CanCustomizeTokenText(key)) == true)
            throw new ArgumentException("Cette variable automatique ne peut pas être remplacée par du texte.");
        if (tokenNumberDigits?.Any(pair => !CanFormatNumber(pair.Key) || pair.Value is < 1 or > 12) == true)
            throw new ArgumentException("La présentation numérique doit contenir de 1 à 12 chiffres.");
        if (tokenNumberPrefixes?.Any(pair => !ValidNumberPrefix(pair.Key, pair.Value)) == true)
            throw new ArgumentException("Le libellé numérique contient un caractère réservé ou dépasse 64 caractères.");
        var rows = new List<MediaRenameRow>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new MediaRenameRow { Source = candidate };
            try
            {
                CaptureStamp(row);
                var root = string.IsNullOrWhiteSpace(overrideRoot)
                    ? keepLocation || candidate.IsDirectory ? Path.GetDirectoryName(candidate.Path)! : candidate.LibraryRoot
                    : Path.GetFullPath(overrideRoot);
                if (string.IsNullOrWhiteSpace(root) ||
                    FindExistingAncestor(root) is null)
                    throw new InvalidOperationException("Dossier de destination inaccessible");
                var missing = new List<string>();
                var relative = TokenPattern.Replace(template, match =>
                {
                    var key = match.Groups[1].Value;
                    var value = tokenTextOverrides?.GetValueOrDefault(NormalizeToken(key)) ?? TokenValue(candidate, key);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        missing.Add(key);
                        return "";
                    }
                    var format = match.Groups[2].Success ? match.Groups[2].Value :
                        tokenNumberDigits?.TryGetValue(NormalizeToken(key), out var digits) == true ? new string('0', digits) : null;
                    if (format is not null && int.TryParse(value,
                            out var number))
                        value = number.ToString(format);
                    var prefix = tokenNumberPrefixes?.GetValueOrDefault(NormalizeToken(key)) ?? "";
                    if (NormalizeToken(key) == "episode" &&
                        candidate.EpisodeEnd is { } end &&
                        end != candidate.Episode)
                        value += "-" + (tokenNumberPrefixes is null ? "E" : prefix) + end.ToString(format ?? "00");
                    value = prefix + value;
                    return CleanPathPart(value);
                });
                if (missing.Count > 0)
                    throw new InvalidOperationException("Données manquantes : " +
                        string.Join(", ", missing.Distinct()));
                if (!candidate.IsDirectory && !template.Contains("{Extension}",
                        StringComparison.OrdinalIgnoreCase))
                    relative += Path.GetExtension(candidate.Path);
                // The simple movie preset must not erase an explicitly known
                // cut/edition from the physical name.
                if ((template == TemplateFor(MediaRenamePreset.Movie) ||
                     template == NormalizePercentTemplate(NameOnlyTemplate(TemplateFor(MediaRenamePreset.Movie)))) &&
                    !string.IsNullOrWhiteSpace(candidate.Edition))
                {
                    var extension = Path.GetExtension(relative);
                    relative = relative[..^extension.Length] + " - " +
                        CleanPathPart(candidate.Edition) + extension;
                }
                // Keeping the current location means *only* changing the name,
                // including for historical templates containing directories.
                if (keepLocation) relative = relative.Split('\\', '/')[^1];
                var parts = relative.Split('\\', '/');
                if (parts.Any(part => string.IsNullOrWhiteSpace(part) ||
                                      part is "." or ".."))
                    throw new InvalidOperationException(
                        "Le modèle produit un nom de dossier ou fichier invalide");
                row.ProposedPath = Path.GetFullPath(Path.Combine(
                    [root, .. parts]));
            }
            catch (Exception exception) when (exception is ArgumentException or
                IOException or NotSupportedException or InvalidOperationException)
            {
                row.Status = exception.Message;
            }
            rows.Add(row);
        }
        Validate(rows, cancellationToken);
        UiPerformanceTrace.Event("RENAME_PREVIEW_GENERATED",
            $"total={rows.Count} applicable={rows.Count(row => row.CanApply)} " +
            $"conflicts={rows.Count(row => !row.CanApply && row.Status != "Inchangé")}");
        return rows;
    }

    public static void Validate(IReadOnlyList<MediaRenameRow> rows, CancellationToken cancellationToken = default)
    {
        var parents = rows.Where(row => !row.Source.IsAssociated)
            .ToDictionary(row => row.CurrentPath, StringComparer.OrdinalIgnoreCase);
        foreach (var child in rows.Where(row => row.Source.IsAssociated))
        {
            if (!parents.TryGetValue(child.Source.ParentPath, out var parent)) continue;
            if (!parent.Included) child.Included = false;
            if (child.ProposedPath.Length > 0 && child.AssociatedParentTarget.Length > 0 &&
                !string.Equals(child.AssociatedParentTarget, parent.ProposedPath, StringComparison.OrdinalIgnoreCase))
            {
                var suffix = Path.GetFileNameWithoutExtension(child.CurrentPath)[Path.GetFileNameWithoutExtension(parent.CurrentPath).Length..];
                child.ProposedPath = parent.ProposedPath.Length == 0 ? "" : Path.Combine(Path.GetDirectoryName(parent.ProposedPath)!,
                    Path.GetFileNameWithoutExtension(parent.ProposedPath) + suffix + Path.GetExtension(child.CurrentPath));
                child.AssociatedParentTarget = parent.ProposedPath;
            }
        }
        var destinations = rows.Where(row => row.Included &&
                !string.IsNullOrWhiteSpace(row.ProposedPath))
            .GroupBy(row => NormalizeTarget(row.ProposedPath),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(),
                StringComparer.OrdinalIgnoreCase);
        var sources = rows.GroupBy(row => NormalizeTarget(row.CurrentPath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        bool WillVacate(string path) => sources.TryGetValue(path, out var owner) && owner.Included &&
            !owner.Source.IsDirectory && !string.IsNullOrWhiteSpace(owner.ProposedPath) &&
            !string.Equals(path, NormalizeTarget(owner.ProposedPath), StringComparison.OrdinalIgnoreCase);
        var includedFolders = rows.Where(row => row.Included && row.Source.IsDirectory).ToArray();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            row.CanApply = false;
            if (!row.Included)
            {
                row.Status = "Ignoré";
                continue;
            }
            if (string.IsNullOrWhiteSpace(row.ProposedPath))
            {
                if (string.IsNullOrWhiteSpace(row.Status))
                    row.Status = "Destination manquante";
                continue;
            }
            try
            {
                var oldPath = Path.GetFullPath(row.CurrentPath);
                if (!Path.IsPathFullyQualified(row.ProposedPath))
                {
                    row.Status = "Utilisez un chemin cible absolu";
                    continue;
                }
                var newPath = Path.GetFullPath(row.ProposedPath);
                if (row.Source.IsAssociated && !rows.Any(parent => parent.Included &&
                    parent.CurrentPath.Equals(row.Source.ParentPath, StringComparison.OrdinalIgnoreCase)))
                    row.Status = "Source parente exclue";
                else if (row.Source.IsDirectory ? !Directory.Exists(oldPath) : !File.Exists(oldPath)) row.Status = "Source absente";
                else if (string.Equals(oldPath, newPath,
                             StringComparison.OrdinalIgnoreCase))
                    row.Status = "Inchangé";
                else if (!row.Source.IsDirectory && !string.Equals(Path.GetExtension(newPath), Path.GetExtension(oldPath),
                             StringComparison.OrdinalIgnoreCase))
                    row.Status = "Extension du fichier modifiée";
                else if (Path.GetRelativePath(Path.GetPathRoot(newPath)!,
                             newPath).Split(Path.DirectorySeparatorChar)
                    .Any(part => IsReservedWindowsName(
                        part.Split('.')[0])))
                    row.Status = "Nom réservé par Windows";
                else if (Path.GetRelativePath(Path.GetPathRoot(newPath)!,
                             newPath).Split(Path.DirectorySeparatorChar)
                    .Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith(' ') || part.EndsWith('.')))
                    row.Status = "Caractère Windows interdit";
                else if (newPath.Length >= 240) row.Status = "Chemin trop long";
                else if (destinations.GetValueOrDefault(newPath) > 1)
                    row.Status = "Plusieurs fichiers ciblent ce chemin";
                else if (sources.ContainsKey(newPath) && (row.Source.IsDirectory || !WillVacate(newPath)))
                    row.Status = "Destination utilisée par une source exclue, inchangée ou non déplaçable";
                else if ((File.Exists(newPath) || Directory.Exists(newPath)) && !WillVacate(newPath))
                    row.Status = "Destination déjà occupée";
                else if (!row.Source.IsDirectory && !row.Source.IsAssociated && string.IsNullOrWhiteSpace(row.Source.MediaId))
                    row.Status = "Media ID absent : indexer le fichier d’abord";
                else if (!row.Source.IsDirectory && !row.Source.IsAssociated && EpisodeIdentityChanged(row.Source, newPath))
                    row.Status = "Saison / épisode différents des métadonnées : corrigez le nom";
                else if (row.Source.IsDirectory && string.Equals(oldPath.TrimEnd('\\'), row.Source.LibraryRoot.TrimEnd('\\'),
                             StringComparison.OrdinalIgnoreCase))
                    row.Status = "Racine de médiathèque protégée";
                else if (includedFolders.Any(other => !ReferenceEquals(row, other) && IsBelow(oldPath, other.CurrentPath)) ||
                    row.Source.IsDirectory && rows.Any(other => !ReferenceEquals(row, other) && other.Included && IsBelow(other.CurrentPath, oldPath)))
                    row.Status = "Dossiers imbriqués : séparez les opérations";
                else if (row.Source.IsDirectory && IsBelow(newPath, oldPath))
                    row.Status = "Un dossier ne peut pas être déplacé dans lui-même";
                else if (row.Source.IsDirectory && !string.Equals(Path.GetPathRoot(oldPath), Path.GetPathRoot(newPath),
                             StringComparison.OrdinalIgnoreCase))
                    row.Status = "Un dossier ne peut pas être renommé vers un autre volume";
                else if (includedFolders.Any(other => !ReferenceEquals(row, other) &&
                    !string.IsNullOrWhiteSpace(other.ProposedPath) &&
                    !string.Equals(other.CurrentPath, NormalizeTarget(other.ProposedPath), StringComparison.OrdinalIgnoreCase) &&
                    (IsBelow(newPath, other.CurrentPath) || IsBelow(newPath, NormalizeTarget(other.ProposedPath)))))
                    row.Status = "La destination dépend d’un dossier renommé dans ce lot";
                else if (!StampMatches(row)) row.Status = "Source modifiée depuis l’aperçu";
                else if (!CanRenameSource(oldPath)) row.Status = "Source verrouillée ou accès refusé";
                else if (FindExistingAncestor(Path.GetDirectoryName(newPath)
                             ?? newPath) is null)
                    row.Status = "Dossier cible inaccessible";
                else
                {
                    row.Status = "Prêt";
                    row.CanApply = true;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or
                IOException or NotSupportedException or UnauthorizedAccessException)
            {
                row.Status = exception.Message;
            }
            if (!row.CanApply && row.Status != "Inchangé")
                UiPerformanceTrace.Event("RENAME_CONFLICT_FOUND",
                    $"media_id={row.Source.MediaId} reason={row.Status}");
        }
        // A destination is available only if its current owner passes *all*
        // validations and will actually move. Propagate failures along chains.
        bool changed;
        do
        {
            changed = false;
            foreach (var row in rows.Where(row => row.CanApply))
                if (sources.TryGetValue(NormalizeTarget(row.ProposedPath), out var owner) && !owner.CanApply)
                {
                    row.CanApply = false; changed = true;
                    row.Status = "La source occupant cette destination ne peut pas être renommée";
                }
        } while (changed);
        var moving = rows.Where(row => row.Included && row.CanApply).ToArray();
        try
        {
            _ = RenameDependencyOrder.Order(moving, row => row.CurrentPath, row => row.ProposedPath);
        }
        catch (IOException error)
        {
            foreach (var row in moving) { row.CanApply = false; row.Status = error.Message; }
        }
    }

    private static string NormalizeTarget(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return path; }
    }

    private static bool EpisodeIdentityChanged(MediaRenameCandidate source, string path)
    {
        if (source.MediaType != "episode" || source.Season is null || source.Episode is null) return false;
        var match = Regex.Match(Path.GetFileNameWithoutExtension(path), @"(?i)S(?<s>[0-9]+)E(?<e>[0-9]+)");
        return match.Success && (!int.TryParse(match.Groups["s"].Value, out var season) ||
            !int.TryParse(match.Groups["e"].Value, out var episode) || season != source.Season || episode != source.Episode);
    }

    private static string TokenValue(MediaRenameCandidate item,
        string token) => NormalizeToken(token) switch
        {
            "titre" => item.Title,
            "titreoriginal" => item.OriginalTitle,
            "annee" => item.Year,
            "serie" => item.Series,
            "saison" => item.Season?.ToString() ?? "",
            "episode" => item.Episode?.ToString() ?? "",
            "numeroabsolu" => item.AbsoluteNumber?.ToString() ?? "",
            "titreepisode" => item.EpisodeTitle,
            "resolution" => item.Resolution,
            "edition" => item.Edition,
            "version" => item.Version,
            "langue" => item.Language,
            "extension" => Path.GetExtension(item.Path).TrimStart('.'),
            "nom" => item.IsDirectory ? Path.GetFileName(item.Path) : Path.GetFileNameWithoutExtension(item.Path),
            _ => ""
        };

    internal static string TemplateValue(MediaRenameCandidate item, string token) => TokenValue(item, token);

    internal static bool CanCustomizeTokenText(string token) => NormalizeToken(token) is
        "nom" or "titre" or "titreoriginal" or "serie" or "titreepisode" or "edition" or "version" or "resolution" or "langue";

    private static string CleanPathPart(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(input.Select(character =>
            invalid.Contains(character) || character is '/' or '\\' ? ' '
                : character).ToArray());
        clean = Regex.Replace(clean, @"\s+", " ").Trim().TrimEnd('.');
        return clean;
    }

    private static bool IsReservedWindowsName(string name)
    {
        var stem = name.TrimEnd(' ', '.').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
               Regex.IsMatch(stem, @"^(COM|LPT)[1-9¹²³]$");
    }

    private static string? FindExistingAncestor(string path)
    {
        var cursor = Path.GetFullPath(path);
        while (!Directory.Exists(cursor))
        {
            if (File.Exists(cursor)) return null;
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrWhiteSpace(parent) || parent == cursor)
                return null;
            cursor = parent;
        }
        return cursor;
    }
}
