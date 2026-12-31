using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

internal sealed class StorageCategoryRow(StorageCategory category, long total)
{
    public string Name => LocalizationService.Get(category.Name);
    public string Path => category.Path;
    public string Recovery => LocalizationService.Get(category.Recovery);
    public string SizeText => StorageManagerDialog.FormatBytes(category.Bytes);
    public string CountText => category.Count.ToString("N0");
    public string RatioText => total > 0
        ? $"{100d * category.Bytes / total:0.0} %" : "0 %";
}

public partial class StorageManagerDialog : Window
{
    private readonly FuzeStorageManagerService _service = new(
        BackgroundTaskScheduler.Shared, MediaRepository.Shared);
    private readonly ObservableCollection<StorageCategoryRow> _rows = [];
    private CancellationTokenSource? _current;
    private bool _initialized;
    private readonly SettingDependencies _settingDependencies = new();

    public StorageManagerDialog()
    {
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);
        if (CategoryList.View is GridView gridView)
            foreach (var column in gridView.Columns)
                if (column.Header is string caption)
                    column.Header = L(caption);
        CategoryList.ItemsSource = _rows;
        RefreshStorageControls();
        RefreshProfileControls();
        _settingDependencies.Add(StorageCustomRootTextBox,
            () => (StorageModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Custom", StorageModeComboBox);
        Closed += (_, _) => _settingDependencies.Dispose();
        _initialized = true;
        Loaded += (_, _) => _ = RefreshAsync();
        RefreshMoveRecovery();
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static string F(string text, params object?[] args) => LocalizationService.Format(text, args);

    internal static string FormatBytes(long size)
    {
        string[] units = LocalizationService.CurrentLanguage == "fr"
            ? ["o", "Ko", "Mo", "Go", "To"] : ["B", "KB", "MB", "GB", "TB"];
        double value = size;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        return $"{value:0.##} {units[index]}";
    }

    private async Task RunAsync(string label, Func<CancellationToken, Task> action,
        bool cancellable = true)
    {
        if (_current is not null) return;
        using var source = new CancellationTokenSource();
        _current = source;
        CancelButton.Visibility = cancellable ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = L(label);
        try { await action(source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        { StatusText.Text = L("Opération annulée; les données validées restent conservées."); }
        catch (Exception error)
        {
            StatusText.Text = F("Opération impossible : {0}", error.Message);
            UiPerformanceTrace.Event("CACHE_CLEANUP_FAILED", error.ToString());
        }
        finally
        {
            _current = null;
            CancelButton.Visibility = Visibility.Collapsed;
            RefreshMoveRecovery();
        }
    }

    private async Task RefreshAsync(bool force = false)
    {
        await RunAsync("Calcul des tailles en cours…", async token =>
        {
            var report = await _service.AnalyzeAsync(token, force);
            ApplyReport(report);
            StatusText.Text = L("Analyse terminée. Les tailles ne comprennent aucun fichier média.");
        });
    }

    private void ApplyReport(StorageReport report)
    {
        _rows.Clear();
        foreach (var category in report.Categories)
            _rows.Add(new StorageCategoryRow(category, report.TotalBytes));
        TotalText.Text = F("Espace utilisé par Fuze : {0}", FormatBytes(report.TotalBytes));
        FreeText.Text = F("Espace libre sur le disque du cache : {0}", FormatBytes(report.FreeBytes));
        CachePathText.Text = F("Cache actuel : {0}", report.CacheRoot);
        var reconstructible = report.Categories.Where(item => !item.Protected &&
            item.Name is not ("Fichiers temporaires" or "Ancien cache"))
            .Sum(item => item.Bytes);
        var limit = CacheProfileService.Current.MaxCacheBytes;
        QuotaText.Text = limit is null
            ? F("Cache reconstructible : {0} — sans limite.", FormatBytes(reconstructible))
            : F("Cache reconstructible : {0} / {1}", FormatBytes(reconstructible), FormatBytes(limit.Value)) +
              (reconstructible > limit.Value
                  ? L(" — limite dépassée. Aucun nettoyage massif n’est lancé sans aperçu.") : string.Empty);
    }

    private void RefreshStorageControls()
    {
        var mode = StorageRootService.Mode;
        StorageModeComboBox.SelectedItem = StorageModeComboBox.Items
            .OfType<ComboBoxItem>().FirstOrDefault(item =>
                item.Tag?.ToString() == mode.ToString());
        StorageRootText.Text = F("Emplacement actif : {0}", StorageRootService.Root);
        StorageCustomRootTextBox.Text = mode == StorageMode.Custom
            ? StorageRootService.Root : string.Empty;
        StorageMigrationText.Text = StorageRootService.PendingDescription ??
            L("La base, les réglages, les images, les sauvegardes et les journaux suivent cet emplacement. La copie précédente est conservée après migration.");
        AbortStorageMigrationButton.Visibility = StorageRootService.PendingDescription is null
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StorageMode_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StorageCustomRootTextBox is null) return;
        _settingDependencies.RefreshFor(StorageModeComboBox);
    }

    private void ChooseStorageRoot_OnClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = L("Choisir un dossier vide pour les données Fuze")
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(picker, this) != true) return;
        StorageCustomRootTextBox.Text = picker.FolderName;
        StorageModeComboBox.SelectedItem = StorageModeComboBox.Items
            .OfType<ComboBoxItem>().First(item => item.Tag?.ToString() == "Custom");
    }

    private void ApplyStorageRoot_OnClick(object sender, RoutedEventArgs e)
    {
        if ((StorageModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() is not
            { } selected || !Enum.TryParse<StorageMode>(selected, out var mode)) return;
        if (mode == StorageRootService.Mode &&
            (mode != StorageMode.Custom || string.Equals(
                StorageCustomRootTextBox.Text.Trim(), StorageRootService.Root,
                StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = L("Cet emplacement est déjà actif.");
            return;
        }
        _ = RunAsync("Préparation du nouveau stockage…", async token =>
        {
            var progress = new Progress<string>(message => StatusText.Text = L(message));
            await StorageRootService.PrepareMigrationAsync(mode,
                StorageCustomRootTextBox.Text, BackgroundTaskScheduler.Shared,
                progress, token);
            RefreshStorageControls();
            StatusText.Text = L("Copie préparée et vérifiée. Redémarrez Fuze pour valider le basculement. L’ancien emplacement restera intact.");
        });
    }

    private void AbortStorageMigration_OnClick(object sender, RoutedEventArgs e)
    {
        if (_current is not null) return;
        try
        {
            StorageRootService.AbortPendingMigration();
            RefreshStorageControls();
            StatusText.Text = L("Migration abandonnée. L’ancien stockage reste actif et intact.");
        }
        catch (Exception error)
        { StatusText.Text = F("Annulation impossible : {0}", error.Message); }
    }

    private void Refresh_OnClick(object sender, RoutedEventArgs e) =>
        _ = RefreshAsync(force: true);

    private void OpenPath_OnClick(object sender, RoutedEventArgs e)
    {
        var path = (CategoryList.SelectedItem as StorageCategoryRow)?.Path ??
                   FuzeStoragePaths.CacheRoot;
        if (File.Exists(path)) path = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(path))
        {
            StatusText.Text = F("Ce dossier n’existe pas actuellement : {0}", path);
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or
                                      System.ComponentModel.Win32Exception)
        { StatusText.Text = F("Impossible d’ouvrir le dossier : {0}", error.Message); }
    }

    private void RefreshProfileControls()
    {
        var wasInitialized = _initialized;
        _initialized = false;
        var profile = CacheProfileService.ActiveProfile;
        var policy = CacheProfileService.Current;
        ProfileComboBox.SelectedItem = ProfileComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(),
                profile.ToString(), StringComparison.Ordinal));
        ProfileHintText.Text = L(profile switch
        {
            CacheProfile.LocalIntegral =>
                "Préparation locale étendue; les tâches s’exécutent progressivement.",
            CacheProfile.LocalIntelligent =>
                "Médias possédés et acteurs directement liés, sans exploration récursive.",
            CacheProfile.Balanced =>
                "Données visibles et récentes; préchargement limité.",
            CacheProfile.SpaceSaving =>
                "Préchargement minimal; les données protégées ne sont jamais purgées.",
            _ => "Réglages avancés choisis individuellement."
        });
        MaxCacheGbTextBox.Text = policy.MaxCacheBytes is { } bytes
            ? (bytes / (1024d * 1024 * 1024)).ToString("0.##") : string.Empty;
        ActorDepthComboBox.SelectedItem = ActorDepthComboBox.Items
            .OfType<ComboBoxItem>().FirstOrDefault(item =>
                item.Tag?.ToString() == policy.ActorPreloadDepth.ToString());
        RetentionComboBox.SelectedItem = RetentionComboBox.Items
            .OfType<ComboBoxItem>().FirstOrDefault(item =>
                item.Tag?.ToString() == policy.DeletedMediaRetentionDays.ToString());
        KeepOriginalCheckBox.IsChecked = policy.KeepOriginalImages;
        MultipleSizesCheckBox.IsChecked = policy.PrepareMultipleThumbnailSizes;
        BiographyCheckBox.IsChecked = policy.DownloadBiographies;
        FilmographyCheckBox.IsChecked = policy.DownloadFilmographies;
        TrailerDownloadCheckBox.IsChecked = policy.DownloadTrailers;
        KeepOwnedCheckBox.IsChecked = policy.ProtectOwnedMediaData;
        SuspendDuringPlaybackCheckBox.IsChecked = policy.SuspendPrefetchDuringPlayback;
        BatteryCheckBox.IsChecked = policy.ReduceWorkOnBattery;
        _initialized = wasInitialized;
    }

    private void Profile_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || ProfileComboBox.SelectedItem is not ComboBoxItem item ||
            !Enum.TryParse<CacheProfile>(item.Tag?.ToString(), out var profile)) return;
        try
        {
            var previous = CacheProfileService.Current;
            CacheProfileService.Select(profile);
            _service.CancelProfilePreparation();
            RefreshProfileControls();
            StatusText.Text = F("Profil appliqué : {0}. Les données existantes restent intactes.",
                L(CacheProfileService.DisplayName(profile)));
            if (CacheProfileService.Current.ActorPreloadDepth >
                previous.ActorPreloadDepth ||
                CacheProfileService.Current.PrepareMultipleThumbnailSizes &&
                !previous.PrepareMultipleThumbnailSizes)
                _ = PrepareProfileAsync();
            _ = RefreshAsync(force: true);
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            StatusText.Text = F("Profil non enregistré : {0}", error.Message);
            RefreshProfileControls();
        }
    }

    private void Advanced_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        try
        {
            long? limit = null;
            if (!string.IsNullOrWhiteSpace(MaxCacheGbTextBox.Text))
            {
                if (!double.TryParse(MaxCacheGbTextBox.Text,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.CurrentCulture,
                        out var gigabytes) || gigabytes < 1 || gigabytes > 100_000)
                    throw new FormatException("Indiquez un nombre de Go entre 1 et 100 000, ou laissez vide.");
                limit = (long)(gigabytes * 1024 * 1024 * 1024);
            }
            var depth = int.TryParse((ActorDepthComboBox.SelectedItem as
                ComboBoxItem)?.Tag?.ToString(), out var selectedDepth)
                ? selectedDepth : CacheProfileService.Current.ActorPreloadDepth;
            var retention = int.TryParse((RetentionComboBox.SelectedItem as
                ComboBoxItem)?.Tag?.ToString(), out var selectedRetention)
                ? selectedRetention : CacheProfileService.Current.DeletedMediaRetentionDays;
            var previous = CacheProfileService.Current;
            CacheProfileService.Change(_ => previous with
            {
                MaxCacheBytes = limit,
                KeepOriginalImages = KeepOriginalCheckBox.IsChecked == true,
                PrepareMultipleThumbnailSizes = MultipleSizesCheckBox.IsChecked == true,
                DownloadBiographies = BiographyCheckBox.IsChecked == true,
                DownloadFilmographies = FilmographyCheckBox.IsChecked == true,
                ActorPreloadDepth = depth,
                ProtectOwnedMediaData = KeepOwnedCheckBox.IsChecked == true,
                DeletedMediaRetentionDays = retention,
                SuspendPrefetchDuringPlayback =
                    SuspendDuringPlaybackCheckBox.IsChecked == true,
                ReduceWorkOnBattery = BatteryCheckBox.IsChecked == true
            });
            _service.CancelProfilePreparation();
            RefreshProfileControls();
            StatusText.Text = L("Réglages enregistrés dans le profil Personnalisé.");
            if (depth > previous.ActorPreloadDepth ||
                MultipleSizesCheckBox.IsChecked == true &&
                !previous.PrepareMultipleThumbnailSizes)
                _ = PrepareProfileAsync();
            _ = RefreshAsync(force: true);
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or FormatException)
        {
            StatusText.Text = F("Réglage non enregistré : {0}", error.Message);
            RefreshProfileControls();
        }
    }

    private void MaxCache_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Advanced_OnChanged(sender, e);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private async Task PrepareProfileAsync()
    {
        try
        {
            await _service.PrepareProfileAsync();
        }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException or
                                      OperationCanceledException)
        {
            UiPerformanceTrace.Event("CACHE_PROFILE_PREPARE_FAILED", error.Message);
        }
    }

    private void Integrity_OnClick(object sender, RoutedEventArgs e) =>
        _ = RunAsync("Vérification du cache…", async token =>
        {
            var issues = await _service.CheckIntegrityAsync(token);
            IssueSummaryText.Text = F("{0:N0} anomalie(s) détectée(s). L’analyse n’a rien modifié.", issues.Count);
            IssueDetailsText.Text = string.Join(Environment.NewLine,
                issues.Take(60).Select(item =>
                    $"{L(item.Kind)} — {item.Path}\n{L(item.Details)}"));
            if (issues.Count > 60)
                IssueDetailsText.AppendText(Environment.NewLine + F("… et {0:N0} autres.", issues.Count - 60));
            StatusText.Text = L("Vérification terminée.");
        });

    private void Thumbnails_OnClick(object sender, RoutedEventArgs e) =>
        _ = CleanupAsync("thumbnails");
    private void Unused_OnClick(object sender, RoutedEventArgs e) =>
        _ = CleanupAsync("unused");
    private void Removed_OnClick(object sender, RoutedEventArgs e) =>
        _ = CleanupAsync("removed");
    private void Quota_OnClick(object sender, RoutedEventArgs e) =>
        _ = CleanupAsync("quota");

    private async Task CleanupAsync(string mode)
    {
        await RunAsync("Préparation de l’aperçu…", async token =>
        {
            var preview = await _service.PreviewCleanupAsync(mode, token);
            var recovery = L(preview.Recovery);
            IssueSummaryText.Text = F("Aperçu : {0:N0} fichier(s), {1} récupérables. {2}.",
                preview.Files.Count, FormatBytes(preview.Bytes), recovery);
            if (preview.Files.Count == 0)
            {
                StatusText.Text = L(mode == "unused" &&
                    CacheProfileService.Current.ProtectOwnedMediaData
                    ? "Aucune image supprimable avec la conservation des médias possédés activée."
                    : "Aucun fichier supprimable dans cette catégorie.");
                return;
            }
            var confirmation = new ConfirmCloseDialog(
                "Confirmer le nettoyage du cache",
                F("Supprimer {0:N0} fichier(s) de « {1} » ?", preview.Files.Count, L(preview.Name)),
                F("Espace récupérable : {0}.", FormatBytes(preview.Bytes)) + "\n" +
                recovery + ".\n\n" +
                L("La base SQL, les associations, les playlists, les progressions et les images personnalisées ne seront pas modifiées."),
                "Nettoyer", destructive: true, expandForLongDescription: true)
            { };
            if (FusePlayer.Services.SecondaryWindowService.ShowDialog(confirmation, this) != true || !confirmation.Confirmed) return;
            var deleted = await _service.ApplyCleanupAsync(preview, mode, token);
            StatusText.Text = F("{0:N0} fichier(s) de cache supprimé(s).", deleted);
            ApplyReport(await _service.AnalyzeAsync(token, force: true));
        });
    }

    private void Rebuild_OnClick(object sender, RoutedEventArgs e) =>
        _ = RunAsync("Reconstruction progressive des miniatures…", async token =>
        {
            await _service.RebuildThumbnailsAsync(token);
            StatusText.Text = L("Miniatures reconstruites à partir des images locales.");
            ApplyReport(await _service.AnalyzeAsync(token, force: true));
        });

    private void Move_OnClick(object sender, RoutedEventArgs e)
    {
        if (_current is not null) return;
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = L("Choisir un dossier vide pour le cache Fuze"),
            InitialDirectory = FuzeStoragePaths.CacheRoot
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(picker, this) != true) return;
        _ = RunAsync("Déplacement du cache…", async token =>
        {
            var progress = new Progress<string>(message =>
            {
                StatusText.Text = L(message);
                if (message.StartsWith("Basculement", StringComparison.Ordinal))
                    CancelButton.Visibility = Visibility.Collapsed;
            });
            await _service.MoveCacheAsync(picker.FolderName, progress, token);
            StatusText.Text = L(FuzeStorageManagerService.PendingMoveDescription is null
                ? "Cache déplacé et vérifié. Les données persistantes sont inchangées."
                : "Nouveau cache actif; l’ancien est conservé pour vérification. Utilisez Récupérer le déplacement après la fin des opérations en cours.");
            ApplyReport(await _service.AnalyzeAsync(token, force: true));
        });
    }

    private void RecoverMove_OnClick(object sender, RoutedEventArgs e) =>
        _ = RunAsync("Récupération du déplacement…", async token =>
        {
            await _service.RecoverPendingMoveAsync(token);
            StatusText.Text = L("État du déplacement récupéré.");
            ApplyReport(await _service.AnalyzeAsync(token, force: true));
        }, cancellable: false);

    private void RefreshMoveRecovery()
    {
        var pending = FuzeStorageManagerService.PendingMoveDescription;
        RecoverMoveButton.Visibility = pending is null ? Visibility.Collapsed :
            Visibility.Visible;
        if (pending is not null) IssueSummaryText.Text = pending;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => _current?.Cancel();
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    { if (e.ChangedButton == MouseButton.Left) DragMove(); }
    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    { if (e.Key == Key.Escape) { Close(); e.Handled = true; } }
}
