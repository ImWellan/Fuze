using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private void OpenModelGuide()
    {
        var guide = new Window
        {
            Title = L("Comprendre et personnaliser les modèles"),
            Width = 900, Height = 660, MinWidth = 420, MinHeight = 340,
            ResizeMode = ResizeMode.CanResize
        };
        SecondaryWindowService.SetOpeningWidthRatio(guide, .82);
        SecondaryWindowService.SetOpeningHeightRatio(guide, .86);
        SecondaryWindowService.SetAdaptiveContent(guide, true);
        var shell = new Grid { Margin = new Thickness(18) };
        shell.RowDefinitions.Add(new RowDefinition());
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SecondaryWindowFrame.Attach(guide, shell);
        var body = new StackPanel();
        shell.Children.Add(new ScrollViewer { Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 14, 8) });
        void Heading(string text)
        {
            var heading = Label(text, 15); heading.FontWeight = FontWeights.SemiBold;
            heading.Margin = new Thickness(0, 14, 0, 5); body.Children.Add(heading);
        }
        void Code(string text)
        {
            var code = new TextBox
            {
                Text = MediaRenameService.NameOnlyTemplate(text), IsReadOnly = true, Height = double.NaN, MinHeight = 30,
                TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 3, 0, 5)
            };
            code.SetResourceReference(StyleProperty, "SecondaryDialogTextBox"); body.Children.Add(code);
        }
        Heading("Le format du nom et le nom du modèle sont deux choses différentes.");
        Hint(body, "Le format construit le nom de chaque fichier. Le nom demandé lors de l’enregistrement sert seulement à retrouver ce modèle dans la liste.");
        Hint(body, "Une variable entre % est remplacée par les métadonnées du fichier. Les espaces, tirets, parenthèses et lettres S ou E que vous écrivez restent dans le nom. Les anciens modèles entre accolades restent compatibles.");
        Heading("Saisir le format");
        Hint(body, "Nom et modèle et Numérotation utilisent directement un format textuel sous Syntaxe avancée. Écrivez les variables et séparateurs à l’endroit voulu, sans composeur de blocs.");
        Hint(body, "L’icône ⓘ à droite du format ouvre les variables disponibles, leur syntaxe, leur valeur et les possibilités de personnalisation. Le choix de famille se fait dans cette aide. Insérer ajoute une variable au curseur ; Personnaliser change sa valeur pour le lot sans modifier les fiches.");
        Hint(body, "Les valeurs des variables utilisées apparaissent directement sous le format. Modifier un texte le rend commun au lot ; le bouton de retour rétablit les valeurs propres à chaque fichier. Saison et Épisode restent automatiques : Chiffres change seulement leur présentation, par exemple 01 ou 001.");
        Hint(body, "L’extension originale est conservée automatiquement. Ne l’ajoutez pas au format. Le sélecteur de famille est uniquement dans l’aide ; le formulaire garde un seul sélecteur de modèle.");
        Hint(body, "Dans Numérotation › Syntaxe avancée, saisissez directement %name% et %num% dans le format, dans l’ordre voulu. Le champ Nom utilisé pour %name%, juste en dessous, définit le même texte pour tout le lot. %num% reste automatique. Le résultat du vrai plan apparaît en haut à droite pour le fichier sélectionné.");
        Hint(body, LocalizationService.GetKey("Library.Rename.SettingsMemoryHelp"));

        Heading("Film");
        Code(MediaRenameService.TemplateFor(MediaRenamePreset.Movie));
        Hint(body, "Exemple : Transformers (2007).mkv");
        Hint(body, "Le modèle Film intégré conserve aussi l’édition ou le montage lorsqu’il est explicitement renseigné.");
        Heading("Série — nom seul");
        Code("%série% - S%saison%E%épisode% - %titreepisode%");
        Hint(body, "Exemple : Supernatural - S02E01 - In My Time of Dying.mkv");
        Hint(body, "S et E sont du texte. :00 ajoute des zéros : 2 devient 02. La saison 0 reste 00.");
        Heading("Série ou anime — avec dossiers");
        Code(MediaRenameService.TemplateFor(MediaRenamePreset.Series));
        Hint(body, @"Exemple : Supernatural\Saison 02\S02E01 - In My Time of Dying.mkv");
        Hint(body, "Cette arborescence ne s’applique que si Conserver le dossier actuel est désactivé dans Paramètres › Fichiers et emplacement. Sinon, seul le dernier nom du modèle est utilisé.");
        Heading("Anime — numéro absolu");
        Code(MediaRenameService.TemplateFor(MediaRenamePreset.AnimeAbsolute));
        Hint(body, @"Exemple : Ma série\027 - Titre de l’épisode.mkv");
        Hint(body, ":000 réserve au moins trois chiffres. Le numéro absolu doit être renseigné : l’ordre du lot ne permet pas de l’inventer.");

        Heading("Toutes les variables disponibles");
        (string Token, string Description)[] tokens =
        [
            ("{Nom}", "Nom actuel du fichier sans extension, ou nom actuel du dossier."),
            ("{Titre}", "Titre du média renseigné dans ses métadonnées."),
            ("{TitreOriginal}", "Titre original renseigné."),
            ("{Année}", "Année du média."),
            ("{Série}", "Nom de la série."),
            ("{Saison:00}", "Numéro de saison sur au moins deux chiffres."),
            ("{Épisode:00}", "Numéro réel de l’épisode. Un épisode double connu peut produire 01-E02."),
            ("{TitreEpisode}", "Titre de l’épisode."),
            ("{NumeroAbsolu:000}", "Numéro absolu de l’épisode, s’il est renseigné."),
            ("{Edition}", "Édition ou montage renseigné."),
            ("{Version}", "Version renseignée."),
            ("{Resolution}", "Résolution renseignée, par exemple 1080p."),
            ("{Langue}", "Langue renseignée.")
        ];
        foreach (var (token, description) in tokens)
        {
            var heading = Label(MediaRenameService.DisplayTemplate(token)); heading.FontFamily = new FontFamily("Consolas");
            heading.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
            body.Children.Add(heading); Hint(body, description);
        }
        Hint(body, "Les alias sans accents %annee%, %serie% et %episode% sont acceptés. Dans Nom et modèle, %name% est aussi un alias de %nom% (nom actuel). La casse n’a pas d’importance. :00 et :000 ajoutent des zéros aux valeurs numériques.");
        Heading("Modèle ou compteur de numérotation");
        Hint(body, "%épisode:00% suit l’identité réelle de l’épisode. Dans Numérotation seulement, %num% suit Départ + Incrément et %name% reprend exactement le champ Nom utilisé pour %name%. Ce compteur n’est pas une variable de métadonnées.");
        Code("%name% - %num%");
        Hint(body, "Pour obtenir E01 : saisissez %name%%num% dans le format, E dans Nom utilisé pour %name%, Départ 1 et Chiffres 2. Le numéro et l’extension ne se saisissent pas dans le champ Nom.");
        Hint(body, "Avec un départ à 1 et deux chiffres, le compteur produit 01, 02, 03… Les exclusions ne consomment aucun numéro. Recommencer par dossier réinitialise le compteur pour chaque dossier source.");
        Heading("Ordre d’application des options");
        Hint(body, "Modèle ou nom actuel → remplacement → numérotation → suppression → déplacement de caractères → préfixe et suffixe. L’aperçu montre le résultat cumulé.");
        Heading("Suppression et déplacement");
        Hint(body, "Ces options modifient uniquement des caractères du nom, jamais le contenu du fichier. La position 0 correspond au premier caractère. La position cible du déplacement est mesurée après le retrait du texte.");
        Hint(body, "Avant ou après le premier marqueur retire le nombre de caractères demandé à cet endroit. Si le marqueur est absent, le nom reste inchangé à cette étape.");
        Heading("Extension, données manquantes et chemins");
        Hint(body, "Sans {Extension}, l’extension réelle est ajoutée automatiquement pour un fichier. Renommer ne convertit pas une vidéo : changer une extension ne transforme pas un MKV en MP4.");
        Hint(body, "Une variable inconnue, mal formée ou sans métadonnée bloque le résultat concerné. Aucune donnée manquante n’est inventée.");
        Hint(body, "Un modèle produit un nom ou un chemin relatif : ni racine absolue ni segment « .. ». Le dossier cible se choisit dans Paramètres. Les chemins Avant / Après sont consultables sous l’aperçu.");
        Hint(body, "En conservant le dossier actuel, une correction individuelle doit contenir seulement un nom. Un chemin absolu n’est possible que si le changement de dossier a été explicitement autorisé.");
        Heading("Avant de renommer");
        Hint(body, "Fermez les réglages pour vérifier chaque nom Avant / Après. Les conflits empêchent l’application. Les sous-titres associés et le contenu des dossiers sont présentés dans le même plan que celui transmis au moteur d’exécution.");
        var close = Button("Fermer le guide"); close.IsCancel = true; close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => guide.DialogResult = false;
        Grid.SetRow(close, 1); shell.Children.Add(close);
        guide.Loaded += (_, _) => close.Focus();
        SecondaryWindowService.ShowDialog(guide, this);
        _guideButton?.Focus();
    }
}
