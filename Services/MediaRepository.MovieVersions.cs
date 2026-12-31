using System.IO;
using System.Text.Json;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record MovieVersionData(string VersionId, string WorkId,
    string MediaId, string Path, string Label, string Edition, long FileSize,
    long DurationMilliseconds, string TechnicalJson, int Ordinal)
{
    public bool IsAvailable => File.Exists(Path);

    public string DisplayLabel
    {
        get
        {
            MovieVersionTechnicalData? technical = null;
            try { technical = JsonSerializer.Deserialize<MovieVersionTechnicalData>(
                TechnicalJson); }
            catch (JsonException) { /* An old row can still show its label. */ }
            var name = !string.IsNullOrWhiteSpace(Label) ? Label :
                !string.IsNullOrWhiteSpace(Edition) ? Edition :
                System.IO.Path.GetFileNameWithoutExtension(Path);
            if (!string.IsNullOrWhiteSpace(Label) &&
                !string.IsNullOrWhiteSpace(Edition) &&
                !Label.Contains(Edition, StringComparison.OrdinalIgnoreCase))
                name += " — " + Edition;
            var format = technical?.Height >= 2160 ? "4K" :
                technical?.Height >= 1080 ? "1080p" :
                technical?.Height >= 720 ? "720p" : "";
            if (technical?.DolbyVision == true) format += " Dolby Vision";
            else if (technical?.Hdr == true) format += " HDR";
            if (!string.IsNullOrWhiteSpace(format) &&
                !name.Contains(format, StringComparison.OrdinalIgnoreCase))
                name += " — " + format.Trim();
            if (!IsAvailable) name += " — Indisponible";
            if (DurationMilliseconds <= 0) return name;
            var duration = TimeSpan.FromMilliseconds(DurationMilliseconds);
            return $"{name} — {(int)duration.TotalHours} h {duration.Minutes:00}";
        }
    }
}

internal sealed record MovieVersionTechnicalData(int Width, int Height,
    string VideoCodec, bool Hdr, bool DolbyVision,
    IReadOnlyList<string> AudioLanguages,
    IReadOnlyList<string> SubtitleLanguages,
    IReadOnlyList<string> AudioCodecs, long DurationMilliseconds);

internal enum MovieVersionLabelKind { Extended, Alternate, Theatrical, Other }

internal sealed record MovieWorkData(string WorkId, string CanonicalMediaId,
    string DefaultVersionId, string LastVersionId, string PinnedVersionId,
    IReadOnlyList<MovieVersionData> Versions)
{
    public MovieVersionData? Pinned => Versions.FirstOrDefault(version => version.VersionId == PinnedVersionId);
    public MovieVersionData? Preferred => (Pinned is { IsAvailable: true } pinned ? pinned : null) ??
        Versions.FirstOrDefault(version =>
            version.VersionId == LastVersionId && version.IsAvailable) ??
        Versions.FirstOrDefault(version => version.VersionId == DefaultVersionId &&
            version.IsAvailable) ?? Versions.FirstOrDefault(version => version.IsAvailable);
    public MovieVersionData? Canonical => Versions.FirstOrDefault(version =>
        version.VersionId == CanonicalMediaId) ?? Versions.FirstOrDefault();
}

