using System.Globalization;
using System.IO;
using System.Text.Json;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

public sealed partial class MediaRepository
{
    internal event Action? WatchHistoryChanged;
    private const string WatchAggregateVersion = "2";
    // Resolve a physical version to the repository's authoritative work data.
    private const string StatisticsMediaJoins = """
        FROM media_entities e
        LEFT JOIN movie_versions v ON v.version_id=e.media_id
        LEFT JOIN movie_works w ON w.work_id=v.work_id
        LEFT JOIN media_entities canonical ON canonical.media_id=w.canonical_media_id
        LEFT JOIN media_metadata common ON common.file_path=canonical.file_path AND common.tmdb_id>0
        LEFT JOIN media_metadata own ON own.file_path=e.file_path
        """;
    // Reconstructible completion state, not watched duration or catalogue Vu state.
    private sealed class WatchCompletionState
    {
        public WatchCompletionState() { }
        public long MaximumPosition { get; set; }
        public long CycleMaximumPosition { get; set; }
        public long CyclePlayedMilliseconds { get; set; }
        public string CompletedSessionId { get; set; } = "";
        public bool AwaitingReplay { get; set; }
    }
    private sealed class InvalidWatchAggregateException : Exception { }
    private sealed record StatsMedia(string Id, string Path, TmdbMediaMetadata? Metadata,
        long Position, long Duration, bool Watched, string Library, string LibraryType,
        string WorkId)
    {
        public bool Episode => Metadata?.EpisodeNumber is not null;
        public bool Movie => !Episode && (Metadata?.MediaType == "movie" ||
            (Metadata is null && LibraryType is "movie" or "film" or "films" or "animated-movie" or "documentary"));
        public string Title => string.IsNullOrWhiteSpace(Metadata?.DisplayTitle)
            ? System.IO.Path.GetFileNameWithoutExtension(Path) : Metadata.DisplayTitle;
    }

