using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private sealed record OptionTab(Button Button, TextBlock Label, TextBlock? Dot, string Caption);
    private readonly Dictionary<string, StackPanel> _optionViews = new();
    private readonly Dictionary<string, OptionTab> _optionTabs = new();
    private readonly Grid _previewSurface = new(), _optionContent = new();
    private readonly Border _optionSurface = new();
    private readonly TextBlock _optionTitle = new(), _optionHint = new();
    private string? _activeOption;
    private bool _loadingPresets;
    private Button? _guideButton;

    private (Button Save, Button Delete, Button Suffix) BuildLayout(string? contextTitle, bool foldersOnly, MediaRenamePreset initialPreset)
    {
        var shell = new Grid { Margin = new Thickness(16, 10, 16, 12) };
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition());
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SecondaryWindowFrame.Attach(this, shell);

        var heading = new StackPanel { Margin = new Thickness(0, 2, 0, 12) };
        var title = new TextBlock { Text = string.IsNullOrWhiteSpace(contextTitle) ? L("Renommer les fichiers") : contextTitle,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = contextTitle };
        title.SetResourceReference(StyleProperty, "SecondaryDialogTitle");
        heading.Children.Add(title);
        _scope.FontSize = 12; _scope.Margin = new Thickness(0, 5, 0, 0);
        _scope.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        heading.Children.Add(_scope);
        var headingRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        headingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        headingRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        headingRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        headingRow.Children.Add(heading);
        var result = new StackPanel { Margin = new Thickness(18, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
        var resultCaption = Label("Résultat"); resultCaption.HorizontalAlignment = HorizontalAlignment.Right;
        resultCaption.Margin = new Thickness(0, 0, 0, 4); result.Children.Add(resultCaption);
        _liveResult.FontSize = 14; _liveResult.FontWeight = FontWeights.SemiBold; _liveResult.TextAlignment = TextAlignment.Right;
        AutomationProperties.SetLiveSetting(_liveResult, AutomationLiveSetting.Polite);
        result.Children.Add(new ScrollViewer { Content = _liveResult, MaxHeight = 70,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Grid.SetColumn(result, 1); headingRow.Children.Add(result); shell.Children.Add(headingRow);
        headingRow.SizeChanged += (_, _) =>
        {
            var narrow = headingRow.ActualWidth < 760;
            Grid.SetColumnSpan(heading, narrow ? 2 : 1);
            Grid.SetRow(result, narrow ? 1 : 0); Grid.SetColumn(result, narrow ? 0 : 1);
            Grid.SetColumnSpan(result, narrow ? 2 : 1);
            result.Margin = narrow ? new Thickness(0, 0, 0, 8) : new Thickness(18, 0, 0, 8);
        };

        // A single navigation row. Narrow/high-DPI windows can scroll it without
        // shrinking the shared controls or hiding a category.
        var navigation = new StackPanel { Orientation = Orientation.Horizontal };
        var navViewport = new ScrollViewer { Content = navigation, Margin = new Thickness(0, 0, 0, 10),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false };
        Grid.SetRow(navViewport, 1); shell.Children.Add(navViewport);
        var workspace = new Grid();
        Grid.SetRow(workspace, 2); shell.Children.Add(workspace);
        workspace.Children.Add(_previewSurface);

        _previewSurface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _previewSurface.RowDefinitions.Add(new RowDefinition());
        _previewSurface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var previewHeading = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var selection = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 440 };
        var all = CompactButton("Tout sélectionner");
        var none = CompactButton("Aucun");
        all.VerticalAlignment = none.VerticalAlignment = VerticalAlignment.Top;
        all.Click += (_, _) => SelectAll(true); none.Click += (_, _) => SelectAll(false);
        selection.Children.Add(BuildSeasonSelector());
        selection.Children.Add(all); selection.Children.Add(none);
        DockPanel.SetDock(selection, Dock.Right); previewHeading.Children.Add(selection);
        var previewLabels = new StackPanel();
        _previewHeader.Text = L("Avant / Après"); _previewHeader.FontSize = 15; _previewHeader.FontWeight = FontWeights.SemiBold;
        previewLabels.Children.Add(_previewHeader);
        _location.FontSize = 12; _location.Margin = new Thickness(0, 5, 0, 0); _location.TextWrapping = TextWrapping.Wrap;
        _location.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        previewLabels.Children.Add(_location); previewHeading.Children.Add(previewLabels);
        _previewSurface.Children.Add(previewHeading);
        ConfigureGrid(); Grid.SetRow(_grid, 1); _previewSurface.Children.Add(_grid);
        var detail = new Expander { Header = L("Fichier sélectionné · noms et chemins"),
            Content = new ScrollViewer { Content = BuildDetail(), MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            IsExpanded = false, Margin = new Thickness(0, 8, 0, 0) };
        detail.SetResourceReference(StyleProperty, "FuseExpander");
        Grid.SetRow(detail, 2); _previewSurface.Children.Add(detail);

        // The preview remains measured, but is hidden and not focusable while
        // this opaque option surface occupies exactly the same workspace.
        _optionSurface.SetResourceReference(StyleProperty, "SecondaryDialogSurface");
        _optionSurface.Visibility = Visibility.Collapsed;
        Panel.SetZIndex(_optionSurface, 1); workspace.Children.Add(_optionSurface);
        var editor = new Grid { Margin = new Thickness(12) };
        editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        editor.RowDefinitions.Add(new RowDefinition());
        _optionSurface.Child = editor;
        var editorHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var dismiss = CompactButton("Voir l’aperçu", "\uE711");
        dismiss.Click += (_, _) => CloseOptions(restoreFocus: true);
        DockPanel.SetDock(dismiss, Dock.Right); editorHeader.Children.Add(dismiss);
        var editorTitles = new StackPanel();
        _optionTitle.SetResourceReference(StyleProperty, "SecondaryDialogTitle"); editorTitles.Children.Add(_optionTitle);
        _optionHint.Text = L("Les réglages sont conservés à la fermeture du panneau.");
        _optionHint.FontSize = 12; _optionHint.Margin = new Thickness(0, 4, 0, 0); _optionHint.TextWrapping = TextWrapping.Wrap;
        _optionHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary"); editorTitles.Children.Add(_optionHint);
        editorHeader.Children.Add(editorTitles); editor.Children.Add(editorHeader);
        var editorScroll = new ScrollViewer { Content = _optionContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Padding = new Thickness(4, 0, 12, 8) };
        Grid.SetRow(editorScroll, 1); editor.Children.Add(editorScroll);

        StackPanel Category(string key, string caption, bool indicator = true)
        {
            var view = new StackPanel { Visibility = Visibility.Collapsed, MaxWidth = 820,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            _optionViews.Add(key, view); _optionContent.Children.Add(view);
            var text = new TextBlock { Text = L(caption), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            var contents = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            contents.Children.Add(text);
            TextBlock? dot = null;
            if (indicator)
            {
                dot = new TextBlock { Text = "·", Width = 10, TextAlignment = TextAlignment.Center,
                    FontSize = 18, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden };
                dot.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush"); contents.Children.Add(dot);
            }
            var button = CompactButton(caption); button.Content = contents;
            button.BorderThickness = new Thickness(0, 0, 0, 2);
            button.Click += (_, _) => { if (_activeOption == key) CloseOptions(); else OpenOptions(key); };
            navigation.Children.Add(button); _optionTabs.Add(key, new(button, text, dot, caption));
            return view;
        }

        var names = Category("names", "Nom et modèle");
        Toggle(names, "template", "Utiliser un modèle", true);
        ConfigureCombo(_preset, []); Field(names, "Modèle enregistré", _preset);
        Text(names, "pattern", "Format du nom", foldersOnly ? "{Titre}" : _filePattern, double.NaN);
        _text["pattern"].Height = double.NaN; _text["pattern"].MinHeight = 38; _text["pattern"].MaxHeight = 76;
        _text["pattern"].TextWrapping = TextWrapping.Wrap;
        _text["pattern"].VerticalContentAlignment = VerticalAlignment.Center;
        _text["pattern"].VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _text["pattern"].FontFamily = new FontFamily("Consolas");
        AddTextTemplate(names, "pattern", initialPreset);
        Hint(names, "Ce format construit les noms. Le nom utilisé pour enregistrer le modèle ne sera jamais ajouté aux fichiers.");
        var nameExtras = Disclosure(names, "Préfixe, suffixe et enregistrement");
        var affixes = new UniformGrid { Columns = 2 }; nameExtras.Children.Add(affixes);
        Text(affixes, "prefix", "Préfixe", "", double.NaN); Text(affixes, "suffix", "Suffixe", "", double.NaN);
        var modelActions = Wrap(); nameExtras.Children.Add(modelActions);
        var save = Button("Enregistrer le modèle…");
        var delete = Button("Supprimer le modèle");
        modelActions.Children.Add(save); modelActions.Children.Add(delete);

        var numbering = Category("number", "Numérotation");
        Toggle(numbering, "number", "Numéroter les fichiers", false);
        var counters = Wrap(); numbering.Children.Add(counters);
        Number(counters, "start", "Départ", 1); Number(counters, "step", "Incrément", 1); Number(counters, "digits", "Chiffres (1–12)", 2);
        AddNumberingFormat(numbering);
        Toggle(numbering, "reset", "Recommencer par dossier", true);
        ConfigureCombo(_order, ["Ordre de sélection", "Nom naturel croissant", "Nom naturel décroissant"]);
        Field(numbering, "Ordre avant numérotation", _order);
        Hint(numbering, "Les fichiers exclus ne prennent aucun numéro. La colonne N° indique l’ordre de traitement.");

        var replace = Category("replace", "Remplacement");
        Toggle(replace, "replace", "Rechercher et remplacer", false);
        Text(replace, "find", "Rechercher (sensible à la casse)", "", double.NaN);
        Text(replace, "replacement", "Remplacer par", "", double.NaN);
        Toggle(replace, "regex", "Expression régulière (Regex)", false);
        Hint(replace, "S’applique au nom sans extension, avant la numérotation. Une expression trop coûteuse est interrompue.");

        var deletion = Category("delete", "Suppression");
        Toggle(deletion, "delete", "Supprimer des caractères", false);
        ConfigureCombo(_deleteMode, ["À une position", "Avant le premier marqueur", "Après le premier marqueur"]);
        Field(deletion, "Méthode", _deleteMode);
        var removal = Wrap(); deletion.Children.Add(removal);
        Number(removal, "deletePosition", "Position (base 0)", 0); Number(removal, "deleteCount", "Nombre à retirer", 1);
        Toggle(deletion, "deleteEnd", "Depuis la fin", false);
        Text(deletion, "marker", "Marqueur", "", double.NaN);
        Hint(deletion, "Retire le nombre indiqué de caractères, à la position choisie ou juste avant/après le premier marqueur. Aucun fichier n’est supprimé.");

        var movement = Category("move", "Déplacement");
        Toggle(movement, "move", "Déplacer des caractères", false);
        var positions = Wrap(); movement.Children.Add(positions);
        Number(positions, "moveFrom", "Position source (base 0)", 0); Number(positions, "moveCount", "Nombre à déplacer", 1);
        Number(positions, "moveTo", "Position cible après retrait", 0);
        Toggle(movement, "moveFromEnd", "Source depuis la fin", false);
        Toggle(movement, "moveToEnd", "Cible depuis la fin", false);
        Hint(movement, "Déplace une partie du nom, pas le fichier sur le disque. Pour changer de dossier : Paramètres › Fichiers et emplacement.");

        var settings = Category("settings", "Paramètres", indicator: false);
        var destination = Disclosure(settings, "Fichiers et emplacement", expanded: true);
        Toggle(destination, "folders", "Renommer les dossiers", foldersOnly);
        Hint(destination, "Mode distinct : les dossiers et leur contenu sont présentés séparément des fichiers.");
        Toggle(destination, "subtitles", "Sous-titres associés", false);
        Hint(destination, "Chaque sous-titre concerné apparaît dans l’aperçu, avec son propre nom et son chemin.");
        Toggle(destination, "keep", "Conserver le dossier actuel", true);
        _browse.Margin = new Thickness(0, 4, 0, 0);
        DockPanel.SetDock(_browse, Dock.Right); _destinationEditor.Children.Add(_browse);
        Text(_destinationEditor, "root", "Dossier de destination (facultatif)", "", double.NaN);
        destination.Children.Add(_destinationEditor);
        Hint(destination, "Par défaut, seul le nom change. Les dossiers présents dans le modèle sont ignorés tant que le dossier actuel est conservé.");
        var validation = Disclosure(settings, "Simulation et validation");
        Toggle(validation, "simulation", "Simulation uniquement", false);
        Hint(validation, "Prépare et vérifie le plan sans effectuer les renommages.");
        var suffix = Button("Résoudre par suffixe"); validation.Children.Add(suffix);
        Hint(validation, "Propose un suffixe aux noms en conflit. Vérifiez le résultat dans l’aperçu avant de confirmer.");
        validation.Children.Add(_preview);

        _guideButton = CompactButton("Guide des modèles", "\uE736");
        _guideButton.ToolTip = L("Comprendre et personnaliser les modèles");
        _guideButton.Click += (_, _) => { CloseOptions(); OpenModelGuide(); };
        navigation.Children.Add(_guideButton);

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition()); footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(footer, 3); shell.Children.Add(footer);
        _summary.FontSize = 12; _summary.Margin = new Thickness(0, 4, 12, 0);
        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite); footer.Children.Add(_summary);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var close = Button("Annuler"); close.IsCancel = true; close.Click += (_, _) => DialogResult = false;
        actions.Children.Add(close); actions.Children.Add(_apply); Grid.SetColumn(actions, 1); footer.Children.Add(actions);
        footer.SizeChanged += (_, _) =>
        {
            var narrow = footer.ActualWidth < 700;
            Grid.SetColumnSpan(_summary, narrow ? 2 : 1);
            Grid.SetRow(actions, narrow ? 1 : 0); Grid.SetColumn(actions, narrow ? 0 : 1);
            Grid.SetColumnSpan(actions, narrow ? 2 : 1);
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || _activeOption is null) return;
            args.Handled = true; CloseOptions(restoreFocus: true);
        };
        return (save, delete, suffix);
    }

    private static Button CompactButton(string caption, string? glyph = null)
    {
        var button = Button(caption);
        button.MinWidth = 0; button.MinHeight = 36; button.FontSize = 12;
        button.Padding = new Thickness(9, 6, 9, 6); button.Margin = new Thickness(0, 0, 4, 0);
        AutomationProperties.SetName(button, L(caption));
        if (glyph is not null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = L(caption), VerticalAlignment = VerticalAlignment.Center });
            button.Content = content;
        }
        return button;
    }

    private static void Hint(Panel panel, string text)
    {
        var hint = Label(text); hint.Margin = new Thickness(0, 3, 12, 10); panel.Children.Add(hint);
    }

    private static StackPanel Disclosure(Panel parent, string caption, bool expanded = false)
    {
        var body = new StackPanel { Margin = new Thickness(8, 7, 0, 12) };
        var disclosure = new Expander { Header = L(caption), IsExpanded = expanded, Content = body, Margin = new Thickness(0, 4, 0, 10) };
        disclosure.SetResourceReference(StyleProperty, "FuseExpander"); parent.Children.Add(disclosure);
        return body;
    }

    private void OpenOptions(string key)
    {
        CloseSeasonPicker();
        _activeOption = key;
        foreach (var (name, view) in _optionViews) view.Visibility = name == key ? Visibility.Visible : Visibility.Collapsed;
        _optionTitle.Text = L(_optionTabs[key].Caption);
        _previewSurface.Visibility = Visibility.Hidden; _optionSurface.Visibility = Visibility.Visible;
        RefreshOptionIndicators(); UpdateSummary();
    }

    private void CloseOptions(bool restoreFocus = false)
    {
        var previous = _activeOption;
        _activeOption = null;
        _optionSurface.Visibility = Visibility.Collapsed; _previewSurface.Visibility = Visibility.Visible;
        RefreshOptionIndicators(); UpdateSummary();
        if (restoreFocus && previous is not null) _optionTabs[previous].Button.Focus();
    }

    private void RefreshOptionIndicators()
    {
        if (_initializing) return;
        foreach (var (key, tab) in _optionTabs)
        {
            var active = key switch
            {
                "names" => On("template") || Value("prefix").Length > 0 || Value("suffix").Length > 0,
                "number" or "replace" or "delete" or "move" => On(key),
                _ => false
            };
            tab.Label.SetResourceReference(TextBlock.ForegroundProperty, active ? "IconAccentBrush" : "TextSecondary");
            if (tab.Dot is not null) tab.Dot.Visibility = active ? Visibility.Visible : Visibility.Hidden;
            tab.Button.SetResourceReference(BorderBrushProperty, _activeOption == key ? "IconAccentBrush" : "ButtonSecondaryBorder");
            AutomationProperties.SetName(tab.Button, L(tab.Caption) + (active ? " · " + L("Option active") : ""));
            tab.Button.ToolTip = L(tab.Caption) + " — " + L(_activeOption == key ? "Cliquer à nouveau pour voir l’aperçu" : "Afficher les réglages");
        }
    }
}
