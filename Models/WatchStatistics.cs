using System.Globalization;

namespace FusePlayer.Models;

internal sealed record WatchInterval(string Id, string SessionId, string GroupId,
    string MediaId, string Location, long StartedTicks, long EndedTicks,
    string LocalDay, long PlayedMilliseconds, long FromMilliseconds,
    long ToMilliseconds, long DurationMilliseconds, bool ReachedWatched,
    long MaximumPositionMilliseconds = 0);

internal sealed record StatisticsPeriod(DateTime? From, DateTime? Through)
{
    public string FromDay => (From ?? DateTime.MinValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string ThroughDay => (Through ?? DateTime.MaxValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string Key => FromDay + "/" + ThroughDay;
}

internal sealed record StatisticsRow(string Name, double Milliseconds, int Count = 0,
    string Detail = "", double Percentage = 0)
{
    public string Time => WatchStatisticsFormat.Duration(Milliseconds);
    public string CountText => Count.ToString("N0");
    public DateTime? PeriodStart => DateTime.TryParseExact(Name.Length switch
        { 4 => Name + "-01-01", 7 => Name + "-01", _ => Name },
        "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.NoCurrentDateDefault, out var date) ? date : null;
}

internal static class WatchCompletionPolicy
{
    internal const double PositionFraction = .80;
    internal const double ReplayStartFraction = .20;
    internal const long MinimumReplayMilliseconds = 60_000;

    internal static bool Reached(long position, long duration) => duration > 0 &&
        Math.Clamp(position, 0, duration) / (double)duration >= PositionFraction;
}

internal sealed class WatchStatisticsSnapshot
{
    public string SourceToken { get; init; } = "";
    public int DistinctActors { get; init; }
    public DateTime CalculatedUtc { get; init; }
    public string PeriodKey { get; init; } = "";
    public long TotalMilliseconds { get; init; }
    public long YearMilliseconds { get; init; }
    public long MonthMilliseconds { get; init; }
    public long AllTimeMilliseconds { get; init; }
    public int CompletedMovies { get; init; }
    public int WatchedEpisodes { get; init; }
    public int CompletedSeries { get; init; }
    public int StartedMedia { get; init; }
    public int CompletedViewings { get; init; }
    public int CompletedMovieViewings { get; init; }
    public int MeasuredMoviesCompleted { get; init; }
    public int MeasuredEpisodesCompleted { get; init; }
    public int Rewatches { get; init; }
    public long LongestMilliseconds { get; init; }
    public double RemainingMilliseconds { get; init; }
    public int UnknownDurations { get; init; }
    public int IncompleteMetadata { get; init; }
    public string FirstMeasuredDay { get; init; } = "";
    public List<StatisticsRow> Days { get; init; } = [];
    public List<StatisticsRow> Months { get; init; } = [];
    public List<StatisticsRow> Years { get; init; } = [];
    public List<StatisticsRow> Genres { get; init; } = [];
    public List<StatisticsRow> Actors { get; init; } = [];
    public List<StatisticsRow> Directors { get; init; } = [];
    public List<StatisticsRow> Series { get; init; } = [];
    public List<StatisticsRow> Libraries { get; init; } = [];
    public List<StatisticsRow> MostRewatched { get; init; } = [];
}

internal sealed record ActorStatisticsSnapshot(string SourceToken, string PeriodKey,
    int DistinctActors, IReadOnlyList<StatisticsRow> Rows, int CompletedMediaCount);

internal static class WatchStatisticsFormat
{
    public static string Duration(double milliseconds)
    {
        var minutes = Math.Max(0, milliseconds) / 60_000;
        return minutes >= 60 ? $"{(long)(minutes / 60):N0} h {(int)(minutes % 60):00} min"
            : $"{minutes:0.#} min";
    }
}
