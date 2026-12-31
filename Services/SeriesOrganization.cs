using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

internal sealed record SeriesOrganizationRule(int Season, string Name);
internal sealed record SeriesOrganizationOptions(bool PreserveEpisodeNumbers,
    Dictionary<string, SeriesOrganizationRule> Folders, SeriesOrganizationReference? Reference = null,
    SeriesOrganizationTracking? Tracking = null);
internal sealed record SeriesOrganizationMember(string MediaId, SeriesOrganizationSource Source,
    SeriesOrganizationEntry Assignment, int TargetEpisodeId, bool Present = true);
internal sealed record SeriesOrganizationTracking(string LibraryId, string LibraryKey, int SeriesId,
    string[] Groups, SeriesOrganizationMember[] Members);
internal sealed record SeriesOrganizationBroadcastBlock(int FirstIndex, int Count);
internal sealed record SeriesOrganizationReference(int SeriesId, DateTime ObservedUtc, RegularEpisode[] Episodes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesOrganizationBroadcastBlock[]? BroadcastBlocks = null);
internal sealed record SeriesOrganizationSource(string Path, int? TmdbSeries, int? TmdbSeason, int? TmdbEpisode,
    bool LocalSpecial = false, int TmdbEpisodeId = 0, int? ViewSeason = null, int? ViewEpisode = null);
internal sealed record SeriesOrganizationFolder(string Key, string Path, int Count, int Season, string Name);
internal sealed record SeriesOrganizationEntry(string Path, int Season, int Episode, string SeasonName);
internal sealed record SeriesOrganizationPlan(SeriesOrganizationEntry[] Entries, SeriesOrganizationFolder[] Folders,
    SeriesOrganizationOptions Options, string[] Warnings, string? Error, string[]? PendingPaths = null);

/// <summary>Presentation only. Never writes metadata, identities, progress or media files.</summary>
internal static class SeriesOrganization
{
    // Compare the actual displayed organization to a verified remote reference,
    // never to stored local season tuples that may repeat the folder's mistake.
    internal static bool IsAlreadyOrganized(IReadOnlyList<SeriesOrganizationSource> sources,
        SeriesOrganizationPlan plan)
    {
        if (sources.Count == 0 || plan.Error is not null || plan.Warnings.Length != 0 ||
            sources.Count != plan.Entries.Length) return false;
        var assigned = plan.Entries.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        return plan.Options.Reference is not null && sources.All(source =>
            assigned.TryGetValue(source.Path, out var target) &&
            target.Season == source.ViewSeason && target.Episode == source.ViewEpisode);
    }

    internal static SeriesOrganizationPlan BuildAutomatic(SeriesOrganizationSource[] sources, SeriesCollectionFacts? facts)
    {
        var baseline = Build(sources);
        var ids = sources.Select(item => item.TmdbSeries).Distinct().ToArray();
        if (ids.Length != 1 || ids[0] is not > 0 || VerifiedReference(facts, ids[0]!.Value) is not { } reference)
            return baseline with { Error = "La structure TMDB complète de cette série est indisponible. Synchronisez sa fiche avant de relancer l’adaptation." };
        return Build(sources, baseline.Options with { Reference = reference });
    }

    internal static SeriesOrganizationReference? VerifiedReference(SeriesCollectionFacts? facts, int id)
    {
        if (facts is null || facts.SeriesId != id || !facts.DefinitionsComplete ||
            facts.DefinitionSource != "TMDBSeriesDetail" || SeriesOfficialCounts.Calculate(facts, id).NeedsValidation ||
            facts.Definitions.Any(item => !SeriesOfficialCounts.HasDetailedResponse(facts, item.Number))) return null;
        var rows = SeriesOfficialCounts.CanonicalDefinitions(facts).SelectMany(season =>
            SeriesOfficialCounts.UniqueEpisodes(facts.Seasons[season.Number])
                .Select(episode => (Episode: new RegularEpisode(season.Number, episode.Number, episode.TmdbId), episode.AirDate))).ToArray();
        var episodes = rows.Select(row => row.Episode).ToArray();
        if (episodes.Length == 0 || episodes.Any(item => item.TmdbId <= 0) ||
            episodes.Select(item => item.TmdbId).Distinct().Count() != episodes.Length)
            return null;
        var blocks = new List<SeriesOrganizationBroadcastBlock>();
        var first = 0;
        DateOnly? prior = null;
        for (var index = 0; index < rows.Length; index++)
        {
            // A long broadcast break is evidence of a local season boundary,
            // not a second official TMDB season. Missing or disordered dates
            // are not enough evidence to infer a split in a partial collection.
            if (!SeriesCollectionCompleteness.TryAirDate(rows[index].AirDate, out var date) || date < prior)
                return new(facts.SeriesId, facts.DefinitionObservedUtc, episodes);
            if (index > 0 && (rows[index - 1].Episode.Season != rows[index].Episode.Season ||
                prior is { } previous && date.DayNumber - previous.DayNumber >= 70))
            {
                blocks.Add(new(first, index - first));
                first = index;
            }
            prior = date;
        }
        blocks.Add(new(first, episodes.Length - first));
        return new(facts.SeriesId, facts.DefinitionObservedUtc, episodes, blocks.ToArray());
    }

