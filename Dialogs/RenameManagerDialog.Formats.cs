using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private sealed record FormatVariable(string Key, string Syntax, string Label, string Description);
    private sealed record FormatFamily(string Key, string Name) { public override string ToString() => L(Name); }
    private static readonly FormatVariable[] FormatVariables =
    [
        new("nom", "%nom%", "Nom actuel", "Nom du fichier sans son extension. L’alias %name% est aussi accepté."),
        new("titre", "%titre%", "Titre", "Titre du média disponible dans ses métadonnées."),
        new("titreoriginal", "%titreoriginal%", "Titre original", "Titre original renseigné dans la fiche."),
        new("annee", "%année%", "Année", "Année disponible dans la fiche ou reconnue dans le nom du fichier."),
        new("serie", "%série%", "Série", "Nom de la série. Un texte personnalisé change seulement le nom proposé pour ce lot."),
        new("saison", "%saison%", "Saison", "Le champ Saison change le texte devant le numéro automatique : S, Saison ou rien. Chiffres règle les zéros ; les spéciaux restent en saison 00."),
        new("episode", "%épisode%", "Épisode", "Le champ Épisode change le texte devant le numéro automatique : E, É ou rien. Chiffres règle les zéros ; le numéro réel n’est jamais modifié."),
        new("titreepisode", "%titreepisode%", "Titre de l’épisode", "Titre de l’épisode renseigné dans la fiche."),
        new("numeroabsolu", "%numeroabsolu%", "Numéro absolu", "Numéro absolu connu. Il n’est jamais inventé à partir de la position du fichier."),
        new("edition", "%edition%", "Édition", "Édition ou montage renseigné."),
        new("version", "%version%", "Version", "Version renseignée."),
        new("resolution", "%resolution%", "Résolution", "Résolution disponible, par exemple 1080p."),
        new("langue", "%langue%", "Langue", "Langue disponible dans les métadonnées ou le nom du fichier.")
    ];
    private readonly Dictionary<string, string> _tokenTextOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly ComboBox _formatFamily = new();
    private readonly TextBlock _liveResult = new() { TextWrapping = TextWrapping.Wrap };

    private static string FormatKey(string syntax)
    {
        var text = syntax.Trim('{', '}', '%').Split(':')[0];
        return text.Replace("É", "E").Replace("é", "e").Replace("è", "e").Replace("â", "a").ToLowerInvariant();
    }

    private PreviewLine? ResultLine => _grid.SelectedItem is PreviewLine { Included: true, IsOperation: true } selected
        ? selected : _grid.Items.OfType<PreviewLine>().FirstOrDefault(line => line.Included && line.IsOperation);

    private MediaRenameCandidate? SelectedCandidate => ResultLine?.Row.Source ??
        _candidates.FirstOrDefault(item => item.IsDirectory == (_toggles.GetValueOrDefault("folders")?.IsChecked == true) && !item.IsAssociated)
        ?? _candidates.FirstOrDefault(item => !item.IsAssociated);

    private string DescribeBlock(string syntax)
    {
        var key = FormatKey(syntax);
        var variable = FormatVariables.FirstOrDefault(item => item.Key == key);
        if (variable is null) return syntax;
        var value = _tokenTextOverrides.GetValueOrDefault(key);
        if (value is null && SelectedCandidate is { } candidate)
        {
            value = MediaRenameService.TemplateValue(candidate, key);
            var match = Regex.Match(syntax, @":(0+)");
            if (match.Success && int.TryParse(value, out var numeric)) value = numeric.ToString(match.Groups[1].Value);
        }
        return L(variable.Label) + (string.IsNullOrWhiteSpace(value) ? " · " + L("non renseigné") : " · " + value);
    }

    private void AddNumberingFormat(Panel parent)
    {
        var syntax = Disclosure(parent, "Syntaxe avancée", expanded: true);
        Text(syntax, "sequence", "Format de numérotation", "%name% - %num%", double.NaN);
        _text["sequence"].FontFamily = new System.Windows.Media.FontFamily("Consolas");
        _text["sequence"].ToolTip = L("Saisissez %name% et %num% à l’endroit voulu, avec vos espaces et séparateurs.");

        var candidate = SelectedCandidate;
        var initialName = candidate is null ? "" : !string.IsNullOrWhiteSpace(candidate.Series)
            ? candidate.Series : !string.IsNullOrWhiteSpace(candidate.Title)
                ? candidate.Title : candidate.IsDirectory ? Path.GetFileName(candidate.Path)
                    : Path.GetFileNameWithoutExtension(candidate.Path);
        Text(syntax, "numberName", "Nom utilisé pour %name%", initialName, double.NaN);
        _text["numberName"].ToolTip = L("Le même nom est utilisé pour tous les fichiers du lot. Ne saisissez ni le numéro ni l’extension.");
        Hint(syntax, "%name% reprend ce nom ; %num% est calculé avec Départ, Incrément et Chiffres. Placez-les librement dans le format.");
        Hint(syntax, "Exemple : format %name%%num%, nom E, départ 1 et 2 chiffres → E01, E02, E03… L’extension est conservée automatiquement.");
    }

    private void AddTextTemplate(Panel parent, string key, MediaRenamePreset initialPreset)
    {
        var source = _text[key];
        var rawField = (FrameworkElement)source.Parent;
        parent.Children.Remove(rawField);
        var box = new StackPanel();
        parent.Children.Add(box);
        var families = _formatFamily;
        ConfigureCombo(families, []);
        families.ItemsSource = new FormatFamily[]
        {
            new("movie", "Film"), new("series", "Série"), new("anime", "Anime"),
            new("music", "Musique"), new("photo", "Photo")
        };
        families.SelectedIndex = initialPreset is MediaRenamePreset.AnimeAbsolute or MediaRenamePreset.AnimeSeasons
            ? 2 : initialPreset == MediaRenamePreset.Series ? 1 : 0;
        var extension = Path.GetExtension(_candidates.FirstOrDefault(item => !item.IsDirectory)?.Path ?? "").ToLowerInvariant();
        if (extension is ".mp3" or ".flac" or ".wav" or ".m4a" or ".ogg" or ".aac") families.SelectedIndex = 3;
        else if (extension is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".tiff") families.SelectedIndex = 4;
        AutomationProperties.SetName(families, L("Famille de variables"));
        families.ToolTip = L("Filtre les variables proposées. Ne change pas le type ou l’association du média.");
        var info = CompactButton("");
        info.Content = new TextBlock { Text = "\uE946", FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 16, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        info.MinWidth = 36; info.ToolTip = L("Variables disponibles et personnalisation");
        AutomationProperties.SetName(info, L("Variables disponibles et personnalisation"));
        info.Click += (_, _) => ShowFormatFamilyInfo((FormatFamily)families.SelectedItem);
        var raw = Disclosure(box, "Syntaxe avancée", expanded: true);
        raw.Children.Add(rawField);
        var fieldPanel = (StackPanel)rawField;
        var caption = (FrameworkElement)fieldPanel.Children[0]; fieldPanel.Children.RemoveAt(0);
        var header = new DockPanel(); DockPanel.SetDock(info, Dock.Right); header.Children.Add(info); header.Children.Add(caption);
        fieldPanel.Children.Insert(0, header);
        source.Text = PrepareTemplateForEditor(source.Text);
        Hint(raw, "Placez les %variables% et vos séparateurs dans le format. L’extension est conservée automatiquement.");
        _templateValues.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = source });
        _templateValues.SizeChanged += (_, _) => _templateValues.Columns = _templateValues.ActualWidth >= 620 ? 2 : 1;
        raw.Children.Add(_templateValues);
        Hint(raw, "Saison et Épisode : choisissez le texte devant le numéro (S, E, É ou rien). Les numéros restent automatiques ; Chiffres règle les zéros. Les autres textes modifiés sont communs au lot.");
        source.TextChanged += (_, _) => RefreshTemplateValues();
        RefreshTemplateValues();
    }

    private static IEnumerable<FormatVariable> VariablesForFamily(string family) => FormatVariables.Where(variable => family switch
    {
        "series" => variable.Key is "nom" or "serie" or "saison" or "episode" or "titreepisode" or "annee" or "langue" or "resolution",
        "anime" => variable.Key is "nom" or "serie" or "saison" or "episode" or "titreepisode" or "numeroabsolu" or "annee" or "langue" or "resolution",
        "music" => variable.Key is "nom" or "titre" or "annee" or "langue",
        "photo" => variable.Key is "nom" or "titre" or "annee",
        _ => variable.Key is "nom" or "titre" or "titreoriginal" or "annee" or "edition" or "version" or "resolution" or "langue"
    });

    private void ShowFormatFamilyInfo(FormatFamily family)
    {
        var window = new Window { Title = L("Variables") + " — " + L(family.Name), Width = 620, Height = 560, MinWidth = 360, MinHeight = 300 };
        SecondaryWindowService.SetAdaptiveContent(window, true);
        var shell = new DockPanel { Margin = new Thickness(18) };
        SecondaryWindowFrame.Attach(window, shell);
        var close = Button("Fermer"); close.IsCancel = true; close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => window.DialogResult = false;
        DockPanel.SetDock(close, Dock.Bottom); shell.Children.Add(close);
        var body = new StackPanel();
        Hint(body, "Ces variables utilisent les informations déjà disponibles. Changer de famille ne réassocie aucun média.");
        var selection = new ComboBox(); ConfigureCombo(selection, []);
        selection.ItemsSource = _formatFamily.ItemsSource; selection.SelectedItem = family;
        AutomationProperties.SetName(selection, L("Famille de variables")); Field(body, "Famille de variables", selection);
        var variables = new StackPanel(); body.Children.Add(variables);
        void FillVariables()
        {
        variables.Children.Clear();
        var chosenFamily = (FormatFamily)selection.SelectedItem; _formatFamily.SelectedItem = chosenFamily;
        foreach (var variable in VariablesForFamily(chosenFamily.Key))
        {
            var label = Label(variable.Syntax + " · " + L(variable.Label), 14); label.FontWeight = FontWeights.SemiBold; variables.Children.Add(label);
            Hint(variables, variable.Description);
            Hint(variables, DescribeBlock(variable.Syntax));
            var actions = Wrap();
            var insert = CompactButton("Insérer"); insert.IsEnabled = _text["pattern"].IsEnabled;
            insert.Click += (_, _) =>
            {
                window.DialogResult = false;
                var input = _text["pattern"]; input.SelectedText = variable.Syntax; input.CaretIndex = input.SelectionStart + input.SelectionLength; input.Focus();
            };
            actions.Children.Add(insert);
            if (MediaRenameService.CanCustomizeTokenText(variable.Key))
            {
                var customize = CompactButton("Personnaliser"); customize.Click += (_, _) => { window.DialogResult = false; EditFormatVariable(variable.Syntax); };
                actions.Children.Add(customize);
            }
            variables.Children.Add(actions);
        }
        if (chosenFamily.Key == "music") Hint(variables, "Le moteur actuel ne fournit pas de variables Artiste, Album ou Piste. Elles ne sont pas inventées : utilisez du texte libre ou le nom actuel.");
        if (chosenFamily.Key == "photo") Hint(variables, "Aucune date EXIF ni donnée de prise de vue n’est ajoutée par cet éditeur. Année fonctionne seulement si cette information est déjà disponible.");
        }
        selection.SelectionChanged += (_, _) => FillVariables(); FillVariables();
        shell.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        SecondaryWindowService.ShowDialog(window, this);
    }

    private void EditFormatVariable(string syntax)
    {
        var key = FormatKey(syntax);
        var variable = FormatVariables.FirstOrDefault(item => item.Key == key);
        var label = variable?.Label ?? syntax;
        var editable = MediaRenameService.CanCustomizeTokenText(key);
        var sourceValue = SelectedCandidate is { } candidate ? MediaRenameService.TemplateValue(candidate, key) : "";
        var custom = _tokenTextOverrides.GetValueOrDefault(key);
        var window = new Window { Title = L("Personnaliser") + " — " + L(label), Width = 580, Height = 390, MinWidth = 360, MinHeight = 280 };
        SecondaryWindowService.SetAdaptiveContent(window, true);
        var shell = new Grid { Margin = new Thickness(18) };
        shell.RowDefinitions.Add(new RowDefinition()); shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SecondaryWindowFrame.Attach(window, shell);
        var body = new StackPanel();
        body.Children.Add(Label(label, 16));
        Hint(body, variable?.Description ?? "Le même texte sera utilisé pour cette variable dans tous les fichiers sélectionnés.");
        Hint(body, string.IsNullOrWhiteSpace(sourceValue) ? "Valeur source : non renseignée" : L("Valeur source : ") + sourceValue);
        var useCustom = new CheckBox { Content = L("Utiliser un texte personnalisé pour ce lot"), IsChecked = custom is not null,
            IsEnabled = editable, Margin = new Thickness(0, 8, 0, 8) };
        useCustom.SetResourceReference(StyleProperty, "FuseSettingsToggle");
        body.Children.Add(useCustom);
        var text = new TextBox { Text = custom ?? sourceValue, MaxLength = 220, IsEnabled = editable && custom is not null };
        text.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
        AutomationProperties.SetName(text, L("Texte personnalisé")); body.Children.Add(text);
        Hint(body, LocalizationService.GetKey("Library.Rename.FormatValueHelp"));
        var error = Label(""); error.SetResourceReference(TextBlock.ForegroundProperty, "Warning"); body.Children.Add(error);
        shell.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Button("Annuler"); cancel.IsCancel = true; cancel.Click += (_, _) => window.DialogResult = false;
        var save = Button(editable ? "Utiliser ce texte" : "Fermer", "FuseAccentButton");
        buttons.Children.Add(cancel); buttons.Children.Add(save); Grid.SetRow(buttons, 1); shell.Children.Add(buttons);
        void Validate()
        {
            text.IsEnabled = editable && useCustom.IsChecked == true;
            var invalid = text.IsEnabled && (string.IsNullOrWhiteSpace(text.Text) ||
                text.Text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || text.Text.IndexOfAny(['{', '}']) >= 0 ||
                text.Text.EndsWith(' ') || text.Text.EndsWith('.'));
            error.Text = invalid ? L("Saisissez un texte non vide, sans caractère réservé, accolade ou point final.") : "";
            save.IsEnabled = !invalid;
        }
        useCustom.Checked += (_, _) => Validate(); useCustom.Unchecked += (_, _) => Validate(); text.TextChanged += (_, _) => Validate();
        save.Click += (_, _) => window.DialogResult = true; Validate();
        if (SecondaryWindowService.ShowDialog(window, this) != true || !editable) return;
        var chosen = useCustom.IsChecked == true ? text.Text : null;
        if (chosen is null) _tokenTextOverrides.Remove(key);
        else _tokenTextOverrides[key] = chosen;
        RefreshFormatLabels(); RefreshOptionIndicators(); InvalidatePreview();
    }

    private void RefreshFormatLabels()
    {
        RefreshTemplateValues();
    }

    private void UpdateLiveResult()
    {
        var line = ResultLine;
        _liveResult.Text = !_validPreview ? L(_busy ? "Actualisation…" : "Résultat à vérifier") :
            line is null ? L("Aucun fichier sélectionné") :
            line.TargetPath.Length == 0 ? line.Status : line.After;
        _liveResult.ToolTip = _validPreview && line is { Included: true }
            ? (line.HasError ? line.Status + "\n" : "") + line.TargetPath : _liveResult.Text;
        _liveResult.SetResourceReference(TextBlock.ForegroundProperty, line?.HasError == true ? "Warning" : "TextPrimary");
        RefreshFormatLabels();
    }
}
