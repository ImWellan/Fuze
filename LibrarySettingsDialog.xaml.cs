using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using FusePlayer.Controls;
using FusePlayer.Services;
using FusePlayer.Dialogs;
using FusePlayer.Models;

namespace FusePlayer;

public sealed record PrimaryApplicationSettingsData(
    string InterfaceLanguage,
    string TopmostBehavior,
    bool AutoAnalyzeLibraries,
    bool DisableApplicationToolTips,
    bool DisablePlayerToolTips,
    bool ShowMediaCast,
    bool ShowOtherMedia,
    bool ShowOtherMediaSameGenre,
    bool ShowRelatedMedia,
    bool ShowMediaTrailer,
    string PreferredCertificationCountry,
    bool FileAssociationsEnabled,
    IReadOnlyList<string> FileAssociationExtensions,
    IReadOnlyList<CustomFileAssociationData> CustomFileAssociationTypes,
    bool RememberMediaSettings,
    int RecentMediaRetentionDays,
    bool DiagnosticLoggingEnabled,
    bool AutoSelectPreferredAudio,
    string PreferredAudioProfile,
    bool AutoSelectPreferredSubtitle,
    string PreferredSubtitleProfile,
    bool AlwaysPrioritizeForcedSubtitles,
    string PreferredForcedSubtitleProfile,
    BigInteger? NavigationHistoryRetentionDays = null,
    bool DisableAudioByDefault = false,
    bool DisableSubtitlesByDefault = false,
    bool SubtitleAutoAlignmentEnabled = false,
    bool AudioAutoAlignmentEnabled = false);

public partial class LibrarySettingsDialog : Window
{
    internal bool SubtitleAutoAlignmentEnabled => SubtitleAutoAlignmentCheckBox.IsChecked == true;
    internal bool AudioAutoAlignmentEnabled => AudioAutoAlignmentCheckBox.IsChecked == true;
    private bool _primarySettingsInitialized;
    private readonly Dictionary<string, double> _settingsSectionOffsets = new(StringComparer.Ordinal);
    private string? _activeSettingsCategory;
    private readonly SettingsKeywordSearch _keywordSearch;
    private readonly Action<string, MenuOptionPreferences> _optionsChanged;
    private readonly IReadOnlyList<string> _displayKeys;
    private readonly IReadOnlyList<string> _librarySortKeys;
    private readonly IReadOnlyList<string> _playlistSortKeys;
    private MenuOptionPreferences _displayOptions;
    private MenuOptionPreferences _librarySortOptions;
    private MenuOptionPreferences _playlistSortOptions;
    private readonly List<CustomFileAssociationData> _customFileAssociationTypes = [];
    private readonly Dictionary<string, Grid> _customFileAssociationRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly FuzeBackupService _backupService = new();
    private FuzeBackupPreferences _backupPreferences = new();
    private bool _backupSettingsInitialized;
    public Func<bool>? PrepareBackupRequested { get; set; }
    public Func<bool>? CanRestoreRequested { get; set; }
    public Func<string, Task<bool>>? UndoOperationRequested { get; set; }

    public string InterfaceLanguage => GetSelectedTag(InterfaceLanguageComboBox, InterfaceLanguages.DefaultCode);
    public string TopmostBehavior => GetSelectedTag(TopmostBehaviorComboBox, "always");
    public bool AutoAnalyzeLibraries => AutoAnalyzeLibrariesCheckBox.IsChecked == true;
    public bool DisableApplicationToolTips => ApplicationToolTipsEnabledCheckBox.IsChecked != true;
    public bool DisablePlayerToolTips => PlayerToolTipsEnabledCheckBox.IsChecked != true;
    public bool ShowMediaCast => ShowMediaCastCheckBox.IsChecked == true;
    public bool ShowOtherMedia => ShowOtherMediaCheckBox.IsChecked == true;
    public bool ShowOtherMediaSameGenre => ShowOtherMediaSameGenreCheckBox.IsChecked == true;
    public bool ShowRelatedMedia => ShowRelatedMediaCheckBox.IsChecked == true;
    public bool ShowMediaTrailer => ShowMediaTrailerCheckBox.IsChecked == true;
    public string PreferredCertificationCountry =>
        GetSelectedTag(CertificationCountryComboBox, "US");
    public bool FileAssociationsEnabled => FileAssociationsEnabledCheckBox.IsChecked == true;
    public IReadOnlyList<string> FileAssociationExtensions => FileAssociationService.SupportedFileTypes
        .Select(type => type.Extension).ToArray();
    public IReadOnlyList<CustomFileAssociationData> CustomFileAssociationTypes =>
        FileAssociationService.NormalizeCustomTypes(_customFileAssociationTypes);
    public bool RememberMediaSettings => RememberMediaSettingsCheckBox.IsChecked == true;
    public int RecentMediaRetentionDays => ReadInteger(RecentMediaRetentionDaysTextBox, 0, 3650, 0);
    public BigInteger NavigationHistoryRetentionDays => _navigationHistoryRetentionDraft;
    public bool DiagnosticLoggingEnabled => DiagnosticLoggingCheckBox.IsChecked == true;
    public bool AutoSelectPreferredAudio => AutoSelectPreferredAudioCheckBox.IsChecked == true;
    public string PreferredAudioProfile => GetSelectedTag(PreferredAudioComboBox, "disabled");
    public bool AutoSelectPreferredSubtitle => AutoSelectPreferredSubtitleCheckBox.IsChecked == true;
    public string PreferredSubtitleProfile => GetSelectedTag(PreferredSubtitleComboBox, "default");
    public bool AlwaysPrioritizeForcedSubtitles => AlwaysPrioritizeForcedSubtitlesCheckBox.IsChecked == true;
    public string PreferredForcedSubtitleProfile => GetSelectedTag(PreferredForcedSubtitleComboBox, "default");
    public bool SettingsImported { get; set; }
    public bool KeepLibraryHardDrivesActive =>
        KeepLibraryHardDrivesActiveCheckBox.IsChecked == true;
    public bool HideUnownedSeasons => HideUnownedSeasonsCheckBox.IsChecked == true;
    public bool HideLibrarySidebarScrollbar =>
        HideLibrarySidebarScrollbarCheckBox.IsChecked == true;
    public bool HideLibraryHomeNavigation =>
        HideLibraryHomeNavigationCheckBox.IsChecked == true;
    public bool HideLibraryPlaylistsNavigation =>
        HideLibraryPlaylistsNavigationCheckBox.IsChecked == true;

