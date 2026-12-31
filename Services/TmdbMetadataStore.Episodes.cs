using System.IO;
using FusePlayer.Models;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record EpisodeFileReconciliation(IReadOnlyList<string> ChangedPaths,
    IReadOnlyList<TmdbMetadataPathMove> Moves);

public sealed partial class TmdbMetadataStore
{
    private sealed record EpisodeFileEvidence(string MediaId, string Path, MediaFileFingerprint Fingerprint);

    // Runs before metadata snapshots/checkpoints. Only physical ID + sampled
    // content, with a unique source and destination, authorizes an automatic move.
    internal EpisodeFileReconciliation ReconcileEpisodeFiles(MediaLibraryData library,
        IReadOnlyCollection<string> files, CancellationToken token)
    {
        var paths = files.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var pathSet = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool InScope(string path) => (library.Folders ?? []).Any(root =>
            path.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) || (library.Files ?? []).Contains(path, StringComparer.OrdinalIgnoreCase);
        var evidence = new List<EpisodeFileEvidence>();
        using (var connection = FuzeCatalogDatabase.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT e.media_id,e.file_path,f.size,f.created_ticks,f.write_ticks,f.physical_id,f.sample_hash,f.version
                FROM media_entities e JOIN media_file_fingerprints f ON f.media_id=e.media_id
                WHERE f.physical_id<>'' AND f.sample_hash<>'';
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(1);
                if (InScope(path)) evidence.Add(new(reader.GetString(0), path, new(reader.GetInt64(2), reader.GetInt64(3),
                    reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetInt32(7))));
            }
        }
        var missing = evidence.Where(entry => !pathSet.Contains(entry.Path) &&
                LocalEpisodeStructure.TryNumbers(entry.Path, out _, out _) && ConfirmedMissingEpisodePath(entry.Path))
            .GroupBy(entry => entry.Fingerprint.PhysicalId).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        var candidates = new List<(EpisodeFileEvidence Source, string Path, MediaFileFingerprint Fingerprint)>();
        var currentFiles = new List<(string Path, MediaFileFingerprint Fingerprint)>();
        var fingerprints = new Dictionary<string, MediaFileFingerprint>(StringComparer.OrdinalIgnoreCase);
        var evidenceByPath = evidence.ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!LocalEpisodeStructure.TryNumbers(path, out _, out _) ||
                MediaFileFingerprint.Capture(path, false, token) is not { } quick) continue;
            currentFiles.Add((path, quick));
            // Establish the evidence before a future external rename, also
            // when synchronization is performed without an open library UI.
            if (evidenceByPath.GetValueOrDefault(path)?.Fingerprint.MatchesSnapshot(quick) != true &&
                MediaFileFingerprint.Capture(path, true, token) is { } captured) fingerprints[path] = captured;
        }
        if (missing.Count > 0)
        {
            foreach (var group in currentFiles.GroupBy(entry => entry.Fingerprint.PhysicalId).Where(group => group.Count() == 1))
            {
                if (!missing.TryGetValue(group.Key, out var old)) continue;
                var target = group.Single();
                // Do not absorb a second live hard-link or another known file.
                if (evidence.Any(entry => entry.Fingerprint.PhysicalId == group.Key &&
                    !entry.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(entry.Path))) continue;
                var verified = fingerprints.GetValueOrDefault(target.Path) ?? MediaFileFingerprint.Capture(target.Path, true, token);
                if (verified is not null && old.Fingerprint.CertainMatch(verified)) candidates.Add((old, target.Path, verified));
            }
        }
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var moves = new List<TmdbMetadataPathMove>();
        var succeeded = WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                var old = candidate.Source;
                if (!ConfirmedMissingEpisodePath(old.Path) ||
                    MediaFileFingerprint.Capture(candidate.Path, false, token) is not { } actual ||
                    !candidate.Fingerprint.MatchesSnapshot(actual)) continue;
                using var identity = connection.CreateCommand();
                identity.Transaction = transaction;
                identity.CommandText = "SELECT media_id FROM media_entities WHERE file_path=$old";
                identity.Parameters.AddWithValue("$old", old.Path);
                if (!string.Equals(identity.ExecuteScalar() as string, old.MediaId, StringComparison.Ordinal)) continue;
                var source = LoadOneCatalog(connection, transaction, old.Path);
                var destination = LoadOneCatalog(connection, transaction, candidate.Path);
                // Never discard independent preferences, manual edits or a
                // conflicting association at an already populated destination.
                using var protectedTarget = connection.CreateCommand();
                protectedTarget.Transaction = transaction;
                protectedTarget.CommandText = """
                    SELECT EXISTS(SELECT 1 FROM media_entities e WHERE e.file_path=$new AND e.media_id<>$id AND (
                        EXISTS(SELECT 1 FROM media_user_state u WHERE u.media_id=e.media_id) OR
                        EXISTS(SELECT 1 FROM media_progress p WHERE p.media_id=e.media_id OR p.location=$new) OR
                        EXISTS(SELECT 1 FROM playlist_media p WHERE p.media_id=e.media_id OR p.location=$new) OR
                        EXISTS(SELECT 1 FROM movie_versions v WHERE v.version_id=e.media_id)));
                    """;
                protectedTarget.Parameters.AddWithValue("$new", candidate.Path);
                protectedTarget.Parameters.AddWithValue("$id", old.MediaId);
                if (Convert.ToInt64(protectedTarget.ExecuteScalar()) != 0 || destination is { IsManualAssociation: true } ||
                    destination?.UserEditedFields is not (null or TmdbMediaEditedFields.None) ||
                    destination?.SeriesTmdbId is > 0 && source?.SeriesTmdbId is > 0 && destination.SeriesTmdbId != source.SeriesTmdbId)
                {
                    BackgroundSchedulerTrace.Event("EPISODE_RENAME_DEFERRED", $"media_id={old.MediaId} old={old.Path} new={candidate.Path} reason=destination-conflict");
                    continue;
                }
                var knownDestination = evidence.FirstOrDefault(entry => entry.Path.Equals(candidate.Path, StringComparison.OrdinalIgnoreCase));
                if (knownDestination is not null && !knownDestination.Fingerprint.CertainMatch(candidate.Fingerprint)) continue;
                ExecuteEpisodeSql(connection, transaction,
                    "DELETE FROM media_file_fingerprints WHERE media_id<>$id AND media_id IN (SELECT media_id FROM media_entities WHERE file_path=$new);",
                    old.MediaId, old.Path, candidate.Path, candidate.Fingerprint.PhysicalId);
                FuzeCatalogDatabase.MoveMediaId(connection, transaction, old.Path, candidate.Path);
                ExecuteEpisodeSql(connection, transaction, """
                    UPDATE media_progress SET location=$new WHERE media_id=$id OR location=$old;
                    UPDATE playlist_media SET location=$new WHERE media_id=$id OR location=$old;
                    DELETE FROM library_files WHERE file_path=$old AND library_key IN (SELECT library_key FROM library_files WHERE file_path=$new);
                    UPDATE library_files SET file_path=$new WHERE file_path=$old;
                    DELETE FROM library_recent_baseline WHERE file_path=$old AND library_key IN (SELECT library_key FROM library_recent_baseline WHERE file_path=$new);
                    UPDATE library_recent_baseline SET file_path=$new WHERE file_path=$old;
                    UPDATE library_recent_baseline SET media_id=$id WHERE file_path=$new;
                    UPDATE library_indexes SET updated_ticks=$now,files_json='[]' WHERE library_key IN
                        (SELECT library_key FROM library_files WHERE file_path=$new);
                    INSERT INTO catalogue_removed_files(file_path,media_id,confirmed_ticks) VALUES($old,$id,$now)
                        ON CONFLICT(file_path) DO UPDATE SET media_id=excluded.media_id,confirmed_ticks=excluded.confirmed_ticks;
                    """, old.MediaId, old.Path, candidate.Path, candidate.Fingerprint.PhysicalId);
                if (source is not null)
                {
                    var relocated = source.CreateSynchronizationSnapshot();
                    relocated.FilePath = candidate.Path;
                    UpsertCatalog(connection, transaction, [relocated]);
                }
                DeleteCatalogPaths(connection, transaction, [old.Path]);
                MediaFileFingerprint.Store(connection, transaction, old.MediaId, candidate.Fingerprint);
                moves.Add(new(old.Path, candidate.Path));
                changed.Add(candidate.Path);
                BackgroundSchedulerTrace.Event("EPISODE_RENAME_RECONCILED", $"media_id={old.MediaId} old={old.Path} new={candidate.Path} evidence=physical-id-and-sampled-hash old_metadata_removed=true");
            }
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!LocalEpisodeStructure.TryNumbers(path, out var season, out var episode)) continue;
                var current = LoadOneCatalog(connection, transaction, path);
                if (current is null || current.SeasonNumber == season && current.EpisodeNumber == episode) continue;
                var rebound = LocalEpisodeStructure.Rebind(current, season, episode);
                UpsertCatalog(connection, transaction, [rebound]);
                changed.Add(path);
                BackgroundSchedulerTrace.Event("EPISODE_IDENTITY_CHANGED", $"path={path} old=S{current.SeasonNumber:00}E{current.EpisodeNumber:00} new=S{season:00}E{episode:00} old_tmdb={current.TmdbId} series={rebound.SeriesTmdbId} episode_cache_invalidated=true");
            }
            foreach (var pair in fingerprints)
            {
                token.ThrowIfCancellationRequested();
                if (MediaFileFingerprint.Capture(pair.Key, false, token) is not { } actual || !pair.Value.MatchesSnapshot(actual)) continue;
                var mediaId = FuzeCatalogDatabase.EnsureMediaId(connection, transaction, pair.Key);
                MediaFileFingerprint.Store(connection, transaction, mediaId, pair.Value);
                changed.Add(pair.Key);
            }
            if (changed.Count > 0) FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        });
        if (!succeeded) throw new IOException("La réconciliation des identités d’épisodes n’a pas pu être enregistrée.");
        BackgroundSchedulerTrace.Event("EPISODE_RECONCILIATION_SUMMARY", $"files={paths.Length} tracked={evidence.Count} absent_with_evidence={missing.Count} candidates={candidates.Count} moved={moves.Count} changed={changed.Count}");
        return new(changed.ToArray(), moves);
    }

    private static bool ConfirmedMissingEpisodePath(string path)
    {
        // An offline directory, access denied or an I/O error is not a rename.
        if (!Directory.Exists(Path.GetDirectoryName(path))) return false;
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal bool UpdateExactEpisodeDetails(int seriesId, int seasonNumber,
        IReadOnlyDictionary<int, TmdbSeriesEpisodeMetadata> details, IEnumerable<string> files,
        IReadOnlySet<int> resolvedStills)
    {
        return WithMetadataWriteLock(() =>
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var updates = new List<TmdbMediaMetadata>();
            foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var entry = LoadOneCatalog(connection, transaction, path);
                if (entry?.SeriesTmdbId != seriesId || entry.SeasonNumber != seasonNumber || entry.EpisodeNumber is not >= 0) continue;
                // A response from before a rename cannot restore the old tuple.
                if (LocalEpisodeStructure.TryNumbers(path, out var localSeason, out var localEpisode) &&
                    (localSeason != seasonNumber || localEpisode != entry.EpisodeNumber)) continue;
                var hasEpisode = details.TryGetValue(entry.EpisodeNumber.Value, out var episode);
                entry.SourceData = new(entry.SourceData ?? []) { ["Episode"] = SourceData.Verified(hasEpisode) };
                entry.SourceData["EpisodeTitle"] = SourceData.Verified(hasEpisode &&
                    SourceData.HasDescriptiveEpisodeTitle(episode!.Name, entry.EpisodeNumber));
                entry.EpisodeAssociationVersion = 1;
                entry.MediaType = "episode";
                // A missing official episode retains only its series association.
                entry.TmdbId = hasEpisode && episode!.TmdbId > 0 ? episode.TmdbId : seriesId;
                entry.SecondaryText = hasEpisode ? episode!.Name : "";
                if (!entry.UserEditedFields.HasFlag(TmdbMediaEditedFields.Overview))
                    entry.Overview = hasEpisode ? episode!.Overview : "";
                entry.RuntimeMinutes = hasEpisode ? episode!.RuntimeMinutes : null;
                entry.EpisodeAirDate = hasEpisode ? episode!.AirDate : "";
                entry.SourceData["Synopsis"] = SourceData.Verified(hasEpisode && !string.IsNullOrWhiteSpace(episode!.Overview));
                if (!hasEpisode || resolvedStills.Contains(entry.EpisodeNumber.Value))
                {
                    entry.EpisodeStillLocalPath = hasEpisode ? episode!.StillLocalPath : null;
                    entry.EpisodeStillResolved = true;
                    entry.SourceData["EpisodeStill"] = SourceData.Verified(hasEpisode && !string.IsNullOrWhiteSpace(episode!.StillLocalPath));
                }
                else
                {
                    // Download failure is retryable, never a false "unavailable".
                    entry.EpisodeStillLocalPath = null;
                    entry.EpisodeStillResolved = false;
                    entry.SourceData["EpisodeStill"] = new(SourceDataAvailability.Available, DateTime.UtcNow, SynchronizationFailed: true);
                }
                updates.Add(entry);
                BackgroundSchedulerTrace.Event("EPISODE_ASSOCIATION_VERIFIED", $"path={path} series={seriesId} season={seasonNumber} episode={entry.EpisodeNumber} tmdb={entry.TmdbId} available={hasEpisode} still={entry.EpisodeStillLocalPath} still_resolved={entry.EpisodeStillResolved}");
            }
            UpsertCatalog(connection, transaction, updates);
            if (updates.Count > 0) FuzeCatalogDatabase.IncrementRevision(connection, transaction);
            transaction.Commit();
            return true;
        });
    }

    private static void ExecuteEpisodeSql(SqliteConnection connection, SqliteTransaction transaction,
        string sql, string id, string oldPath, string newPath, string physical)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$old", oldPath);
        command.Parameters.AddWithValue("$new", newPath);
        command.Parameters.AddWithValue("$physical", physical);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.ExecuteNonQuery();
    }
}
