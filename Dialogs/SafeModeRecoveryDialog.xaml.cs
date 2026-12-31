using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer;

public partial class SafeModeRecoveryDialog : Window
{
    private readonly SafeModeService _service;
    private readonly Action<SafeModeComponent> _reenable;
    private readonly Action _health;
    private readonly Action _backups;
    private readonly Action _settings;
    private readonly Action _restart;

    internal SafeModeRecoveryDialog(SafeModeService service,
        Action<SafeModeComponent> reenable, Action health, Action backups,
        Action settings, Action restart)
    {
        _service = service;
        _reenable = reenable;
        _health = health;
        _backups = backups;
        _settings = settings;
        _restart = restart;
        InitializeComponent();
        LocalizationService.ApplyToWindow(this);
        ReasonText.Text = StartupRecoveryCopy.Reason(service.Reason) +
            "\n" + LocalizationService.FormatKey("Settings.Recovery.FailureCount", service.ConsecutiveFailures) +
            (service.IsReducedSafeMode
                ? "\n" + LocalizationService.Get("Un démarrage sans échec a aussi échoué : les composants secondaires restent désactivés.")
                : string.Empty);
        foreach (var component in Enum.GetValues<SafeModeComponent>())
            AddComponent(component);
    }

    private void AddComponent(SafeModeComponent component)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = GridLength.Auto
        });
        var label = new TextBlock
        {
            Text = LocalizationService.Get(component switch
            {
                SafeModeComponent.AutomaticAnalysis => "Analyse automatique des médiathèques",
                SafeModeComponent.Synchronization => "Synchronisations TMDB",
                SafeModeComponent.Preloading => "Préchargement hors écran et images",
                SafeModeComponent.TmdbAutomation => "Préparation automatique TMDB",
                _ => "Maintenance automatique"
            }),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005")
        };
        var button = new Button
        {
            Content = LocalizationService.Get(_service.IsEnabled(component) ? "Réactivé" : "Réactiver"),
            Width = 100,
            Height = 30,
            IsEnabled = !_service.IsEnabled(component),
            Style = (Style)FindResource("TextButton")
        };
        button.Click += (_, _) =>
        {
            _reenable(component);
            button.Content = LocalizationService.Get("Réactivé");
            button.IsEnabled = false;
        };
        Grid.SetColumn(button, 1);
        row.Children.Add(label);
        row.Children.Add(button);
        ComponentsPanel.Children.Add(row);
    }

    private void Health_OnClick(object sender, RoutedEventArgs e)
    { Close(); _health(); }
    private void Backups_OnClick(object sender, RoutedEventArgs e)
    { Close(); _backups(); }
    private void Settings_OnClick(object sender, RoutedEventArgs e)
    { Close(); _settings(); }
    private void Restart_OnClick(object sender, RoutedEventArgs e)
    { Close(); _restart(); }
    private void Continue_OnClick(object sender, RoutedEventArgs e) => Close();
    private void TitleBar_OnMouseLeftButtonDown(object sender,
        MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        e.Handled = true;
    }
}