    public string WatchedThresholdMode =>
        WatchedThresholdPercentageRadioButton.IsChecked == true
            ? "percentage"
            : "time";

    public double WatchedThresholdValue =>
        int.TryParse(WatchedThresholdValueTextBox.Text,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 5d;

    public string StartedThresholdMode =>
        StartedThresholdPercentageRadioButton.IsChecked == true
            ? "percentage"
            : "time";

    public double StartedThresholdValue =>
        int.TryParse(StartedThresholdValueTextBox.Text,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 5d;

    public bool MarkEpisodeWatchedOnNextEpisode =>
        MarkEpisodeWatchedOnNextEpisodeCheckBox.IsChecked == true;

    public string NextEpisodeWatchedThresholdMode =>
        NextEpisodeWatchedThresholdPercentageRadioButton.IsChecked == true
            ? "percentage"
            : "time";

    public double NextEpisodeWatchedThresholdValue =>
        int.TryParse(NextEpisodeWatchedThresholdValueTextBox.Text,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 25d;

    public LibrarySettingsDialog(bool keepLibraryHardDrivesActive,
        bool hideUnownedSeasons,
        bool hideLibrarySidebarScrollbar,
        bool hideLibraryHomeNavigation,
        bool hideLibraryPlaylistsNavigation,
        string watchedThresholdMode, double watchedThresholdValue,
        string startedThresholdMode, double startedThresholdValue,
        bool markEpisodeWatchedOnNextEpisode,
        string nextEpisodeWatchedThresholdMode,
        double nextEpisodeWatchedThresholdValue,
        Action<string, MenuOptionPreferences> optionsChanged,
        MenuOptionPreferences displayOptions,
        MenuOptionPreferences librarySortOptions,
        MenuOptionPreferences playlistSortOptions,
        IReadOnlyList<string> displayKeys,
        IReadOnlyList<string> librarySortKeys,
        IReadOnlyList<string> playlistSortKeys,
        PrimaryApplicationSettingsData primarySettings,
        IReadOnlyList<HomeSectionSettings> homeSections,
        IReadOnlyList<(string Key, string Name)> homeLibraries,
        IReadOnlyList<CustomPlaylistData> homePlaylists,
        DisplayRefreshSettings displayRefreshSettings,
        ContextMenuSettings contextMenuSettings,
        CardQuickActionSettings cardQuickActions)
    {
        _optionsChanged = optionsChanged;
        _displayOptions = displayOptions;
        _librarySortOptions = librarySortOptions;
        _playlistSortOptions = playlistSortOptions;
        _displayKeys = displayKeys;
        _librarySortKeys = librarySortKeys;
        _playlistSortKeys = playlistSortKeys;
        InitializeComponent();
        SubtitleAutoAlignmentCheckBox.IsChecked = primarySettings.SubtitleAutoAlignmentEnabled;
        AudioAutoAlignmentCheckBox.IsChecked = primarySettings.AudioAutoAlignmentEnabled;
        InitializeNavigationRetentionEditor();
        InitializePerformanceEditor();
        InitializeTextDisclosureEditor();
        InitializeThemeEditor();
        InitializeContextMenuEditor(contextMenuSettings);
        InitializeCardQuickActionEditor(cardQuickActions);
        InitializeDisplayRefreshEditor(displayRefreshSettings);
        InitializeHomeSectionsEditor(homeSections, homeLibraries, homePlaylists);
        ActiveCacheProfileText.Text = LocalizationService.FormatKey("Settings.Storage.ActiveProfile",
            LocalizationService.Get(CacheProfileService.DisplayName(CacheProfileService.ActiveProfile)));
        InitializeBackupSettings();
        KeepLibraryHardDrivesActiveCheckBox.IsChecked = keepLibraryHardDrivesActive;
        HideUnownedSeasonsCheckBox.IsChecked = hideUnownedSeasons;
        HideLibrarySidebarScrollbarCheckBox.IsChecked = hideLibrarySidebarScrollbar;
        HideLibraryHomeNavigationCheckBox.IsChecked = hideLibraryHomeNavigation;
        HideLibraryPlaylistsNavigationCheckBox.IsChecked = hideLibraryPlaylistsNavigation;
        InitializePrimarySettings(primarySettings);
        _primarySettingsInitialized = true;
        UpdatePreferredTrackControlStates();
        var normalizedMode = watchedThresholdMode?.Trim();
        var percentage = string.IsNullOrWhiteSpace(normalizedMode) ||
            string.Equals(normalizedMode, "percentage",
                StringComparison.OrdinalIgnoreCase) || string.Equals(
                normalizedMode, "percent", StringComparison.OrdinalIgnoreCase);
        WatchedThresholdTimeRadioButton.IsChecked = !percentage;
        WatchedThresholdPercentageRadioButton.IsChecked = percentage;
        WatchedThresholdValueTextBox.Text = Math.Clamp(
                double.IsFinite(watchedThresholdValue) ? watchedThresholdValue : 5d,
                1d, percentage ? 100d : 1440d)
            .ToString("0.##", CultureInfo.InvariantCulture);
        UpdateWatchedThresholdUnit();
        var startedPercentage = string.IsNullOrWhiteSpace(startedThresholdMode) ||
            string.Equals(startedThresholdMode, "percentage",
                StringComparison.OrdinalIgnoreCase) || string.Equals(
                startedThresholdMode, "percent", StringComparison.OrdinalIgnoreCase);
        StartedThresholdTimeRadioButton.IsChecked = !startedPercentage;
        StartedThresholdPercentageRadioButton.IsChecked = startedPercentage;
        StartedThresholdValueTextBox.Text = Math.Clamp(
                double.IsFinite(startedThresholdValue) ? startedThresholdValue : 5d,
                1d, startedPercentage ? 100d : 1440d)
            .ToString("0.##", CultureInfo.InvariantCulture);
        UpdateStartedThresholdUnit();
        var nextEpisodePercentage = string.IsNullOrWhiteSpace(
                nextEpisodeWatchedThresholdMode) ||
            string.Equals(nextEpisodeWatchedThresholdMode, "percentage",
                StringComparison.OrdinalIgnoreCase) || string.Equals(
                nextEpisodeWatchedThresholdMode, "percent", StringComparison.OrdinalIgnoreCase);
        NextEpisodeWatchedThresholdTimeRadioButton.IsChecked = !nextEpisodePercentage;
        NextEpisodeWatchedThresholdPercentageRadioButton.IsChecked = nextEpisodePercentage;
        NextEpisodeWatchedThresholdValueTextBox.Text = Math.Clamp(
                double.IsFinite(nextEpisodeWatchedThresholdValue)
                    ? nextEpisodeWatchedThresholdValue : 25d,
                1d, nextEpisodePercentage ? 100d : 1440d)
            .ToString("0.##", CultureInfo.InvariantCulture);
        MarkEpisodeWatchedOnNextEpisodeCheckBox.IsChecked =
            markEpisodeWatchedOnNextEpisode;
        UpdateNextEpisodeWatchedThresholdUnit();
        UpdateNextEpisodeWatchedThresholdControls();
        InitializeSettingDependencies(primarySettings);
        LocalizationService.ApplyToWindow(this);
        CategoryList_OnSelectionChanged(CategoryList, null!);
        _keywordSearch = new SettingsKeywordSearch(CategoryList, SettingsSearchBar, SettingsSearchNote,
            new Dictionary<string, FrameworkElement>
            {
                ["General"] = GeneralPanel, ["Interface"] = InterfacePanel, ["Home"] = HomePanel,
                ["Menus"] = MenusPanel, ["PlaybackHistory"] = PlaybackHistoryPanel, ["Libraries"] = LibrariesPanel,
                ["Tmdb"] = TmdbPanel, ["Storage"] = StoragePanel, ["PhonePairing"] = PhonePairingPanel,
                ["Maintenance"] = MaintenancePanel, ["About"] = AboutPanel
            }, key => LocalizationService.GetKey("Settings.Search." + key));
        CaptureThemeEditorBaseline();
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (ValidateThemeEditor() && ValidateDisplayRefreshSettings() && ValidateCardQuickActionEditor() &&
            SaveUndoRetention()) DialogResult = true;
    }

    internal void CompleteForSetup(bool save)
    {
        if (save) Save_OnClick(this, new RoutedEventArgs());
        else DialogResult = false;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void WatchedThresholdMode_OnChecked(object sender, RoutedEventArgs e) =>
        UpdateWatchedThresholdUnit();

    private void UpdateWatchedThresholdUnit()
    {
        if (WatchedThresholdUnitTextBlock is null)
            return;

        WatchedThresholdUnitTextBlock.Text =
            WatchedThresholdPercentageRadioButton.IsChecked == true ? "%" : "min";
    }

    private void StartedThresholdMode_OnChecked(object sender, RoutedEventArgs e) =>
        UpdateStartedThresholdUnit();

    private void UpdateStartedThresholdUnit()
    {
        if (StartedThresholdUnitTextBlock is null)
            return;

        StartedThresholdUnitTextBlock.Text =
            StartedThresholdPercentageRadioButton.IsChecked == true ? "%" : "min";
    }

    private void NextEpisodeWatchedThresholdMode_OnChecked(object sender,
        RoutedEventArgs e) => UpdateNextEpisodeWatchedThresholdUnit();

    private void UpdateNextEpisodeWatchedThresholdUnit()
    {
        if (NextEpisodeWatchedThresholdUnitTextBlock is null)
            return;

        NextEpisodeWatchedThresholdUnitTextBlock.Text =
            NextEpisodeWatchedThresholdPercentageRadioButton.IsChecked == true
                ? "%" : "min";
    }

    private void MarkEpisodeWatchedOnNextEpisode_OnChanged(object sender,
        RoutedEventArgs e) => UpdateNextEpisodeWatchedThresholdControls();

    private void UpdateNextEpisodeWatchedThresholdControls()
    {
        if (NextEpisodeWatchedThresholdControlsPanel is null ||
            MarkEpisodeWatchedOnNextEpisodeCheckBox is null)
            return;

        _settingDependencies.RefreshFor(MarkEpisodeWatchedOnNextEpisodeCheckBox);
    }

    private void WatchedThresholdValueTextBox_OnPreviewTextInput(
        object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(character => !char.IsDigit(character));
    }

    private void StartedThresholdValueTextBox_OnPreviewTextInput(
        object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(character => !char.IsDigit(character));
    }

    private void NextEpisodeWatchedThresholdValueTextBox_OnPreviewTextInput(
        object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(character => !char.IsDigit(character));
    }

    private void CategoryList_OnSelectionChanged(object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListBox categories ||
            SettingsSearchPanel is null || InterfacePanel is null || GeneralPanel is null ||
            PlaybackHistoryPanel is null || LibrariesPanel is null || TmdbPanel is null || StoragePanel is null ||
            HomePanel is null || MenusPanel is null || MaintenancePanel is null || PhonePairingPanel is null ||
            AboutPanel is null || AboutContentHost is null)
            return;

        var category = (categories.SelectedItem as System.Windows.Controls.ListBoxItem)
            ?.Tag as string;
        if (category != _activeSettingsCategory && category is not null)
        {
            if (_activeSettingsCategory is not null) _settingsSectionOffsets[_activeSettingsCategory] = MainSettingsScrollViewer.VerticalOffset;
            _activeSettingsCategory = category;
            var offset = _settingsSectionOffsets.GetValueOrDefault(category);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (_activeSettingsCategory == category) MainSettingsScrollViewer.ScrollToVerticalOffset(offset);
            }));
        }
        SettingsSearchPanel.Visibility = category == "Search"
            ? Visibility.Visible : Visibility.Collapsed;
        InterfacePanel.Visibility = category == "Interface"
            ? Visibility.Visible : Visibility.Collapsed;
        GeneralPanel.Visibility = category == "General"
            ? Visibility.Visible : Visibility.Collapsed;
        PlaybackHistoryPanel.Visibility = category == "PlaybackHistory"
            ? Visibility.Visible : Visibility.Collapsed;
        LibrariesPanel.Visibility = category == "Libraries"
            ? Visibility.Visible : Visibility.Collapsed;
        TmdbPanel.Visibility = category == "Tmdb"
            ? Visibility.Visible : Visibility.Collapsed;
        StoragePanel.Visibility = category == "Storage"
            ? Visibility.Visible : Visibility.Collapsed;
        HomePanel.Visibility = category == "Home"
            ? Visibility.Visible : Visibility.Collapsed;
        MenusPanel.Visibility = category == "Menus"
            ? Visibility.Visible : Visibility.Collapsed;
        MaintenancePanel.Visibility = category == "Maintenance"
            ? Visibility.Visible : Visibility.Collapsed;
        PhonePairingPanel.Visibility = category == "PhonePairing"
            ? Visibility.Visible : Visibility.Collapsed;
        AboutPanel.Visibility = category == "About" ? Visibility.Visible : Visibility.Collapsed;
        if (category == "About" && AboutContentHost.Child is null)
        {
            var about = new FusePlayer.Controls.AboutFuzeView();
            AboutContentHost.Child = about;
            Closed += (_, _) => about.CloseUpdateView();
        }
        if (!string.IsNullOrWhiteSpace(category))
            UiPerformanceTrace.Event("MAIN_SETTINGS_SECTION_LOAD", category);
    }

