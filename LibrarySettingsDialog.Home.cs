using System.Globalization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Models;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private List<HomeSectionSettings> _editedHomeSections = [];
    private IReadOnlyList<(string Key, string Name)> _homeEditorLibraries = [];
    private IReadOnlyList<CustomPlaylistData> _homeEditorPlaylists = [];
    private readonly HashSet<string> _expandedHomeSections = new(StringComparer.Ordinal);
    private readonly ObservableCollection<Border> _homeEditorRows = [];
    private ReorderListDragController<Border>? _homeReorder;
    private readonly Dictionary<StackPanel, SettingDependencies> _homeDetailDependencies = [];

    public IReadOnlyList<HomeSectionSettings> HomeSections =>
        HomeSectionSettingsCatalog.Normalize(_editedHomeSections);

    private void InitializeHomeSectionsEditor(IReadOnlyList<HomeSectionSettings> sections,
        IReadOnlyList<(string Key, string Name)> libraries,
        IReadOnlyList<CustomPlaylistData> playlists)
    {
        _editedHomeSections = HomeSectionSettingsCatalog.Normalize(sections);
        _homeEditorLibraries = libraries;
        _homeEditorPlaylists = playlists;
        RebuildHomeSectionsEditor();
        Closed += (_, _) => { _homeReorder?.Dispose(); DisposeHomeDetailDependencies(); };
    }

    private void RebuildHomeSectionsEditor()
    {
        DisposeHomeDetailDependencies();
        HomeSectionsEditorPanel.Children.Clear();
        _homeReorder?.Dispose();
        _homeEditorRows.Clear();
        var list = new FuseReorderList { ItemsSource = _homeEditorRows };
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        HomeSectionsEditorPanel.Children.Add(list);
        foreach (var section in _editedHomeSections)
        {
            var row = new Border
            {
                Padding = new Thickness(4), Tag = section.Id
            };
            row.SetResourceReference(Border.CornerRadiusProperty, "ControlCornerRadius");
            var contents = new StackPanel();
            row.Child = contents;
            var header = new Grid { MinHeight = 32 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var grip = new FuseReorderHandle();
            header.Children.Add(grip);
            var enabled = new CheckBox
            {
                IsChecked = section.Enabled, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 14, 0),
                ToolTip = LocalizationService.Get("Afficher cette section"),
                Style = TryFindResource("FuseSettingsToggle") as Style
            };
            enabled.Checked += (_, _) => section.Enabled = true;
            enabled.Unchecked += (_, _) => section.Enabled = false;
            Grid.SetColumn(enabled, 2);
            header.Children.Add(enabled);
            var title = new TextBlock
            {
                Text = LocalizationService.Get(HomeSectionSettingsCatalog.Title(section.Id)),
                FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            Grid.SetColumn(title, 1);
            header.Children.Add(title);
            var expand = new Button
            {
                Content = LocalizationService.Get(_expandedHomeSections.Contains(section.Id) ? "Réduire" : "Paramètres"),
                Padding = new Thickness(8, 4, 8, 4),
                Style = TryFindResource("FuseSettingsButton") as Style
            };
            expand.Click += (_, _) =>
            {
                if (!_expandedHomeSections.Add(section.Id))
                    _expandedHomeSections.Remove(section.Id);
                if (contents.Children.Count > 1)
                {
                    if (contents.Children[1] is StackPanel previous && _homeDetailDependencies.Remove(previous, out var rules)) rules.Dispose();
                    contents.Children.RemoveAt(1);
                }
                if (_expandedHomeSections.Contains(section.Id)) BuildHomeSectionDetails(contents, section, enabled);
                expand.Content = LocalizationService.Get(_expandedHomeSections.Contains(section.Id) ? "Réduire" : "Paramètres");
            };
            Grid.SetColumn(expand, 3);
            header.Children.Add(expand);
            contents.Children.Add(header);
            if (_expandedHomeSections.Contains(section.Id))
                BuildHomeSectionDetails(contents, section, enabled);
            _homeEditorRows.Add(row);
        }
        _homeReorder = new ReorderListDragController<Border>(this, list, _homeEditorRows, () =>
        {
            var byId = _editedHomeSections.ToDictionary(section => section.Id);
            _editedHomeSections = _homeEditorRows.Select(row => byId[(string)row.Tag]).ToList();
            NotifyInterfaceOrderChanged();
        });
    }

    private void DisposeHomeDetailDependencies()
    {
        foreach (var rules in _homeDetailDependencies.Values) rules.Dispose();
        _homeDetailDependencies.Clear();
    }

    private void BuildHomeSectionDetails(StackPanel host, HomeSectionSettings section, CheckBox enabled)
    {
        var details = new StackPanel { Margin = new Thickness(28, 10, 0, 2) };
        host.Children.Add(details);
        var dependencies = new SettingDependencies();
        _homeDetailDependencies[details] = dependencies;
        dependencies.Add(details, () => section.Enabled, enabled);
        var count = new TextBox
        {
            Style = TryFindResource("FuseSettingsNumberBox") as Style,
            HorizontalAlignment = HorizontalAlignment.Left,
            Text = section.MaxItems.ToString(CultureInfo.InvariantCulture),
        };
        count.TextChanged += (_, _) =>
        {
            if (int.TryParse(count.Text, out var number))
                section.MaxItems = Math.Clamp(number, 1,
                    HomeSectionSettingsCatalog.MaxAllowedItems);
        };
        AddHomeEditorRow(details, "Nombre maximal de cartes", count);
        AddHomeEditorRow(details, "Taille des cartes", HomeEditorCombo(
            ["Petite", "Normale", "Grande"], section.CardSize,
            value => section.CardSize = value));
        if (section.Id is not ("NextEpisodes" or "SeriesStarted" or "Playlist"))
            AddHomeEditorRow(details, "Contenu", HomeEditorCombo(
                ["Both", "Films", "Séries"], section.ContentType,
                value => section.ContentType = value,
                value => value == "Both" ? "Films et séries" : value));

        var libraryBox = new StackPanel();
        var all = new CheckBox
        {
            Content = "Toutes les médiathèques",
            IsChecked = section.LibraryKeys.Count == 0,
            Style = TryFindResource("FuseSettingsToggle") as Style
        };
        libraryBox.Children.Add(all);
        var specific = new StackPanel { Margin = new Thickness(14, 3, 0, 0) };
        var selection = section.LibraryKeys.Count > 0 ? section.LibraryKeys : section.SpecificLibraryKeys;
        if (selection.Count == 0) selection = _homeEditorLibraries.Select(library => library.Key).ToList();
        section.SpecificLibraryKeys = [.. selection];
        foreach (var library in _homeEditorLibraries)
        {
            var choice = new CheckBox
            {
                Content = library.Name, Tag = library.Key,
                IsChecked = section.SpecificLibraryKeys.Contains(library.Key,
                    StringComparer.OrdinalIgnoreCase),
                Style = TryFindResource("FuseSettingsToggle") as Style
            };
            LocalizationService.SetPreserveUserText(choice, true);
            choice.Checked += (_, _) =>
            {
                if (!section.SpecificLibraryKeys.Contains(library.Key, StringComparer.OrdinalIgnoreCase))
                    section.SpecificLibraryKeys.Add(library.Key);
                if (all.IsChecked == true) return;
                if (!section.LibraryKeys.Contains(library.Key,
                        StringComparer.OrdinalIgnoreCase))
                    section.LibraryKeys.Add(library.Key);
            };
            choice.Unchecked += (_, _) =>
            {
                section.SpecificLibraryKeys.RemoveAll(key => string.Equals(key, library.Key, StringComparison.OrdinalIgnoreCase));
                if (all.IsChecked == true) return;
                section.LibraryKeys.RemoveAll(key => string.Equals(key, library.Key,
                    StringComparison.OrdinalIgnoreCase));
                if (section.LibraryKeys.Count == 0)
                    all.IsChecked = true;
            };
            specific.Children.Add(choice);
        }
        all.Checked += (_, _) => section.LibraryKeys.Clear();
        all.Unchecked += (_, _) =>
        {
            if (section.SpecificLibraryKeys.Count == 0)
                section.SpecificLibraryKeys = _homeEditorLibraries.Select(library => library.Key).ToList();
            section.LibraryKeys = [.. section.SpecificLibraryKeys];
            foreach (var choice in specific.Children.OfType<CheckBox>())
                choice.IsChecked = section.SpecificLibraryKeys.Contains((string)choice.Tag, StringComparer.OrdinalIgnoreCase);
        };
        dependencies.Add(specific, () => all.IsChecked != true, all);
        libraryBox.Children.Add(specific);
        AddHomeEditorRow(details, "Médiathèques sources", libraryBox);

        var sorts = new[] { "Default", "Alphanumérique", "Dernière lecture" }
            .Concat(section.Id == "Playlist" ? ["Ordre de playlist"] : [])
            .Concat(_librarySortKeys.Where(key => key is not ("Playlists" or "Aucun tri") &&
                (section.ContentType != "Séries" || key != "Durée")))
            .Distinct(StringComparer.Ordinal).ToArray();
        var sort = HomeEditorCombo(sorts,
            section.SortCriterion, value => section.SortCriterion = value,
            value => value == "Default" ? "Tri naturel de la section" : value);
        AddHomeEditorRow(details, "Trier par", sort);
        dependencies.Add(SettingDependencies.Item(sort), () => section.Id != "Random");
        var direction = new CheckBox { IsChecked = section.SortDescending,
            Style = TryFindResource("FuseSettingsToggle") as Style };
        direction.Checked += (_, _) => section.SortDescending = true;
        direction.Unchecked += (_, _) => section.SortDescending = false;
        AddHomeEditorRow(details, "Sens du tri", direction);
        dependencies.Add(SettingDependencies.Item(direction),
            () => section.Id != "Random" && section.SortCriterion != "Default", sort);
        if (section.Id is not ("Unwatched" or "Continue" or "NextEpisodes"))
        {
            var hideWatched = new CheckBox { IsChecked = section.HideWatched,
                Style = TryFindResource("FuseSettingsToggle") as Style };
            hideWatched.Checked += (_, _) => section.HideWatched = true;
            hideWatched.Unchecked += (_, _) => section.HideWatched = false;
            AddHomeEditorRow(details, "Visionnement", hideWatched);
        }
        if (section.Id == "Playlist")
        {
            var playlistOptions = new[] { "" }.Concat(_homeEditorPlaylists.Select(item => item.Id));
            if (!string.IsNullOrWhiteSpace(section.PlaylistId) &&
                !_homeEditorPlaylists.Any(item => item.Id == section.PlaylistId))
                playlistOptions = playlistOptions.Append(section.PlaylistId);
            AddHomeEditorRow(details, "Playlist choisie", HomeEditorCombo(
                playlistOptions, section.PlaylistId,
                value => section.PlaylistId = value,
                value => string.IsNullOrEmpty(value) ? "Aucune playlist" :
                    _homeEditorPlaylists.FirstOrDefault(item => item.Id == value)?.Name ??
                    "Playlist supprimée"));
        }
        LocalizationService.ApplyToElement(details);
    }

    private ComboBox HomeEditorCombo(IEnumerable<string> options,
        string selected, Action<string> changed, Func<string, string>? label = null)
    {
        var combo = new ComboBox { Width = 230, Height = 38, HorizontalAlignment = HorizontalAlignment.Left,
            Style = TryFindResource("SettingsComboBox") as Style };
        foreach (var option in options)
        {
            var item = new ComboBoxItem { Tag = option, Content = label?.Invoke(option) ?? option };
            if (_homeEditorPlaylists.Any(playlist => string.Equals(playlist.Id, option, StringComparison.Ordinal)))
                LocalizationService.SetPreserveUserText(item, true);
            combo.Items.Add(item);
        }
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, selected,
                StringComparison.Ordinal)) ?? combo.Items[0];
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string value })
                changed(value);
        };
        return combo;
    }

    private static void AddHomeEditorRow(StackPanel host, string label, UIElement control)
    {
        host.Children.Add(new SettingItem { Title = label, IsStacked = label == "Médiathèques sources", Description = label switch
        {
            "Nombre maximal de cartes" => "Limite le nombre de médias affichés dans cette section de l’Accueil.",
            "Taille des cartes" => "Choisit la taille des cartes de cette section.",
            "Contenu" => "Choisit les types de médias inclus dans cette section.",
            "Médiathèques sources" => "Utilise toutes les médiathèques ou seulement celles activées ci-dessous.",
            "Trier par" => "Détermine l’ordre des médias à l’intérieur de la section.",
            "Sens du tri" => "Inverse le sens du critère de tri choisi.",
            "Visionnement" => "Choisit si les médias déjà vus restent visibles.",
            "Playlist choisie" => "Choisit la playlist à afficher dans cette section.",
            _ => string.Empty
        }, Content = control });
    }
}
