using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    // One resolver for health snapshots and local availability. Portrait/Profile
    // evidence is language-independent; optional text evidence is not.
    internal static Dictionary<string, SourceDataEvidence> ResolvePersonSourceEvidence(int personId, string language,
        TmdbPersonMetadata? profile, IEnumerable<(string Language, string Payload, long UpdatedTicks)> people,
        IEnumerable<(string Field, string Language, string Payload)> sources)
    {
        var result = new Dictionary<string, SourceDataEvidence>(StringComparer.Ordinal);
        var legacyTicks = 0L;
        void Add(string key, SourceDataEvidence? evidence)
        {
            if (SourceData.IsVerified(evidence) && (!result.TryGetValue(key, out var previous) || previous.VerifiedUtc <= evidence!.VerifiedUtc))
                result[key] = evidence!;
        }
        foreach (var pair in profile?.SourceData ?? []) Add(pair.Key, pair.Value);
        foreach (var row in people)
        {
            try
            {
                var person = JsonSerializer.Deserialize<TmdbPersonMetadata>(row.Payload);
                if (person?.TmdbId != personId) continue;
                if (person.DataVersion > 0 && !string.IsNullOrWhiteSpace(person.Name)) legacyTicks = Math.Max(legacyTicks, row.UpdatedTicks);
                foreach (var pair in person.SourceData ?? [])
                    if (pair.Key is "Profile" or "Portrait" || TmdbPersonStore.NormalizeLanguage(row.Language) == TmdbPersonStore.NormalizeLanguage(language)) Add(pair.Key, pair.Value);
            }
            catch (JsonException) { }
        }
        foreach (var row in sources.Where(row => row.Field is "Profile" or "Portrait" || row.Language == "*" || TmdbPersonStore.NormalizeLanguage(row.Language) == TmdbPersonStore.NormalizeLanguage(language)))
            try { Add(row.Field, JsonSerializer.Deserialize<SourceDataEvidence>(row.Payload)); } catch (JsonException) { }
        if (!result.ContainsKey("Profile") && legacyTicks > 0 && legacyTicks <= DateTime.MaxValue.Ticks)
            Add("Profile", new(SourceDataAvailability.Available, new DateTime(legacyTicks, DateTimeKind.Utc)));
        return result;
    }

    internal Dictionary<string, SourceDataEvidence> LoadPersonSourceEvidenceSet(int personId, string language,
        TmdbPersonMetadata? profile = null)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        var people = new List<(string, string, long)>();
        var sources = new List<(string, string, string)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT language,payload,updated_ticks FROM person_metadata WHERE person_id=$id";
            command.Parameters.AddWithValue("$id", personId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) people.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT field,language,payload FROM person_source_data WHERE person_id=$id";
            command.Parameters.AddWithValue("$id", personId);
            command.Parameters.AddWithValue("$language", language);
            using var reader = command.ExecuteReader();
            while (reader.Read()) sources.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return ResolvePersonSourceEvidence(personId, language, profile, people, sources);
    }

    public void SavePersonSourceEvidence(int personId, string field, string language, SourceDataEvidence evidence)
    {
        if (personId <= 0 || !SourceData.IsVerified(evidence)) return;
        if (field is "Profile" or "Portrait") language = "*";
        else language = TmdbPersonStore.NormalizeLanguage(language);
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO person_source_data(person_id,field,language,payload,verified_ticks)
                VALUES($id,$field,$language,$payload,$ticks)
                ON CONFLICT(person_id,field,language) DO UPDATE SET payload=excluded.payload,verified_ticks=excluded.verified_ticks
                WHERE excluded.verified_ticks>=person_source_data.verified_ticks;
                """;
            command.Parameters.AddWithValue("$id", personId);
            command.Parameters.AddWithValue("$field", field);
            command.Parameters.AddWithValue("$language", language);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(evidence));
            command.Parameters.AddWithValue("$ticks", evidence.VerifiedUtc.Ticks);
            if (command.ExecuteNonQuery() == 0) return;
        }
        BackgroundSchedulerTrace.Event(evidence.Availability == SourceDataAvailability.Unavailable
            ? "PERSON_SYNC_DATA_UNAVAILABLE_AT_SOURCE" : evidence.Availability == SourceDataAvailability.Available
            ? "PERSON_SYNC_DATA_AVAILABLE" : "PERSON_SYNC_FAILED", $"person={personId} field={field} source=TMDB persisted=true");
        PersonChanged?.Invoke(personId);
    }

    public SourceDataEvidence? LoadPersonSourceEvidence(int personId, string field, string language)
    {
        return LoadPersonSourceEvidenceSet(personId, language).GetValueOrDefault(field);
    }
}
