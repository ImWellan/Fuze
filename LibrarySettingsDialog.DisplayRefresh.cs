using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FusePlayer.Models;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private ComboBox _refreshMode = null!, _refreshTarget = null!, _refreshMonitor = null!, _refreshDelay = null!;
    private TextBox _refreshCustomDelay = null!;
    private CheckBox _refreshRestore = null!;
    private double _lastValidRefreshCustomDelay;

    public DisplayRefreshSettings DisplayRefreshSettings => new DisplayRefreshSettings
    {
        Mode = (_refreshMode.SelectedItem as ComboBoxItem)?.Tag is DisplayRefreshMode mode ? mode : DisplayRefreshMode.Disabled,
        Target = (_refreshTarget.SelectedItem as ComboBoxItem)?.Tag is DisplayRefreshTarget target ? target : DisplayRefreshTarget.PlayerScreen,
        DisplayId = (_refreshMonitor.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty,
        DisplayName = _refreshMonitor.SelectedItem is ComboBoxItem item
            ? item.ReadLocalValue(FrameworkElement.DataContextProperty) as string ?? item.Content as string ?? string.Empty
            : string.Empty,
        DelaySeconds = ReadDisplayRefreshDelay(),
        CustomDelaySeconds = ReadCustomDisplayRefreshDelay(),
        RestoreAfterPlayback = _refreshRestore.IsChecked == true
    }.ValidatedCopy();

    private double ReadDisplayRefreshDelay() => (_refreshDelay.SelectedItem as ComboBoxItem)?.Tag is double delay
        ? delay : ReadCustomDisplayRefreshDelay();

    private double ReadCustomDisplayRefreshDelay() => double.TryParse(_refreshCustomDelay.Text.Replace(',', '.'),
        NumberStyles.Float, CultureInfo.InvariantCulture, out var custom) && double.IsFinite(custom) && custom is >= 0 and <= 30
        ? custom : _lastValidRefreshCustomDelay;

    private bool ValidateDisplayRefreshSettings()
    {
        if ((_refreshMode.SelectedItem as ComboBoxItem)?.Tag is DisplayRefreshMode.Disabled ||
            (_refreshDelay.SelectedItem as ComboBoxItem)?.Tag is double) return true;
        if (double.TryParse(_refreshCustomDelay.Text.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var delay) && double.IsFinite(delay) && delay is >= 0 and <= 30) return true;
        FuzeMessageBox.Show(this, "Le délai doit être compris entre 0 et 30 secondes.",
            "Fréquence de l’écran", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void InitializeDisplayRefreshEditor(DisplayRefreshSettings value)
    {
        var settings = value.ValidatedCopy();
        _lastValidRefreshCustomDelay = settings.CustomDelaySeconds ?? settings.DelaySeconds;
        var content = new StackPanel();
        var surface = new SettingGroup
        {
            Title = "Fréquence de l’écran",
            Description = "Adaptez la fréquence de l’écran à la vidéo et choisissez les conditions de retour à la fréquence précédente.",
            Content = content
        };
        DisplayRefreshSettingsHost.Child = surface;
        var pendingTitle = string.Empty;
        void Label(string text) => pendingTitle = text;
        ComboBox Combo(params (string Label, object Tag)[] choices)
        {
            var combo = new ComboBox { Style = (Style)FindResource("SettingsComboBox"), Width = 230, Height = 38, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var choice in choices) combo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Tag });
            content.Children.Add(new SettingItem { Title = pendingTitle, Description = pendingTitle switch
            {
                "Adapter automatiquement la fréquence de l’écran" => "Adapte la fréquence à la vidéo selon le mode de lecture choisi.",
                "Écran utilisé pour le changement automatique" => "Choisit l’écran dont la fréquence peut être adaptée.",
                "Écran précis" => "Utilisé uniquement lorsque le choix précédent cible un écran précis.",
                "Délai avant changement de fréquence" => "Laisse le temps au lecteur de se stabiliser avant le changement.",
                _ => string.Empty
            }, Content = combo });
            return combo;
        }
        static void Select(ComboBox combo, object value)
        { combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, value)); }

        Label("Adapter automatiquement la fréquence de l’écran");
        _refreshMode = Combo(("Désactivé", DisplayRefreshMode.Disabled),
            ("Seulement en plein écran", DisplayRefreshMode.FullscreenOnly),
            ("Toujours pendant la lecture", DisplayRefreshMode.DuringPlayback));
        Select(_refreshMode, settings.Mode);
        Label("Écran utilisé pour le changement automatique");
        _refreshTarget = Combo(("Écran du lecteur", DisplayRefreshTarget.PlayerScreen),
            ("Écran principal", DisplayRefreshTarget.PrimaryScreen), ("Écran précis", DisplayRefreshTarget.SpecificScreen));
        Select(_refreshTarget, settings.Target);
        Label("Écran précis");
        _refreshMonitor = Combo();
        if (!string.IsNullOrWhiteSpace(settings.DisplayId))
        {
            var saved = new ComboBoxItem { Content = settings.DisplayName, Tag = settings.DisplayId };
            LocalizationService.SetPreserveUserText(saved, true);
            _refreshMonitor.Items.Add(saved);
            _refreshMonitor.SelectedItem = saved;
        }
        Label("Délai avant changement de fréquence");
        _refreshDelay = Combo(("Immédiat", 0d), ("1 seconde", 1d), ("2 secondes", 2d),
            ("3 secondes", 3d), ("Personnalisé (0–30 secondes)", "custom"));
        Select(_refreshDelay, settings.DelaySeconds is 0 or 1 or 2 or 3 ? (object)settings.DelaySeconds : "custom");
        _refreshCustomDelay = new TextBox { Style = (Style)FindResource("SettingsNumberBox"),
            Text = _lastValidRefreshCustomDelay.ToString("0.##", CultureInfo.InvariantCulture),
            Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
        var customDelaySetting = new SettingItem { Title = "Délai personnalisé (secondes)", Description = "Une valeur entre 0 et 30 secondes.", Content = _refreshCustomDelay };
        content.Children.Add(customDelaySetting);
        _refreshCustomDelay.TextChanged += (_, _) => _lastValidRefreshCustomDelay = ReadCustomDisplayRefreshDelay();
        _refreshRestore = new CheckBox { Style = (Style)FindResource("FuseSettingsToggle"), IsChecked = settings.RestoreAfterPlayback };
        content.Children.Add(new SettingItem { Title = "Restaurer la fréquence précédente après lecture", Description = "Rétablit le mode d’écran initial après la lecture (recommandé).", Content = _refreshRestore });
        bool RefreshEnabled() => (_refreshMode.SelectedItem as ComboBoxItem)?.Tag is DisplayRefreshMode mode && mode != DisplayRefreshMode.Disabled;
        _settingDependencies.Add(SettingDependencies.Item(_refreshTarget), RefreshEnabled, _refreshMode);
        _settingDependencies.Add(SettingDependencies.Item(_refreshMonitor),
            () => RefreshEnabled() && (_refreshTarget.SelectedItem as ComboBoxItem)?.Tag is DisplayRefreshTarget.SpecificScreen,
            _refreshMode, _refreshTarget);
        _settingDependencies.Add(SettingDependencies.Item(_refreshDelay), RefreshEnabled, _refreshMode);
        _settingDependencies.Add(customDelaySetting,
            () => RefreshEnabled() && (_refreshDelay.SelectedItem as ComboBoxItem)?.Tag is string,
            _refreshMode, _refreshDelay);
        _settingDependencies.Add(SettingDependencies.Item(_refreshRestore),
            () => (_refreshMode.SelectedItem as ComboBoxItem)?.Tag is DisplayRefreshMode.DuringPlayback, _refreshMode);
        var compatibilityNote = new TextBlock
        {
            Text = "Seuls les modes compatibles à résolution identique sont utilisés. L’écran est conservé pour la session, même si le lecteur est déplacé. En mode plein écran, la sortie restaure toujours la fréquence précédente.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), FontSize = 11
        };
        compatibilityNote.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryShade018");
        content.Children.Add(compatibilityNote);
        var recoveryStatus = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        recoveryStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentPrimaryShade009");
        var retryRecovery = new Button { Content = "Réessayer la restauration de l’écran",
            Style = (Style)FindResource("FuseSettingsButton"), Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        content.Children.Add(recoveryStatus);
        content.Children.Add(retryRecovery);
        void UpdateRecoveryStatus()
        {
            recoveryStatus.Text = LocalizationService.Get(DisplayRefreshService.Shared.RecoveryNotice ?? string.Empty);
            recoveryStatus.Visibility = retryRecovery.Visibility =
                string.IsNullOrWhiteSpace(recoveryStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
        retryRecovery.Click += async (_, _) =>
        {
            retryRecovery.IsEnabled = false;
            await DisplayRefreshService.Shared.RetryRecoveryAsync();
            retryRecovery.IsEnabled = true;
            UpdateRecoveryStatus();
        };
        Loaded += async (_, _) =>
        {
            UpdateRecoveryStatus();
            try
            {
                var monitors = await Task.Run(() => WindowsDisplayRefresh.Read().Displays);
                if (!IsLoaded) return;
                _refreshMonitor.Items.Clear();
                foreach (var display in monitors)
                    _refreshMonitor.Items.Add(new ComboBoxItem
                    {
                        Content = $"{display.Name} — {display.GdiName} ({display.Source.Width} × {display.Source.Height})",
                        Tag = display.Id
                    });
                Select(_refreshMonitor, settings.DisplayId);
                if (_refreshMonitor.SelectedItem is null && !string.IsNullOrWhiteSpace(settings.DisplayId))
                {
                    var missing = new ComboBoxItem
                    {
                        Content = LocalizationService.Format("{0} — indisponible", settings.DisplayName),
                        DataContext = settings.DisplayName,
                        Tag = settings.DisplayId
                    };
                    _refreshMonitor.Items.Add(missing);
                    _refreshMonitor.SelectedItem = missing;
                }
                else if (_refreshMonitor.SelectedItem is null && _refreshMonitor.Items.Count > 0)
                    _refreshMonitor.SelectedIndex = 0;
            }
            catch (Exception error)
            {
                UiPerformanceTrace.Event("DISPLAY_REFRESH_TARGET_SELECTED", "Monitor enumeration unavailable: " + error.Message);
                var unavailableNote = new TextBlock { Text = LocalizationService.Get("Liste des écrans indisponible. Aucun changement automatique ne sera forcé."),
                    TextWrapping = TextWrapping.Wrap };
                unavailableNote.SetResourceReference(TextBlock.ForegroundProperty, "AccentPrimaryShade009");
                content.Children.Add(unavailableNote);
            }
        };
    }
}