    internal static SeriesOrganizationPlan Build(IEnumerable<SeriesOrganizationSource> source,
        SeriesOrganizationOptions? options = null, bool allowUnpinned = false)
    {
        var files = source.GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToArray();
        if (options?.Reference is not null) return BuildAgainstReference(files, options, allowUnpinned);
        if (files.Length == 0) return new([], [], options ?? new(true, []), [], "Aucun épisode local disponible.");
        var warnings = new List<string>();
        var groups = files.GroupBy(item => FolderKey(item), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, NaturalTextComparer.Instance).ToArray();
        var occupied = new HashSet<int>(options?.Folders.Values.Select(rule => rule.Season) ?? []);
        var folders = new List<SeriesOrganizationFolder>();
        var rules = new Dictionary<string, SeriesOrganizationRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var path = System.IO.Path.GetDirectoryName(group.First().Path) ?? string.Empty;
            var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            var match = Regex.Match(name, @"^(?:saison|season|s)[ ._-]*(\d{1,4})$", RegexOptions.IgnoreCase);
            var season = group.All(item => item.LocalSpecial || item.TmdbSeason == 0) ? 0 :
                match.Success ? int.Parse(match.Groups[1].Value) : -1;
            if (options?.Folders.TryGetValue(group.Key, out var chosen) == true)
            {
                season = chosen.Season;
                name = chosen.Name;
            }
            else
            {
                if (season < 0 || season > 0 && occupied.Contains(season))
                {
                    season = 1;
                    while (occupied.Contains(season)) season++;
                }
                name = season == 0 ? LocalizationService.Get("Spéciaux") :
                    LocalizationService.Format("Saison {0}", season);
            }
            if (season is < 0 or > 9999 || string.IsNullOrWhiteSpace(name) || name.Length > 120)
                return new([], [], options ?? new(true, []), [], "Numéro ou nom de saison invalide.");
            occupied.Add(season);
            rules[group.Key] = new(season, name.Trim());
            folders.Add(new(group.Key, path, group.Count(), season, name.Trim()));
        }
        var entries = new List<SeriesOrganizationEntry>();
        foreach (var season in files.GroupBy(item => rules[FolderKey(item)].Season).OrderBy(group => group.Key))
        {
            var canonicalOrderKnown = season.All(item => item.TmdbSeries is > 0 && item.TmdbSeason is >= 0 && item.TmdbEpisode is >= 0) &&
                season.Select(item => item.TmdbSeries).Distinct().Count() == 1;
            var rawNumbers = season.Select(item => LocalNumber(item.Path)).ToArray();
            var multipleFileSeasons = season.Select(item => FileSeason(item.Path)).Where(number => number.HasValue).Distinct().Count() > 1;
            var localNumbersUnique = rawNumbers.All(number => number is >= 0) && rawNumbers.Distinct().Count() == rawNumbers.Length;
            var ordered = localNumbersUnique && !multipleFileSeasons
                ? season.OrderBy(item => LocalNumber(item.Path)).ToArray()
                : canonicalOrderKnown
                ? season.OrderBy(item => item.TmdbSeason).ThenBy(item => item.TmdbEpisode)
                    .ThenBy(item => item.Path, NaturalTextComparer.Instance).ToArray()
                : season.OrderBy(item => item.Path, NaturalTextComparer.Instance).ToArray();
            var numbers = ordered.Select(item => LocalNumber(item.Path)).ToArray();
            var preserve = (options?.PreserveEpisodeNumbers ?? true) && localNumbersUnique && !multipleFileSeasons;
            if (!preserve && (options?.PreserveEpisodeNumbers ?? true))
                warnings.Add(LocalizationService.Format("Saison {0} : {1}. Une numérotation d’affichage continue sera utilisée.",
                    season.Key, LocalizationService.Get(multipleFileSeasons ? "numérotation relancée par saison" :
                        rawNumbers.Any(number => number is null) ? "numéros absents" : "numéros répétés")));
            if (ordered.Select(item => rules[FolderKey(item)].Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() > 1)
                return new([], folders.ToArray(), options ?? new(true, rules), warnings.ToArray(),
                    "Les dossiers regroupés dans une saison doivent utiliser le même nom de saison.");
            for (var index = 0; index < ordered.Length; index++)
                entries.Add(new(ordered[index].Path, season.Key, preserve ? numbers[index]!.Value : index + 1,
                    rules[FolderKey(ordered[index])].Name));
        }
        var unknown = files.Where(item => item.TmdbSeries is not > 0 || item.TmdbSeason is null || item.TmdbEpisode is null).ToArray();
        if (unknown.Length > 0)
            warnings.Add(LocalizationService.Format("{0} épisode(s) sans correspondance TMDB complète : {1}. Les fiches actuelles seront conservées, sans association devinée.",
                unknown.Length, string.Join(", ", unknown.Take(5).Select(item => System.IO.Path.GetFileName(item.Path))) + (unknown.Length > 5 ? "…" : "")));
        var seriesIds = files.Select(item => item.TmdbSeries).Where(id => id is > 0).Distinct().Order().ToArray();
        if (seriesIds.Length > 1)
            warnings.Add(LocalizationService.Format("Identifiants de séries TMDB enregistrés : {0}. Seule leur organisation locale sera commune ; les fiches ne seront pas fusionnées.", string.Join(", ", seriesIds)));
        var duplicates = files.Where(item => item.TmdbSeries is > 0 && item.TmdbSeason is >= 0 && item.TmdbEpisode is >= 0)
            .GroupBy(item => (item.TmdbSeries, item.TmdbSeason, item.TmdbEpisode)).Count(group => group.Count() > 1);
        if (duplicates > 0)
            warnings.Add(LocalizationService.Format("{0} correspondance(s) TMDB concernent plusieurs fichiers. Ces fichiers resteront distincts dans Fuze.", duplicates));
        if (files.Any(item => (item.LocalSpecial || item.TmdbSeason == 0) && rules[FolderKey(item)].Season != 0))
            return new([], folders.ToArray(), new(options?.PreserveEpisodeNumbers ?? true, rules), warnings.ToArray(),
                "Les épisodes spéciaux doivent rester dans la saison 0.");
        return new(entries.ToArray(), folders.ToArray(), new(options?.PreserveEpisodeNumbers ?? true, rules, Tracking: options?.Tracking),
            warnings.Distinct().ToArray(), null);
    }

