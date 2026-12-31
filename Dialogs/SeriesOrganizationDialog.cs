using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed class SeriesOrganizationDialog : Window
{
    private sealed class FolderRow(SeriesOrganizationFolder folder)
    {
        public string Key { get; } = folder.Key;
        public string Folder { get; } = folder.Path;
        public int Files { get; } = folder.Count;
        public string Season { get; set; } = folder.Season.ToString(System.Globalization.CultureInfo.CurrentCulture);
        public string Name { get; set; } = folder.Name;
    }
    private readonly FolderRow[] _rows;
    internal SeriesOrganizationOptions Options { get; private set; }

    internal SeriesOrganizationDialog(SeriesOrganizationPlan plan)
    {
        Title = L("Vérifier l’adaptation"); Width = 900; Height = 540; MinWidth = 600; MinHeight = 360;
        Options = plan.Options;
        _rows = plan.Folders.Select(folder => new FolderRow(folder)).ToArray();
        SecondaryWindowService.SetAdaptiveContent(this, true);
        var shell = new Grid { Margin = new Thickness(16) };
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition());
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SecondaryWindowFrame.Attach(this, shell);
        var hint = new TextBlock { Text = L("Chaque dossier devient une saison dans Fuze. Donnez le même numéro et le même nom pour réunir plusieurs dossiers. Aucun fichier ne sera déplacé."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary"); shell.Children.Add(hint);
        var table = new DataGrid { ItemsSource = _rows, AutoGenerateColumns = false,
            CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false,
            EnableRowVirtualization = true, SelectionMode = DataGridSelectionMode.Single };
        table.SetResourceReference(StyleProperty, "FuseStatisticsDataGrid");
        VirtualizingPanel.SetVirtualizationMode(table, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(table, true);
        table.Columns.Add(new DataGridTextColumn { Header = L("Dossier actuel"), Binding = new Binding(nameof(FolderRow.Folder)), IsReadOnly = true,
            Width = new DataGridLength(2, DataGridLengthUnitType.Star), MinWidth = 180 });
        table.Columns.Add(new DataGridTextColumn { Header = L("Épisodes"), Binding = new Binding(nameof(FolderRow.Files)), IsReadOnly = true, Width = 70 });
        table.Columns.Add(new DataGridTextColumn { Header = L("Saison dans Fuze"), Binding = new Binding(nameof(FolderRow.Season)), Width = 110 });
        table.Columns.Add(new DataGridTextColumn { Header = L("Nom dans Fuze"), Binding = new Binding(nameof(FolderRow.Name)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 150 });
        foreach (var column in table.Columns.OfType<DataGridTextColumn>())
            column.EditingElementStyle = (Style)FindResource("SecondaryDialogTextBox");
        var folderText = new Style(typeof(TextBlock));
        folderText.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        folderText.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(FolderRow.Folder))));
        ((DataGridTextColumn)table.Columns[0]).ElementStyle = folderText;
        Grid.SetRow(table, 1); shell.Children.Add(table);
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 390 };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(actions, Dock.Right); footer.Children.Add(actions); footer.Children.Add(message);
        Button Action(string label)
        {
            var button = new Button { Content = L(label), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 0, 0, 0) };
            button.SetResourceReference(StyleProperty, "FuseButton"); actions.Children.Add(button); return button;
        }
        var cancel = Action("Annuler"); cancel.IsCancel = true;
        cancel.Click += (_, _) => DialogResult = false;
        var apply = Action("Appliquer l’adaptation");
        apply.SetResourceReference(StyleProperty, "FuseAccentButton");
        apply.Click += (_, _) =>
        {
            if (!table.CommitEdit(DataGridEditingUnit.Cell, true) || !table.CommitEdit(DataGridEditingUnit.Row, true)) return;
            var rules = new Dictionary<string, SeriesOrganizationRule>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _rows)
            {
                if (!int.TryParse(row.Season, out var number) || number is < 0 or > 9999 || string.IsNullOrWhiteSpace(row.Name) || row.Name.Length > 120)
                { message.Text = L("Numéro ou nom de saison invalide."); return; }
                rules[row.Key] = new(number, row.Name.Trim());
            }
            if (rules.GroupBy(pair => pair.Value.Season).Any(group => group.Select(pair => pair.Value.Name)
                .Distinct(StringComparer.CurrentCultureIgnoreCase).Count() > 1))
            { message.Text = L("Les dossiers regroupés dans une saison doivent utiliser le même nom de saison."); return; }
            if (rules.Any(pair => pair.Key.EndsWith("\n#specials", StringComparison.Ordinal) && pair.Value.Season != 0))
            { message.Text = L("Les épisodes spéciaux doivent rester dans la saison 0."); return; }
            Options = plan.Options with { Folders = rules };
            DialogResult = true;
        };
        Grid.SetRow(footer, 2); shell.Children.Add(footer);
    }
    private static string L(string text) => LocalizationService.Get(text);
}
