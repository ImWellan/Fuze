using Microsoft.Data.Sqlite;
using System.Text;

namespace FusePlayer.Services;

internal sealed record DuplicateDecision(string GroupKey, string Signature,
    string Decision);

public sealed partial class MediaRepository
{
    internal IReadOnlyDictionary<string, DuplicateDecision> LoadDuplicateDecisions()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_key,signature,decision FROM duplicate_decisions;";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, DuplicateDecision>(
            StringComparer.Ordinal);
        while (reader.Read())
        {
            var item = new DuplicateDecision(reader.GetString(0),
                reader.GetString(1), reader.GetString(2));
            result[item.GroupKey] = item;
        }
        return result;
    }

    internal bool SaveDuplicateDecision(string groupKey, string signature,
        string decision)
    {
        if (decision is not ("version" or "edition") ||
            string.IsNullOrWhiteSpace(groupKey) ||
            string.IsNullOrWhiteSpace(signature)) return false;
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO duplicate_decisions(group_key,signature,decision,
                updated_ticks) VALUES($key,$signature,$decision,$ticks)
            ON CONFLICT(group_key) DO UPDATE SET
                signature=excluded.signature,decision=excluded.decision,
                updated_ticks=excluded.updated_ticks;
            """;
        command.Parameters.AddWithValue("$key", groupKey);
        command.Parameters.AddWithValue("$signature", signature);
        command.Parameters.AddWithValue("$decision", decision);
        command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
        if (command.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        PublishChange(new MediaRepositoryChange("duplicate_decision", "",
            groupKey));
        return true;
    }

    internal bool ClearDuplicateDecision(string groupKey, string signature)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM duplicate_decisions
            WHERE group_key=$key AND signature=$signature;
            """;
        command.Parameters.AddWithValue("$key", groupKey);
        command.Parameters.AddWithValue("$signature", signature);
        if (command.ExecuteNonQuery() != 1) return false;
        PublishChange(new MediaRepositoryChange("duplicate_decision", "",
            groupKey));
        return true;
    }

    internal string BuildDuplicateMergePreview(DuplicateGroup group)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        var text = new StringBuilder();
        text.AppendLine(LocalizationService.GetKey("Library.Duplicates.Compare.ReadOnly"));
        text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.KindLine", DuplicateDisplay.Kind(group.Kind)));
        text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.ConfidenceLine", DuplicateDisplay.Confidence(group.Confidence)));
        text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.EvidenceLine", group.Evidence));
        foreach (var item in group.Items)
        {
            text.AppendLine();
            text.AppendLine(item.Summary);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                  (SELECT COUNT(*) FROM media_metadata WHERE file_path=$path),
                  (SELECT COALESCE(poster_path,'') FROM media_metadata
                   WHERE file_path=$path LIMIT 1),
                  (SELECT COALESCE(backdrop_path,'') FROM media_metadata
                   WHERE file_path=$path LIMIT 1),
                  (SELECT COUNT(*) FROM media_cast WHERE file_path=$path),
                  (SELECT COUNT(DISTINCT playlist_id) FROM playlist_media
                   WHERE media_id=$id),
                  (SELECT COALESCE(MAX(position_ms),0) FROM media_progress
                   WHERE media_id=$id),
                  (SELECT COALESCE(MAX(is_watched),0) FROM media_progress
                   WHERE media_id=$id),
                  (SELECT COALESCE(MIN(added_ticks),0)
                   FROM library_recent_baseline WHERE media_id=$id),
                  (SELECT COALESCE(MAX(watchlist),0) FROM media_user_state
                   WHERE media_id=$id),
                  (SELECT COALESCE(MAX(hidden),0) FROM media_user_state
                   WHERE media_id=$id);
                """;
            command.Parameters.AddWithValue("$path", item.Path);
            command.Parameters.AddWithValue("$id", item.MediaId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) continue;
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.LocalRecord", DuplicateDisplay.YesNo(reader.GetInt64(0) > 0)));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Poster", reader.GetString(1)));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Backdrop", reader.GetString(2)));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Cast", reader.GetInt64(3)));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Playlists", reader.GetInt64(4)));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Progress", reader.GetInt64(5) / 60000d));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Watched", DuplicateDisplay.YesNo(reader.GetInt64(6) != 0)));
            var addedTicks = reader.GetInt64(7);
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.Added",
                (addedTicks > 0 && addedTicks <= DateTime.MaxValue.Ticks
                    ? new DateTime(addedTicks, DateTimeKind.Utc)
                        .ToLocalTime().ToString("g", LocalizationService.CurrentCulture)
                    : DuplicateDisplay.Unknown)));
            text.AppendLine(LocalizationService.FormatKey("Library.Duplicates.Compare.WatchlistAndHidden",
                DuplicateDisplay.YesNo(reader.GetInt64(8) != 0), DuplicateDisplay.YesNo(reader.GetInt64(9) != 0)));
        }
        text.AppendLine();
        text.AppendLine(LocalizationService.GetKey("Library.Duplicates.Compare.MergePolicy"));
        return text.ToString();
    }
}
