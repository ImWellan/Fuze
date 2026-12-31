using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FusePlayer.Services;
using Microsoft.Win32;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private CancellationTokenSource? _portableTransferOperation;
    private bool _portableTransferCommitting;
    public Func<bool>? CanPortableTransferRequested { get; set; }

    private static string PortableText(string key) => LocalizationService.Get(key);
    private static string PortableFilter =>
        PortableText("Transfert Fuze") + " (*" + FuzePortableTransfer.Extension +
        ")|*" + FuzePortableTransfer.Extension;

    private bool CheckPortableTransferReady()
    {
        if (CanPortableTransferRequested?.Invoke() == true) return true;
        ShowTransferNotice("Transfert entre PC",
            "Fermez le lecteur et attendez la fin des sauvegardes ou de la synchronisation avant le transfert.");
        return false;
    }

    private async void ExportPortableTransfer_OnClick(object sender, RoutedEventArgs e)
    {
        if (_portableTransferOperation is not null || !CheckPortableTransferReady()) return;
        var dialog = new SaveFileDialog
        {
            Title = PortableText("Exporter le transfert Fuze"),
            Filter = PortableFilter, DefaultExt = FuzePortableTransfer.Extension, AddExtension = true,
            FileName = "fuze-transfert" + FuzePortableTransfer.Extension,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            OverwritePrompt = true
        };
        if (SecondaryWindowService.ShowDialog(dialog, this) != true || !CheckPortableTransferReady()) return;
        if (PrepareBackupRequested?.Invoke() != true)
        {
            ShowTransferNotice("Export impossible", "Les paramètres du PC n’ont pas pu être enregistrés.");
            return;
        }
        await RunPortableTransferAsync("Vérification des fichiers et préparation de l’export…", async token =>
        {
            var sessions = new SessionStore();
            var result = await Task.Run(() => FuzePortableTransfer.Export(dialog.FileName, sessions.Load(), token), token);
            if (!IsVisible) return;
            PortableTransferStatus.Text = LocalizationService.Format(
                "Paramètres exportés · Associations : {0} · Fichiers non vérifiables : {1}", result.Exported, result.Skipped);
        });
    }

    private async void ImportPortableTransfer_OnClick(object sender, RoutedEventArgs e)
    {
        if (_portableTransferOperation is not null || !CheckPortableTransferReady()) return;
        var dialog = new OpenFileDialog
        {
            Title = PortableText("Importer le transfert Fuze"),
            Filter = PortableFilter, CheckFileExists = true, Multiselect = false
        };
        if (SecondaryWindowService.ShowDialog(dialog, this) != true || !CheckPortableTransferReady()) return;
        if (PrepareBackupRequested?.Invoke() != true)
        {
            ShowTransferNotice("Import impossible", "Les paramètres du PC n’ont pas pu être enregistrés.");
            return;
        }

        await RunPortableTransferAsync("Lecture du fichier de transfert…", async token =>
        {
            var sessions = new SessionStore();
            var (package, current) = await Task.Run(
                () => (FuzePortableTransfer.Read(dialog.FileName), sessions.Load()), token);
            if (!IsVisible || token.IsCancellationRequested) return;
            var map = SelectPortableDestinations(package, FuzePortableTransfer.Folders(current));
            if (map is null) { PortableTransferStatus.Text = PortableText("Transfert annulé."); return; }

            PortableTransferStatus.Text = PortableText("Vérification des fichiers sur ce PC…");
            var plan = await Task.Run(() => FuzePortableTransfer.Inspect(package, current, map, token), token);
            if (!IsVisible || token.IsCancellationRequested) return;
            var count = plan.Candidates.Where(item => !item.AlreadyExists).Select(item => item.Metadata.FilePath)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var preview = LocalizationService.Format(
                "À ajouter : {0}\nDéjà présentes : {1}\nConflits conservés : {2}\nFichiers introuvables, non indexés ou différents : {3}\nSans dossier choisi : {4}",
                count, plan.Existing, plan.Conflicts, plan.MissingOrChanged, plan.NotMapped);
            var confirm = new ConfirmCloseDialog("Transfert entre PC",
                plan.Candidates.Count > 0 ? "Importer les paramètres et les associations ?" : "Importer seulement les paramètres ?",
                preview + "\n\n" + PortableText("Les paramètres transférables de ce PC seront remplacés. Les associations existantes seront conservées. Une sauvegarde de sécurité sera créée, puis Fuze se fermera."),
                "Importer", expandForLongDescription: true, requireExplicitConfirmation: true);
            if (SecondaryWindowService.ShowDialog(confirm, this) != true || !confirm.Confirmed)
            { PortableTransferStatus.Text = PortableText("Transfert annulé."); return; }
            if (!CheckPortableTransferReady() || PrepareBackupRequested?.Invoke() != true)
            { PortableTransferStatus.Text = PortableText("Transfert annulé."); return; }

            _portableTransferCommitting = true;
            PortableTransferStatus.Text = PortableText("Sauvegarde de sécurité et importation…");
            var result = await _backupService.ImportPortableTransferAsync(plan, sessions, token);
            _portableTransferCommitting = false;
            ShowTransferNotice("Transfert terminé", LocalizationService.Format(
                "Les paramètres ont été importés. Associations ajoutées : {0}. Fichiers écartés après vérification finale : {1}. Rouvrez Fuze pour charger les données.",
                result.Imported, result.Retained));
            Application.Current.Shutdown();
        });
    }

    private sealed record PortableFolderChoice(FuzePortableTransfer.Folder? Folder, string Label);

    private FuzePortableTransfer.Folder?[]? SelectPortableDestinations(FuzePortableTransfer.Package package,
        FuzePortableTransfer.Folder[] folders)
    {
        if (package.Sources.Count == 0) return [];
        var panel = new StackPanel();
        var choices = new List<ComboBox>();
        foreach (var source in package.Sources)
        {
            var compatible = folders.Where(folder => FuzePortableTransfer.Supports(folder, source)).ToArray();
            var exact = compatible.Where(folder =>
                string.Equals(folder.LibraryName, source.LibraryName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(folder.Path), source.FolderLabel, StringComparison.OrdinalIgnoreCase)).ToArray();
            var skip = new PortableFolderChoice(null, PortableText("Ne pas importer ce dossier"));
            var options = new[] { skip }.Concat(compatible.Select(folder =>
                new PortableFolderChoice(folder, folder.Display))).ToArray();
            var caption = LocalizationService.Format("{0} · {1} · {2} association(s)",
                source.LibraryName, source.FolderLabel, source.Entries.Count);
            var text = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap };
            text.SetResourceReference(FrameworkElement.StyleProperty, "FuseSettingTitle");
            var combo = new ComboBox
            {
                ItemsSource = options,
                DisplayMemberPath = nameof(PortableFolderChoice.Label),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 4, 0, 10),
                SelectedIndex = exact.Length == 1 ? Array.IndexOf(compatible, exact[0]) + 1 : 0
            };
            combo.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryDialogComboBox");
            AutomationProperties.SetLabeledBy(combo, text);
            ToolTipService.SetToolTip(combo, (combo.SelectedItem as PortableFolderChoice)?.Label);
            combo.SelectionChanged += (_, _) => ToolTipService.SetToolTip(combo,
                (combo.SelectedItem as PortableFolderChoice)?.Label);
            choices.Add(combo);
            panel.Children.Add(text);
            panel.Children.Add(combo);
        }
        var dialog = new ConfirmCloseDialog("Transfert entre PC", "Choisir les dossiers de destination",
            "Si un dossier n’apparaît pas, ajoutez-le à une médiathèque sur ce PC et attendez son indexation.",
            "Vérifier les fichiers", requireExplicitConfirmation: true);
        dialog.SetStructuredDetails(panel, width: 720, maxHeight: 640);
        return SecondaryWindowService.ShowDialog(dialog, this) == true && dialog.Confirmed
            ? choices.Select(box => (box.SelectedItem as PortableFolderChoice)?.Folder).ToArray() : null;
    }

    private async Task RunPortableTransferAsync(string status, Func<CancellationToken, Task> run)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            ((App)Application.Current).StartupCoordinator.Cancellation);
        _portableTransferOperation = cancellation;
        void ClosingTransfer(object? sender, CancelEventArgs args)
        {
            if (_portableTransferCommitting) args.Cancel = true;
            else cancellation.Cancel();
        }
        Closing += ClosingTransfer;
        ExportPortableTransferButton.IsEnabled = ImportPortableTransferButton.IsEnabled = false;
        var oldBackupEnabled = CreateBackupButton.IsEnabled;
        var oldRestoreEnabled = RestoreBackupButton.IsEnabled;
        CreateBackupButton.IsEnabled = RestoreBackupButton.IsEnabled = SettingsOnlyTransfer.IsEnabled = false;
        PortableTransferStatus.Text = PortableText(status);
        try
        {
            await run(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (IsVisible) PortableTransferStatus.Text = PortableText("Transfert annulé.");
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("PORTABLE_TRANSFER_FAILED", error.GetType().Name);
            if (IsVisible)
            {
                PortableTransferStatus.Text = PortableText("Transfert impossible. Vérifiez le fichier et les dossiers choisis, puis réessayez.");
                if (error is IOException)
                    PortableTransferStatus.Text = PortableText("Transfert impossible. Vérifiez l’accès au fichier et l’espace disponible, puis réessayez.");
            }
        }
        finally
        {
            Closing -= ClosingTransfer;
            _portableTransferCommitting = false;
            _portableTransferOperation = null;
            ExportPortableTransferButton.IsEnabled = ImportPortableTransferButton.IsEnabled = true;
            SettingsOnlyTransfer.IsEnabled = true;
            CreateBackupButton.IsEnabled = oldBackupEnabled;
            RestoreBackupButton.IsEnabled = oldRestoreEnabled;
        }
    }
}
