using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

/// <summary>Read-only projection of the exact accepted plan, not a second planner.</summary>
internal static class RenameConfirmationDetails
{
    private sealed record Item(string CurrentPath, string FinalPath)
    {
        public string Before => Path.GetFileName(CurrentPath);
        public string After => Path.GetFileName(FinalPath);
        public string Folder => Path.GetDirectoryName(FinalPath) ?? FinalPath;
        public bool SameFolder => string.Equals(Path.GetDirectoryName(CurrentPath), Folder,
            StringComparison.OrdinalIgnoreCase);
        public string Destination => SameFolder ? L("Dossier inchangé") : Folder;
    }

    internal static FrameworkElement Create(IReadOnlyList<MediaRenameRow> accepted)
    {
        var items = accepted.Select(row => new Item(row.CurrentPath, row.ProposedPath)).ToArray();
        var panel = new StackPanel();
        var folders = items.Select(item => item.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var destination = ReadOnlyValue("Destination");
        destination.Text = folders.Length == 1 ? folders[0] :
            LocalizationService.Format("{0} dossiers de destination", folders.Length);
        panel.Children.Add(ValueRow("Destination", destination));

        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true,
            CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false,
            CanUserReorderColumns = false, EnableRowVirtualization = true, EnableColumnVirtualization = true,
            SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.None,
            // A finite viewport preserves recycling inside the outer dialog scroller.
            Height = Math.Min(278, 40 + items.Length * 34d), MinHeight = 74,
            RowHeight = 34, FontSize = 12, Margin = new Thickness(0, 10, 0, 8),
            ItemsSource = items, ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader
        };
        grid.SetResourceReference(FrameworkElement.StyleProperty, "FuseStatisticsDataGrid");
        var cell = new Style(typeof(DataGridCell), (Style)Application.Current.FindResource("FuseStatisticsCell"));
        cell.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultShade003")));
        cell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
        grid.CellStyle = cell;
        AutomationProperties.SetName(grid, L("Renommages à confirmer : avant, résultat et destination"));
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(grid, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Auto);
        AddColumn(grid, "Avant", nameof(Item.Before), nameof(Item.CurrentPath), 1, 160);
        AddColumn(grid, "Résultat", nameof(Item.After), nameof(Item.FinalPath), 1.2, 180);
        AddColumn(grid, "Destination", nameof(Item.Destination), nameof(Item.Folder), 1, 150);
        panel.Children.Add(grid);

        // Full values are also selectable/copiable without relying on hover.
        var source = ReadOnlyValue("Chemin actuel");
        var target = ReadOnlyValue("Chemin final");
        var paths = new StackPanel();
        paths.Children.Add(ValueRow("Chemin actuel", source));
        paths.Children.Add(ValueRow("Chemin final", target));
        var detail = new Expander { Header = L("Chemins complets du fichier sélectionné"), Content = paths };
        detail.SetResourceReference(FrameworkElement.StyleProperty, "FuseExpander");
        panel.Children.Add(detail);
        grid.SelectionChanged += (_, _) =>
        {
            var selected = grid.SelectedItem as Item;
            source.Text = selected?.CurrentPath ?? string.Empty;
            target.Text = selected?.FinalPath ?? string.Empty;
        };
        if (items.Length > 0) grid.SelectedIndex = 0;
        return panel;
    }

    private static void AddColumn(DataGrid grid, string caption, string value, string fullValue,
        double weight, double minWidth)
    {
        var text = new Style(typeof(TextBlock));
        text.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
        text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        text.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        text.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(fullValue)));
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = L(caption), Binding = new Binding(value), ElementStyle = text,
            ClipboardContentBinding = new Binding(fullValue),
            Width = new DataGridLength(weight, DataGridLengthUnitType.Star), MinWidth = minWidth
        });
    }

    private static TextBox ReadOnlyValue(string caption)
    {
        var value = new TextBox
        {
            IsReadOnly = true, Height = 30, MinWidth = 0, FontSize = 12,
            Padding = new Thickness(6, 3, 6, 3), TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        value.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryDialogTextBox");
        AutomationProperties.SetName(value, L(caption));
        return value;
    }

    internal static FrameworkElement ValueRow(string caption, TextBox value, double labelWidth = 112)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = new Label
        {
            Content = L(caption), Target = value, MinWidth = labelWidth,
            VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 0, 12, 0), FontSize = 12
        };
        label.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        var separator = new Border { BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(12, 0, 0, 0), Child = value };
        separator.SetResourceReference(Border.BorderBrushProperty, "BorderDefaultShade003");
        Grid.SetColumn(separator, 1); row.Children.Add(label); row.Children.Add(separator);
        return row;
    }

    private static string L(string text) => LocalizationService.Get(text);
}
