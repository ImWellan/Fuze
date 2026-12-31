using System.Globalization;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    private readonly object _actorStatisticsGate = new();
    private readonly Dictionary<string, ActorStatisticsSnapshot> _actorStatisticsReports = [];
    private long _actorStatisticsEpoch;
    private sealed record StatisticalActor(int Id, string Name);

    partial void OnPersonStatisticsChanged() => InvalidateActorStatisticsCache("person_saved");

    // Immutable history intervals advance rowid; restores/merges change their
    // epoch. Metadata revisions include cast/identity changes by the worker.
    // Old JSON reports without this versioned dependency token are not reused.
    private string ReadStatisticsSourceToken(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var query = StatsCommand(connection, transaction, """
            SELECT COALESCE((SELECT value FROM catalog_state WHERE key='metadata_revision'),'0'),
                COALESCE((SELECT value FROM catalog_state WHERE key='watch_history_epoch'),''),
                COALESCE(MAX(rowid),0) FROM watch_intervals;
            """);
        using var reader = query.ExecuteReader();
        reader.Read();
        // Report 4 exposes complete table datasets; old Top-50 JSON is not reusable.
        return $"report-4:{reader.GetString(0)}:{reader.GetString(1)}:{reader.GetInt64(2)}:{Interlocked.Read(ref _actorStatisticsEpoch)}";
    }

    internal void InvalidateActorStatisticsCache(string reason)
    {
        Interlocked.Increment(ref _actorStatisticsEpoch);
        lock (_actorStatisticsGate) _actorStatisticsReports.Clear();
        UiPerformanceTrace.Event("ACTOR_STATS_CACHE_INVALIDATED", $"reason={reason}");
    }

    internal ActorStatisticsSnapshot ReadActorWatchStatistics(StatisticsPeriod period, CancellationToken token)
    {
        try { return ReadActorWatchStatisticsCore(period, token); }
        catch (InvalidWatchAggregateException)
        {
            InvalidateWatchAggregates();
            return ReadActorWatchStatisticsCore(period, token);
        }
    }

    private ActorStatisticsSnapshot ReadActorWatchStatisticsCore(StatisticsPeriod period, CancellationToken token)
    {
        if (FuzeBackupService.RestorationInProgress) throw new OperationCanceledException();
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        EnsureWatchAggregates(connection, token);
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = ReadActorWatchStatistics(connection, transaction, period,
            ReadStatisticsSourceToken(connection, transaction), token);
        transaction.Commit();
        return result;
    }

    private ActorStatisticsSnapshot ReadActorWatchStatistics(SqliteConnection connection,
        SqliteTransaction transaction, StatisticsPeriod period, string sourceToken, CancellationToken token)
    {
        ActorStatisticsSnapshot? previous;
        lock (_actorStatisticsGate)
        {
            _actorStatisticsReports.TryGetValue(period.Key, out previous);
            if (previous?.SourceToken == sourceToken) return previous;
        }
        if (previous is not null)
            UiPerformanceTrace.Event("ACTOR_STATS_CACHE_INVALIDATED", $"period={period.Key} reason=source_changed");
        var measured = new List<(string Id, string Source, int SeriesId, double Time, bool Completed)>();
        var total = 0d;
        using (var query = StatsCommand(connection, transaction, """
            SELECT d.media_id,d.played_ms,COALESCE(common.file_path,e.file_path,''),
                COALESCE(common.series_tmdb_id,own.series_tmdb_id,0),
                EXISTS(SELECT 1 FROM watch_viewings viewed WHERE viewed.media_id=d.media_id
                    AND viewed.local_day BETWEEN $from AND $through)
            FROM (SELECT media_id,SUM(played_ms) played_ms FROM watch_daily
                WHERE local_day BETWEEN $from AND $through GROUP BY media_id) d
            LEFT JOIN media_entities e ON e.media_id=d.media_id
            LEFT JOIN movie_versions v ON v.version_id=e.media_id
            LEFT JOIN movie_works w ON w.work_id=v.work_id
            LEFT JOIN media_entities canonical ON canonical.media_id=w.canonical_media_id
            LEFT JOIN media_metadata common ON common.file_path=canonical.file_path AND common.tmdb_id>0
            LEFT JOIN media_metadata own ON own.file_path=e.file_path;
            """, ("$from", period.FromDay), ("$through", period.ThroughDay)))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var time = reader.GetInt64(1);
                if (time < 0) throw new InvalidWatchAggregateException();
                total += time;
                if (time >= WatchSessionRecorder.SignificantViewingMilliseconds)
                    measured.Add((reader.GetString(0), reader.GetString(2), reader.GetInt32(3), time, reader.GetBoolean(4)));
            }
        var sources = ReadStatisticalActorSources(connection, transaction,
            measured.Select(item => item.Source), token);
        var seriesSources = new Dictionary<int, string>();
        // Synchronization intentionally stores one complete cast per series
        // scope, not hundreds of identical copies on its cloned episodes.
        // Resolve that existing local source once per series, deterministically.
        foreach (var batch in measured.Where(item => item.SeriesId > 0 &&
                     (!sources.TryGetValue(item.Source, out var people) || people.Count == 0))
                 .Select(item => item.SeriesId).Distinct().Chunk(400))
        {
            var parameters = batch.Select((id, index) => ($"$series{index}", (object)id)).ToArray();
            using var query = StatsCommand(connection, transaction, """
                SELECT series_tmdb_id,file_path FROM (
                    SELECT m.series_tmdb_id,m.file_path,ROW_NUMBER() OVER (
                        PARTITION BY m.series_tmdb_id ORDER BY
                            CASE WHEN json_valid(m.payload) THEN COALESCE(json_extract(m.payload,'$.CastDataVersion'),0) ELSE 0 END DESC,
                            (SELECT COUNT(*) FROM media_cast c WHERE c.file_path=m.file_path) DESC,
                            m.matched_ticks DESC,m.file_path) rank
                    FROM media_metadata m WHERE m.series_tmdb_id IN (
                """ + string.Join(',', parameters.Select(item => item.Item1)) + """
                    ) AND (EXISTS(SELECT 1 FROM media_cast c WHERE c.file_path=m.file_path)
                        OR CASE WHEN json_valid(m.payload) THEN json_array_length(m.payload,'$.Cast') ELSE 0 END > 0)
                ) WHERE rank=1;
                """, parameters);
            using var reader = query.ExecuteReader();
            while (reader.Read()) { token.ThrowIfCancellationRequested(); seriesSources[reader.GetInt32(0)] = reader.GetString(1); }
        }
        foreach (var pair in ReadStatisticalActorSources(connection, transaction, seriesSources.Values, token))
            sources[pair.Key] = pair.Value;
        var actors = new Dictionary<int, (double Time, HashSet<string> Completed, string Name)>();
        foreach (var item in measured)
        {
            token.ThrowIfCancellationRequested();
            sources.TryGetValue(item.Source, out var people);
            if (people is not { Count: > 0 } && seriesSources.TryGetValue(item.SeriesId, out var shared))
                sources.TryGetValue(shared, out people);
            foreach (var person in people ?? [])
            {
                if (!actors.TryGetValue(person.Id, out var value)) value = (0, [], person.Name);
                value.Time += item.Time; // Measured elapsed time only; never position/duration.
                if (item.Completed) value.Completed.Add(item.Id); // Replays do not add another media.
                if (!string.IsNullOrWhiteSpace(person.Name)) value.Name = person.Name;
                actors[person.Id] = value;
            }
        }
        // Relations remain usable even when no person profile exists locally.
        foreach (var batch in actors.Where(pair => string.IsNullOrWhiteSpace(pair.Value.Name))
                     .OrderByDescending(pair => pair.Value.Time).Select(pair => pair.Key).Chunk(400))
        {
            var parameters = batch.Select((id, index) => ($"$person{index}", (object)id)).ToArray();
            using var query = StatsCommand(connection, transaction, """
                SELECT person_id,CASE WHEN json_valid(payload) THEN json_extract(payload,'$.Name') END
                FROM person_metadata WHERE person_id IN (
                """ + string.Join(',', parameters.Select(item => item.Item1)) + ") ORDER BY updated_ticks DESC;", parameters);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var id = reader.GetInt32(0); var value = actors[id];
                if (string.IsNullOrWhiteSpace(value.Name) && !reader.IsDBNull(1))
                    actors[id] = (value.Time, value.Completed, reader.GetString(1));
            }
        }
        var rows = actors.OrderByDescending(pair => pair.Value.Time).ThenBy(pair => pair.Key)
            .Select(pair => new StatisticsRow(string.IsNullOrWhiteSpace(pair.Value.Name) ? $"Personne {pair.Key}" : pair.Value.Name,
                pair.Value.Time, pair.Value.Completed.Count, total > 0 ? $"{pair.Value.Time / total * 100:0.#}% du temps" : "",
                total > 0 ? pair.Value.Time / total * 100 : 0)).ToArray();
        var completedMedia = measured.Count(item => item.Completed);
        var result = new ActorStatisticsSnapshot(sourceToken, period.Key, actors.Count, rows, completedMedia);
        lock (_actorStatisticsGate)
        {
            _actorStatisticsReports[period.Key] = result;
            if (_actorStatisticsReports.Count > 12) _actorStatisticsReports.Remove(_actorStatisticsReports.Keys.First());
        }
        UiPerformanceTrace.Event("ACTOR_STATS_REFRESH", $"period={period.Key} measured_media={measured.Count} distinct_actors={actors.Count} local_only=true");
        UiPerformanceTrace.Event("ACTOR_STATS_WATCHTIME_UPDATED", $"period={period.Key} measured_ms={total:0}");
        UiPerformanceTrace.Event("ACTOR_STATS_DISTINCT_MEDIA_UPDATED", $"period={period.Key} completed_media={completedMedia}");
        if (previous is not null && completedMedia > previous.CompletedMediaCount)
            UiPerformanceTrace.Event("ACTOR_STATS_MEDIA_ADDED", $"period={period.Key} completed_media_added={completedMedia - previous.CompletedMediaCount}");
        return result;
    }

    private static Dictionary<string, IReadOnlyList<StatisticalActor>> ReadStatisticalActorSources(
        SqliteConnection connection, SqliteTransaction transaction, IEnumerable<string> paths, CancellationToken token)
    {
        var result = new Dictionary<string, IReadOnlyList<StatisticalActor>>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(400))
        {
            var parameters = batch.Select((path, index) => ($"$path{index}", (object)path)).ToArray();
            using var query = StatsCommand(connection, transaction, """
                SELECT file_path,CASE WHEN json_valid(payload) THEN json_extract(payload,'$.Cast') END,
                    (SELECT json_group_array(person_id) FROM media_cast c WHERE c.file_path=m.file_path)
                FROM media_metadata m WHERE file_path IN (
                """ + string.Join(',', parameters.Select(item => item.Item1)) + ");", parameters);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var people = new Dictionary<int, StatisticalActor>();
                if (!reader.IsDBNull(1))
                {
                    try
                    {
                        using var document = JsonDocument.Parse(reader.GetString(1));
                        if (document.RootElement.ValueKind == JsonValueKind.Array)
                            foreach (var person in document.RootElement.EnumerateArray())
                                if (person.ValueKind == JsonValueKind.Object && person.TryGetProperty("TmdbId", out var id) &&
                                    id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var personId) && personId > 0)
                                    people[personId] = new(personId, person.TryGetProperty("Name", out var name) &&
                                        name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "");
                    }
                    catch (JsonException) { /* Isolate malformed payload; persisted relations still work. */ }
                }
                if (!reader.IsDBNull(2))
                    foreach (var personId in JsonSerializer.Deserialize<int[]>(reader.GetString(2)) ?? [])
                        if (personId > 0) people.TryAdd(personId, new(personId, ""));
                result[reader.GetString(0)] = people.Values.ToArray();
            }
        }
        return result;
    }
}
