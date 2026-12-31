using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Text.Json;
using System.Globalization;
using System.Windows.Input;
using FusePlayer.Models;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private ThemeSettings _themeBeforePreview = new(), _themeDraft = new();
    private bool _populatingTheme;
    private ComboBox _themeChoice = null!, _themeBase = null!, _themeBackground = null!, _themeText = null!,
        _themeCards = null!, _themeCorners = null!;
    private Button _themeAccent = null!;
    private Border _themeAccentSwatch = null!;
    private TextBlock _themeAccentValue = null!;
    private ComboBox _themeOrange = null!;
    private TextBox _themeTransparency = null!;
    private FuzeNumericStepButtons _themeTransparencySteps = null!;
    private TextBlock _themeContrastWarning = null!;
    private string _nonThemeBaseline = string.Empty;

    public ThemeSettings ThemeSettings => _themeDraft.ValidatedCopy();
    // Theme, text disclosure, contextual menu and card shortcut drafts share a presentation-only save path;
    // Navigation retention also uses this lightweight save path: it does not
    // require playback reconfiguration or a catalogue/card rebuild.
    public bool HasNonPresentationChanges => _nonThemeBaseline != NonThemeFingerprint();

    private void CaptureThemeEditorBaseline() => _nonThemeBaseline = NonThemeFingerprint();

    private string NonThemeFingerprint() => JsonSerializer.Serialize(new
    {
        KeepLibraryHardDrivesActive, HideLibrarySidebarScrollbar, HideLibraryHomeNavigation,
        HideLibraryPlaylistsNavigation, WatchedThresholdMode, WatchedThresholdValue,
        StartedThresholdMode, StartedThresholdValue, MarkEpisodeWatchedOnNextEpisode,
        NextEpisodeWatchedThresholdMode, NextEpisodeWatchedThresholdValue, InterfaceLanguage, TopmostBehavior,
        AutoAnalyzeLibraries, DisableApplicationToolTips, DisablePlayerToolTips, ShowMediaCast, ShowOtherMedia,
        ShowOtherMediaSameGenre, ShowRelatedMedia, ShowMediaTrailer, PreferredCertificationCountry,
        FileAssociationsEnabled, FileAssociationExtensions, CustomFileAssociationTypes, RememberMediaSettings,
        RecentMediaRetentionDays, DiagnosticLoggingEnabled,
        AutoSelectPreferredAudio, PreferredAudioProfile, AutoSelectPreferredSubtitle, PreferredSubtitleProfile,
        AlwaysPrioritizeForcedSubtitles, PreferredForcedSubtitleProfile, HomeSections,
        SubtitleAutoAlignmentEnabled, AudioAutoAlignmentEnabled, DisplayRefresh = RefreshSettingsFingerprint(),
        DisplayOptions = _displayOptions, LibrarySortOptions = _librarySortOptions, PlaylistSortOptions = _playlistSortOptions
    });

    private object RefreshSettingsFingerprint()
    {
        var settings = DisplayRefreshSettings;
        // Monitor enumeration changes display labels asynchronously; it must not
        // turn a theme-only save into a player reconfiguration/catalogue refresh.
        return new
        {
            settings.Mode, settings.Target, settings.DelaySeconds, settings.RestoreAfterPlayback,
            DisplayId = settings.Target == DisplayRefreshTarget.SpecificScreen && settings.Mode != DisplayRefreshMode.Disabled
                ? settings.DisplayId : string.Empty
        };
    }

    private void InitializeThemeEditor()
    {
        _themeBeforePreview = ThemeService.Current;
        _themeDraft = _themeBeforePreview.ValidatedCopy();
        var panel = new StackPanel();
        var surface = new SettingGroup
        {
            Title = "Apparence",
            Description = "Aperçu immédiat dans toute l’interface. Enregistrer conserve le choix ; Annuler rétablit l’apparence précédente. Les images média restent inchangées.",
            Content = panel
        };
        ThemeSettingsHost.Child = surface;
        ComboBox Combo(string label, params (string Label, object Value)[] choices)
        {
            var combo = new ComboBox { Style = (Style)FindResource("SettingsComboBox"), Width = 230, Height = 38 };
            foreach (var choice in choices) combo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Value });
            AddRow(label, combo);
            return combo;
        }
        void AddRow(string label, FrameworkElement control)
        {
            control.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(new SettingItem { Title = label, Description = label switch
            {
                "Thème actif" => "Applique immédiatement le thème choisi à toutes les fenêtres Fuze.",
                "Base du thème personnalisé" => "Définit la palette de référence utilisée pour personnaliser le thème.",
                "Couleur d’accent" => "Définit la couleur principale utilisée pour les accents de l’interface. Cliquez sur l’aperçu pour choisir librement une couleur.",
                "Intensité de la couleur d’accent" => "Ajuste l’intensité de la couleur choisie, de Très faible à Très fort. Normal conserve le rendu standard de Fuze.",
                "Style de fond" => "Choisit une surface unie ou l’illustration de fond atténuée.",
                "Transparence des surfaces" => "Saisissez un pourcentage de 0 à 25 %. Les images des médias restent inchangées.",
                "Contraste du texte" => "Ajuste la lisibilité des textes selon vos préférences.",
                "Apparence des cartes" => "Choisit la présentation visuelle des cartes média.",
                "Arrondi des coins" => "Applique le même arrondi à tous les contrôles thémés.",
                _ => string.Empty
            }, Content = control });
        }
        static void Select(ComboBox combo, object value) => combo.SelectedItem =
            combo.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, value));
        static T Selected<T>(ComboBox combo, T fallback) => (combo.SelectedItem as ComboBoxItem)?.Tag is T value ? value : fallback;

        _themeChoice = Combo("Thème actif", Enum.GetValues<FuseTheme>().Select(theme =>
            (ThemeService.DisplayName(theme), (object)theme)).ToArray());
        _themeBase = Combo("Base du thème personnalisé", Enum.GetValues<FuseTheme>().Where(theme => theme != FuseTheme.Custom)
            .Select(theme => (ThemeService.DisplayName(theme), (object)theme)).ToArray());
        var accentContent = new StackPanel { Orientation = Orientation.Horizontal };
        _themeAccentSwatch = new Border { Width = 26, Height = 22, BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 10, 0) };
        _themeAccentSwatch.SetResourceReference(Border.BorderBrushProperty, "BorderDefault");
        ThemeService.BindCorner(_themeAccentSwatch, "ControlCornerRadius");
        _themeAccentValue = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Cascadia Mono") };
        _themeAccentValue.SetResourceReference(SettingPresentation.ForegroundProperty, "TextPrimary");
        accentContent.Children.Add(_themeAccentSwatch);
        accentContent.Children.Add(_themeAccentValue);
        _themeAccent = new Button { Style = (Style)FindResource("FuseSettingsButton"), Width = 230, Content = accentContent, ToolTip = "Choisir la couleur d’accent" };
        AutomationProperties.SetName(_themeAccent, "Choisir la couleur d’accent");
        AddRow("Couleur d’accent", _themeAccent);
        _themeOrange = Combo("Intensité de la couleur d’accent", new[] { "Très faible", "Faible", "Normal", "Fort", "Très fort" }
            .Select((label, index) => (label, (object)ThemeAppearance.AccentIntensityLevels[index])).ToArray());
        _themeBackground = Combo("Style de fond", ("Uni", ThemeBackground.Solid), ("Backdrop", ThemeBackground.Backdrop),
            ("Backdrop atténué", ThemeBackground.MutedBackdrop));
        _themeTransparency = new TextBox { Style = (Style)FindResource("FuseSettingsNumberBox") };
        AutomationProperties.SetName(_themeTransparency, LocalizationService.Get("Transparence des surfaces en pourcentage"));
        var percentageControl = new Grid { Width = 230 };
        percentageControl.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        percentageControl.ColumnDefinitions.Add(new ColumnDefinition());
        percentageControl.Children.Add(_themeTransparency);
        var percentUnit = new TextBlock { Text = "%", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        percentUnit.SetResourceReference(SettingPresentation.ForegroundProperty, "TextSecondary");
        Grid.SetColumn(percentUnit, 1);
        percentageControl.Children.Add(percentUnit);
        _themeTransparencySteps = new FuzeNumericStepButtons(_themeTransparency, minimum: 0,
            maximum: ThemeAppearance.MaximumTransparency * 100, step: 1,
            lastValid: () => _themeDraft.Effective.Transparency * 100);
        AddRow("Transparence des surfaces", percentageControl);
        _themeText = Combo("Contraste du texte", ("Doux", ThemeTextContrast.Soft), ("Normal", ThemeTextContrast.Normal), ("Élevé", ThemeTextContrast.High));
        _themeCards = Combo("Apparence des cartes", ("Minimal", ThemeCardStyle.Minimal), ("Fuze", ThemeCardStyle.Fuse), ("Accentué", ThemeCardStyle.Emphasized));
        _themeCorners = Combo("Arrondi des coins", ("Carré", ThemeCorners.Square), ("Léger", ThemeCorners.Slight),
            ("Normal", ThemeCorners.Normal), ("Très arrondi", ThemeCorners.Rounded));
        _themeContrastWarning = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 11.5 };
        _themeContrastWarning.SetResourceReference(SettingPresentation.ForegroundProperty, "Warning");
        panel.Children.Add(_themeContrastWarning);

        void Populate()
        {
            _populatingTheme = true;
            try
            {
                var a = _themeDraft.Effective;
                Select(_themeChoice, _themeDraft.Selected);
                Select(_themeBase, a.BaseTheme);
                UpdateAccentPreview();
                Select(_themeOrange, a.OrangeIntensity);
                Select(_themeBackground, a.Background);
                _themeTransparency.Text = FormatTransparencyPercentage(a.Transparency);
                UpdateTransparencyInputState();
                Select(_themeText, a.TextContrast);
                Select(_themeCards, a.Cards);
                Select(_themeCorners, a.Corners);
                UpdateWarning();
            }
            finally { _populatingTheme = false; }
            _settingDependencies.RefreshFor(_themeChoice, _themeBase);
        }
        void UpdateAccentPreview()
        {
            var accent = _themeDraft.Effective.Accent;
            _themeAccentValue.Text = accent;
            _themeAccentSwatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accent));
        }
        void UpdateWarning() => _themeContrastWarning.Text = LocalizationService.Get(_themeDraft.Effective.BaseTheme == FuseTheme.HighContrast
                ? "Contraste élevé : les transparences et les backdrops sont limités pour préserver la lisibilité."
                : ThemeService.AccentContrast(_themeDraft.Effective) < 3
                    ? "La couleur choisie est conservée. Les textes sur l’accent et les contrôles critiques utilisent une variante lisible si nécessaire."
                    : string.Empty);
        void Edit(Action<ThemeAppearance> edit)
        {
            if (_populatingTheme) return;
            var a = _themeDraft.Effective;
            edit(a);
            _themeDraft.Custom = a.ValidatedCopy();
            _themeDraft.Selected = FuseTheme.Custom;
            _populatingTheme = true;
            Select(_themeChoice, FuseTheme.Custom);
            if (a.BaseTheme == FuseTheme.HighContrast)
            {
                // The high-contrast theme disables surface transparency. Do not
                // leave invalid editing text in a field the user can no longer correct.
                _themeTransparency.Text = FormatTransparencyPercentage(a.Transparency);
                UpdateTransparencyInputState();
            }
            _populatingTheme = false;
            _settingDependencies.RefreshFor(_themeChoice, _themeBase);
            ThemeService.Apply(_themeDraft);
            UpdateWarning();
        }
        _themeChoice.SelectionChanged += (_, _) =>
        {
            if (_populatingTheme) return;
            _themeDraft.Selected = Selected(_themeChoice, FuseTheme.Dark);
            Populate();
            ThemeService.Apply(_themeDraft);
        };
        _themeBase.SelectionChanged += (_, _) => Edit(a => a.BaseTheme = Selected(_themeBase, FuseTheme.Dark));
        _themeAccent.Click += (_, _) =>
        {
            if (_populatingTheme) return;
            var before = _themeDraft.ValidatedCopy();
            var picker = new AccentColorDialog(before.Effective);
            picker.PreviewChanged += accent =>
            {
                if (!IsVisible || Dispatcher.HasShutdownStarted) return;
                _themeDraft = before.WithAccent(accent);
                ThemeService.Apply(_themeDraft);
                UpdateAccentPreview();
                UpdateWarning();
            };
            var accepted = false;
            try { accepted = SecondaryWindowService.ShowDialog(picker, this) == true && picker.Confirmed; }
            finally
            {
                // X/Cancel/Escape restore exactly the draft before this picker;
                // closing the outer settings restores its original saved theme.
                _themeDraft = accepted ? before.WithAccent(picker.SelectedHex) : before;
                if (IsVisible && !Dispatcher.HasShutdownStarted)
                {
                    ThemeService.Apply(_themeDraft);
                    Populate();
                }
            }
        };
        _themeOrange.SelectionChanged += (_, _) => Edit(a => a.OrangeIntensity = Selected(_themeOrange, 1d));
        _themeBackground.SelectionChanged += (_, _) => Edit(a => a.Background = Selected(_themeBackground, ThemeBackground.Backdrop));
        _themeTransparency.TextChanged += (_, _) =>
        {
            if (_populatingTheme) return;
            UpdateTransparencyInputState();
            // Empty/partial/out-of-range editing leaves the last valid preview
            // intact. Saving validates the visible input instead of silently clamping it.
            if (TryReadTransparencyPercentage(out var percentage)) Edit(a => a.Transparency = percentage / 100);
        };
        _themeTransparency.PreviewTextInput += (_, args) =>
            args.Handled = args.Text.Any(character => !char.IsAsciiDigit(character) && character is not ('.' or ','));
        DataObject.AddPastingHandler(_themeTransparency, (_, args) =>
        {
            if (args.DataObject.GetData(DataFormats.UnicodeText) is not string pasted)
            {
                args.CancelCommand();
                return;
            }
            var number = pasted.Trim().TrimEnd('%').Trim();
            if (number.Any(character => !char.IsAsciiDigit(character) && character is not ('.' or ','))) args.CancelCommand();
            else args.DataObject = new DataObject(DataFormats.UnicodeText, number);
        });
        _themeTransparency.LostKeyboardFocus += (_, _) =>
        {
            if (TryReadTransparencyPercentage(out var percentage))
                _themeTransparency.Text = FormatTransparencyPercentage(percentage / 100);
        };
        _themeText.SelectionChanged += (_, _) => Edit(a => a.TextContrast = Selected(_themeText, ThemeTextContrast.Normal));
        _themeCards.SelectionChanged += (_, _) => Edit(a => a.Cards = Selected(_themeCards, ThemeCardStyle.Fuse));
        _themeCorners.SelectionChanged += (_, _) => Edit(a => a.Corners = Selected(_themeCorners, ThemeCorners.Normal));
        Populate();
        _settingDependencies.Add(SettingDependencies.Item(_themeBase),
            () => _themeDraft.Selected == FuseTheme.Custom, _themeChoice);
        _settingDependencies.Add(SettingDependencies.Item(_themeTransparency),
            () => _themeDraft.Effective.BaseTheme != FuseTheme.HighContrast, _themeChoice, _themeBase);
        _settingDependencies.Add(SettingDependencies.Item(_themeBackground),
            () => _themeDraft.Effective.BaseTheme != FuseTheme.HighContrast, _themeChoice, _themeBase);
        Closed += (_, _) =>
        {
            if (DialogResult != true && !SettingsImported) ThemeService.Apply(_themeBeforePreview);
        };
    }

    private bool ValidateThemeEditor()
    {
        if (!TryReadTransparencyPercentage(out _))
        {
            FuzeMessageBox.Show(this, "La transparence doit être un nombre compris entre 0 et 25 %.",
                "Transparence des surfaces", MessageBoxButton.OK, MessageBoxImage.Warning);
            _themeTransparency.Focus();
            _themeTransparency.SelectAll();
            return false;
        }
        if (ThemeAppearance.IsColor(_themeDraft.Effective.Accent)) return true;
        FuzeMessageBox.Show(this, "La couleur d’accent doit être au format #RRGGBB.",
            "Thème personnalisé", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private static string FormatTransparencyPercentage(double fraction) =>
        FuzeNumericStepButtons.Format(fraction * 100);

    private bool TryReadTransparencyPercentage(out double percentage) =>
        _themeTransparencySteps.TryRead(out percentage);

    private void UpdateTransparencyInputState()
    {
        var valid = TryReadTransparencyPercentage(out _);
        _themeTransparency.SetResourceReference(Control.BorderBrushProperty, valid ? "BorderDefault" : "Error");
        var explanation = LocalizationService.Get(valid
            ? "0 à 25 %. Saisie directe ; les flèches Haut / Bas ajustent la valeur de 1 %."
            : "La transparence doit être un nombre compris entre 0 et 25 %.");
        _themeTransparency.ToolTip = explanation;
        AutomationProperties.SetHelpText(_themeTransparency, explanation);
    }
}
