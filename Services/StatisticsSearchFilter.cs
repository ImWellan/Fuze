using System.Globalization;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Transient presentation filter over already computed statistics.
/// Never changes a snapshot, metric or selected sort preference.</summary>
internal sealed class StatisticsSearchFilter
{
    private sealed record SearchText(string[] Words);
    private readonly Dictionary<string, Dictionary<string, SearchText>> _documents = [];
    private readonly Dictionary<string, string> _documentCultures = [];
    private string[] _terms = [];
    internal string ActiveTable { get; private set; } = "";
    internal string Query { get; private set; } = "";
    internal bool HasQuery => _terms.Length > 0;

    internal void SelectTable(string table, bool clearQuery)
    {
        ActiveTable = table;
        if (clearQuery) SetQuery("");
    }

    internal void SetQuery(string query)
    {
        Query = query;
        _terms = SearchTokens.From(query);
    }

    internal void PrepareRows(string table, IReadOnlyList<StatisticsRow> rows, CultureInfo culture)
    {
        // Reuse names when only times/counts changed. Drop removed names and
        // rebuild localized periods only when their name or locale changed.
        var previous = _documentCultures.GetValueOrDefault(table) == culture.Name
            ? _documents.GetValueOrDefault(table) : null;
        var next = new Dictionary<string, SearchText>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (next.ContainsKey(row.Name)) continue;
            next[row.Name] = previous is not null && previous.TryGetValue(row.Name, out var text)
                ? text : Document(table, row.Name, culture);
        }
        _documents[table] = next;
        _documentCultures[table] = culture.Name;
    }

    internal bool Matches(string table, StatisticsRow row)
    {
        if (!HasQuery || table != ActiveTable) return true;
        return MatchPriority(table, row) < int.MaxValue;
    }

    internal int MatchPriority(string table, StatisticsRow row)
    {
        if (!HasQuery || table != ActiveTable) return 0;
        if (!_documents.TryGetValue(table, out var names) || !names.TryGetValue(row.Name, out var text)) return int.MaxValue;
        return SearchTokens.MatchStart(text.Words, _terms) switch { 0 => 0, > 0 => 1, _ => int.MaxValue };
    }

    private static SearchText Document(string table, string name, CultureInfo culture)
    {
        var source = name;
        if (table.StartsWith("evolution.", StringComparison.Ordinal) && new StatisticsRow(name, 0).PeriodStart is { } date)
        {
            // Preserve the actual scale: an annual row is not a January/day row.
            var formats = table switch
            {
                "evolution.year" => new[] { "yyyy" },
                "evolution.month" => ["yyyy-MM", "MM/yyyy", "MMMM yyyy", "MMM yyyy"],
                _ => ["yyyy-MM-dd", "d", "D", "dd MMMM yyyy", "dd MMM yyyy"]
            };
            source += " " + string.Join(' ', formats.SelectMany(format => new[]
            { date.ToString(format, culture), date.ToString(format, CultureInfo.InvariantCulture) }));
        }
        return new(SearchTokens.From(source));
    }
}
