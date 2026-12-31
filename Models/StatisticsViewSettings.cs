namespace FusePlayer.Models;

/// <summary>Local presentation only. Stable IDs are independent of labels and visual indexes.</summary>
public sealed class StatisticsViewSettings
{
    public int Version { get; set; } = 1;
    public string Period { get; set; } = "all";
    public DateTime? From { get; set; }
    public DateTime? Through { get; set; }
    public string EvolutionScale { get; set; } = "month";
    public string SelectedTab { get; set; } = "evolution";
    public Dictionary<string, StatisticsTableSettings> Tables { get; set; } = [];

    public StatisticsViewSettings ValidatedCopy() => new()
    {
        Period = Period is "all" or "year" or "previous-year" or "month" or "last-30" or "custom" ? Period : "all",
        From = From?.Date, Through = Through?.Date,
        EvolutionScale = EvolutionScale is "day" or "month" or "year" ? EvolutionScale : "month",
        SelectedTab = SelectedTab is "evolution" or "genres" or "actors" or "rewatches" or "libraries" ? SelectedTab : "evolution",
        Tables = (Tables ?? []).Where(pair => pair.Value is not null && pair.Key.Length <= 80)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ValidatedCopy(), StringComparer.Ordinal)
    };
}

public sealed class StatisticsTableSettings
{
    public string SortColumn { get; set; } = "";
    public bool Descending { get; set; }
    public Dictionary<string, StatisticsColumnSettings> Columns { get; set; } = [];

    public StatisticsTableSettings ValidatedCopy() => new()
    {
        SortColumn = SortColumn ?? "", Descending = Descending,
        Columns = (Columns ?? []).Where(pair => pair.Value is not null && pair.Key.Length <= 80)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ValidatedCopy(), StringComparer.Ordinal)
    };
}

public sealed class StatisticsColumnSettings
{
    public double Width { get; set; }
    public string WidthUnit { get; set; } = "pixel";
    public int DisplayIndex { get; set; }

    public StatisticsColumnSettings ValidatedCopy() => new()
    {
        Width = Math.Clamp(double.IsFinite(Width) ? Width : 130, .1, 3000),
        WidthUnit = WidthUnit is "pixel" or "star" or "auto" or "cells" or "header" ? WidthUnit : "pixel",
        DisplayIndex = Math.Clamp(DisplayIndex, 0, 100)
    };
}
