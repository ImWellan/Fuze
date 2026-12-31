using System.Windows;
using System.Windows.Input;
using System.Diagnostics;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class ConfirmCloseDialog : Window
{
    private readonly bool _requireExplicitConfirmation;
    private DispatcherTimer? _autoDismissTimer;
    private long _autoDismissStarted;
    private int _autoDismissSeconds, _autoDismissDisplayed = -1;
    private bool _autoDismissEnded;

    public ConfirmCloseDialog()
        : this("Fermer Fuze", "Fermer Fuze ?",
            "La lecture en cours sera arrêtée et la session sera enregistrée.",
            "Fermer Fuze")
    {
    }

    public ConfirmCloseDialog(string title, string question, string description,
        string confirmLabel, bool showApplyToAll = false,
        bool destructive = false, bool expandForLongDescription = false,
        bool requireExplicitConfirmation = false)
    {
        _requireExplicitConfirmation = requireExplicitConfirmation;
        InitializeComponent();
        Title = LocalizationService.Get(title);
        DialogTitleTextBlock.Text = LocalizationService.Get(title);
        DialogQuestionTextBlock.Text = LocalizationService.Get(question);
        DialogDescriptionTextBlock.Text = LocalizationService.Get(description);
        DialogConfirmButton.Content = LocalizationService.Get(confirmLabel);
        if (expandForLongDescription)
        {
            // Les confirmations de playlist contiennent un avertissement
            // volontairement détaillé. Leur largeur supplémentaire permet au
            // texte de se replier proprement sans couper la fin du message,
            // tout en conservant la même structure et les mêmes marges Fuse.
            Width = 620;
        }
        if (destructive)
            DialogConfirmButton.Style = (Style)FindResource("DestructiveTextButton");
        if (showApplyToAll)
        {
            ApplyToAllCheckBox.Visibility = Visibility.Visible;
        }
        if (requireExplicitConfirmation)
        {
            // Opt-in for sensitive actions: no default Enter confirmation.
            // Keep existing confirmations unchanged unless explicitly requested.
            DialogConfirmButton.IsDefault = false;
            if (destructive)
            {
                // Let the shared sensitive-action style supply its theme colors,
                // instead of the accent values used by the standard confirmation.
                DialogConfirmButton.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
                DialogConfirmButton.ClearValue(System.Windows.Controls.Control.BorderBrushProperty);
                DialogConfirmButton.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
            }
            DialogQuestionTextBlock.TextWrapping = TextWrapping.Wrap;
            DialogTitleTextBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            ConfirmationViewport.Focusable = false;
            MaxHeight = 640;
            SecondaryWindowService.SetContentViewport(this, ConfirmationViewport);
            Loaded += (_, _) => DialogCancelButton.Focus();
        }
        LocalizationService.ApplyToWindow(this);
    }

    public bool Confirmed { get; private set; }
    public bool ApplyToAll => ApplyToAllCheckBox.IsChecked == true;

    internal void SetReturnAction()
        => SetCancelActionLabel("Retour");

    internal void SetCancelActionLabel(string text)
    {
        var label = LocalizationService.Get(text);
        DialogCancelButton.Content = label;
        DialogTitleCloseButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(DialogTitleCloseButton, label);
    }

    // Opt-in informational notice only. Expiration always cancels; it never
    // confirms an action, starts a recheck or changes any application preference.
    internal void EnableAutoDismiss(int seconds, string closeLabel)
    {
        if (seconds <= 0 || _autoDismissTimer is not null) throw new ArgumentOutOfRangeException(nameof(seconds));
        _autoDismissSeconds = seconds;
        DialogCancelButton.Content = LocalizationService.Get(closeLabel);
        AutoDismissTextBlock.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(AutoDismissTextBlock,
            System.Windows.Automation.AutomationLiveSetting.Polite);
        UpdateAutoDismissText(seconds);
        _autoDismissTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _autoDismissTimer.Tick += AutoDismiss_OnTick;
        ContentRendered += (_, _) =>
        {
            if (_autoDismissStarted != 0 || _autoDismissEnded) return;
            _autoDismissStarted = Stopwatch.GetTimestamp();
            _autoDismissTimer?.Start();
        };
        Closed += (_, _) => StopAutoDismiss();
    }

    internal void UseCloseOnly()
    {
        DialogCancelButton.Visibility = Visibility.Collapsed;
        DialogConfirmButton.Content = LocalizationService.Get("Fermer");
        DialogConfirmButton.IsDefault = true;
        Loaded += (_, _) => DialogConfirmButton.Focus();
    }

    private void AutoDismiss_OnTick(object? sender, EventArgs args)
    {
        if (_autoDismissEnded || !IsVisible) return;
        var remaining = (int)Math.Ceiling(_autoDismissSeconds - Stopwatch.GetElapsedTime(_autoDismissStarted).TotalSeconds);
        if (remaining <= 0) { Cancel_OnClick(this, new RoutedEventArgs()); return; }
        UpdateAutoDismissText(remaining);
    }

    private void UpdateAutoDismissText(int seconds)
    {
        if (_autoDismissDisplayed == seconds) return;
        _autoDismissDisplayed = seconds;
        AutoDismissTextBlock.Text = seconds == 1
            ? LocalizationService.Get("Cette fenêtre se fermera dans 1 seconde.")
            : LocalizationService.Format("Cette fenêtre se fermera dans {0} secondes.", seconds);
    }

    private void StopAutoDismiss()
    {
        _autoDismissEnded = true;
        _autoDismissTimer?.Stop();
    }

    // Business-owned detail content inside the existing confirmation shell.
    // Ordinary text confirmations keep their layout, focus and key handling.
    internal void SetStructuredDetails(FrameworkElement details, double width = 1040, double maxHeight = 720)
    {
        StructuredDetailsHost.Content = details;
        StructuredDetailsHost.Visibility = Visibility.Visible;
        Width = width;
        MaxHeight = maxHeight;
        DialogQuestionTextBlock.TextWrapping = TextWrapping.Wrap;
        DialogTitleTextBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        SecondaryWindowService.SetContentViewport(this, ConfirmationViewport);
    }

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        StopAutoDismiss();
        Confirmed = true;
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        StopAutoDismiss();
        Confirmed = false;
        DialogResult = false;
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !_requireExplicitConfirmation)
        {
            Confirm_OnClick(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Cancel_OnClick(sender, e);
            e.Handled = true;
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        DragMove();
        e.Handled = true;
    }
}