internal sealed class MovieVersionIndex
{
    internal Dictionary<string, MovieWorkData> ByWork { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, MovieWorkData> ByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public sealed partial class MediaRepository
{
    private readonly object _movieVersionGate = new();
    private MovieVersionIndex? _movieVersionIndex;

    internal void InvalidateMovieVersionIndex()
    {
        lock (_movieVersionGate) _movieVersionIndex = null;
    }

    private MovieVersionIndex GetMovieVersionIndex()
    {
        lock (_movieVersionGate)
        {
            if (_movieVersionIndex is not null) return _movieVersionIndex;
            var index = new MovieVersionIndex();
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT w.work_id,w.canonical_media_id,w.default_version_id,
                       w.last_version_id,v.version_id,e.file_path,v.label,
                       v.edition,v.file_size,v.duration_ms,v.technical_json,
                       v.ordinal, COALESCE(p.version_id,
                           CASE WHEN w.default_version_id <> w.canonical_media_id
                                THEN w.default_version_id ELSE '' END)
                FROM movie_works w
                JOIN movie_versions v ON v.work_id=w.work_id
                JOIN media_entities e ON e.media_id=v.version_id
                LEFT JOIN movie_version_pins p ON p.work_id=w.work_id
                ORDER BY w.work_id,v.ordinal,v.version_id;
                """;
            using var reader = command.ExecuteReader();
            var rows = new Dictionary<string, (string Canonical, string Default,
                string Last, string Pinned, List<MovieVersionData> Versions)>(
                    StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                var workId = reader.GetString(0);
                if (!rows.TryGetValue(workId, out var work))
                    work = (reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(12), []);
                work.Versions.Add(new MovieVersionData(reader.GetString(4),
                    workId, reader.GetString(4), reader.GetString(5),
                    reader.GetString(6), reader.GetString(7),reader.GetInt64(8),
                    reader.GetInt64(9), reader.GetString(10), reader.GetInt32(11)));
                rows[workId] = work;
            }
            foreach (var (id, value) in rows)
            {
                var work = new MovieWorkData(id, value.Canonical,
                    value.Default, value.Last, value.Pinned, value.Versions);
                index.ByWork[id] = work;
                foreach (var version in work.Versions)
                    index.ByPath[version.Path] = work;
            }
            _movieVersionIndex = index;
            return index;
        }
    }

    internal MovieWorkData? GetMovieWork(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return GetMovieVersionIndex().ByPath.GetValueOrDefault(path); }
        catch (Exception error) when (error is SqliteException or IOException or
                                      UnauthorizedAccessException)
        {
            Diagnostic?.Invoke("MOVIE_VERSION_READ_FAILED", error.ToString());
            return null;
        }
    }

    internal string GetMoviePresentationPath(string path)
    {
        var work = GetMovieWork(path);
        return work?.Canonical is { IsAvailable: true } canonical
            ? canonical.Path : work?.Preferred?.Path ?? path;
    }

    internal string GetMovieGroupKey(string path) =>
        GetMovieWork(path)?.WorkId is { } workId
            ? "movie:" + workId : "file:" + path;

    internal string ResolvePreferredMovieVersion(string path)
    {
        var work = GetMovieWork(path);
        return work?.Preferred?.Path ?? path;
    }

    internal void RememberMovieVersion(string path)
    {
        var work = GetMovieWork(path);
        var version = work?.Versions.FirstOrDefault(item =>
            string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        if (version is null || work!.LastVersionId == version.VersionId) return;
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE movie_works SET last_version_id=$version,
                    updated_ticks=$ticks WHERE work_id=$work;
                """;
            command.Parameters.AddWithValue("$version", version.VersionId);
            command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
            command.Parameters.AddWithValue("$work", work.WorkId);
            command.ExecuteNonQuery();
            InvalidateMovieVersionIndex();
        }
        catch (Exception error) when (error is SqliteException or IOException)
        {
            UiPerformanceTrace.Event("MOVIE_VERSION_REMEMBER_FAILED",
                $"version={version.VersionId} error={error}");
        }
    }

    internal void UpdateMovieVersionTechnical(string versionId,
        MovieVersionTechnicalData technical)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE movie_versions SET technical_json=$technical,
                duration_ms=CASE WHEN $duration>0 THEN $duration
                                 ELSE duration_ms END,
                updated_ticks=$ticks WHERE version_id=$id;
            """;
        command.Parameters.AddWithValue("$technical",
            JsonSerializer.Serialize(technical));
        command.Parameters.AddWithValue("$duration", technical.DurationMilliseconds);
        command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("$id", versionId);
        if (command.ExecuteNonQuery() != 1) return;
        InvalidateMovieVersionIndex();
        var path = FindPath(versionId) ?? "";
        PublishChange(new MediaRepositoryChange("movie_version_technical",
            versionId, path));
    }

    internal string BuildMovieVersionGroupingPreview(DuplicateGroup group)
    {
        var existing = group.Items.Select(item => GetMovieWork(item.Path))
            .FirstOrDefault(work => work is not null);
        var canonical = existing?.Canonical?.Path ??
            (group.Items.FirstOrDefault(item => item.TmdbId > 0) ??
             group.Items[0]).Path;
        var text = new StringBuilder();
        text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Grouping.SharedWork", Path.GetFileNameWithoutExtension(canonical)));
        text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Grouping.SharedMetadata", canonical));
        var tmdbId = group.Items.FirstOrDefault(item => item.TmdbId > 0)?.TmdbId
            ?? 0;
        text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.TmdbLine",
            tmdbId > 0 ? tmdbId.ToString(LocalizationService.CurrentCulture) : DuplicateDisplay.Missing));
        text.AppendLine();
        foreach (var item in group.Items)
        {
            text.AppendLine("• " + item.Path);
            text.AppendLine("  " + LocalizationService.FormatKey("Library.Duplicates.Grouping.RetainedId", item.MediaId));
            text.AppendLine("  " + LocalizationService.GetKey("Library.Duplicates.Grouping.RetainedPreferences"));
            if (!string.IsNullOrWhiteSpace(item.EditionHint))
                text.AppendLine("  " + LocalizationService.FormatKey("Library.Duplicates.Grouping.DetectedEdition", item.EditionHint));
        }
        text.AppendLine();
        text.AppendLine(LocalizationService.GetKey("Library.Duplicates.Grouping.Policy"));
        return text.ToString();
    }

    internal string GroupMovieVersions(DuplicateGroup group, string backupId)
    {
        if (group.Kind is not (DuplicateKind.SameWork or DuplicateKind.Probable) ||
            group.Items.Count < 2 || group.Items.Any(item =>
                string.IsNullOrWhiteSpace(item.MediaId) ||
                !File.Exists(item.Path) ||
                !string.IsNullOrWhiteSpace(item.MediaType) &&
                !string.Equals(item.MediaType, "movie",
                    StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                "Ce groupe ne contient pas plusieurs versions de film valides.");
        var tmdbIds = group.Items.Select(item => item.TmdbId).Where(id => id > 0)
            .Distinct().ToArray();
        if (tmdbIds.Length > 1)
            throw new InvalidOperationException(
                "Les fichiers portent des associations TMDB différentes.");

        var ids = group.Items.Select(item => item.MediaId).Distinct(
            StringComparer.OrdinalIgnoreCase).ToArray();
        var canonicalId = (group.Items.FirstOrDefault(item => item.TmdbId > 0)
            ?? group.Items[0]).MediaId;
        if (ids.Length != group.Items.Count)
            throw new InvalidOperationException(
                "Un Media ID représente plusieurs fichiers dans ce groupe.");
        var journal = new FuzeOperationJournal();
        var operation = journal.Create("MovieVersionGroup",
            $"Regrouper {ids.Length} versions de {group.Title}", canonicalId,
            before: ids, after: group.Id, resources: group.Items.Select(item =>
                item.Path).ToArray(), undoable: false, backupId: backupId);
        journal.Start(operation.Id);
        var committed = false;
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            // The scan is advisory. Recheck identities and associations inside
            // the write transaction before attaching any file.
            foreach (var item in group.Items)
            {
                using var verify = connection.CreateCommand();
                verify.Transaction = transaction;
                verify.CommandText = """
                    SELECT e.file_path,COALESCE(m.media_type,''),
                           COALESCE(m.tmdb_id,0)
                    FROM media_entities e
                    LEFT JOIN media_metadata m ON m.file_path=e.file_path
                    WHERE e.media_id=$id;
                    """;
                verify.Parameters.AddWithValue("$id", item.MediaId);
                using var reader = verify.ExecuteReader();
                if (!reader.Read() || !string.Equals(reader.GetString(0),
                        item.Path, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrWhiteSpace(reader.GetString(1)) &&
                    !string.Equals(reader.GetString(1), "movie",
                        StringComparison.OrdinalIgnoreCase) ||
                    reader.GetInt32(2) != item.TmdbId)
                    throw new InvalidOperationException(
                        "Un média a changé depuis l’analyse; relancez celle-ci.");
            }
            var previousWorks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                using var read = connection.CreateCommand();
                read.Transaction = transaction;
                read.CommandText =
                    "SELECT work_id FROM movie_versions WHERE version_id=$id;";
                read.Parameters.AddWithValue("$id", id);
                if (read.ExecuteScalar() is string existing)
                    previousWorks.Add(existing);
            }
            if (previousWorks.Count > 1)
                throw new InvalidOperationException(
                    "Des versions appartiennent déjà à plusieurs œuvres; détachez-les d’abord.");
            var workId = previousWorks.FirstOrDefault() ?? Guid.NewGuid().ToString("N");
            if (previousWorks.Count == 0)
            {
                using var create = connection.CreateCommand();
                create.Transaction = transaction;
                create.CommandText = """
                    INSERT INTO movie_works(work_id,canonical_media_id,
                        default_version_id,last_version_id,updated_ticks)
                    VALUES($work,$canonical,$canonical,'',$ticks);
                    """;
                create.Parameters.AddWithValue("$work", workId);
                create.Parameters.AddWithValue("$canonical", canonicalId);
                create.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
                create.ExecuteNonQuery();
            }
            for (var index = 0; index < group.Items.Count; index++)
            {
                var item = group.Items[index];
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT OR IGNORE INTO movie_versions(version_id,work_id,
                        label,edition,file_size,duration_ms,technical_json,
                        ordinal,updated_ticks)
                    VALUES($id,$work,'',$edition,$size,$duration,'{}',
                        $ordinal,$ticks);
                    """;
                insert.Parameters.AddWithValue("$id", item.MediaId);
                insert.Parameters.AddWithValue("$work", workId);
                insert.Parameters.AddWithValue("$edition", item.EditionHint);
                insert.Parameters.AddWithValue("$size", item.Size);
                insert.Parameters.AddWithValue("$duration", item.DurationMilliseconds);
                insert.Parameters.AddWithValue("$ordinal", index);
                insert.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
                insert.ExecuteNonQuery();
            }
            using (var decision = connection.CreateCommand())
            {
                decision.Transaction = transaction;
                decision.CommandText = """
                    INSERT INTO duplicate_decisions(group_key,signature,decision,
                        updated_ticks) VALUES($key,$signature,'version',$ticks)
                    ON CONFLICT(group_key) DO UPDATE SET
                        signature=excluded.signature,decision='version',
                        updated_ticks=excluded.updated_ticks;
                    """;
                decision.Parameters.AddWithValue("$key", group.Id);
                decision.Parameters.AddWithValue("$signature", group.Signature);
                decision.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
                decision.ExecuteNonQuery();
            }
            transaction.Commit();
            committed = true;
            journal.Complete(operation.Id, undoable: false);
            InvalidateMovieVersionIndex();
            PublishChange(new MediaRepositoryChange("movie_versions", canonicalId,
                group.Items[0].Path, Paths: group.Items.Select(item =>
                    item.Path).ToArray()));
            UiPerformanceTrace.Event("DUPLICATE_MARKED_AS_VERSION",
                $"work={workId} versions={ids.Length} operation={operation.Id}");
            _ = PopulateMovieVersionTechnicalDataAsync(group.Items
                .Select(item => (item.MediaId, item.Path)).ToArray());
            return workId;
        }
        catch (Exception error)
        {
            if (committed) journal.RequireRecovery(operation.Id,
                error.ToString());
            else journal.Fail(operation.Id, error);
            throw;
        }
    }

    internal async Task PopulateMovieVersionTechnicalDataAsync(
        IReadOnlyList<(string MediaId, string Path)> items)
    {
        foreach (var item in items)
        {
            try
            {
                var existing = GetMovieWork(item.Path)?.Versions.FirstOrDefault(
                    version => version.VersionId == item.MediaId);
                if (existing is null || existing.TechnicalJson != "{}")
                    continue;
                var technical = await BackgroundTaskScheduler.Shared.ScheduleAsync(
                    "movie.version.probe", BackgroundWorkPriority.Offscreen,
                    BackgroundResource.Disk,
                    token => MediaProbeService.ProbeMovieVersionAsync(
                        item.Path, token),
                    key: "movie.version.probe:" + item.MediaId);
                if (technical is not null)
                    await BackgroundTaskScheduler.Shared.Schedule(
                        "movie.version.persist", BackgroundWorkPriority.Offscreen,
                        BackgroundResource.Sql,
                        _ => UpdateMovieVersionTechnical(item.MediaId, technical),
                        key: "movie.version.persist:" + item.MediaId);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("MOVIE_VERSION_PROBE_FAILED",
                    $"media_id={item.MediaId} error={error}");
            }
        }
    }

    internal bool SetMovieVersionLabel(MovieVersionData target, MovieVersionLabelKind kind, string customLabel)
    {
        var current = GetMovieWork(target.Path);
        if (current is null || current.WorkId != target.WorkId ||
            !current.Versions.Any(item => item.VersionId == target.VersionId &&
                string.Equals(item.Path, target.Path, StringComparison.OrdinalIgnoreCase)))
            return false;
        var edition = kind switch
        {
            MovieVersionLabelKind.Extended => "extended",
            MovieVersionLabelKind.Alternate => "alternate",
            MovieVersionLabelKind.Theatrical => "theatrical",
            MovieVersionLabelKind.Other => null,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var label = kind == MovieVersionLabelKind.Other ? customLabel.Trim() : "";
        if (kind == MovieVersionLabelKind.Other && label.Length == 0)
            throw new ArgumentException("A custom label cannot be empty.", nameof(customLabel));

        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE movie_versions
            SET label=$label, edition=COALESCE($edition,edition), updated_ticks=$ticks
            WHERE version_id=$id AND work_id=$work;
            """;
        command.Parameters.AddWithValue("$label", label);
        // A custom display name does not erase the edition known for the file.
        command.Parameters.AddWithValue("$edition", (object?)edition ?? DBNull.Value);
        command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("$id", target.VersionId);
        command.Parameters.AddWithValue("$work", target.WorkId);
        if (command.ExecuteNonQuery() == 0) return false;
        InvalidateMovieVersionIndex();
        PublishChange(new MediaRepositoryChange("movie_version_label",
            target.MediaId, target.Path));
        return true;
    }

    internal void SetMovieVersionPinned(string path, bool pinned)
    {
        var work = GetMovieWork(path) ?? throw new InvalidOperationException(
            "Aucune œuvre regroupée pour ce fichier.");
        var version = work.Versions.First(item => string.Equals(item.Path,
            path, StringComparison.OrdinalIgnoreCase));
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = pinned
                ? """
                    INSERT INTO movie_version_pins(work_id, version_id)
                    SELECT work_id, version_id FROM movie_versions WHERE work_id=$work AND version_id=$id
                    ON CONFLICT(work_id) DO UPDATE SET version_id=excluded.version_id;
                    """
                : "DELETE FROM movie_version_pins WHERE work_id=$work AND version_id=$id;";
            command.Parameters.AddWithValue("$id", version.VersionId);
            command.Parameters.AddWithValue("$work", work.WorkId);
            if (pinned && command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException(LocalizationService.GetKey("MediaDetail.MovieVersions.PinFailed"));
            if (!pinned) command.ExecuteNonQuery();
        }
        // Clear the old implicit preference so unpinning also works for
        // versions made preferred before the explicit pin was introduced.
        using (var legacy = connection.CreateCommand())
        {
            legacy.Transaction = transaction;
            legacy.CommandText = """
                UPDATE movie_works SET default_version_id=canonical_media_id,updated_ticks=$ticks
                WHERE work_id=$work;
                """;
            legacy.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
            legacy.Parameters.AddWithValue("$work", work.WorkId);
            legacy.ExecuteNonQuery();
        }
        transaction.Commit();
        InvalidateMovieVersionIndex();
        PublishChange(new MediaRepositoryChange("movie_version_default",
            version.MediaId, path));
    }

    internal void DetachMovieVersion(string path, string backupId)
    {
        var work = GetMovieWork(path) ?? throw new InvalidOperationException(
            "Aucune œuvre regroupée pour ce fichier.");
        var version = work.Versions.First(item => string.Equals(item.Path,
            path, StringComparison.OrdinalIgnoreCase));
        var journal = new FuzeOperationJournal();
        var operation = journal.Create("MovieVersionDetach",
            $"Détacher {version.DisplayLabel}", version.MediaId,
            before: work.WorkId, after: version.VersionId,
            resources: work.Versions.Select(item => item.Path).ToArray(),
            undoable: false, backupId: backupId);
        journal.Start(operation.Id);
        var committed = false;
        try
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var transaction = connection.BeginTransaction();
            using (var remove = connection.CreateCommand())
            {
                remove.Transaction = transaction;
                remove.CommandText = """
                    DELETE FROM movie_versions
                    WHERE version_id=$version AND work_id=$work;
                    """;
                remove.Parameters.AddWithValue("$version", version.VersionId);
                remove.Parameters.AddWithValue("$work", work.WorkId);
                if (remove.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException(
                        "Le rattachement a changé; rouvrez la fiche.");
            }
            var remaining = work.Versions.Where(item =>
                item.VersionId != version.VersionId).ToArray();
            if (remaining.Length == 0)
            {
                using var deleteWork = connection.CreateCommand();
                deleteWork.Transaction = transaction;
                deleteWork.CommandText =
                    "DELETE FROM movie_works WHERE work_id=$work;";
                deleteWork.Parameters.AddWithValue("$work", work.WorkId);
                deleteWork.ExecuteNonQuery();
            }
            else
            {
                var canonical = remaining.FirstOrDefault(item =>
                    item.VersionId == work.CanonicalMediaId) ?? remaining[0];
                var preferredDefault = remaining.FirstOrDefault(item =>
                    item.VersionId == work.DefaultVersionId) ?? canonical;
                var last = remaining.FirstOrDefault(item =>
                    item.VersionId == work.LastVersionId)?.VersionId ?? "";
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE movie_works SET canonical_media_id=$canonical,
                        default_version_id=$default,last_version_id=$last,
                        updated_ticks=$ticks WHERE work_id=$work;
                    """;
                update.Parameters.AddWithValue("$canonical", canonical.VersionId);
                update.Parameters.AddWithValue("$default", preferredDefault.VersionId);
                update.Parameters.AddWithValue("$last", last);
                update.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
                update.Parameters.AddWithValue("$work", work.WorkId);
                update.ExecuteNonQuery();
            }
            transaction.Commit();
            committed = true;
            journal.Complete(operation.Id, undoable: false);
            InvalidateMovieVersionIndex();
            PublishChange(new MediaRepositoryChange("movie_versions",
                version.MediaId, version.Path,
                Paths: work.Versions.Select(item => item.Path).ToArray()));
        }
        catch (Exception error)
        {
            if (committed) journal.RequireRecovery(operation.Id,
                error.ToString());
            else journal.Fail(operation.Id, error);
            throw;
        }
    }
}
