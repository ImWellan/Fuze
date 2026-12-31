using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

/// <summary>Fiches de personnes TMDB locales, distinctes des médias et des crédits.</summary>
public sealed class TmdbPersonStore
{
    // Neutral UI languages and their default regional form address the same
    // person sheet. Different explicit regions keep their localized texts.
    internal static string NormalizeLanguage(string language)
    {
        try
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(language.Trim().Replace('_', '-'));
            return (culture.IsNeutralCulture ? System.Globalization.CultureInfo.CreateSpecificCulture(culture.Name) : culture).Name;
        }
        catch (System.Globalization.CultureNotFoundException) { return language; }
    }

    public HashSet<int> LoadFreshPersonIds(IReadOnlyCollection<int> requestedIds,
        string language, int minimumDataVersion,
        IReadOnlySet<int>? portraitRequiredIds = null,
        int requiredDetailFlags = 3)
    {
        var requested = requestedIds.ToHashSet();
        var ready = new HashSet<int>();
        if (requested.Count == 0)
            return ready;

        // One catalog read replaces thousands of separate SQLite connection
        // opens during actor-stage restoration. Only the requested IDs are
        // deserialized and each portrait path is checked before counting it.
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT person_id,payload,updated_ticks,language FROM person_metadata;
            """;
        using var reader = command.ExecuteReader();
        var minimumTicks = (DateTime.UtcNow - TimeSpan.FromDays(30)).Ticks;
        while (reader.Read())
        {
            if (NormalizeLanguage(reader.GetString(3)) != NormalizeLanguage(language)) continue;
            var personId = reader.GetInt32(0);
            if (!requested.Contains(personId) || reader.GetInt64(2) < minimumTicks)
                continue;
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(1));
                var root = document.RootElement;
                if (!root.TryGetProperty("TmdbId", out var tmdbId) ||
                    tmdbId.GetInt32() != personId ||
                    !root.TryGetProperty("DataVersion", out var version) ||
                    version.GetInt32() < minimumDataVersion)
                    continue;
                var detailFlags = root.TryGetProperty("CachedDetailFlags", out var flags)
                    ? flags.GetInt32() : 3;
                if ((detailFlags & requiredDetailFlags) != requiredDetailFlags)
                    continue;
                var profilePath = root.TryGetProperty("ProfileLocalPath", out var profile)
                    ? profile.GetString() : null;
                if (portraitRequiredIds?.Contains(personId) == true &&
                    string.IsNullOrWhiteSpace(profilePath))
                {
                    var absent = root.TryGetProperty("SourceData", out var sourceData) &&
                        sourceData.TryGetProperty("Portrait", out var portraitData)
                        ? JsonSerializer.Deserialize<SourceDataEvidence>(portraitData.GetRawText()) : null;
                    if (!(SourceData.IsVerified(absent) && absent!.Availability == SourceDataAvailability.Unavailable &&
                          !SourceData.IsRevalidationDue(absent))) continue;
                }
                if (string.IsNullOrWhiteSpace(profilePath) ||
                    File.Exists(profilePath) && new FileInfo(profilePath).Length > 0)
                    ready.Add(personId);
            }
            catch (Exception error) when (error is JsonException or
                                          InvalidOperationException or FormatException or
                                          IOException or UnauthorizedAccessException)
            {
                // Invalid entries are retried individually by the sync queue.
            }
        }
        return ready;
    }

    internal sealed record PortraitResolution(string? Path, string Source, string Language,
        bool IsThumbnail, string Diagnostics);

    // A portrait belongs to a person, not to the language of their biography.
    // Callers may supply their actual image decoder (WPF in the application).
    internal PortraitResolution ResolvePortrait(int personId, string language = "",
        string? fallback = null, Func<string, bool>? isValid = null)
    {
        isValid ??= LibraryThumbnailStore.IsImageReadable;
        var candidates = new List<(string Path, string Source, string Language)>();
        var diagnostics = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (personId <= 0) return new(null, "none", language, false, "invalid_person_id");
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload,language FROM person_metadata
            WHERE person_id = $person_id ORDER BY updated_ticks DESC;
            """;
        command.Parameters.AddWithValue("$person_id", personId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var person = JsonSerializer.Deserialize<TmdbPersonMetadata>(reader.GetString(0));
                var profilePath = person?.ProfileLocalPath;
                if (person?.TmdbId != personId) continue;
                var rowLanguage = reader.GetString(1);
                diagnostics.Add($"sql[{rowLanguage}]={profilePath ?? "null"}");
                if (!string.IsNullOrWhiteSpace(profilePath)) candidates.Add((profilePath, "person_metadata", rowLanguage));
            }
            catch (JsonException) { diagnostics.Add($"invalid_sheet={reader.GetString(1)}"); }
        }
        reader.Close();
        var fromSheet = TryCandidates(candidates.OrderBy(c =>
            NormalizeLanguage(c.Language) == NormalizeLanguage(language) ? 0 : 1));
        if (fromSheet is not null) return fromSheet;
        // A valid cast portrait is another persistent, person-ID keyed source.
        using var castCommand = connection.CreateCommand();
        castCommand.CommandText = """
            SELECT m.payload FROM media_metadata m JOIN media_cast c ON c.file_path=m.file_path
            WHERE c.person_id=$id ORDER BY m.file_path;
            """;
        castCommand.Parameters.AddWithValue("$id", personId);
        using var castReader = castCommand.ExecuteReader();
        while (castReader.Read())
        {
            try
            {
                var portrait = JsonSerializer.Deserialize<TmdbMediaMetadata>(castReader.GetString(0))?.Cast?
                    .FirstOrDefault(p => p.TmdbId == personId)?.ProfileLocalPath;
                if (portrait is not null) candidates.Add((portrait, "media_cast", "*"));
            }
            catch (JsonException) { }
        }
        castReader.Close();
        if (fallback is not null) candidates.Add((fallback, "display_fallback", language));
        // Only the person-ID keyed image cache is examined, never arbitrary
        // folders. Prefer a referenced image/version over an orphaned older one.
        var referenced = TryCandidates(candidates);
        if (referenced is not null) return referenced;
        if (Directory.Exists(FuzeStoragePaths.ImagesDirectory))
        {
            var files = Directory.EnumerateFiles(FuzeStoragePaths.ImagesDirectory, $"person-{personId}-*.*")
                .Select(path => (Path: path, Match: Regex.Match(System.IO.Path.GetFileName(path),
                    $@"^person-{personId}-(?:([A-Fa-f0-9]{{16}})-)?w(?:1280|780|500|342)\.[^.]+$")))
                .Where(p => p.Match.Success && isValid(p.Path)).ToArray();
            // Multiple unrelated TMDB portraits without a persistent reference
            // are ambiguous; never choose an arbitrary historical photo.
            var versions = files.GroupBy(p => p.Match.Groups[1].Value, StringComparer.OrdinalIgnoreCase).ToArray();
            if (versions.Length == 1)
                return Found(versions[0].OrderByDescending(p => p.Path.Contains("-w1280.", StringComparison.OrdinalIgnoreCase)).First().Path, "person_id_cache", "*");
            diagnostics.Add($"unreferenced_versions={versions.Length}");
        }
        return new(null, "none", language, false, string.Join(";", diagnostics));

        PortraitResolution? TryCandidates(IEnumerable<(string Path, string Source, string Language)> entries)
        {
            foreach (var candidate in entries)
            {
                if (!seen.Add(candidate.Path)) continue;
                var identity = Regex.Match(System.IO.Path.GetFileName(candidate.Path), @"^person-(\d+)(?:-|\.)", RegexOptions.IgnoreCase);
                if (identity.Success && identity.Groups[1].Value != personId.ToString())
                { diagnostics.Add($"wrong_person={candidate.Path}"); continue; }
                var valid = isValid(candidate.Path);
                diagnostics.Add($"{candidate.Source}:{candidate.Path}:decodable={valid}");
                var version = Regex.Match(System.IO.Path.GetFileName(candidate.Path), $@"^person-{personId}-([A-Fa-f0-9]{{16}})-w\d+\.[^.]+$");
                // Legacy, versionless references must also discover their own
                // already-downloaded larger variant before requesting TMDB.
                if (!version.Success && Regex.IsMatch(System.IO.Path.GetFileName(candidate.Path),
                        $@"^person-{personId}-w(?:342|500|780)\.[^.]+$", RegexOptions.IgnoreCase))
                {
                    var larger = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(candidate.Path)!,
                        Regex.Replace(System.IO.Path.GetFileName(candidate.Path), @"-w\d+(?=\.)", "-w1280"));
                    if (isValid(larger)) return Found(larger, "same_source_legacy_cache", candidate.Language);
                }
                // Reuse a high-resolution copy of this same source when required.
                if (version.Success && Directory.Exists(FuzeStoragePaths.ImagesDirectory) &&
                    (!valid || CacheProfileService.Current.KeepOriginalImages && !candidate.Path.Contains("-w1280.", StringComparison.OrdinalIgnoreCase)))
                    foreach (var path in Directory.EnumerateFiles(FuzeStoragePaths.ImagesDirectory,
                        $"person-{personId}-{version.Groups[1].Value}-w*.*").OrderByDescending(p => p.Contains("-w1280.", StringComparison.OrdinalIgnoreCase)))
                        if (isValid(path) && (!valid || path.Contains("-w1280.", StringComparison.OrdinalIgnoreCase)))
                            return Found(path, "same_source_cache", candidate.Language);
                if (valid) return Found(candidate.Path, candidate.Source, candidate.Language);
            }
            return null;
        }

        PortraitResolution Found(string path, string source, string rowLanguage) => new(path, source, rowLanguage,
            IsThumbnailPath(path), string.Join(";", diagnostics));
    }

    internal static bool IsThumbnailPath(string path) =>
        string.Equals(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)),
            System.IO.Path.GetFullPath(LibraryThumbnailStore.DirectoryPath).TrimEnd(System.IO.Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    public string? LoadProfileImagePath(int personId) => ResolvePortrait(personId).Path;

    // Update ONLY the nonlinguistic reference. In particular, do not clone a
    // fallback-language sheet or refresh the age/version of its textual data.
    public bool SaveProfileImagePath(int personId, string language,
        string profileLocalPath)
    {
        if (personId <= 0 || string.IsNullOrWhiteSpace(language) ||
            string.IsNullOrWhiteSpace(profileLocalPath))
            throw new ArgumentException("Identité ou référence du portrait invalide.");
        if (!LibraryThumbnailStore.IsImageReadable(profileLocalPath))
            throw new IOException("Le portrait local n’est pas exploitable.");
        var identity = Regex.Match(System.IO.Path.GetFileName(profileLocalPath), @"^person-(\d+)(?:-|\.)", RegexOptions.IgnoreCase);
        if (identity.Success && identity.Groups[1].Value != personId.ToString())
            throw new IOException("Le portrait appartient à une autre personne.");
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT language,payload FROM person_metadata WHERE person_id=$id";
        read.Parameters.AddWithValue("$id", personId);
        var aliases = new List<(string Language, string? Path)>();
        using (var rows = read.ExecuteReader())
        {
            while (rows.Read())
            {
                var rowLanguage = rows.GetString(0);
                if (!string.Equals(NormalizeLanguage(rowLanguage), NormalizeLanguage(language), StringComparison.OrdinalIgnoreCase)) continue;
                var person = JsonSerializer.Deserialize<TmdbPersonMetadata>(rows.GetString(1));
                if (person?.TmdbId != personId) throw new IOException("La fiche personne persistante ne correspond pas à son identité.");
                aliases.Add((rowLanguage, person.ProfileLocalPath));
            }
        }
        var changed = aliases.Where(row => !string.Equals(row.Path, profileLocalPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (aliases.Count > 0 && changed.Length == 0) { transaction.Commit(); return false; }
        using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """
            INSERT INTO person_metadata(person_id,language,payload,updated_ticks) VALUES($id,$language,$new,0)
            ON CONFLICT(person_id,language) DO UPDATE SET payload=json_set(person_metadata.payload,'$.ProfileLocalPath',$path);
            """;
        write.Parameters.AddWithValue("$id", personId); write.Parameters.AddWithValue("$language", language);
        write.Parameters.AddWithValue("$path", profileLocalPath);
        write.Parameters.AddWithValue("$new", JsonSerializer.Serialize(new TmdbPersonMetadata
            { TmdbId = personId, ProfileLocalPath = profileLocalPath, CachedDetailFlags = 0 }));
        // Reconcile every true alias, otherwise a more recent 'fr' sheet could
        // immediately reintroduce the old reference just written to 'fr-FR'.
        // No texts, flags, timestamps or unrelated language rows are changed.
        foreach (var rowLanguage in aliases.Count == 0 ? new[] { language } : changed.Select(row => row.Language))
        {
            write.Parameters["$language"].Value = rowLanguage;
            if (write.ExecuteNonQuery() != 1) throw new IOException("La référence du portrait n’a pas été enregistrée.");
            using var verify = connection.CreateCommand(); verify.Transaction = transaction;
            verify.CommandText = "SELECT payload FROM person_metadata WHERE person_id=$id AND language=$language";
            verify.Parameters.AddWithValue("$id", personId); verify.Parameters.AddWithValue("$language", rowLanguage);
            var persisted = JsonSerializer.Deserialize<TmdbPersonMetadata>((string)verify.ExecuteScalar()!);
            if (persisted?.TmdbId != personId || persisted.ProfileLocalPath != profileLocalPath)
                throw new IOException("La référence persistée du portrait n’a pas pu être validée.");
        }
        transaction.Commit();
        return true;
    }

    public (TmdbPersonMetadata Person, DateTime UpdatedUtc)? Load(int personId,
        string language)
    {
        if (personId <= 0)
            return null;

        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT payload, updated_ticks, language
                FROM person_metadata
                WHERE person_id = $person_id
                ORDER BY updated_ticks DESC, CASE WHEN language=$language THEN 0 ELSE 1 END;
                """;
            command.Parameters.AddWithValue("$person_id", personId);
            command.Parameters.AddWithValue("$language", NormalizeLanguage(language));
            using var reader = command.ExecuteReader();
            var localized = new List<(string Language, string Payload, long UpdatedTicks)>();
            while (reader.Read())
            {
                // The payload's language is stored in its row, not in the JSON.
                // Select only a true language alias; do not borrow biographies
                // from an unrelated language.
                var rowLanguage = reader.GetString(2);
                if (!string.Equals(NormalizeLanguage(rowLanguage), NormalizeLanguage(language), StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    var person = JsonSerializer.Deserialize<TmdbPersonMetadata>(reader.GetString(0));
                    if (person is null || person.TmdbId != personId) continue;
                    var ticks = reader.GetInt64(1);
                    var updatedUtc = new DateTime(Math.Clamp(ticks, DateTime.MinValue.Ticks,
                        DateTime.MaxValue.Ticks), DateTimeKind.Utc);
                    localized.Add((rowLanguage, reader.GetString(0), updatedUtc.Ticks));
                }
                catch (JsonException) { /* Try the valid language alias. */ }
            }
            return ResolveLocalized(personId, language, localized);
        }
        catch (Exception exception) when (exception is SqliteException or
                                          JsonException or ArgumentException)
        {
            return null;
        }
    }

    public void Save(TmdbPersonMetadata person, string language)
    {
        if (person.HasCachedBiography.HasValue || person.HasCachedFilmography.HasValue)
            throw new InvalidOperationException("Un instantané de santé partiel ne peut pas remplacer une fiche acteur complète.");
        if (person.TmdbId <= 0)
            return;

        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO person_metadata(person_id, language, payload, updated_ticks)
                VALUES($person_id, $language, $payload, $updated_ticks)
                ON CONFLICT(person_id, language) DO UPDATE SET
                    payload = excluded.payload,
                    updated_ticks = excluded.updated_ticks;
                """;
            command.Parameters.AddWithValue("$person_id", person.TmdbId);
            command.Parameters.AddWithValue("$language", NormalizeLanguage(language));
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(person));
            command.Parameters.AddWithValue("$updated_ticks", DateTime.UtcNow.Ticks);
            command.ExecuteNonQuery();
        }
        catch (SqliteException error)
        {
            throw new IOException("La fiche acteur n’a pas pu être enregistrée dans le catalogue.", error);
        }
    }

    internal static (TmdbPersonMetadata Person, DateTime UpdatedUtc)? ResolveLocalized(int personId, string language,
        IEnumerable<(string Language, string Payload, long UpdatedTicks)> rows)
    {
        var candidates = new List<(TmdbPersonMetadata Person, long Ticks)>();
        foreach (var row in rows.Where(row => NormalizeLanguage(row.Language) == NormalizeLanguage(language))
                     .OrderByDescending(row => row.UpdatedTicks))
            try
            {
                var person = JsonSerializer.Deserialize<TmdbPersonMetadata>(row.Payload);
                if (person?.TmdbId == personId) candidates.Add((person, row.UpdatedTicks));
            }
            catch (JsonException) { }
        if (candidates.Count == 0) return null;
        var primary = candidates[0].Person;
        // Alias rows are the same localized sheet. Fill holes only; do not
        // overwrite nonempty user-visible text, nor borrow another language.
        foreach (var (other, _) in candidates.Skip(1))
        {
            if (other.HasCachedBiography == true) primary.HasCachedBiography = true;
            if (other.HasCachedFilmography == true) primary.HasCachedFilmography = true;
            if (string.IsNullOrWhiteSpace(primary.Biography) && !string.IsNullOrWhiteSpace(other.Biography))
            { primary.Biography = other.Biography; primary.BiographyLanguage = other.BiographyLanguage; primary.CachedDetailFlags |= 1; }
            if (string.IsNullOrWhiteSpace(primary.Name)) primary.Name = other.Name;
            if (string.IsNullOrWhiteSpace(primary.ProfileLocalPath)) primary.ProfileLocalPath = other.ProfileLocalPath;
        }
        return (primary, new DateTime(Math.Clamp(candidates[0].Ticks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc));
    }
}