    private static SeriesOrganizationPlan BuildAgainstReference(SeriesOrganizationSource[] files, SeriesOrganizationOptions options, bool allowUnpinned)
    {
        // The saved official sequence is a presentation reference, never a rewrite
        // of canonical associations. Recompute by identity, not by title or a shared mutable row.
        var baseline = Build(files, options with { Reference = null,
            Folders = options.Tracking is null ? options.Folders : new(StringComparer.OrdinalIgnoreCase) });
        var reference = options.Reference!;
        bool Eligible(SeriesOrganizationSource item) => item.TmdbSeries == reference.SeriesId ||
            options.Tracking is not null && item.TmdbSeries.GetValueOrDefault() <= 0;
        SeriesOrganizationPlan Fail(string message) => baseline with { Options = options, Error = message };
        if (baseline.Error is not null) return Fail(baseline.Error);
        var regular = files.Where(item => !item.LocalSpecial && item.TmdbSeason != 0).ToArray();
        var official = reference.Episodes.OrderBy(item => item.Season).ThenBy(item => item.Episode).ToArray();
        var byId = official.ToDictionary(item => item.TmdbId);
        var targets = new Dictionary<string, RegularEpisode>(StringComparer.OrdinalIgnoreCase);
        var regularByPath = regular.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var item in regular)
            if (Eligible(item) && byId.TryGetValue(item.TmdbEpisodeId, out var target)) targets[item.Path] = target;
        // Retain previously approved ordinal correspondences after filesystem
        // changes. The reconciler updates these paths only from stable Media IDs.
        foreach (var member in options.Tracking?.Members ?? [])
        {
            if (!member.Present) continue;
            if (!regularByPath.TryGetValue(member.Source.Path, out var item)) continue;
            var same = SameIdentity(item, member.Source) || item.TmdbSeries.GetValueOrDefault() <= 0 &&
                member.Source.TmdbSeries.GetValueOrDefault() <= 0 && item.TmdbEpisodeId <= 0 && member.Source.TmdbEpisodeId <= 0 &&
                item.LocalSpecial == member.Source.LocalSpecial;
            if (!same || targets.ContainsKey(item.Path) || !byId.TryGetValue(member.TargetEpisodeId, out var target)) continue;
            targets[item.Path] = target;
        }
        var inferred = regular.Length - targets.Count;
        var matchedBroadcastBlocks = false;
        if (inferred > 0)
        {
            var regularPaths = regular.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ordered = baseline.Entries.Where(item => regularPaths.Contains(item.Path))
                .OrderBy(item => item.Season).ThenBy(item => item.Episode)
                .ThenBy(item => item.Path, NaturalTextComparer.Instance).ToArray();
            // Complete local coverage permits a split/merge by ordered position,
            // but only if every real TMDB episode-ID anchor agrees. Partial sets,
            // duplicate local positions and contradictory anchors are not guessed.
            var completeOrder = ordered.Length == official.Length &&
                (options.Tracking is null || allowUnpinned) &&
                regular.All(item => Eligible(item) &&
                    (item.TmdbEpisodeId <= 0 || item.TmdbEpisodeId == reference.SeriesId || byId.ContainsKey(item.TmdbEpisodeId))) &&
                (options.Tracking is null || regular.Where(item => !targets.ContainsKey(item.Path)).All(item => LocalNumber(item.Path) is >= 0)) &&
                ordered.Select(item => (item.Season, item.Episode)).Distinct().Count() == ordered.Length &&
                ordered.Select((item, index) => !targets.TryGetValue(item.Path, out var known) || known == official[index]).All(value => value);
            if ((options.Tracking is null || allowUnpinned) &&
                regular.All(item => Eligible(item) &&
                    (item.TmdbEpisodeId <= 0 || item.TmdbEpisodeId == reference.SeriesId || byId.ContainsKey(item.TmdbEpisodeId))) &&
                TryMapBroadcastBlocks(regular, reference, targets))
            {
                // Mapping is committed only after every local block and existing
                // identity agrees. The user confirms this inferred grouping.
                matchedBroadcastBlocks = true;
            }
            else if (completeOrder)
                for (var index = 0; index < ordered.Length; index++) targets[ordered[index].Path] = official[index];
            else
            {
                // Already valid tuples can describe a partial collection, but an
                // unknown positive episode ID is not allowed to override its identity.
                var tuples = official.ToDictionary(item => (item.Season, item.Episode));
                foreach (var item in regular.Where(item => !targets.ContainsKey(item.Path)))
                    if ((options.Tracking is null || allowUnpinned) && Eligible(item) && (item.TmdbEpisodeId <= 0 || item.TmdbEpisodeId == reference.SeriesId) &&
                        item.TmdbSeason is int season && item.TmdbEpisode is int episode && tuples.TryGetValue((season, episode), out var target) &&
                        !targets.Values.Contains(target) && regular.Count(other => Eligible(other) &&
                            other.TmdbSeason == season && other.TmdbEpisode == episode) == 1)
                        targets[item.Path] = target;
                if (targets.Count != regular.Length && options.Tracking is null)
                    return Fail(LocalizationService.Format(
                        "TMDB répertorie {0} épisodes réguliers ; Fuze a trouvé {1} fichiers réguliers. {2} fichier(s) n’ont ni identifiant d’épisode confirmé ni position vérifiable dans l’ordre TMDB. Aucune adaptation automatique n’a été appliquée.",
                        official.Length, regular.Length, regular.Length - targets.Count));
            }
        }
        var pending = regular.Where(item => !targets.ContainsKey(item.Path)).Select(item => item.Path).ToArray();
        var pendingSet = pending.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = baseline.Entries.Where(item => !pendingSet.Contains(item.Path)).Select(item => targets.TryGetValue(item.Path, out var target)
            ? new SeriesOrganizationEntry(item.Path, target.Season, target.Episode, LocalizationService.Format("Saison {0}", target.Season)) : item).ToArray();
        var folders = baseline.Folders.Select(folder =>
        {
            var paths = files.Where(item => FolderKey(item) == folder.Key).Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seasons = entries.Where(item => paths.Contains(item.Path)).Select(item => item.Season).Distinct().ToArray();
            return seasons.Length == 1 ? folder with { Season = seasons[0], Name = seasons[0] == 0 ? LocalizationService.Get("Spéciaux") : LocalizationService.Format("Saison {0}", seasons[0]) } : folder;
        }).ToArray();
        var changed = files.Count(item => targets.TryGetValue(item.Path, out var target) &&
            (item.ViewSeason != target.Season || item.ViewEpisode != target.Episode));
        var warnings = changed > 0 && inferred > 0 ? new[] { matchedBroadcastBlocks
            ? LocalizationService.Get("Les plages suivent l’ordre de diffusion TMDB. Vérifiez la correspondance avec vos dossiers avant d’appliquer.")
            : LocalizationService.Format(
            "{0} épisode(s) seront replacés selon l’ordre local et la structure TMDB vérifiée. Vérifiez que les fichiers suivent bien l’ordre de diffusion. Les associations et fichiers restent inchangés.", inferred) } : Array.Empty<string>();
        return new(entries, folders, options with { Folders = options.Tracking is not null ? options.Folders : folders.ToDictionary(item => item.Key,
            item => new SeriesOrganizationRule(item.Season, item.Name), StringComparer.OrdinalIgnoreCase) }, warnings, null, pending);
    }

    private static bool TryMapBroadcastBlocks(SeriesOrganizationSource[] files, SeriesOrganizationReference reference,
        Dictionary<string, RegularEpisode> targets)
    {
        if (reference.BroadcastBlocks is not { Length: > 1 } blocks || targets.Count == 0) return false;
        var nextIndex = 0;
        foreach (var block in blocks)
        {
            if (block is null || block.FirstIndex != nextIndex || block.Count <= 0 ||
                block.Count > reference.Episodes.Length - nextIndex) return false;
            nextIndex += block.Count;
        }
        if (nextIndex != reference.Episodes.Length) return false;
        var numbered = new List<(SeriesOrganizationSource File, int Season, int Episode)>(files.Length);
        foreach (var file in files)
        {
            if (!LocalEpisodeStructure.TryNumbers(file.Path, out var season, out var episode) || season <= 0 || episode <= 0)
                return false;
            numbered.Add((file, season, episode));
        }

        var groups = numbered.GroupBy(item => item.Season).OrderBy(group => group.Key).ToArray();
        if (groups.Length > blocks.Length) return false;
        var proposed = new Dictionary<string, RegularEpisode>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            // A missing whole local season doesn't shift the next one. Local
            // labels select the official broadcast block by its original index.
            if (group.Key > blocks.Length) return false;
            var block = blocks[group.Key - 1];
            var remote = reference.Episodes.AsSpan(block.FirstIndex, block.Count);
            var ordered = group.OrderBy(item => item.Episode).ToArray();
            if (ordered.Length != remote.Length || ordered.Length == 0) return false;
            var restartsAtOne = ordered[0].Episode == 1;
            for (var index = 0; index < ordered.Length; index++)
            {
                var (file, _, episode) = ordered[index];
                var official = remote[index];
                if (episode != (restartsAtOne ? index + 1 : official.Episode) ||
                    (index > 0 && official.Episode != remote[index - 1].Episode + 1) ||
                    (targets.TryGetValue(file.Path, out var known) && known != official))
                    return false;
                proposed[file.Path] = official;
            }
        }
        foreach (var pair in proposed) targets[pair.Key] = pair.Value;
        return true;
    }

    internal static bool SameIdentity(SeriesOrganizationSource first, SeriesOrganizationSource second) =>
        first.TmdbSeries == second.TmdbSeries && first.TmdbSeason == second.TmdbSeason &&
        first.TmdbEpisode == second.TmdbEpisode && first.TmdbEpisodeId == second.TmdbEpisodeId && first.LocalSpecial == second.LocalSpecial;

    private static int? LocalNumber(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var match = Regex.Match(name, @"(?i)S\d{1,4}[ ._-]*E(?<n>\d{1,6})");
        if (match.Success && int.TryParse(match.Groups["n"].Value, out var n)) return n;
        return LocalEpisodeStructure.TryEpisodeName(name, out var number) ? number : null;
    }

    private static int? FileSeason(string path)
    {
        var match = Regex.Match(System.IO.Path.GetFileNameWithoutExtension(path), @"(?i)S(?<s>\d{1,4})[ ._-]*E\d{1,6}");
        return match.Success && int.TryParse(match.Groups["s"].Value, out var number) ? number : null;
    }

    // Specials retain their separate grouping even beside regular files.
    internal static string FolderKey(SeriesOrganizationSource item) =>
        (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(item.Path)) ?? item.Path).TrimEnd('\\', '/') +
        (item.LocalSpecial || item.TmdbSeason == 0 ? "\n#specials" : string.Empty);
}
