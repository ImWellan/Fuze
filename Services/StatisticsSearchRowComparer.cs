using System.Collections;
using System.Globalization;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>Actor match category, then the user's existing typed sort. Never
/// changes the selected column/direction or introduces an alphabetic fallback.</summary>
internal sealed class StatisticsSearchRowComparer : IComparer
{
    private readonly StatisticsSearchFilter _search;
    private readonly string _member;
    private readonly bool _descending;
    private readonly StringComparer _names;
    private readonly Dictionary<StatisticsRow, int> _sourceOrder = new(ReferenceEqualityComparer.Instance);

    internal StatisticsSearchRowComparer(StatisticsSearchFilter search, string member, bool descending,
        CultureInfo culture, IReadOnlyList<StatisticsRow> source)
    {
        _search = search; _member = member; _descending = descending;
        _names = StringComparer.Create(culture, ignoreCase: false);
        for (var index = 0; index < source.Count; index++) _sourceOrder.TryAdd(source[index], index);
    }

    public int Compare(object? x, object? y)
    {
        if (x is not StatisticsRow a || y is not StatisticsRow b) return 0;
        var priority = _search.MatchPriority("actors", a).CompareTo(_search.MatchPriority("actors", b));
        if (priority != 0) return priority;
        var sorted = _descending ? CompareValue(b, a) : CompareValue(a, b);
        return sorted != 0 ? sorted : _sourceOrder.GetValueOrDefault(a).CompareTo(_sourceOrder.GetValueOrDefault(b));
    }

    private int CompareValue(StatisticsRow a, StatisticsRow b) => _member switch
    {
        nameof(StatisticsRow.Milliseconds) => a.Milliseconds.CompareTo(b.Milliseconds),
        nameof(StatisticsRow.Count) => a.Count.CompareTo(b.Count),
        nameof(StatisticsRow.Percentage) => a.Percentage.CompareTo(b.Percentage),
        nameof(StatisticsRow.PeriodStart) => Nullable.Compare(a.PeriodStart, b.PeriodStart),
        _ => _names.Compare(a.Name, b.Name)
    };
}
