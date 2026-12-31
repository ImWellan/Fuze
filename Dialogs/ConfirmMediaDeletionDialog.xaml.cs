using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

internal sealed record MediaDeletionField(string Label, string Value);
internal sealed record MediaDeletionPreview(string Media, IReadOnlyList<MediaDeletionField> Details);

/// <summary>Presentation only: no repository write or deletion takes place here.</summary>
public partial class ConfirmMediaDeletionDialog : Window
{
    internal ConfirmMediaDeletionDialog(IReadOnlyList<MediaDeletionPreview> media, bool catalogueEntryRemoval = false, bool metadataRemoval = false)
    {
        InitializeComponent();
        SecondaryWindowService.SetContentViewport(this, DetailsViewport);
        // Immutable previews also keep bulk confirmations stable while workers
        // continue to update the Health Center behind this modal window.
        MediaItems.ItemsSource = media.ToArray();
        FileCountText.Text = media.Count == 1
            ? LocalizationService.Get("1 fichier sera retiré du catalogue Fuze.")
            : LocalizationService.Format("{0:N0} fichiers seront retirés du catalogue Fuze.", media.Count);
        if (catalogueEntryRemoval)
        {
            Title = DialogTitleText.Text = "Confirmer la suppression des entrées";
            ConfirmationMessageText.Text = "Ces anciennes entrées ne représentent plus des médias que vous souhaitez conserver dans le catalogue Fuze. Seules leurs données de catalogue seront retirées ; aucun fichier physique, notamment un nouveau fichier trouvé sur le disque, ne sera supprimé.";
            FileCountText.Text = (media.Count == 1 ? LocalizationService.Get("1 entrée sera retirée du catalogue Fuze.") :
                LocalizationService.Format("{0:N0} entrées seront retirées du catalogue Fuze.", media.Count)) +
                " " + LocalizationService.Get("Les fichiers physiques ne seront pas supprimés.");
        }
        if (metadataRemoval)
        {
            Title = DialogTitleText.Text = "Confirmer la suppression des métadonnées";
            ConfirmationMessageText.Text = LocalizationService.Get(media.Count == 1 ? "Supprimer les métadonnées de cette entrée ?" : "Supprimer les métadonnées de ces entrées ?") +
                " " + LocalizationService.Get("Les données correspondantes seront retirées du catalogue Fuze. Aucun fichier physique ne sera supprimé. Les autres médias, les fiches acteurs, les images et les caches partagés sont conservés.");
            FileCountText.Text = (media.Count == 1 ? LocalizationService.Get("1 entrée Fuze sera retirée.") :
                LocalizationService.Format("{0:N0} entrées Fuze seront retirées.", media.Count)) +
                " " + LocalizationService.Get("Aucun fichier physique ne sera supprimé.");
        }
        Loaded += (_, _) => CancelButton.Focus();
        LocalizationService.ApplyToWindow(this);
    }

    public bool Confirmed { get; private set; }

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel_OnClick(sender, e);
        }
        else if (e.Key == Key.Enter)
        {
            // There is deliberately no destructive default action. Enter must
            // not accept this prompt, even after focus happens to move.
            e.Handled = true;
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;
        DragMove();
    }
}