    private void OpenPhonePairing_OnClick(object sender, RoutedEventArgs e) =>
        SecondaryWindowService.ShowDialog(new PhonePairingDialog(), this);

    public void SelectCategory(string category)
    {
        var showBackups = category == "Backups";
        category = category switch
        {
            "Accounts" => "PhonePairing",
            "System" or "LanguageTracks" => "PlaybackHistory",
            "MediaDetails" => "Interface",
            "FileAssociations" or "PerformanceDiagnostics" => "General",
            "Backups" or "DiagnosticConfiguration" => "Maintenance",
            _ => category
        };
        if (CategoryList.Items.Cast<object>().FirstOrDefault(item =>
                item is ListBoxItem entry &&
                string.Equals(entry.Tag as string, category,
                    StringComparison.Ordinal)) is ListBoxItem selected)
            CategoryList.SelectedItem = selected;
        if (showBackups)
        {
            void RevealBackups() => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                new Action(() => BackupFrequencyComboBox.BringIntoView()));
            if (IsLoaded) RevealBackups();
            else Loaded += (_, _) => RevealBackups();
        }
    }

    private void InitializePrimarySettings(PrimaryApplicationSettingsData settings)
    {
        InterfaceLanguages.Populate(InterfaceLanguageComboBox, settings.InterfaceLanguage);
        SelectTaggedItem(TopmostBehaviorComboBox, settings.TopmostBehavior, "always");
        AutoAnalyzeLibrariesCheckBox.IsChecked = settings.AutoAnalyzeLibraries;
        ApplicationToolTipsEnabledCheckBox.IsChecked = !settings.DisableApplicationToolTips;
        PlayerToolTipsEnabledCheckBox.IsChecked = !settings.DisablePlayerToolTips;
        ShowMediaCastCheckBox.IsChecked = settings.ShowMediaCast;
        ShowOtherMediaCheckBox.IsChecked = settings.ShowOtherMedia;
        ShowOtherMediaSameGenreCheckBox.IsChecked = settings.ShowOtherMediaSameGenre;
        ShowRelatedMediaCheckBox.IsChecked = settings.ShowRelatedMedia;
        ShowMediaTrailerCheckBox.IsChecked = settings.ShowMediaTrailer;
        SelectTaggedItem(CertificationCountryComboBox,
            settings.PreferredCertificationCountry, "US");
        FileAssociationsEnabledCheckBox.IsChecked = settings.FileAssociationsEnabled;
        InitializeCustomFileAssociations(settings.CustomFileAssociationTypes);
        RememberMediaSettingsCheckBox.IsChecked = settings.RememberMediaSettings;
        RecentMediaRetentionDaysTextBox.Text = Math.Clamp(settings.RecentMediaRetentionDays, 0, 3650)
            .ToString(CultureInfo.InvariantCulture);
        NavigationHistoryRetentionDaysTextBox.Text = BigInteger.Max(BigInteger.Zero, settings.NavigationHistoryRetentionDays ?? BigInteger.One)
            .ToString(CultureInfo.InvariantCulture);
        DiagnosticLoggingCheckBox.IsChecked = settings.DiagnosticLoggingEnabled;
        AutoSelectPreferredAudioCheckBox.IsChecked = settings.AutoSelectPreferredAudio;
        SelectTaggedItem(PreferredAudioComboBox, settings.PreferredAudioProfile, "disabled");
        AutoSelectPreferredSubtitleCheckBox.IsChecked = settings.AutoSelectPreferredSubtitle;
        SelectTaggedItem(PreferredSubtitleComboBox, settings.PreferredSubtitleProfile, "default");
        AlwaysPrioritizeForcedSubtitlesCheckBox.IsChecked = settings.AlwaysPrioritizeForcedSubtitles;
        SelectTaggedItem(PreferredForcedSubtitleComboBox,
            settings.PreferredForcedSubtitleProfile, "default");
        UpdatePreferredTrackControlStates();
        DiagnosticLogPathTextBlock.Text = SettingsDialog.DiagnosticLogPath;
    }

    private void UpdatePreferredTrackControlStates()
    {
        // Checked/Unchecked can fire while WPF is still materializing the XAML.
        // In particular, a checked default precedes the ComboBox declared
        // underneath it, so its field is still null at that point.
        if (!_primarySettingsInitialized ||
            AutoSelectPreferredAudioCheckBox is null ||
            PreferredAudioComboBox is null ||
            AutoSelectPreferredSubtitleCheckBox is null ||
            PreferredSubtitleComboBox is null ||
            AlwaysPrioritizeForcedSubtitlesCheckBox is null ||
            PreferredForcedSubtitleComboBox is null)
            return;

        _settingDependencies.RefreshFor(AutoSelectPreferredAudioCheckBox,
            AutoSelectPreferredSubtitleCheckBox, AlwaysPrioritizeForcedSubtitlesCheckBox);
    }

    private void PreferredTrackPreference_OnChanged(object sender, RoutedEventArgs e) =>
        UpdatePreferredTrackControlStates();

    private void ConfigureTmdb_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new TmdbSettingsDialog();
        FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this);
    }

    private void InitializeCustomFileAssociations(
        IReadOnlyList<CustomFileAssociationData>? customTypes)
    {
        _customFileAssociationTypes.Clear();
        _customFileAssociationTypes.AddRange(FileAssociationService.NormalizeCustomTypes(customTypes)
            .Select(type => new CustomFileAssociationData
            {
                Title = type.Title,
                Extension = type.Extension,
                IsAudio = type.IsAudio,
                Enabled = type.Enabled
            }));
        RefreshCustomFileAssociationChoices();
        UpdateCustomFileAssociationState();
    }

    private void FileAssociationsEnabledCheckBox_OnChanged(object sender, RoutedEventArgs e) =>
        UpdateCustomFileAssociationState();

    private void UpdateCustomFileAssociationState()
    {
        if (CustomFileAssociationPanel is null || FileAssociationsEnabledCheckBox is null)
            return;

        _settingDependencies.RefreshFor(FileAssociationsEnabledCheckBox);
    }

    private void RefreshCustomFileAssociationChoices()
    {
        foreach (var row in _customFileAssociationRows.Values.ToArray())
        {
            if (row.Parent is Panel parent)
                parent.Children.Remove(row);
        }
        _customFileAssociationRows.Clear();

        foreach (var type in _customFileAssociationTypes)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var checkBox = new CheckBox
            {
                Content = $"{type.Title} ({type.Extension}) · {LocalizationService.Get(type.IsAudio ? "Audio" : "Vidéo")}",
                IsChecked = type.Enabled,
                Style = (Style)FindResource("FuseSettingsToggle")
            };
            checkBox.Checked += (_, _) => type.Enabled = true;
            checkBox.Unchecked += (_, _) => type.Enabled = false;
            row.Children.Add(checkBox);

            var removeButton = new Button
            {
                Content = "×",
                Tag = type,
                Width = 27,
                Height = 27,
                Padding = new Thickness(0),
                Margin = new Thickness(8, 0, 0, 0),
                ToolTip = LocalizationService.Get("Retirer ce type de fichier"),
                Style = (Style)FindResource("FuseSettingsButton")
            };
            removeButton.Click += RemoveCustomFileAssociation_OnClick;
            Grid.SetColumn(removeButton, 1);
            row.Children.Add(removeButton);
            CustomFileAssociationTypesPanel.Children.Add(row);
            _customFileAssociationRows[type.Extension] = row;
        }
    }

    private void AddCustomFileAssociation_OnClick(object sender, RoutedEventArgs e)
    {
        var title = CustomFileTitleTextBox.Text.Trim();
        var rawExtension = CustomFileExtensionTextBox.Text.Trim();
        var extension = rawExtension.StartsWith('.') ? rawExtension : $".{rawExtension}";
        var isAudio = string.Equals(GetSelectedTag(CustomFileKindComboBox, "video"), "audio",
            StringComparison.OrdinalIgnoreCase);
        var candidate = new CustomFileAssociationData
        {
            Title = title,
            Extension = extension,
            IsAudio = isAudio
        };
        if (string.IsNullOrWhiteSpace(title) ||
            FileAssociationService.NormalizeCustomTypes([candidate]).Length == 0)
        {
            FuzeMessageBox.Show(this,
                LocalizationService.Get("Entrez un titre et une extension valide, par exemple : MP3 et .mp3."),
                LocalizationService.Get("Format personnalisé"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (FileAssociationService.SupportedFileTypes.Any(type =>
                string.Equals(type.Extension, extension, StringComparison.OrdinalIgnoreCase)) ||
            _customFileAssociationTypes.Any(type =>
                string.Equals(type.Extension, extension, StringComparison.OrdinalIgnoreCase)))
        {
            FuzeMessageBox.Show(this,
                LocalizationService.Get("Cette extension existe déjà dans la liste."),
                LocalizationService.Get("Format personnalisé"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _customFileAssociationTypes.Add(new CustomFileAssociationData
        {
            Title = candidate.Title,
            Extension = extension.ToLowerInvariant(),
            IsAudio = candidate.IsAudio,
            Enabled = candidate.Enabled
        });
        CustomFileTitleTextBox.Clear();
        CustomFileExtensionTextBox.Clear();
        SelectTaggedItem(CustomFileKindComboBox, "video", "video");
        RefreshCustomFileAssociationChoices();
    }

    private void RemoveCustomFileAssociation_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CustomFileAssociationData type })
        {
            _customFileAssociationTypes.Remove(type);
            RefreshCustomFileAssociationChoices();
        }
    }

    public event Action<string>? ExportSettingsRequested;
    public event Action<string>? ImportSettingsRequested;

    public void ShowTransferNotice(string title, string message) =>
        FuzeMessageBox.Show(this, LocalizationService.Get(message), LocalizationService.Get(title),
            MessageBoxButton.OK, MessageBoxImage.Information);

    private void ExportSettings_OnClick(object sender, RoutedEventArgs e)
    {
        var exportDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Fuze", "Exports");
        try { Directory.CreateDirectory(exportDirectory); }
        catch { exportDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationService.Get("Exporter les paramètres Fuze"),
            Filter = LocalizationService.Get("Configuration Fuze (*.json)|*.json|Tous les fichiers|*.*"),
            DefaultExt = ".json",
            AddExtension = true,
            FileName = "fuze-parametres.json",
            InitialDirectory = exportDirectory,
            OverwritePrompt = true
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) == true)
            ExportSettingsRequested?.Invoke(dialog.FileName);
    }

    private void ImportSettings_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Get("Importer les paramètres Fuze"),
            Filter = LocalizationService.Get("Configuration Fuze (*.json)|*.json|Tous les fichiers|*.*"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) == true)
            ImportSettingsRequested?.Invoke(dialog.FileName);
    }

    private void InitializeBackupSettings()
    {
        _backupPreferences = FuzeBackupService.LoadPreferences();
        SelectTaggedItem(BackupFrequencyComboBox, _backupPreferences.Frequency,
            "weekly");
        BackupRetentionTextBox.Text = _backupPreferences.RetentionCount.ToString(
            CultureInfo.InvariantCulture);
        UndoRetentionDaysTextBox.Text = _backupPreferences.UndoRetentionDays.ToString(CultureInfo.InvariantCulture);
        _ = new FuzeNumericStepButtons(UndoRetentionDaysTextBox, 0, 999, 1,
            () => _backupPreferences.UndoRetentionDays);
        BackupRestoreScopeComboBox.SelectedIndex = 0;
        _backupSettingsInitialized = true;
        RefreshBackupDirectory();
        RefreshBackupSnapshots();
    }

    private bool SaveUndoRetention()
    {
        if (!_backupSettingsInitialized) return true;
        var previous = _backupPreferences.UndoRetentionDays;
        if (!int.TryParse(UndoRetentionDaysTextBox.Text, NumberStyles.None,
                CultureInfo.InvariantCulture, out var days) || days is < 0 or > 999)
        {
            FuzeMessageBox.Show(this, LocalizationService.GetKey("Settings.Backup.UndoDays.Invalid"),
                LocalizationService.GetKey("Settings.Backup.UndoDays"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (days == previous) return true;
        try
        {
            _backupPreferences.UndoRetentionDays = days;
            FuzeBackupService.SavePreferences(_backupPreferences);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _backupPreferences.UndoRetentionDays = previous;
            FuzeMessageBox.Show(this, error.Message, LocalizationService.GetKey("Settings.Backup.UndoDays"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        FuzeBackupService.RequestUndoCleanup();
        return true;
    }

    private void BackupPreferences_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_backupSettingsInitialized)
            return;
        _backupPreferences.Frequency = GetSelectedTag(BackupFrequencyComboBox,
            "weekly");
        _backupPreferences.RetentionCount = ReadInteger(BackupRetentionTextBox,
            1, 100, 10);
        try
        {
            FuzeBackupService.SavePreferences(_backupPreferences);
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("BACKUP_SETTINGS_WRITE_FAILED",
                exception.ToString());
        }
    }

    private void RefreshBackupDirectory()
    {
        var directory = FuzeBackupService.GetDirectory(_backupPreferences);
        BackupDirectoryTextBlock.Text = directory;
        try
        {
            var root = Path.GetPathRoot(directory);
            if (root is not null)
            {
                var drive = new DriveInfo(root);
                BackupFreeSpaceTextBlock.Text = drive.IsReady
                    ? LocalizationService.FormatKey("Settings.Backup.AvailableSpace", drive.AvailableFreeSpace / 1073741824d)
                    : string.Empty;
            }
        }
        catch (Exception exception) when (exception is IOException or
                                          ArgumentException or UnauthorizedAccessException)
        {
            BackupFreeSpaceTextBlock.Text = string.Empty;
        }
    }

    private void RefreshBackupSnapshots()
    {
        BackupSnapshotsList.Items.Clear();
        foreach (var item in FuzeBackupService.List(_backupPreferences))
        {
            BackupSnapshotsList.Items.Add(new ListBoxItem
            {
                Content = BackupDisplayCopy.Row(item.Manifest),
                Tag = item.Path,
                ToolTip = item.Path
            });
        }
        if (BackupSnapshotsList.Items.Count > 0)
            BackupSnapshotsList.SelectedIndex = 0;
    }

    private void ChooseBackupDirectory_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = LocalizationService.GetKey("Settings.Backup.LocationDialog"),
            InitialDirectory = FuzeBackupService.GetDirectory(_backupPreferences)
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) != true)
            return;
        _backupPreferences.DirectoryPath = dialog.FolderName;
        try
        {
            Directory.CreateDirectory(dialog.FolderName);
            FuzeBackupService.SavePreferences(_backupPreferences);
            RefreshBackupDirectory();
            RefreshBackupSnapshots();
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException)
        {
            FuzeMessageBox.Show(this, exception.Message, LocalizationService.GetKey("Settings.Backup.Notice.Title"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenStorageManager_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new StorageManagerDialog();
            SecondaryWindowService.ShowDialog(dialog, this);
            ActiveCacheProfileText.Text = LocalizationService.FormatKey("Settings.Storage.ActiveProfile",
                LocalizationService.Get(CacheProfileService.DisplayName(CacheProfileService.ActiveProfile)));
        }
        catch (Exception error) when (error is XamlParseException or IOException or UnauthorizedAccessException)
        {
            UiPerformanceTrace.Event("STORAGE_MANAGER_OPEN_FAILED", error.ToString());
            FuzeMessageBox.Show(this,
                LocalizationService.Get("Le gestionnaire de stockage n’a pas pu s’ouvrir. Les paramètres restent ouverts. Vous pouvez réessayer."),
                LocalizationService.Get("Gestionnaire de stockage"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void CreateBackup_OnClick(object sender, RoutedEventArgs e)
    {
        if (PrepareBackupRequested?.Invoke() == false)
        {
            FuzeMessageBox.Show(this,
                LocalizationService.GetKey("Settings.Backup.Notice.SyncBeforeBackup"),
                LocalizationService.GetKey("Settings.Backup.Notice.BackupFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        CreateBackupButton.IsEnabled = false;
        try
        {
            await _backupService.CreateAsync(FuzeBackupKind.Manual,
                "Créée depuis les paramètres");
            RefreshBackupSnapshots();
            FuzeMessageBox.Show(this, LocalizationService.GetKey("Settings.Backup.Notice.BackupCreated"),
                LocalizationService.GetKey("Settings.Backup.Notice.Title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            FuzeMessageBox.Show(this, exception.Message,
                LocalizationService.GetKey("Settings.Backup.Notice.BackupFailed"), MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            CreateBackupButton.IsEnabled = true;
        }
    }

    private async void BackupRestoreScope_OnChanged(object sender, RoutedEventArgs e)
    {
        if (BackupMediaComboBox is null || BackupRestoreScopeComboBox is null)
            return;
        BackupMediaComboBox.Visibility = GetSelectedTag(
            BackupRestoreScopeComboBox, "All") == "Media"
            ? Visibility.Visible : Visibility.Collapsed;
        if (_backupSettingsInitialized && BackupMediaComboBox.Visibility == Visibility.Visible)
            await LoadBackupMediaChoicesAsync();
    }

    private async void BackupSnapshots_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_backupSettingsInitialized && BackupMediaComboBox is not null &&
            BackupMediaComboBox.Visibility == Visibility.Visible)
            await LoadBackupMediaChoicesAsync();
    }

    private async Task LoadBackupMediaChoicesAsync()
    {
        if (BackupSnapshotsList.SelectedItem is not ListBoxItem { Tag: string path })
            return;
        BackupMediaComboBox.ItemsSource = null;
        BackupMediaComboBox.IsEnabled = false;
        try
        {
            var media = await BackgroundTaskScheduler.Shared.Schedule(
                "backup.list-media", BackgroundWorkPriority.Visible,
                BackgroundResource.Disk,
                _ => FuzeBackupService.ListMedia(path));
            if (BackupSnapshotsList.SelectedItem is ListBoxItem { Tag: string selected } &&
                string.Equals(path, selected, StringComparison.OrdinalIgnoreCase))
                BackupMediaComboBox.ItemsSource = media;
        }
        catch (Exception exception)
        {
            UiPerformanceTrace.Event("BACKUP_VALIDATION_FAILED", exception.ToString());
        }
        finally
        {
            BackupMediaComboBox.IsEnabled = true;
        }
    }

    private async void RestoreBackup_OnClick(object sender, RoutedEventArgs e)
    {
        if (BackupSnapshotsList.SelectedItem is not ListBoxItem { Tag: string path })
            return;
        if (CanRestoreRequested?.Invoke() == false)
        {
            FuzeMessageBox.Show(this,
                LocalizationService.GetKey("Settings.Backup.Notice.SyncBeforeRestore"),
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Enum.TryParse<FuzeRestoreScope>(GetSelectedTag(
                BackupRestoreScopeComboBox, "All"), out var scope))
            return;
        var mediaId = scope == FuzeRestoreScope.Media
            ? BackupMediaComboBox.SelectedValue as string : null;
        if (scope == FuzeRestoreScope.Media && string.IsNullOrWhiteSpace(mediaId))
        {
            FuzeMessageBox.Show(this, LocalizationService.GetKey("Settings.Backup.Notice.SelectMedia"),
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            await BackgroundTaskScheduler.Shared.Schedule(
                "backup.validate", BackgroundWorkPriority.UserSynchronization,
                BackgroundResource.Disk,
                _ => FuzeBackupService.Validate(path));
        }
        catch (Exception exception)
        {
            FuzeMessageBox.Show(this, exception.Message,
                LocalizationService.GetKey("Settings.Backup.Notice.InvalidBackup"), MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }
        var confirm = new ConfirmCloseDialog(
            LocalizationService.GetKey("Settings.Backup.ConfirmRestore"),
            LocalizationService.GetKey("Settings.Backup.RestoreQuestion"),
            LocalizationService.GetKey("Settings.Backup.RestoreDescription"),
            LocalizationService.GetKey("Settings.Backup.Restore"), destructive: true, requireExplicitConfirmation: true);
        if (SecondaryWindowService.ShowDialog(confirm, this) != true || !confirm.Confirmed)
            return;
        if (PrepareBackupRequested?.Invoke() == false)
        {
            FuzeMessageBox.Show(this,
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreCancelled"),
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RestoreBackupButton.IsEnabled = false;
        try
        {
            await _backupService.RestoreAsync(path, scope, mediaId);
            FuzeMessageBox.Show(this,
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreComplete"),
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreTitle"), MessageBoxButton.OK,
                MessageBoxImage.Information);
            Application.Current.Shutdown();
        }
        catch (Exception exception)
        {
            FuzeMessageBox.Show(this, exception.Message,
                LocalizationService.GetKey("Settings.Backup.Notice.RestoreFailed"), MessageBoxButton.OK,
                MessageBoxImage.Error);
            RefreshBackupSnapshots();
        }
        finally
        {
            RestoreBackupButton.IsEnabled = true;
        }
    }

    private void OpenOperationJournal_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OperationJournalDialog(new FuzeOperationJournal(),
            UndoOperationRequested ?? (_ => Task.FromResult(false)));
        FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this);
    }

    private void OpenDiagnosticLog_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsDialog.DiagnosticLogPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{SettingsDialog.DiagnosticLogPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            FuzeMessageBox.Show(this,
                LocalizationService.Format("Impossible d’ouvrir l’emplacement du journal : {0}", exception.Message),
                LocalizationService.Get("JOURNAL DE DIAGNOSTIC"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string GetSelectedTag(ComboBox comboBox, string fallback) =>
        comboBox.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : fallback;

    private static void SelectTaggedItem(ComboBox comboBox, string? selectedTag, string fallback)
    {
        var target = string.IsNullOrWhiteSpace(selectedTag) ? fallback : selectedTag.Trim();
        comboBox.SelectedItem = comboBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, target,
                StringComparison.OrdinalIgnoreCase)) ?? comboBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, fallback,
                StringComparison.OrdinalIgnoreCase));
    }

    private static int ReadInteger(TextBox textBox, int minimum, int maximum, int fallback) =>
        int.TryParse(textBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, minimum, maximum)
            : fallback;

    private void EditOptions_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kind })
            return;

        var (title, keys, current) = kind switch
        {
            "display" => ("Afficher", _displayKeys, _displayOptions),
            "library-sort" => ("Trier par", _librarySortKeys, _librarySortOptions),
            "playlist-sort" => ("Trier par — Playlists", _playlistSortKeys,
                _playlistSortOptions),
            _ => (string.Empty, Array.Empty<string>() as IReadOnlyList<string>,
                new MenuOptionPreferences())
        };
        if (keys.Count == 0)
            return;

        var dialog = new MenuOptionsDialog(title, keys, current, updated =>
        {
            switch (kind)
            {
                case "display": _displayOptions = updated; break;
                case "library-sort": _librarySortOptions = updated; break;
                case "playlist-sort": _playlistSortOptions = updated; break;
            }
            _optionsChanged(kind, updated);
        }) { };
        FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this);
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_keywordSearch?.ClearFromKeyboard(e) == true) return;
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        if (_performanceEventDetails is { IsKeyboardFocusWithin: true })
        {
            ClosePerformanceEventDetails(restoreFocus: true);
            return;
        }
        DialogResult = false;
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }


}
