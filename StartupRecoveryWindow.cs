using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

namespace FusePlayer;

/// <summary>Read-only recovery content, hosted in the existing bootstrap shell.</summary>
internal sealed class StartupRecoveryView : UserControl
{
    private readonly TextBlock _status;
    private readonly StartupCoordinator _startup;
    internal StartupRecoveryView(StartupCoordinator startup, string reason)
    {
        _startup = startup;
        Style = new Style(typeof(UserControl));
        UseLayoutRounding = true; SnapsToDevicePixels = true;
        var palette = StartupVisualPalette.Capture();
        Background = new SolidColorBrush(palette.Background);
        Foreground = new SolidColorBrush(palette.Foreground);
        Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("/Fuze;component/Themes/StartupChrome.xaml", UriKind.Relative) });
        Resources["TextOnImage"] = Foreground;
        Resources["IconAccentBrush"] = new SolidColorBrush(palette.Accent);
        Resources["MenuItemHoverBackground"] = new SolidColorBrush(palette.Hover);
        Resources["StartupHoverForeground"] = new SolidColorBrush(palette.HoverForeground);
        Resources["CornerShape003"] = palette.Corner;
        var panel = new StackPanel { Margin = new Thickness(28), MaxWidth = 720 };
        panel.Children.Add(Text("Démarrage sécurisé", 24));
        panel.Children.Add(Text("Centre de santé / récupération", 16));
        panel.Children.Add(Text(StartupRecoveryCopy.Reason(reason)));
        if (!string.IsNullOrWhiteSpace(startup.DiagnosticId))
            panel.Children.Add(Text(LocalizationService.Format("Étape : {0}", LocalizationService.Get(startup.FailurePhaseLabel)) +
                "\n" + LocalizationService.Format("Diagnostic : {0}", startup.DiagnosticId)));
        panel.Children.Add(Text("Vos médias, états de lecture, playlists et paramètres ne sont pas modifiés. Ce mode ne lance aucune synchronisation, migration, aucun préchargement ni travail de maintenance."));
        panel.Children.Add(Text(LocalizationService.Format("Paramètres essentiels (lecture seule) : thème {0} · accent {1}",
            ThemeService.Current.Selected, ThemeService.Current.Effective.Accent)));
        _status = Text("Catalogue : vérification d’accès en lecture seule…");
        _status.SetValue(System.Windows.Automation.AutomationProperties.LiveSettingProperty,
            System.Windows.Automation.AutomationLiveSetting.Polite);
        panel.Children.Add(_status);
        AddAction("Réessayer un démarrage normal", () => { ((App)Application.Current).RestartStartup(false); return Task.CompletedTask; });
        AddAction("Ouvrir le diagnostic", async () => { if (await StartupRecoveryActions.OpenDiagnosticAsync(startup) is { } message) _status.Text = LocalizationService.Get(message); });
        AddAction("Copier le diagnostic", async () => { if (await StartupRecoveryActions.CopyDiagnosticAsync(startup) is { } message) _status.Text = LocalizationService.Get(message); });
        AddAction("Vérifier l’intégrité du catalogue (lecture seule)", ProbeIntegrityAsync);
        AddAction("Fermer Fuze", () => { ((App)Application.Current).RequestStartupClose(); return Task.CompletedTask; });
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Loaded += async (_, _) =>
        {
            try { _status.Text = await Task.Run(() => ProbeDatabase(integrity: false), startup.Cancellation); }
            catch (OperationCanceledException) when (startup.IsClosing) { }
            catch (Exception error) { _status.Text = LocalizationService.Format("Catalogue inaccessible en lecture seule : {0}", error.Message); startup.Diagnostic("SAFE_STARTUP_READ_ONLY_PROBE_FAILED", error.ToString()); }
        };

        void AddAction(string label, Func<Task> action)
        {
            var button = new Button { Content = LocalizationService.Get(label), Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += async (_, _) =>
            {
                button.IsEnabled = false;
                try { await action(); }
                catch (Exception error) { _status.Text = LocalizationService.Format("L’action n’a pas pu être terminée : {0}", error.Message); startup.Diagnostic("STARTUP_RECOVERY_ACTION_FAILED", error.ToString()); }
                finally { button.IsEnabled = true; }
            };
            panel.Children.Add(button);
        }
    }

    private static TextBlock Text(string value, double size = 14) => new()
    { Text = LocalizationService.Get(value), FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };

    private async Task ProbeIntegrityAsync()
    {
        _status.Text = LocalizationService.Get("Vérification du catalogue en cours. Vous pouvez toujours fermer Fuze.");
        _status.Text = await Task.Run(() => ProbeDatabase(integrity: true), _startup.Cancellation);
    }

    private static string ProbeDatabase(bool integrity)
    {
        var path = FuzeCatalogDatabase.DatabasePath;
        if (!File.Exists(path)) return LocalizationService.Get("Aucun catalogue présent à cet emplacement. Aucune base vide n’a été créée.") + "\n" + path;
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = integrity ? "PRAGMA quick_check" : "PRAGMA user_version";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read() && rows.Count < 20) rows.Add(reader.GetValue(0).ToString() ?? "");
        return LocalizationService.Format(integrity ? "Vérification SQLite : {0}" : "Catalogue accessible en lecture seule — schéma {0}",
            string.Join("\n", rows)) + "\n" + path;
    }
}

/// <summary>Last resort only when the minimal MainWindow itself cannot exist.</summary>
internal sealed class StartupRecoveryWindow : Window
{
    internal StartupRecoveryWindow(StartupCoordinator startup, string reason)
    {
        Style = new Style(typeof(Window));
        Title = LocalizationService.Get("Fuze — Récupération");
        Width = 780; Height = 620; MinWidth = 420; MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var palette = StartupVisualPalette.Capture();
        Icon = palette.Icon;
        Content = new StartupRecoveryView(startup, reason);
        SecondaryWindowService.SetExempt(this, true);
        Closing += (_, _) => ((App)Application.Current).RequestStartupClose();
    }
}