    private static SqliteCommand StatsCommand(SqliteConnection connection,
        SqliteTransaction transaction, string sql, params (string Key, object Value)[] values)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
        return command;
    }

    internal void RecordWatchIntervals(IReadOnlyList<WatchInterval> intervals, CancellationToken token)
    {
        try { RecordWatchIntervalsCore(intervals, token); }
        catch (InvalidWatchAggregateException)
        {
            InvalidateWatchAggregates();
            // Source intervals still commit while disposable summaries rebuild.
            RecordWatchIntervalsCore(intervals, token);
        }
    }

    private static void InvalidateWatchAggregates()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        FuzeCatalogDatabase.WriteState(connection, transaction, "watch_aggregate_version", "0");
        FuzeCatalogDatabase.WriteState(connection, transaction, "watch_history_epoch", Guid.NewGuid().ToString("N"));
        transaction.Commit();
    }

    internal static void ValidateWatchInterval(WatchInterval source)
    {
        var positionCheckpoint = source.PlayedMilliseconds == 0 &&
            source.FromMilliseconds == source.ToMilliseconds &&
            (source.MaximumPositionMilliseconds > 0 || source.ReachedWatched);
        if (string.IsNullOrWhiteSpace(source.Id) || string.IsNullOrWhiteSpace(source.SessionId) ||
            string.IsNullOrWhiteSpace(source.GroupId) ||
            source.PlayedMilliseconds < 0 || source.EndedTicks < source.StartedTicks ||
            (!positionCheckpoint && (source.PlayedMilliseconds == 0 || source.ToMilliseconds <= source.FromMilliseconds)) ||
            source.FromMilliseconds < 0 || source.ToMilliseconds < 0 || source.DurationMilliseconds < 0 ||
            source.MaximumPositionMilliseconds < 0 ||
            source.StartedTicks <= 0 || source.EndedTicks > DateTime.MaxValue.Ticks ||
            !DateTime.TryParseExact(source.LocalDay, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            throw new InvalidDataException("Intervalle de lecture invalide.");
    }

    internal static string ResolveWatchMediaAlias(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        var visited = new HashSet<string>();
        while (visited.Add(id))
        {
            using var alias = StatsCommand(connection, transaction,
                "SELECT media_id FROM watch_media_aliases WHERE old_media_id=$id;", ("$id", id));
            if (alias.ExecuteScalar() is not string canonical) break;
            id = canonical;
        }
        return id;
    }

    private void RecordWatchIntervalsCore(IReadOnlyList<WatchInterval> intervals, CancellationToken token)
    {
        if (intervals.Count == 0) return;
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var aggregateVersion = StatsCommand(connection, transaction,
            "SELECT value FROM catalog_state WHERE key='watch_aggregate_version';");
        var aggregatesReady = aggregateVersion.ExecuteScalar()?.ToString() == WatchAggregateVersion;
        if (!aggregatesReady)
        {
            using var sourceExists = StatsCommand(connection, transaction, "SELECT 1 FROM watch_intervals LIMIT 1;");
            if (sourceExists.ExecuteScalar() is null)
            {
                using var clear = StatsCommand(connection, transaction,
                    "DELETE FROM watch_daily; DELETE FROM watch_groups; DELETE FROM watch_viewings; DELETE FROM watch_coverage;");
                clear.ExecuteNonQuery();
                FuzeCatalogDatabase.WriteState(connection, transaction, "watch_aggregate_version", WatchAggregateVersion);
                aggregatesReady = true;
            }
        }
        var restoreCutoffs = new Dictionary<string, long>();
        using (var cutoffs = StatsCommand(connection, transaction,
                   "SELECT key,value FROM catalog_state WHERE key LIKE 'watch_history_restore:%';"))
        using (var reader = cutoffs.ExecuteReader())
            while (reader.Read())
                if (long.TryParse(reader.GetString(1), out var cutoff))
                    restoreCutoffs[reader.GetString(0)["watch_history_restore:".Length..]] = cutoff;
        var added = 0;
        using var latestSource = StatsCommand(connection, transaction,
            "SELECT COALESCE(MAX(started_ticks),0) FROM watch_intervals;");
        var latestSourceTicks = Convert.ToInt64(latestSource.ExecuteScalar());
        foreach (var source in intervals.OrderBy(item => item.StartedTicks))
        {
            token.ThrowIfCancellationRequested();
            ValidateWatchInterval(source);
            using var existing = StatsCommand(connection, transaction,
                "SELECT 1 FROM watch_intervals WHERE interval_id=$id;", ("$id", source.Id));
            if (existing.ExecuteScalar() is not null) continue;
            var id = source.MediaId;
            if (string.IsNullOrWhiteSpace(id))
            {
                if (!Path.IsPathFullyQualified(source.Location) ||
                    source.Location.Contains("://", StringComparison.Ordinal)) continue;
                using var identity = StatsCommand(connection, transaction,
                    "SELECT media_id FROM media_entities WHERE file_path=$path;",
                    ("$path", Path.GetFullPath(source.Location)));
                id = identity.ExecuteScalar()?.ToString() ?? "";
                if (id.Length == 0 && !File.Exists(source.Location))
                {
                    UiPerformanceTrace.Event("WATCH_SESSION_UNRESOLVED", "physical_identity_missing=true");
                    continue; // Never invent an identity for a stream or missing file.
                }
                if (id.Length == 0)
                    id = FuzeCatalogDatabase.EnsureMediaId(connection, transaction, source.Location);
            }
            id = ResolveWatchMediaAlias(connection, transaction, id);
            if ((restoreCutoffs.TryGetValue("*", out var globalCutoff) && source.EndedTicks <= globalCutoff) ||
                (restoreCutoffs.TryGetValue(id, out var mediaCutoff) && source.EndedTicks <= mediaCutoff))
                continue; // An explicit restore supersedes uncommitted old checkpoints.
            if (source.StartedTicks < latestSourceTicks && aggregatesReady)
            {
                aggregatesReady = false;
                FuzeCatalogDatabase.WriteState(connection, transaction, "watch_aggregate_version", "0");
                FuzeCatalogDatabase.WriteState(connection, transaction, "watch_history_epoch", Guid.NewGuid().ToString("N"));
            }
            latestSourceTicks = Math.Max(latestSourceTicks, source.StartedTicks);
            var item = source with { MediaId = id };
            using var insert = StatsCommand(connection, transaction, """
                INSERT OR IGNORE INTO watch_intervals(interval_id,session_id,group_id,media_id,
                    started_ticks,ended_ticks,local_day,played_ms,from_ms,to_ms,duration_ms,
                    reached_watched,maximum_position_ms) VALUES(
                    $id,$session,$group,$media,$start,$end,$day,$played,$from,$to,$duration,$watched,$maximum);
                """, ("$id", item.Id), ("$session", item.SessionId), ("$group", item.GroupId),
                ("$media", id), ("$start", item.StartedTicks), ("$end", item.EndedTicks),
                ("$day", item.LocalDay), ("$played", item.PlayedMilliseconds),
                ("$from", item.FromMilliseconds), ("$to", item.ToMilliseconds),
                ("$duration", item.DurationMilliseconds), ("$watched", item.ReachedWatched ? 1 : 0),
                ("$maximum", item.MaximumPositionMilliseconds));
            if (insert.ExecuteNonQuery() == 0) continue;
            if (aggregatesReady) AccumulateWatchInterval(connection, transaction, item);
            added++;
        }
        transaction.Commit();
        if (added > 0)
        {
            UiPerformanceTrace.Event("WATCH_SESSION_RECORDED", $"intervals={added}");
            WatchHistoryChanged?.Invoke();
        }
    }

    private static void AccumulateWatchInterval(SqliteConnection connection,
        SqliteTransaction transaction, WatchInterval item, string tablePrefix = "")
    {
        if (item.PlayedMilliseconds > 0)
        using (var daily = StatsCommand(connection, transaction, $"""
            INSERT INTO {tablePrefix}watch_daily VALUES($day,$media,$played)
            ON CONFLICT(local_day,media_id) DO UPDATE SET played_ms=played_ms+excluded.played_ms;
            INSERT INTO {tablePrefix}watch_groups VALUES($group,$day,$played)
            ON CONFLICT(group_id,local_day) DO UPDATE SET played_ms=played_ms+excluded.played_ms;
            """, ("$day", item.LocalDay), ("$media", item.MediaId),
            ("$played", item.PlayedMilliseconds), ("$group", item.GroupId)))
            daily.ExecuteNonQuery();

        var state = new WatchCompletionState();
        var count = 0;
        using (var read = StatsCommand(connection, transaction,
                   $"SELECT ranges_json,completed_count FROM {tablePrefix}watch_coverage WHERE media_id=$id;",
                   ("$id", item.MediaId)))
        using (var reader = read.ExecuteReader())
            if (reader.Read())
            {
                try
                {
                    state = JsonSerializer.Deserialize<WatchCompletionState>(reader.GetString(0))
                        ?? throw new InvalidWatchAggregateException();
                    count = reader.GetInt32(1);
                    if (count < 0 || state.MaximumPosition < 0 || state.CycleMaximumPosition < 0 ||
                        state.CycleMaximumPosition > state.MaximumPosition || state.CyclePlayedMilliseconds < 0 ||
                        state.CompletedSessionId is null || (count > 0 && state.CompletedSessionId.Length == 0) ||
                        (state.AwaitingReplay && count == 0))
                        throw new InvalidWatchAggregateException();
                }
                catch (JsonException) { throw new InvalidWatchAggregateException(); }
            }
        if (item.DurationMilliseconds > 0)
        {
            // Legacy intervals retain only positions actually observed; an old
            // end-of-file flag must not fabricate either position or watch time.
            var maximum = Math.Clamp(Math.Max(item.MaximumPositionMilliseconds,
                Math.Max(item.FromMilliseconds, item.ToMilliseconds)), 0, item.DurationMilliseconds);
            state.MaximumPosition = Math.Max(state.MaximumPosition, maximum);
            if (state.AwaitingReplay && item.SessionId != state.CompletedSessionId &&
                item.PlayedMilliseconds > 0 &&
                item.FromMilliseconds <= item.DurationMilliseconds * WatchCompletionPolicy.ReplayStartFraction)
            {
                state.AwaitingReplay = false;
                state.CycleMaximumPosition = 0;
                state.CyclePlayedMilliseconds = 0;
            }
            if (!state.AwaitingReplay)
            {
                state.CycleMaximumPosition = Math.Max(state.CycleMaximumPosition, maximum);
                state.CyclePlayedMilliseconds += item.PlayedMilliseconds;
                if (WatchCompletionPolicy.Reached(state.CycleMaximumPosition, item.DurationMilliseconds) &&
                    state.CyclePlayedMilliseconds >= (count == 0 ? 1 : WatchCompletionPolicy.MinimumReplayMilliseconds))
                {
                    count++;
                    using var viewing = StatsCommand(connection, transaction,
                        $"INSERT OR IGNORE INTO {tablePrefix}watch_viewings VALUES($id,$media,$day,$ticks,$ordinal);",
                        ("$id", item.Id), ("$media", item.MediaId), ("$day", item.LocalDay),
                        ("$ticks", item.EndedTicks), ("$ordinal", count));
                    viewing.ExecuteNonQuery();
                    state.AwaitingReplay = true;
                    state.CompletedSessionId = item.SessionId;
                    if (count > 1 && tablePrefix.Length == 0)
                        UiPerformanceTrace.Event("REWATCH_DETECTED", "position_threshold=80;measured_replay=true");
                }
            }
        }
        using var save = StatsCommand(connection, transaction, $"""
            INSERT INTO {tablePrefix}watch_coverage VALUES($id,$ranges,$count)
            ON CONFLICT(media_id) DO UPDATE SET ranges_json=excluded.ranges_json,
                completed_count=excluded.completed_count;
            """, ("$id", item.MediaId), ("$ranges", JsonSerializer.Serialize(state)), ("$count", count));
        save.ExecuteNonQuery();
    }

    private static WatchInterval ReadWatchInterval(SqliteDataReader reader) => new(reader.GetString(0),
        reader.GetString(1), reader.GetString(2), reader.GetString(3), "", reader.GetInt64(4),
        reader.GetInt64(5), reader.GetString(6), reader.GetInt64(7), reader.GetInt64(8),
        reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11) != 0, reader.GetInt64(12));

    private static void EnsureWatchAggregates(SqliteConnection connection,
        CancellationToken token, bool force = false)
    {
        if (!force && FuzeCatalogDatabase.ReadState(connection, "watch_aggregate_version") == WatchAggregateVersion) return;
        UiPerformanceTrace.Event("WATCH_STATS_REBUILD_START");
        string epoch;
        long highWater;
        // Long work owns only a WAL read snapshot and private TEMP tables.
        // The catalogue writer lock is held solely for the final publication.
        using (var preparation = connection.BeginTransaction(deferred: true))
        {
            using (var setup = StatsCommand(connection, preparation, """
                DROP TABLE IF EXISTS temp.build_watch_daily;
                DROP TABLE IF EXISTS temp.build_watch_groups;
                DROP TABLE IF EXISTS temp.build_watch_coverage;
                DROP TABLE IF EXISTS temp.build_watch_viewings;
                CREATE TEMP TABLE build_watch_daily(local_day TEXT,media_id TEXT,played_ms INTEGER,PRIMARY KEY(local_day,media_id));
                CREATE TEMP TABLE build_watch_groups(group_id TEXT,local_day TEXT,played_ms INTEGER,PRIMARY KEY(group_id,local_day));
                CREATE TEMP TABLE build_watch_coverage(media_id TEXT PRIMARY KEY,ranges_json TEXT,completed_count INTEGER);
                CREATE TEMP TABLE build_watch_viewings(viewing_id TEXT PRIMARY KEY,media_id TEXT,local_day TEXT,completed_ticks INTEGER,ordinal INTEGER);
                """)) setup.ExecuteNonQuery();
            using (var state = StatsCommand(connection, preparation,
                       "SELECT COALESCE((SELECT value FROM catalog_state WHERE key='watch_history_epoch'),''),COALESCE(MAX(rowid),0) FROM watch_intervals;"))
            using (var reader = state.ExecuteReader())
            { reader.Read(); epoch = reader.GetString(0); highWater = reader.GetInt64(1); }
            using (var query = StatsCommand(connection, preparation, """
                       SELECT interval_id,session_id,group_id,media_id,started_ticks,ended_ticks,
                              local_day,played_ms,from_ms,to_ms,duration_ms,reached_watched,maximum_position_ms
                       FROM watch_intervals ORDER BY started_ticks,interval_id;
                       """))
            using (var reader = query.ExecuteReader())
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (FuzeBackupService.RestorationInProgress) throw new OperationCanceledException();
                    AccumulateWatchInterval(connection, preparation, ReadWatchInterval(reader), "temp.build_");
                }
            preparation.Commit();
        }
        token.ThrowIfCancellationRequested();
        using (var publish = connection.BeginTransaction())
        {
            using var checkEpoch = StatsCommand(connection, publish,
                "SELECT COALESCE((SELECT value FROM catalog_state WHERE key='watch_history_epoch'),'');");
            if (checkEpoch.ExecuteScalar()?.ToString() != epoch)
                throw new InvalidOperationException("Historique restauré ou fusionné pendant le calcul : relancer les résumés.");
            // Include small checkpoints appended during the read snapshot.
            using (var tail = StatsCommand(connection, publish, """
                       SELECT interval_id,session_id,group_id,media_id,started_ticks,ended_ticks,
                              local_day,played_ms,from_ms,to_ms,duration_ms,reached_watched,maximum_position_ms
                       FROM watch_intervals WHERE rowid>$water ORDER BY started_ticks,interval_id;
                       """, ("$water", highWater)))
            using (var reader = tail.ExecuteReader())
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    AccumulateWatchInterval(connection, publish, ReadWatchInterval(reader), "temp.build_");
                }
            using var apply = StatsCommand(connection, publish, """
                DELETE FROM watch_daily; DELETE FROM watch_groups;
                DELETE FROM watch_coverage; DELETE FROM watch_viewings;
                INSERT INTO watch_daily SELECT * FROM temp.build_watch_daily;
                INSERT INTO watch_groups SELECT * FROM temp.build_watch_groups;
                INSERT INTO watch_coverage SELECT * FROM temp.build_watch_coverage;
                INSERT INTO watch_viewings SELECT * FROM temp.build_watch_viewings;
                DELETE FROM catalog_state WHERE key LIKE 'watch_stats_report:%';
                """);
            apply.ExecuteNonQuery();
            FuzeCatalogDatabase.WriteState(connection, publish, "watch_aggregate_version", WatchAggregateVersion);
            publish.Commit();
        }
        UiPerformanceTrace.Event("WATCH_STATS_REBUILD_COMPLETE");
    }

    internal void RebuildWatchStatistics(CancellationToken token)
    {
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
            EnsureWatchAggregates(connection, token, force: true);
            WatchHistoryChanged?.Invoke();
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("WATCH_STATS_REBUILD_FAILED", error.GetType().Name);
            throw;
        }
    }

    internal WatchStatisticsSnapshot? ReadCachedWatchStatistics(StatisticsPeriod period)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        if (FuzeCatalogDatabase.ReadState(connection, "watch_aggregate_version") != WatchAggregateVersion) return null;
        using var transaction = connection.BeginTransaction(deferred: true);
        try
        {
            using var report = StatsCommand(connection, transaction,
                "SELECT value FROM catalog_state WHERE key=$key;", ("$key", "watch_stats_report:" + period.Key));
            var json = report.ExecuteScalar()?.ToString();
            var snapshot = json is null ? null : JsonSerializer.Deserialize<WatchStatisticsSnapshot>(json);
            return snapshot is not null && snapshot.PeriodKey == period.Key &&
                   snapshot.SourceToken == ReadStatisticsSourceToken(connection, transaction) &&
                   snapshot.DistinctActors >= 0 &&
                   snapshot.TotalMilliseconds >= 0 && snapshot.AllTimeMilliseconds >= 0 &&
                   snapshot.Days is not null && snapshot.Months is not null && snapshot.Years is not null &&
                   snapshot.Genres is not null && snapshot.Actors is not null && snapshot.Directors is not null &&
                   snapshot.Series is not null && snapshot.Libraries is not null && snapshot.MostRewatched is not null
                ? snapshot : null;
        }
        catch (JsonException) { return null; } // disposable accelerator only
    }

    internal WatchStatisticsSnapshot ReadWatchStatistics(StatisticsPeriod period,
        IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        try { return ReadWatchStatisticsCore(period, libraries, token); }
        catch (InvalidWatchAggregateException)
        {
            InvalidateWatchAggregates();
            return ReadWatchStatisticsCore(period, libraries, token);
        }
    }

    private WatchStatisticsSnapshot ReadWatchStatisticsCore(StatisticsPeriod period,
        IReadOnlyList<MediaLibraryData> libraries, CancellationToken token)
    {
        if (FuzeBackupService.RestorationInProgress) throw new OperationCanceledException();
        using var connection = FuzeCatalogDatabase.OpenConnection(isolatedCache: true);
        EnsureWatchAggregates(connection, token);
        using var transaction = connection.BeginTransaction(deferred: true);
        var sourceToken = ReadStatisticsSourceToken(connection, transaction);
        var libraryKeys = libraries.GroupBy(LibraryIndexStore.GetLibraryKey)
            .ToDictionary(group => group.Key, group => group.First());
        var membership = new Dictionary<string, MediaLibraryData>(StringComparer.OrdinalIgnoreCase);
        using (var query = StatsCommand(connection, transaction,
                   "SELECT library_key,file_path FROM library_files ORDER BY library_key,ordinal;"))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (libraryKeys.TryGetValue(reader.GetString(0), out var library))
                    membership.TryAdd(reader.GetString(1), library);
            }
        var media = new Dictionary<string, StatsMedia>();
        var incompleteMetadata = 0;
        using (var query = StatsCommand(connection, transaction, """
                   SELECT e.media_id,e.file_path,
                          CASE WHEN json_valid(COALESCE(common.payload,own.payload))
                          THEN json_extract(COALESCE(common.payload,own.payload),
                              '$.Genres','$.Directors','$.RuntimeMinutes') ELSE NULL END,
                          COALESCE(p.position_ms,0),COALESCE(p.duration_ms,0),COALESCE(p.is_watched,0),
                          COALESCE(v.work_id,e.media_id),COALESCE(common.media_type,own.media_type),
                          COALESCE(common.series_tmdb_id,own.series_tmdb_id),
                          own.season_number,own.episode_number,
                          COALESCE(common.display_title,own.display_title)
                   """ + "\n" + StatisticsMediaJoins + "\n" + """
                   LEFT JOIN (SELECT media_id,MAX(position_ms) position_ms,MAX(duration_ms) duration_ms,
                                     MAX(is_watched) is_watched FROM media_progress GROUP BY media_id) p
                          ON p.media_id=e.media_id
                   ;
                   """))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                TmdbMediaMetadata? metadata = null;
                try
                {
                    if (!reader.IsDBNull(2))
                    {
                        using var properties = JsonDocument.Parse(reader.GetString(2));
                        var values = properties.RootElement;
                        metadata = new TmdbMediaMetadata
                        {
                            Genres = values[0].ValueKind == JsonValueKind.String ? values[0].GetString() ?? "" : "",
                            Directors = values[1].ValueKind == JsonValueKind.String ? values[1].GetString() ?? "" : "",
                            RuntimeMinutes = values[2].ValueKind == JsonValueKind.Number && values[2].TryGetInt32(out var runtime) ? runtime : null,
                            MediaType = reader.IsDBNull(7) ? "" : reader.GetString(7),
                            SeriesTmdbId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                            SeasonNumber = reader.IsDBNull(9) ? null : reader.GetInt32(9),
                            EpisodeNumber = reader.IsDBNull(10) ? null : reader.GetInt32(10),
                            DisplayTitle = reader.IsDBNull(11) ? "" : reader.GetString(11)
                        };
                    }
                }
                catch (JsonException) { }
                if (metadata is null) incompleteMetadata++;
                membership.TryGetValue(reader.GetString(1), out var library);
                var duration = reader.GetInt64(4);
                if (duration <= 0) duration = Math.Max(0, metadata?.RuntimeMinutes ?? 0) * 60_000L;
                var item = new StatsMedia(reader.GetString(0), reader.GetString(1), metadata,
                    reader.GetInt64(3), duration, reader.GetInt64(5) != 0,
                    library?.Name ?? "Hors médiathèque actuelle", library?.Type ?? "", reader.GetString(6));
                media[item.Id] = item;
            }

        var times = new Dictionary<string, long>();
        var days = new List<StatisticsRow>();
        long total = 0, allTime = 0, year = 0, month = 0;
        var today = DateTime.Today;
        var yearDay = new DateTime(today.Year, 1, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var monthDay = new DateTime(today.Year, today.Month, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var todayDay = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using (var query = StatsCommand(connection, transaction, """
                   SELECT media_id,SUM(played_ms) FROM watch_daily
                   WHERE local_day BETWEEN $from AND $through GROUP BY media_id;
                   """, ("$from", period.FromDay), ("$through", period.ThroughDay)))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                var time = reader.GetInt64(1);
                if (time < 0) throw new InvalidWatchAggregateException();
                times[reader.GetString(0)] = time; total += time;
            }
        using (var query = StatsCommand(connection, transaction, """
                   SELECT COALESCE(SUM(played_ms),0),
                          COALESCE(SUM(CASE WHEN local_day BETWEEN $year AND $today THEN played_ms ELSE 0 END),0),
                          COALESCE(SUM(CASE WHEN local_day BETWEEN $month AND $today THEN played_ms ELSE 0 END),0)
                   FROM watch_daily;
                   """, ("$year", yearDay), ("$month", monthDay), ("$today", todayDay)))
        using (var reader = query.ExecuteReader())
            if (reader.Read()) { allTime = reader.GetInt64(0); year = reader.GetInt64(1); month = reader.GetInt64(2); }
        using (var query = StatsCommand(connection, transaction, """
                   SELECT d.local_day,SUM(d.played_ms),COALESCE(v.count,0) FROM watch_daily d
                   LEFT JOIN (SELECT local_day,COUNT(*) count FROM watch_viewings GROUP BY local_day) v
                         ON v.local_day=d.local_day
                   WHERE d.local_day BETWEEN $from AND $through GROUP BY d.local_day ORDER BY d.local_day;
                   """, ("$from", period.FromDay), ("$through", period.ThroughDay)))
        using (var reader = query.ExecuteReader())
            while (reader.Read()) days.Add(new StatisticsRow(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2)));

        var completeViewings = 0; var movieViewings = 0; var rewatches = 0;
        var measuredMovies = new HashSet<string>(); var measuredEpisodes = new HashSet<string>();
        var rewatched = new Dictionary<string, int>();
        using (var query = StatsCommand(connection, transaction, """
                   SELECT media_id,COUNT(*),SUM(CASE WHEN viewing_number>1 THEN 1 ELSE 0 END)
                   FROM (
                       SELECT measured.media_id,measured.local_day,
                           ROW_NUMBER() OVER (
                               PARTITION BY CASE WHEN own.series_tmdb_id>0 AND own.episode_number IS NOT NULL
                                   THEN 'episode:'||own.series_tmdb_id||':'||own.season_number||':'||own.episode_number
                                   ELSE COALESCE(v.work_id,measured.media_id) END
                               ORDER BY measured.completed_ticks,measured.viewing_id) viewing_number
                       FROM watch_viewings measured
                       LEFT JOIN movie_versions v ON v.version_id=measured.media_id
                       LEFT JOIN media_entities e ON e.media_id=measured.media_id
                       LEFT JOIN media_metadata own ON own.file_path=e.file_path
                   ) WHERE local_day BETWEEN $from AND $through GROUP BY media_id;
                   """, ("$from", period.FromDay), ("$through", period.ThroughDay)))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                var id = reader.GetString(0); var count = reader.GetInt32(1); var repeats = reader.GetInt32(2);
                completeViewings += count;
                if (media.TryGetValue(id, out var item))
                {
                    if (item.Movie) { movieViewings += count; measuredMovies.Add(item.WorkId); }
                    if (item.Episode) measuredEpisodes.Add(item.Metadata!.SeriesTmdbId > 0
                        ? $"{item.Metadata.SeriesTmdbId}:{item.Metadata.SeasonNumber}:{item.Metadata.EpisodeNumber}" : item.Id);
                }
                rewatches += repeats;
                if (repeats > 0) rewatched[id] = repeats;
            }
        long longest;
        using (var query = StatsCommand(connection, transaction, """
                   SELECT COALESCE(MAX(ms),0) FROM
                   (SELECT SUM(played_ms) ms FROM watch_groups WHERE local_day BETWEEN $from AND $through GROUP BY group_id);
                   """, ("$from", period.FromDay), ("$through", period.ThroughDay)))
            longest = Convert.ToInt64(query.ExecuteScalar());
        string firstDay;
        using (var query = StatsCommand(connection, transaction, "SELECT COALESCE(MIN(local_day),'') FROM watch_daily;"))
            firstDay = query.ExecuteScalar()?.ToString() ?? "";

        var genres = new Dictionary<string, (double Time, HashSet<string> Media)>(StringComparer.OrdinalIgnoreCase);
        var directors = new Dictionary<string, (double Time, HashSet<string> Media)>(StringComparer.OrdinalIgnoreCase);
        var libraryTotals = new Dictionary<string, (double Time, HashSet<string> Media)>();
        static void Add(Dictionary<string, (double Time, HashSet<string> Media)> target, string key,
            double time, string id)
        {
            if (!target.TryGetValue(key, out var value)) value = (0, []);
            value.Time += time; value.Media.Add(id); target[key] = value;
        }
        static string[] Names(string? value) => (value ?? "").Split(',', StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var (id, time) in times)
        {
            token.ThrowIfCancellationRequested();
            media.TryGetValue(id, out var item);
            var genreNames = Names(item?.Metadata?.Genres);
            if (genreNames.Length == 0) genreNames = ["Genre non renseigné"];
            foreach (var genre in genreNames) Add(genres, genre, time / (double)genreNames.Length, id);
            Add(libraryTotals, item?.Library ?? "Média retiré du catalogue", time, id);
            if (time < WatchSessionRecorder.SignificantViewingMilliseconds) continue;
            foreach (var director in Names(item?.Metadata?.Directors)) Add(directors, director, time, id);
        }
        var actorStatistics = ReadActorWatchStatistics(connection, transaction, period, sourceToken, token);

        var active = media.Values.Where(item => membership.ContainsKey(item.Path)).ToArray();
        var moviesCompleted = active.Where(item => item.Movie && item.Watched).Select(item => item.WorkId).Distinct().Count();
        var episodeGroups = active.Where(item => item.Episode)
            .GroupBy(item => item.Metadata!.SeriesTmdbId > 0
                ? $"{item.Metadata.SeriesTmdbId}:{item.Metadata.SeasonNumber}:{item.Metadata.EpisodeNumber}" : item.Id)
            .Select(group => new { Item = group.First(), Watched = group.Any(item => item.Watched),
                Position = group.Max(item => item.Position), Duration = group.Max(item => item.Duration) }).ToArray();
        var episodesWatched = episodeGroups.Count(item => item.Watched);
        var seriesRows = new List<StatisticsRow>();
        var seriesCompleted = 0;
        double remaining = 0; var unknown = 0;
        foreach (var series in episodeGroups.Where(item => item.Item.Metadata!.SeriesTmdbId > 0)
                     .GroupBy(item => item.Item.Metadata!.SeriesTmdbId))
        {
            var items = series.ToArray();
            var watched = items.Count(item => item.Watched);
            if (watched == items.Length) { seriesCompleted++; continue; }
            if (!items.Any(item => item.Watched || item.Position > 0)) continue;
            // Persisted episode DisplayTitle is "Series — SxxExx".
            var name = System.Text.RegularExpressions.Regex.Replace(items[0].Item.Title,
                @"\s—\sS\d{1,3}E\d{1,4}.*$", "", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            seriesRows.Add(new StatisticsRow(name, 0, watched,
                $"{watched} / {items.Length} épisodes locaux — {watched * 100d / items.Length:0}%",
                watched * 100d / items.Length));
            foreach (var episode in items.Where(item => !item.Watched))
                if (episode.Duration > 0) remaining += Math.Max(0, episode.Duration - episode.Position);
                else unknown++;
        }
        var startedMovies = active.Where(item => item.Movie && !item.Watched && item.Position > 0)
            .GroupBy(item => item.WorkId).Select(group => group.OrderByDescending(item => item.Position).First()).ToArray();
        foreach (var movie in startedMovies)
            if (movie.Duration > 0) remaining += Math.Max(0, movie.Duration - movie.Position);
            else unknown++;
        foreach (var episode in episodeGroups.Where(item => item.Item.Metadata!.SeriesTmdbId is not > 0 &&
                     !item.Watched && item.Position > 0))
            if (episode.Duration > 0) remaining += Math.Max(0, episode.Duration - episode.Position);
            else unknown++;
        var started = startedMovies.Length + episodeGroups.Count(item => !item.Watched && item.Position > 0);
        var otherStarted = active.Count(item => !item.Movie && !item.Episode && !item.Watched && item.Position > 0);
        started += otherStarted;
        foreach (var item in active.Where(item => !item.Movie && !item.Episode && !item.Watched && item.Position > 0))
            if (item.Duration > 0) remaining += Math.Max(0, item.Duration - item.Position);
            else unknown++;

        List<StatisticsRow> Rank(Dictionary<string, (double Time, HashSet<string> Media)> values,
            Func<string, string>? label = null) => values.OrderByDescending(pair => pair.Value.Time)
            .Select(pair => new StatisticsRow(label?.Invoke(pair.Key) ?? pair.Key,
                pair.Value.Time, pair.Value.Media.Count, total > 0 ? $"{pair.Value.Time / total * 100:0.#}% du temps" : "",
                total > 0 ? pair.Value.Time / total * 100 : 0)).ToList();
        List<StatisticsRow> PeriodRows(int length) => days.GroupBy(day => day.Name[..length])
            .Select(group => new StatisticsRow(group.Key, group.Sum(day => day.Milliseconds), group.Sum(day => day.Count))).ToList();
        var result = new WatchStatisticsSnapshot
        {
            CalculatedUtc = DateTime.UtcNow, PeriodKey = period.Key, TotalMilliseconds = total,
            SourceToken = sourceToken, DistinctActors = actorStatistics.DistinctActors,
            AllTimeMilliseconds = allTime, YearMilliseconds = year, MonthMilliseconds = month,
            CompletedMovies = moviesCompleted, WatchedEpisodes = episodesWatched, CompletedSeries = seriesCompleted,
            StartedMedia = started, CompletedViewings = completeViewings, CompletedMovieViewings = movieViewings,
            MeasuredMoviesCompleted = measuredMovies.Count, MeasuredEpisodesCompleted = measuredEpisodes.Count,
            Rewatches = rewatches, LongestMilliseconds = longest, RemainingMilliseconds = remaining,
            UnknownDurations = unknown, IncompleteMetadata = incompleteMetadata + times.Keys.Count(id => !media.ContainsKey(id)), FirstMeasuredDay = firstDay,
            Days = days, Months = PeriodRows(7), Years = PeriodRows(4), Genres = Rank(genres),
            Actors = actorStatistics.Rows.ToList(), Directors = Rank(directors), Libraries = Rank(libraryTotals),
            Series = seriesRows.OrderByDescending(item => item.Percentage).Take(50).ToList(),
            MostRewatched = rewatched.OrderByDescending(pair => pair.Value)
                .Select(pair => new StatisticsRow(media.TryGetValue(pair.Key, out var item) ? item.Title : "Média retiré du catalogue",
                    0, pair.Value, "Revisionnements complets mesurés")).ToList()
        };
        transaction.Commit();
        // The report is an explicitly disposable accelerator, never source history.
        using (var cacheTransaction = connection.BeginTransaction())
        {
            FuzeCatalogDatabase.WriteState(connection, cacheTransaction, "watch_stats_report:" + period.Key,
                JsonSerializer.Serialize(result));
            if (period.From is null && period.Through is null)
            {
                using var previousLongest = StatsCommand(connection, cacheTransaction,
                    "SELECT value FROM catalog_state WHERE key='watch_longest_reported_ms';");
                if (!long.TryParse(previousLongest.ExecuteScalar()?.ToString(), out var oldLongest) || longest > oldLongest)
                {
                    FuzeCatalogDatabase.WriteState(connection, cacheTransaction, "watch_longest_reported_ms", longest.ToString(CultureInfo.InvariantCulture));
                    if (longest > 0) UiPerformanceTrace.Event("LONGEST_SESSION_UPDATED", "local_only=true");
                }
            }
            using var retain = StatsCommand(connection, cacheTransaction, """
                DELETE FROM catalog_state WHERE key LIKE 'watch_stats_report:%' AND key NOT IN
                (SELECT key FROM catalog_state WHERE key LIKE 'watch_stats_report:%' ORDER BY rowid DESC LIMIT 12);
                """);
            retain.ExecuteNonQuery();
            cacheTransaction.Commit();
        }
        UiPerformanceTrace.Event("WATCH_STATS_UPDATED", "local_only=true");
        return result;
    }
}
