using Microsoft.Data.Sqlite;

namespace FusePlayer.Services;

internal sealed record MediaRenameTemplate(string Id, string Name,
    string Pattern);

/// <summary>Named user templates are durable catalog data, included in the
/// normal SQLite backup and portable storage migration.</summary>
internal static class MediaRenameTemplateStore
{
    internal static IReadOnlyList<MediaRenameTemplate> Load()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT template_id,name,pattern FROM rename_templates
            ORDER BY name COLLATE NOCASE;
            """;
        using var reader = command.ExecuteReader();
        var result = new List<MediaRenameTemplate>();
        while (reader.Read())
            result.Add(new MediaRenameTemplate(reader.GetString(0),
                reader.GetString(1), reader.GetString(2)));
        return result;
    }

    internal static MediaRenameTemplate Save(string? id, string name,
        string pattern)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 80)
            throw new ArgumentException("Le nom doit contenir de 1 à 80 caractères.");
        if (MediaRenameService.ValidateTemplate(pattern) is { } templateError)
            throw new ArgumentException(templateError);
        id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO rename_templates(template_id,name,pattern,updated_ticks)
            VALUES($id,$name,$pattern,$ticks)
            ON CONFLICT(template_id) DO UPDATE SET name=excluded.name,
                pattern=excluded.pattern,updated_ticks=excluded.updated_ticks;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$pattern", pattern);
        command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
        try { command.ExecuteNonQuery(); }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException(
                "Un modèle portant déjà ce nom existe.", error);
        }
        return new MediaRenameTemplate(id, name, pattern);
    }

    internal static void Delete(string id)
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM rename_templates WHERE template_id=$id;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}
