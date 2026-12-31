using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

/// <summary>A read-only before/after view of the approved plan; no new mapping decisions.</summary>
internal static class SeriesOrganizationConfirmationDetails
{
    private sealed record Row(string FolderPath, string FolderLabel, string Result);

    internal static FrameworkElement Create(SeriesOrganizationPlan plan)
    {
        var panel = new StackPanel();
        var regular = plan.Entries.Where(entry => entry.Season > 0).ToArray();
        var seasons = regular.Select(entry => entry.Season).Distinct().Count();
        var episodes = regular.Length;
        var specials = plan.Entries.Length - episodes;
        var totals = new List<string>();
        if (episodes > 0)
        {
            totals.Add(seasons == 1 ? L("1 saison locale") : LocalizationService.Format("{0} saisons locales", seasons));
            totals.Add(episodes == 1 ? L("1 épisode local") : LocalizationService.Format("{0} épisodes locaux", episodes));
        }
        if (specials > 0)
            totals.Add(specials == 1 ? L("1 spécial local") : LocalizationService.Format("{0} spéciaux locaux", specials));
        var summary = new TextBlock
        {
            Text = string.Join(" · ", totals),
            FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        if (totals.Count > 0) panel.Children.Add(summary);

        var rows = plan.Entries.GroupBy(entry => Path.GetDirectoryName(entry.Path) ?? entry.Path, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, NaturalTextComparer.Instance)
            .SelectMany(folder => folder.GroupBy(entry => (entry.Season, entry.SeasonName))
                .OrderBy(group => group.Key.Season)
                .Select(group => new Row(folder.Key, FolderLabel(folder.Key),
                    $"{group.Key.SeasonName} · {EpisodeRange(group.Select(entry => entry.Episode))}")))
            .ToArray();
        if (rows.Length == 0) return panel;

        var table = new DataGrid
        {
            ItemsSource = rows, IsReadOnly = true, AutoGenerateColumns = false,
            CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false,
            CanUserReorderColumns = false, CanUserResizeColumns = false, CanUserResizeRows = false,
            EnableRowVirtualization = true, SelectionMode = DataGridSelectionMode.Single,
            SelectionUnit = DataGridSelectionUnit.FullRow, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.None, MinRowHeight = 36, MaxHeight = 280,
            ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader, Margin = new Thickness(0, 0, 0, 4)
        };
        table.SetResourceReference(FrameworkElement.StyleProperty, "FuseStatisticsDataGrid");
        var cell = new Style(typeof(DataGridCell), (Style)Application.Current.FindResource("FuseStatisticsCell"));
        cell.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultShade003")));
        cell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
        table.CellStyle = cell;
        AutomationProperties.SetName(table, L("Correspondance des dossiers et des épisodes"));
        VirtualizingPanel.SetVirtualizationMode(table, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(table, true);
        ScrollViewer.SetVerticalScrollBarVisibility(table, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(table, ScrollBarVisibility.Disabled);
        AddColumn(table, "Dossier Windows", nameof(Row.FolderLabel), nameof(Row.FolderPath), 1, bold: false);
        AddColumn(table, plan.Options.Reference is null ? "Dans Fuze" : "Dans Fuze (TMDB)", nameof(Row.Result), nameof(Row.Result), 1.8, bold: true);
        panel.Children.Add(table);
        return panel;
    }

    private static string FolderLabel(string path)
    {
        var name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static string EpisodeRange(IEnumerable<int> values)
    {
        var numbers = values.Distinct().Order().ToArray();
        if (numbers.Length == 1) return LocalizationService.Format("Épisode {0}", EpisodeTitleResolver.NumberLabel(numbers[0]));
        var ranges = new List<string>();
        string Number(int value) => Convert.ToString(EpisodeTitleResolver.NumberLabel(value), CultureInfo.CurrentCulture)!;
        for (var first = 0; first < numbers.Length;)
        {
            var last = first;
            while (last + 1 < numbers.Length && numbers[last + 1] - numbers[last] == 1) last++;
            ranges.Add(last == first ? Number(numbers[first]) : $"{Number(numbers[first])}–{Number(numbers[last])}");
            first = last + 1;
        }
        return LocalizationService.Format("Épisodes {0}", string.Join(", ", ranges));
    }

    private static void AddColumn(DataGrid table, string header, string value, string fullValue, double weight, bool bold)
    {
        var text = new Style(typeof(TextBlock));
        text.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        text.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(fullValue)));
        text.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        if (bold) text.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
        table.Columns.Add(new DataGridTextColumn
        {
            Header = L(header), Binding = new Binding(value), ClipboardContentBinding = new Binding(fullValue),
            ElementStyle = text, Width = new DataGridLength(weight, DataGridLengthUnitType.Star)
        });
    }

    private static string L(string key) => LocalizationService.Get(key);
}
