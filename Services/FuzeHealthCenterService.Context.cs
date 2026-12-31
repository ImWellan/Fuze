using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private sealed partial class DiagnosticContext
    {
        private readonly HealthRepositorySnapshot _source;
        private readonly Dictionary<string, HealthMediaMetadata> _metadata;
        private readonly Dictionary<string, string[]> _libraries;
        private readonly Dictionary<string, string> _identities;
        private readonly Dictionary<string, string[]> _mediaIds;
        private readonly Dictionary<string, string> _aliases;
        private readonly Dictionary<string, (string Name, string Library)> _playlists = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> _series;
        internal readonly Dictionary<int, HealthCast[]> Cast;
        internal readonly Dictionary<int, string> Names;
        internal readonly Dictionary<int, HealthPerson[]> People;
        internal readonly Dictionary<string, string> LibraryLanguages;
        private readonly Dictionary<int, FuzeHealthIssue?> _actorIssues = [];
        private readonly (string Path, string Name, bool Folder)[] _roots;

        internal DiagnosticContext(HealthRepositorySnapshot data, IReadOnlyList<MediaLibraryData> libraries)
        {
            _source = data;
            _sourceEvidenceRows = (data.PersonSources ?? []).GroupBy(row => row.PersonId).ToDictionary(group => group.Key, group => group.ToArray());
            var names = libraries.GroupBy(LibraryIndexStore.GetLibraryKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
            LibraryLanguages = libraries.GroupBy(library => library.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => TmdbMetadataService.ResolveLanguage(group.First().Language), StringComparer.OrdinalIgnoreCase);
            _metadata = data.Metadata.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            _identities = data.Entities.GroupBy(row => row.MediaId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Path, StringComparer.OrdinalIgnoreCase);
            _mediaIds = data.Entities.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Select(row => row.MediaId).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
            _aliases = data.Aliases.ToDictionary(row => row.OldMediaId, row => row.MediaId, StringComparer.OrdinalIgnoreCase);
            foreach (var row in data.Playlists)
                try
                {
                    if (JsonSerializer.Deserialize<CustomPlaylistData>(row.Payload) is { } playlist)
                        _playlists[row.Id] = (playlist.Name ?? "", playlist.LibraryName ?? "");
                }
                catch (JsonException) { /* Keep the malformed playlist's diagnostic without inventing a name. */ }
            _libraries = data.LibraryFiles.GroupBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Select(row => names.GetValueOrDefault(row.LibraryKey, ""))
                    .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(), StringComparer.OrdinalIgnoreCase);
            _roots = libraries.SelectMany(library => (library.Folders ?? [])
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => (Path: path.TrimEnd('\\', '/'), library.Name, Folder: true))
                .Concat((library.Files ?? []).Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(path => (Path: path.TrimEnd('\\', '/'), library.Name, Folder: false)))).ToArray();
            Cast = data.Cast.Where(row => row.PersonId > 0).GroupBy(row => row.PersonId)
                .ToDictionary(group => group.Key, group => group.ToArray());
            People = data.People.GroupBy(row => row.PersonId).ToDictionary(group => group.Key, group => group.ToArray());
            Names = data.People.Where(row => row.Name.Length > 0).Select(row => (row.PersonId, row.Name))
                .Concat(data.Cast.Where(row => row.Name.Length > 0).Select(row => (row.PersonId, row.Name)))
                .GroupBy(row => row.PersonId).ToDictionary(group => group.Key, group => group.First().Name);
            _series = data.Metadata.Where(row => row.TmdbId > 0 && row.MediaType == "tv" &&
                    row.EpisodeNumber is null && row.SeasonNumber is null && row.Title.Length > 0)
                .GroupBy(row => row.TmdbId).ToDictionary(group => group.Key, group => group.First().Title);
        }

        internal string[] LibrariesFor(string path) => _libraries.GetValueOrDefault(path) ?? _roots
            .Where(root => path.Equals(root.Path, StringComparison.OrdinalIgnoreCase) ||
                root.Folder && path.StartsWith(root.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(root => root.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        internal string PathFor(FuzeHealthIssue issue)
        {
            var id = issue.EntityId;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (id.Length > 0 && visited.Add(id))
            {
                if (_identities.TryGetValue(id, out var path)) return path;
                if (!_aliases.TryGetValue(id, out id!)) break;
            }
            // Image diagnostics identify their owner by its media path, while
            // Path contains the image itself. Context must use that owner.
            return _metadata.ContainsKey(issue.EntityId) || _libraries.ContainsKey(issue.EntityId)
                ? issue.EntityId : issue.Path;
        }
        internal string AssociationFor(string path, bool episodeDetail = true)
        {
            if (!_metadata.TryGetValue(path, out var row)) return path.Length > 0 ? Path.GetFileName(path) : "Catalogue Fuze";
            var seriesId = row.SeriesTmdbId ?? (row.MediaType == "tv" ? row.TmdbId : 0);
            if (seriesId > 0)
            {
                var title = _series.GetValueOrDefault(seriesId, EpisodeTitleResolver.SeriesTitle(row.Title));
                return "Série : " + (title.Length > 0 ? title : "nom local indisponible") +
                    (episodeDetail && row.SeasonNumber.HasValue ? $" · Saison : {row.SeasonNumber}" : "") +
                    (episodeDetail && row.EpisodeNumber.HasValue ? $" · Épisode : {row.EpisodeNumber}" : "");
            }
            return (row.MediaType == "movie" ? "Film : " : "Média : ") +
                (row.Title.Length > 0 ? row.Title : Path.GetFileNameWithoutExtension(path));
        }

        internal FuzeHealthIssue? ActorIssueFor(int personId)
        {
            if (!_actorIssues.TryGetValue(personId, out var issue))
                _actorIssues[personId] = issue = Cast.TryGetValue(personId, out var credits)
                    ? BuildActorIssue(this, personId, credits) : null;
            return issue;
        }

        internal FuzeHealthIssue Enrich(FuzeHealthIssue issue)
        {
            if (issue.Rule == "library-reference-orphan") return issue;
            var personId = issue.PersonId ?? (int.TryParse(issue.EntityId, out var id) && Cast.ContainsKey(id) ? id : (int?)null);
            var paths = personId.HasValue ? Cast.GetValueOrDefault(personId.Value)?.Select(row => row.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? []
                : new[] { PathFor(issue) };
            var playlist = _playlists.GetValueOrDefault(issue.PlaylistId);
            var libraryNames = (issue.LibraryNames ?? []).Concat(paths.SelectMany(LibrariesFor))
                .Concat(LibraryLanguages.ContainsKey(playlist.Library ?? "") ? new[] { playlist.Library ?? "" } : [])
                .Where(name => name.Length > 0 && LibraryLanguages.ContainsKey(name))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
            var association = issue.Association;
            if (association.Length == 0)
                association = personId.HasValue ? string.Join("\n", paths.SelectMany(path => LibrariesFor(path)
                    .Select(library => $"• Médiathèque {library} — {AssociationFor(path, episodeDetail: false)}"))
                    .Distinct(StringComparer.OrdinalIgnoreCase)) : AssociationFor(paths[0]);
            if (issue.PlaylistId.Length > 0 && !association.StartsWith("Playlist : ", StringComparison.Ordinal))
                association = "Playlist : " + (string.IsNullOrWhiteSpace(playlist.Name) ? "nom local indisponible" : playlist.Name) +
                    (association == "Catalogue Fuze" ? "" : "\n" + association);
            var actorName = issue.ActorName.Length > 0 ? issue.ActorName : personId.HasValue
                ? Names.GetValueOrDefault(personId.Value, "Nom non disponible dans les crédits locaux") : "";
            var tech = issue.TechnicalDetails;
            if (personId.HasValue && !tech.Contains("TMDB Person ID :", StringComparison.Ordinal))
                tech += $"\nTMDB Person ID : {personId}\nType d’association : crédit de distribution local" +
                    "\nMedia ID associés : " + string.Join(", ", paths.SelectMany(path => _mediaIds.GetValueOrDefault(path) ?? []).Distinct());
            else if (!personId.HasValue && _metadata.TryGetValue(paths[0], out var row))
                tech += $"\nTMDB : {row.TmdbId}\nSérie TMDB : {row.SeriesTmdbId}\nMedia ID : " +
                    string.Join(", ", _mediaIds.GetValueOrDefault(paths[0]) ?? []);
            if (issue.PersonLanguage.Length > 0 && !tech.Contains("Langue de la fiche :", StringComparison.Ordinal))
                tech += "\nLangue de la fiche : " + issue.PersonLanguage;
            return issue with { LibraryNames = libraryNames, Association = association, PersonId = personId,
                ActorName = actorName, TechnicalDetails = tech,
                ReferenceMediaId = !personId.HasValue && issue.ReferenceMediaId.Length == 0
                    ? _mediaIds.GetValueOrDefault(paths[0])?.FirstOrDefault() ?? "" : issue.ReferenceMediaId,
                EntityLabel = issue.EntityLabel.Length > 0 ? issue.EntityLabel : personId.HasValue ? "Acteur : " + actorName : "" };
        }
    }

    // The saved scan and its signatures remain language-neutral in behavior:
    // localize only the wrappers we recognize, leaving embedded names alone.
    internal static string DisplayAssociation(FuzeHealthIssue issue)
    {
        const string libraryPrefix = "• Médiathèque ";
        const string separator = " — ";
        var libraries = (issue.LibraryNames ?? []).OrderByDescending(name => name.Length).ToArray();
        return string.Join("\n", issue.Association.Split('\n').Select(line =>
        {
            if (line.StartsWith(libraryPrefix, StringComparison.Ordinal))
            {
                foreach (var library in libraries)
                {
                    var prefix = libraryPrefix + library + separator;
                    if (line.StartsWith(prefix, StringComparison.Ordinal))
                        return LocalizationService.FormatKey("Settings.Health.Association.Library",
                            library, DisplayAssociationLine(line[prefix.Length..]));
                }
                return line;
            }
            return DisplayAssociationLine(line);
        }));
    }

    private static string DisplayAssociationLine(string line)
    {
        const string seriesPrefix = "Série : ";
        if (line.StartsWith(seriesPrefix, StringComparison.Ordinal))
        {
            var title = line[seriesPrefix.Length..];
            var episode = TakeAssociationNumber(ref title, " · Épisode : ");
            var season = TakeAssociationNumber(ref title, " · Saison : ");
            var formatted = LocalizationService.FormatKey("Settings.Health.Association.Series", DisplayAssociationName(title));
            if (season is int seasonNumber)
                formatted += " · " + LocalizationService.FormatKey("Settings.Health.Association.Season", seasonNumber);
            if (episode is int episodeNumber)
                formatted += " · " + LocalizationService.FormatKey("Settings.Health.Association.Episode", episodeNumber);
            return formatted;
        }
        if (line.StartsWith("Film : ", StringComparison.Ordinal))
            return LocalizationService.FormatKey("Settings.Health.Association.Movie", line["Film : ".Length..]);
        if (line.StartsWith("Média : ", StringComparison.Ordinal))
            return LocalizationService.FormatKey("Settings.Health.Association.Media", line["Média : ".Length..]);
        if (line.StartsWith("Playlist : ", StringComparison.Ordinal))
            return LocalizationService.FormatKey("Settings.Health.Association.Playlist",
                DisplayAssociationName(line["Playlist : ".Length..]));
        return line;
    }

    private static int? TakeAssociationNumber(ref string text, string separator)
    {
        var index = text.LastIndexOf(separator, StringComparison.Ordinal);
        if (index < 0 || !int.TryParse(text.AsSpan(index + separator.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var result))
            return null;
        text = text[..index];
        return result;
    }

    private static string DisplayAssociationName(string name) => name == "nom local indisponible"
        ? LocalizationService.GetKey("Settings.Health.Association.NameUnavailable") : name;

    private static IReadOnlyList<FuzeHealthIssue> BuildActorDiagnostics(HealthRepositorySnapshot data,
        IReadOnlyList<MediaLibraryData> libraries, CancellationToken token,
        IProgress<FuzeHealthScanProgress>? progress = null, AnalysisJournal? journal = null)
    {
        var context = new DiagnosticContext(data, libraries);
        var issues = new List<FuzeHealthIssue>();
        var completed = 0;
        foreach (var (personId, credits) in context.Cast)
        {
            token.ThrowIfCancellationRequested();
            using var unit = journal?.Unit("person:" + personId, new
            {
                ActionableDiagnosticsVersion,
                Credits = credits, People = context.People.GetValueOrDefault(personId),
                SourceEvidence = context.SourceEvidenceRows(personId),
                Assets = PersonAssetStamp(context.People.GetValueOrDefault(personId) ?? []),
                CreditAssets = credits.Select(c => AssetStamp(c.PortraitPath, "person")).ToArray(),
                Associations = credits.Select(c => new { Association = context.AssociationFor(c.Path, false),
                    Libraries = context.LibrariesFor(c.Path) }).ToArray(),
                Languages = context.LibraryLanguages, Policy = CacheProfileService.Current
            }, issues, context.Cast.Count);
            if (unit?.IsCached == true) continue;
            if (context.ActorIssueFor(personId) is { } issue) issues.Add(issue);
            if (journal is null && (++completed % 50 == 0 || completed == context.Cast.Count))
                progress?.Report(new FuzeHealthScanProgress("Acteurs et relations", completed, context.Cast.Count));
        }
        return issues;
    }

    private static FuzeHealthIssue? BuildActorIssue(DiagnosticContext context, int personId, HealthCast[] credits)
    {
            var preferredLanguage = credits.SelectMany(credit => context.LibrariesFor(credit.Path))
                .Select(name => context.LibraryLanguages.GetValueOrDefault(name)).FirstOrDefault(language => language is not null) ?? "fr-FR";
            TmdbPersonMetadata? profile = null;
            var language = preferredLanguage;
            var invalid = false;
            foreach (var person in (context.People.GetValueOrDefault(personId) ?? []).OrderBy(person => person.Language == preferredLanguage ? 0 : 1))
            {
                try
                {
                    var candidate = JsonSerializer.Deserialize<TmdbPersonMetadata>(person.Payload);
                    if (candidate?.TmdbId != personId) { invalid = true; continue; }
                    profile = candidate;
                    language = person.Language;
                    break;
                }
                catch (Exception error) when (error is JsonException or NotSupportedException) { invalid = true; }
            }
            // Reuse the catalogue's shared availability rules (including the
            // current cache profile). A fetched-but-empty biography is not
            // confused with a biography that was never cached.
            language = TmdbPersonStore.NormalizeLanguage(preferredLanguage);
            profile = TmdbPersonStore.ResolveLocalized(personId, language,
                (context.People.GetValueOrDefault(personId) ?? []).Select(row =>
                    (row.Language, row.Payload, row.UpdatedTicks)))?.Person;
            var evidenceData = context.EvidenceFor(personId, language, profile);
            if (SourceData.IsUnavailable(evidenceData, "Profile")) return null;
            if (profile is not null) profile.SourceData = evidenceData;
            var availability = LocalAvailabilityService.Shared.EvaluatePerson(personId, profile, refresh: false,
                language: language, evidence: evidenceData);
            // Absence on disk does not establish availability at TMDB. Unknown
            // optional legacy data is not an actionable failure. A source
            // response, failed fetch, or an existing image reference is needed.
            // Derivatives of an available portrait remain reconstructible.
            bool Actionable(LocalAvailabilityItem item)
            {
                if (item.Ready) return false;
                if (item.Name == "Fiche") return SourceData.IsAvailable(evidenceData, "Profile");
                if (item.Name is "Portrait haute résolution" or "Miniatures du portrait") return SourceData.IsAvailable(evidenceData, "Portrait");
                var key = item.Name switch { "Portrait" => "Portrait", "Biographie" => "Biography", "Filmographie" => "Filmography", _ => "" };
                return SourceData.IsAvailable(evidenceData, key);
            }
            var missing = availability.Items.Where(Actionable).Select(item => item.Name == "Fiche" ? "Métadonnées de la fiche" : item.Name).ToList();
            if (profile is null && invalid && SourceData.IsAvailable(evidenceData, "Profile")) missing.Add("Fiche locale illisible ou incohérente");
            if (missing.Count > 0)
            {
                var title = missing.Count == 1 ? missing[0] switch
                {
                    "Portrait" => "Portrait acteur non synchronisé",
                    "Biographie" => "Biographie acteur non mise en cache",
                    "Filmographie" => "Filmographie acteur non mise en cache",
                    _ => "Fiche acteur incomplète — " + missing[0]
                } : "Fiche acteur incomplète — " + string.Join(" + ", missing);
                var signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("actor-local-state|" + personId)));
                return context.Enrich(new FuzeHealthIssue(signature, "actor-local-state", FuzeHealthCategory.Actors,
                    invalid || availability.State == LocalAvailabilityState.Error ? FuzeHealthSeverity.Warning : FuzeHealthSeverity.Information,
                    title, availability.Explanation.Length > 0 ? availability.Explanation :
                        "État calculé à partir des données locales et du profil de cache actuel. Une donnée vide confirmée par TMDB n’est pas assimilée à un téléchargement manquant.",
                    EntityId: personId.ToString(), Path: credits[0].Path, PersonId: personId,
                    ActorName: profile?.Name is { Length: > 0 } name ? name : context.Names.GetValueOrDefault(personId, "Nom non disponible dans les crédits locaux"),
                    CacheState: availability.Label, MissingData: missing, PersonLanguage: language, SourceVerifiedAvailable: true));
            }
            return null;
    }
}
