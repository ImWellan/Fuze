using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

public partial class TmdbSettingsDialog : Window
{
    private const string SignUpUrl = "https://www.themoviedb.org/signup";
    private const string ApiSettingsUrl = "https://www.themoviedb.org/settings/api";
    private readonly TmdbCredentialStore _credentials = new();
    private readonly SettingDependencies _settingDependencies = new();
    private double _scrollOffsetBeforeHelp;

    public TmdbSettingsDialog(bool showStartupReminder = false)
    {
        InitializeComponent();
        if (showStartupReminder)
        {
            ShowReminder(true);
            Loaded += (_, _) => LaterButton.Focus();
        }
        SuppressReminderToggle.IsChecked = TmdbReminderPreference.IsSuppressed;
        _settingDependencies.Add(RemoveTokenButton, () => _credentials.HasToken);
        Closed += (_, _) => _settingDependencies.Dispose();
        SavedTokenStateText.Text = _credentials.HasToken
            ? LocalizationService.Get("Un jeton TMDB est déjà enregistré. Laissez le champ vide pour le conserver.")
            : LocalizationService.Get("Aucun jeton TMDB n’est enregistré. Créez-en un dans les paramètres API de votre compte TMDB.");
        LocalizationService.ApplyToWindow(this);
    }

    private void ShowReminder(bool show)
    {
        var reminderVisibility = show ? Visibility.Visible : Visibility.Collapsed;
        var formVisibility = show ? Visibility.Collapsed : Visibility.Visible;
        ReminderDescription.Visibility = ReminderActions.Visibility = reminderVisibility;
        FormDescription.Visibility = TokenForm.Visibility = FormActions.Visibility = formVisibility;
    }

    private void Configure_OnClick(object sender, RoutedEventArgs e)
    {
        ShowReminder(false);
        TokenPasswordBox.Focus();
    }

    private void Help_OnClick(object sender, RoutedEventArgs e) =>
        SetHelpVisible(HelpPanel.Visibility != Visibility.Visible);

    private void SetHelpVisible(bool show)
    {
        if (show) _scrollOffsetBeforeHelp = BodyViewport.VerticalOffset;
        HelpPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HelpButton.Content = LocalizationService.Get(show ? "Masquer les étapes" : "Comment connecter TMDB ?");
        if (show)
            BodyViewport.ScrollToTop();
        else
            BodyViewport.ScrollToVerticalOffset(_scrollOffsetBeforeHelp);
    }

    private void CreateAccount_OnClick(object sender, RoutedEventArgs e) => OpenTmdbPage(SignUpUrl);

    private void OpenApiSettings_OnClick(object sender, RoutedEventArgs e) => OpenTmdbPage(ApiSettingsUrl);

    private void OpenTmdbPage(string url)
    {
        ActionErrorText.Visibility = Visibility.Collapsed;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            ShowActionError(LocalizationService.Format("Impossible d’ouvrir le navigateur. Ouvrez cette adresse manuellement : {0}", url));
        }
    }

    private void SuppressReminder_OnClick(object sender, RoutedEventArgs e)
    {
        ActionErrorText.Visibility = Visibility.Collapsed;
        var suppress = SuppressReminderToggle.IsChecked == true;
        if (!TmdbReminderPreference.TrySave(suppress))
        {
            SuppressReminderToggle.IsChecked = TmdbReminderPreference.IsSuppressed;
            ShowActionError(LocalizationService.Get("Le réglage du rappel n’a pas pu être enregistré."));
        }
    }

    private void ShowActionError(string message)
    {
        ActionErrorText.Text = message;
        ActionErrorText.Visibility = Visibility.Visible;
        ActionErrorText.BringIntoView();
    }

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TokenPasswordBox.Password) && !_credentials.HasToken)
        {
            SavedTokenStateText.Text = LocalizationService.Get("Collez votre jeton d’accès en lecture avant d’enregistrer.");
            TokenPasswordBox.Focus();
            return;
        }
        if (!string.IsNullOrWhiteSpace(TokenPasswordBox.Password) &&
            !_credentials.SaveToken(TokenPasswordBox.Password))
        {
            SavedTokenStateText.Text = LocalizationService.Get("Le jeton TMDB n’a pas pu être enregistré.");
            return;
        }

        DialogResult = true;
    }

    private void RemoveToken_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_credentials.DeleteToken())
        {
            SavedTokenStateText.Text = LocalizationService.Get("Le jeton TMDB n’a pas pu être supprimé.");
            return;
        }

        TokenPasswordBox.Clear();
        _settingDependencies.Refresh();
        SavedTokenStateText.Text = LocalizationService.Get("Le jeton TMDB a été supprimé.");
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (HelpPanel.Visibility == Visibility.Visible)
            {
                SetHelpVisible(false);
                HelpButton.Focus();
            }
            else
                DialogResult = false;
            e.Handled = true;
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }
}
