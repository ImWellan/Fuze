using System.Text.Json.Serialization;
using System.Numerics;
using System.ComponentModel;
using FusePlayer.Services;
using FusePlayer.Playback;

namespace FusePlayer.Models;

/// <summary>
/// Layout sauvegardé de la barre de commandes inférieure. Les identifiants
/// correspondent aux contrôles de la fenêtre principale; les listes décrivent
/// les trois zones de la ligne (gauche, centre et droite).
/// </summary>
public sealed class BottomBarLayoutPresetData : INotifyPropertyChanged
{
    private string _name = string.Empty;

    public string Name
    {
        get => _name;
        set
        {
            if (string.Equals(_name, value, StringComparison.Ordinal))
                return;

            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    [JsonIgnore]
    public string DisplayName => LocalizationService.Get(Name);

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RefreshLocalizedDisplayName() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
    public bool IsBuiltIn { get; set; }
    public List<string> LeftItems { get; set; } = [];
    public List<string> CenterItems { get; set; } = [];
    public List<string> RightItems { get; set; } = [];
    // Position horizontale normalisée du centre de chaque commande (0 à 1).
    // Une collection vide conserve la disposition historique gauche/centre/droite.
    public Dictionary<string, double> HorizontalPositions { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public int Spacing { get; set; } = 4;
    // Largeur réservée au nom du média dans la barre inférieure.
    public int TitleWidth { get; set; } = 230;
    // Décalage vertical du repère central par rapport à sa position de base.
    // 10 px est la position verticale initiale; une valeur négative remonte
    // la ligne par rapport à sa position de base.
    public int CenterBarOffset { get; set; } = 10;
    // Masquage des repères verticaux 25 %, 50 % et 75 % dans l’éditeur.
    // Désactivé par défaut pour conserver les repères visibles.
    public bool HideVerticalGuides { get; set; }
    // Masquage de la barre horizontale centrale dans l’éditeur.
    // Désactivé par défaut pour conserver la ligne centrale visible.
    public bool HideHorizontalCenterGuide { get; set; }
    // Sépare le temps écoulé et le temps restant en deux commandes déplaçables.
    // Désactivé par défaut : le compteur demeure un seul bloc avec séparateur.
    public bool SplitTimeline { get; set; }
    // Identifiant de la commande qui reste centrée dans l'éditeur. Lorsque la
    // valeur est nulle, les commandes suivent leur position habituelle.
    public string? CenterLockedItemId { get; set; }
}

public enum DisplayRefreshMode { Disabled, FullscreenOnly, DuringPlayback }
public enum DisplayRefreshTarget { PlayerScreen, PrimaryScreen, SpecificScreen }

public sealed class DisplayRefreshSettings
{
    public DisplayRefreshMode Mode { get; set; } = DisplayRefreshMode.Disabled;
    public DisplayRefreshTarget Target { get; set; } = DisplayRefreshTarget.PlayerScreen;
    public string DisplayId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public double DelaySeconds { get; set; } = 1;
    // Inactive custom input is independent of the selected preset delay.
    // Null in old sessions adopts their existing delay, without changing it.
    public double? CustomDelaySeconds { get; set; }
    public bool RestoreAfterPlayback { get; set; } = true;

    public DisplayRefreshSettings ValidatedCopy() => new()
    {
        Mode = Enum.IsDefined(Mode) ? Mode : DisplayRefreshMode.Disabled,
        Target = Enum.IsDefined(Target) ? Target : DisplayRefreshTarget.PlayerScreen,
        DisplayId = DisplayId ?? string.Empty,
        DisplayName = DisplayName ?? string.Empty,
        DelaySeconds = Math.Clamp(double.IsFinite(DelaySeconds) ? DelaySeconds : 1, 0, 30),
        CustomDelaySeconds = Math.Clamp(CustomDelaySeconds is { } custom && double.IsFinite(custom)
            ? custom : double.IsFinite(DelaySeconds) ? DelaySeconds : 1, 0, 30),
        RestoreAfterPlayback = RestoreAfterPlayback
    };
}

public sealed class PlayerSession
{
    public StatisticsViewSettings StatisticsView { get; set; } = new();
    public ThemeSettings Theme { get; set; } = new();
    public TextDisclosureSettings TextDisclosure { get; set; } = new();
    public ContextMenuSettings ContextMenus { get; set; } = new();
    public CardQuickActionSettings CardQuickActions { get; set; } = new();
    public DisplayRefreshSettings DisplayRefresh { get; set; } = new();
    // SQLite media state revision. A newer JSON checkpoint can repair an
    // interrupted SQLite write without discarding other user preferences.
    public long MediaStateRevision { get; set; }
    // Clés internes stables : les libellés traduits ne sont jamais persistés.
    public MenuOptionPreferences DisplayFilterOptions { get; set; } = new();
    public MenuOptionPreferences LibrarySortOptions { get; set; } = new();
    public MenuOptionPreferences PlaylistSortOptions { get; set; } = new();
    // One global selection for all media libraries. Null only identifies
    // sessions created before this preference was persisted (migration).
    public string? LibraryDisplayFilter { get; set; }
    public List<int> ExcludedIncompleteCollectionSeriesIds { get; set; } = [];
    public string LibrarySortCriterion { get; set; } = "Aucun tri";
    public bool LibrarySortDescending { get; set; }
    public string PlaylistMediaSortCriterion { get; set; } = "Aucun tri";
    public bool PlaylistMediaSortDescending { get; set; }
    public string PlaylistOverviewSortCriterion { get; set; } = "Aucun tri";
    public bool PlaylistOverviewSortDescending { get; set; }
    public List<PlaylistItemData> Playlist { get; init; } = [];
    // Playlists personnalisées affichées dans l'onglet Playlists de la
    // bibliothèque. Les chemins de médias restent locaux à cet ordinateur.
    public List<CustomPlaylistData> CustomPlaylists { get; set; } = [];
    public Dictionary<string, CustomPlaylistResumeData> CustomPlaylistResumes { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    // Médiathèques locales configurées dans l’accueil de la version avec suivi.
    // Elles restent sur l’ordinateur et ne sont pas incluses dans un export de
    // paramètres partagé.
    public List<MediaLibraryData> Libraries { get; init; } = [];
    public List<HomeSectionSettings> HomeSections { get; set; } = [];
    // Compatibilité avec les anciennes versions qui créaient des données de
    // test. Les nouveaux builds ne les provisionnent plus.
    public bool ReorderTestLibrariesProvisioned { get; set; }
    public bool TemporaryTestPlaylistsProvisioned { get; set; }
    // Une synchronisation TMDB lancée manuellement peut être reprise après
    // une fermeture volontaire de Fuse. Les éléments déjà présents dans le
    // cache sont réutilisés lors de la reprise.
    public PendingLibrarySynchronizationData? PendingLibrarySynchronization { get; set; }
    // Préférences locales d'affichage de la médiathèque. Elles ne font pas
    // partie des paramètres exportables, car elles dépendent de l'écran.
    public bool LibraryUsesGridView { get; set; } = true;
    // Nombre d'affiches par rangée dans la vue en grille (5 à 12).
    // Le champ en pourcentage ci-dessous est conservé pour migrer les anciennes
    // sessions qui l'utilisaient encore.
    public int? LibraryGridColumns { get; set; }
    public double LibraryGridSizePercent { get; set; } = 100d;
    public double LibraryListSizePercent { get; set; } = 100d;
    // Préférences d'affichage de la page Playlists. Elles restent séparées
    // de celles des médiathèques afin qu'un changement d'affichage dans une
    // page ne modifie pas l'autre.
    public bool PlaylistUsesGridView { get; set; } = true;
    public int? PlaylistGridColumns { get; set; }
    public string PlaylistDisplayMode { get; set; } = "grid";
    public string SelectedLibraryName { get; set; } = string.Empty;
    public string LibraryFolderPickerPath { get; set; } = string.Empty;
    // Dossiers de bibliothèque choisis dans l'accueil de la version avec suivi.
    // Ils restent locaux à l'installation et ne sont pas inclus dans un export
    // de paramètres partagé.
    public List<string> LibraryFolders { get; init; } = [];
    public int Volume { get; set; } = 100;
    public bool ResetVolumeOnStartup { get; set; } = true;
    public int StartupVolume { get; set; } = 100;
    public int SelectedIndex { get; set; } = -1;
    public bool PlaylistVisible { get; set; }
    public int RewindSeconds { get; set; } = 15;
    public int ForwardSeconds { get; set; } = 30;
    public bool PrioritizeChapters { get; set; } = true;
    public ChapterSkipSettings ChapterSkip { get; set; } = new();
    public bool PlayNextMediaAutomatically { get; set; } = true;
    public bool EnhancedPlaybackEnabled { get; set; } = true;
    public bool EnhancedFolderAdvanceEnabled { get; set; }
    public bool EnhancedFolderShowNameEnabled { get; set; } = true;
    public bool ShowEnhancedUpcomingInPlaylist { get; set; } = true;
    public bool ShowEnhancedNextFolderInPlaylist { get; set; }
    public bool ResumePlayback { get; set; } = true;
    public int ResumePromptStartSkipPercent { get; set; } = 5;
    public int ResumePromptEndSkipPercent { get; set; } = 5;
    public bool AutoPlayOnOpen { get; set; } = true;
    public bool ConfirmClose { get; set; }
    public bool PreventSleepDuringPlayback { get; set; } = true;
    // Seuil global à partir duquel un film ou un épisode est automatiquement
    // considéré comme vu. Le mode « time » utilise des minutes restantes;
    // « percentage » utilise le pourcentage restant avant la fin.
    public string WatchedThresholdMode { get; set; } = "percentage";
    public double WatchedThresholdValue { get; set; } = 5d;
    // Version du format du seuil. Les sessions antérieures à l'ajout de ce
    // champ utilisaient par défaut « time / 5 min »; ce cas est migré une
    // seule fois vers le nouveau défaut « percentage / 5 % ».
    public int WatchedThresholdSettingsVersion { get; set; }
    // Seuil de progression minimale pour considérer un film ou un épisode
    // comme commencé. Le pourcentage représente la partie déjà visionnée.
    public string StartedThresholdMode { get; set; } = "percentage";
    public double StartedThresholdValue { get; set; } = 5d;
    // Option distincte pour marquer un épisode vu lorsque l'utilisateur
    // navigue réellement vers l'épisode suivant.
    public bool MarkEpisodeWatchedOnNextEpisode { get; set; }
    public string NextEpisodeWatchedThresholdMode { get; set; } = "percentage";
    public double NextEpisodeWatchedThresholdValue { get; set; } = 25d;
    // Effectue périodiquement une petite lecture non mise en cache sur les
    // disques mécaniques locaux qui hébergent les médiathèques, uniquement
    // pendant que Fuze est ouvert. Désactivé par défaut.
    public bool KeepLibraryHardDrivesActive { get; set; }
    public bool HideUnownedSeasons { get; set; }
    // Masque uniquement le rail de défilement de navigation des médiathèques.
    // Le défilement lui-même reste actif; désactivé par défaut.
    public bool HideLibrarySidebarScrollbar { get; set; }
    // Visibilité des deux raccourcis principaux dans le panneau Bibliothèque.
    // Les pages et leurs données restent disponibles par leurs autres accès.
    public bool HideLibraryHomeNavigation { get; set; }
    public bool HideLibraryPlaylistsNavigation { get; set; }
    public bool RememberMediaSettings { get; set; }
    // 0 conserve l'historique sans limite de temps.
    public int RecentMediaRetentionDays { get; set; }
    // Pages du bouton Historique, distinctes des médias récents. 0 = illimité.
    [JsonConverter(typeof(NavigationRetentionDaysJsonConverter))]
    public BigInteger NavigationHistoryRetentionDays { get; set; } = BigInteger.One;
    // Nombre de dossiers parents affichés dans le menu des médias récents.
    // Deux correspond à l'affichage historique (grand-parent, parent, média).
    public int RecentMediaFolderDepth { get; set; } = 2;
    // Nombre de dossiers parents affichés dans chaque chemin de la file.
    // Deux conserve le rendu historique; 0 n'affiche que le nom du média.
    public int PlaylistFolderDepth { get; set; } = 2;
    public bool FileAssociationsEnabled { get; set; } = true;
    public List<string> FileAssociationExtensions { get; set; } = [];
    public List<CustomFileAssociationData> CustomFileAssociationTypes { get; set; } = [];
    public bool ShufflePlayback { get; set; }
    public bool RepeatPlayback { get; set; }
    public bool RepeatPlaylist { get; set; }
    public string? LastMediaLocation { get; set; }
    public long LastMediaPositionMilliseconds { get; set; }
    public bool HardwareDecoding { get; set; } = true;
    public bool Deinterlacing { get; set; }
    public string HdrMode { get; set; } = "auto";
    public bool BufferingEnabled { get; set; } = true;
    public bool AudioNormalization { get; set; }
    public bool AutoSwitchAudioDevice { get; set; }
    public bool AdaptiveAudioModeEnabled { get; set; }
    public List<AdaptiveAudioDisplayMappingData> AdaptiveAudioDisplayMappings { get; set; } = [];
    public bool PreferSdhSubtitles { get; set; }
    public bool ShowScreenshotButton { get; set; }
    public bool AdaptiveInterfaceScale { get; set; } = true;
    public bool AutoHideCursor { get; set; } = true;
    public int CursorAutoHideDelayMilliseconds { get; set; } = 3000;
    public bool AutoAnalyzeLibraries { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = true;
    // Null identifies settings files saved before the selectable window-priority modes.
    public string? TopmostBehavior { get; set; }
    public bool ShowOsd { get; set; } = true;
    // Langue de l’interface persistée entre les sessions (en, fr ou es).
    public string InterfaceLanguage { get; set; } = "en";
    public bool DisableToolTips { get; set; }
    // Les versions précédentes n’avaient qu’un seul interrupteur global.
    // Null permet de migrer cet ancien état vers le réglage du lecteur sans
    // écraser les deux préférences indépendantes des versions récentes.
    public bool? DisablePlayerToolTips { get; set; }
    public bool ShowChapterNameInSeekPreview { get; set; } = true;
    public bool TogglePlaybackOnSingleClick { get; set; } = true;
    public bool ToggleFullscreenOnDoubleClick { get; set; } = true;
    // Compatibilité avec les sessions précédentes : ce réglage contrôle
    // désormais la protection contre la superposition Discord.
    public bool DiscordActivityEnabled { get; set; } = true;
    public bool DiagnosticLoggingEnabled { get; set; }
    public int TopBarAutoHideDelayMilliseconds { get; set; } = 1500;
    public int BottomBarAutoHideDelayMilliseconds { get; set; } = 500;
    // Missing in older settings files: the initializer enables the feature.
    public bool ShowControlsOnJump { get; set; } = true;
    public bool UseNormalControlsDelayForSeek { get; set; } = true;
    public int SeekControlsAutoHideDelayMilliseconds { get; set; } = PlaybackControlsTiming.DefaultSeekDelayMilliseconds;
    // Vitesse de défilement automatique de la file pendant un glisser-déposer.
    // La valeur est volontairement exprimée comme une vitesse simple dans
    // l'interface; l'implémentation la convertit en déplacement par tick.
    public int PlaylistScrollSpeed { get; set; } = 20;
    public bool AutoCompactMissingBottomBarItems { get; set; } = true;
    public List<BottomBarLayoutPresetData> BottomBarLayoutPresets { get; set; } = [];
    public string ActiveBottomBarLayoutPreset { get; set; } = "Fuze — classique";
    public int VolumeControlStyle { get; set; } = 3;
    public int VolumePopupHideDelayMilliseconds { get; set; } = 2000;
    public int VolumeIndicatorHideDelayMilliseconds { get; set; } = 1000;
    public bool HideInterfaceOnVideoStart { get; set; } = true;
    public bool ShowSynchronizationButton { get; set; }
    public bool ShowShuffleButton { get; set; }
    public bool ShowRepeatButton { get; set; }
    public bool ShowSpeedButton { get; set; } = true;
    public bool ShowPlaylistButton { get; set; } = true;
    public bool ShowVideoPanButton { get; set; } = false;
    public bool ShowAdditionalMediaInformation { get; set; }
    public bool ShowMediaCast { get; set; } = true;
    public bool ShowOtherMedia { get; set; } = true;
    public bool ShowOtherMediaSameGenre { get; set; } = true;
    public bool ShowRelatedMedia { get; set; } = true;
    public bool ShowMediaTrailer { get; set; } = true;
    public string PreferredCertificationCountry { get; set; } = "US";
    public bool StartVideoFullscreen { get; set; } = true;
    public string PreferredVideoDisplay { get; set; } = "auto";
    public string VideoOutput { get; set; } = "auto";
    public int CustomZoomPercent { get; set; } = 100;
    public string CustomAspectRatio { get; set; } = "16:9";
    // Réglages de présentation appliqués par défaut à chaque nouveau média.
    // « no » correspond à Original ; « fit-resolution » désigne le mode Fuse
    // Adapter selon la résolution (ratio source, sans panscan/zoom/déplacement).
    public double VideoZoom { get; set; }
    public string VideoAspectRatio { get; set; } = "no";
    public string ScreenshotBaseDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    public string ScreenshotFolderName { get; set; } = "Fuze";
    public string ScreenshotFormat { get; set; } = "png";
    public string ScreenshotAffixMode { get; set; } = "prefix";
    public string ScreenshotAffixText { get; set; } = "Fuze";
    public bool ScreenshotSequentialNumbering { get; set; }
    public bool CopyScreenshotsToClipboard { get; set; }
    public Dictionary<string, string> KeyboardShortcuts { get; set; } = ShortcutCatalog.CreateDefaults();
    public bool MouseWheelTimelineEnabled { get; set; } = true;
    public bool MouseWheelVolumeEnabled { get; set; } = true;
    public bool CenterWheelVolumeEnabled { get; set; } = true;
    public bool CenterWheelTimelineEnabled { get; set; }
    public bool MouseWheelAudioTracksEnabled { get; set; } = true;
    public bool MouseWheelSubtitleTracksEnabled { get; set; } = true;
    public bool IgnoreKeyboardVolumeButtons { get; set; }
    public string AudioDevice { get; set; } = "auto";
    public int AudioOutputMode { get; set; }
    public int AudioTreatmentMode { get; set; }
    public bool AudioPassthrough { get; set; }
    public bool AudioExclusive { get; set; }
    public bool DisableAudioByDefault { get; set; }
    public bool AutoSelectPreferredAudio { get; set; }
    public string PreferredAudioProfile { get; set; } = "disabled";
    public List<string> PreferredAudioTitlePriorities { get; set; } = [];
    public int DefaultAudioDelayMilliseconds { get; set; }
    public bool StartupTitleOverlayEnabled { get; set; } = true;
    public bool PreferOriginalTitleForStartup { get; set; }
    public string StartupTitlePosition { get; set; } = "top-center";
    public int StartupTitleDelayMilliseconds { get; set; } = 250;
    public int StartupTitleDurationMilliseconds { get; set; } = 3000;
    public string StartupTitleFont { get; set; } = "Arial";
    public int StartupTitleFontSize { get; set; } = 42;
    public string StartupTitleTextColor { get; set; } = "#FFFFFFFF";
    public string StartupTitleBorderColor { get; set; } = "#FF000000";
    public double StartupTitleBorderSize { get; set; } = 2.5;
    public bool StartupTitleShadow { get; set; } = true;
    public int StartupTitleMarginX { get; set; } = 20;
    public int StartupTitleMarginY { get; set; } = 36;
    public bool StartupTitleScaleWithWindow { get; set; } = true;
    public bool AutoSelectPreferredSubtitle { get; set; }
    public bool AlwaysPrioritizeForcedSubtitles { get; set; } = true;
    public bool AutoLoadExternalSubtitles { get; set; }
    public string PreferredSubtitleProfile { get; set; } = "default";
    public string PreferredForcedSubtitleProfile { get; set; } = "default";
    public List<string> PreferredSubtitleTitlePriorities { get; set; } = [];
    public bool DisableSubtitlesByDefault { get; set; }
    public bool SubtitleAutoAlignmentEnabled { get; set; }
    public bool AudioAutoAlignmentEnabled { get; set; }
    public string SubtitleEncoding { get; set; } = "auto";
    public string SubtitleFont { get; set; } = "Arial";
    public int SubtitleFontSize { get; set; } = 42;
    public string SubtitleTextColor { get; set; } = "#FFFFFFFF";
    public string SubtitleBorderColor { get; set; } = "#FF000000";
    public double SubtitleBorderSize { get; set; } = 2.5;
    public bool SubtitleShadow { get; set; } = true;
    public bool SubtitleForcePosition { get; set; }
    public string SubtitlePosition { get; set; } = "bottom-center";
    public int SubtitleMarginX { get; set; } = 20;
    public int SubtitleMarginY { get; set; } = 36;
    public bool SubtitleScaleWithWindow { get; set; } = true;
    public List<string> RecentMedia { get; init; } = [];
    public Dictionary<string, DateTime> RecentMediaLastOpenedUtc { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MediaPlaybackPreferencesData> MediaPlaybackPreferences { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SeriesTrackPreference> SeriesTrackPreferences { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    // Progression locale de chaque média affiché dans une médiathèque. Elle
    // est conservée séparément des préférences de pistes/zoom afin que la
    // vue bibliothèque puisse afficher « Vu » ou le temps restant.
    public Dictionary<string, MediaWatchProgressData> LibraryMediaProgress { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MenuOptionPreferences
{
    public List<string> Order { get; set; } = [];
    public List<string> Hidden { get; set; } = [];
}

/// <summary>
/// Définition locale d’une médiathèque. La classification en ligne sera
/// ajoutée séparément; ces informations servent uniquement à préparer la
/// bibliothèque et son affichage dans l’accueil.
/// </summary>
public sealed class MediaLibraryData
{
    // Navigation only: independent of mutable names/source signatures and of
    // SQL catalogue keys. Empty legacy values are assigned deterministically.
    public string NavigationId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "other-video";
    public string Cover { get; set; } = "other-video";
    public string Language { get; set; } = "system";
    // Paramètres avancés propres à cette médiathèque. Les valeurs par défaut
    // restent compatibles avec les sessions existantes.
    public string Visibility { get; set; } = "home-search";
    public string CertificationCountry { get; set; } = "US";
    public bool UseOriginalTitles { get; set; }
    public string ArtworkLanguagePreference { get; set; } = "library";
    public bool HideSingleSeason { get; set; }
    public bool AutoSynchronize { get; set; } = true;
    // The TMDB cache is shared by file path, but synchronization state is
    // deliberately owned by each library so identical files do not make two
    // libraries appear synchronized together. Null is treated as not synced,
    // which keeps sessions written before this property was introduced safe.
    public bool? IsSynchronized { get; set; }
    // Nombre d'éléments déjà calculé pour cette portée. Il est persisté avec
    // la médiathèque afin que l'accueil puisse afficher immédiatement le
    // compteur sans relire toutes les métadonnées TMDB au démarrage.
    public int? SynchronizedElementCount { get; set; }
    // Associations explicitly allowed for this library. This keeps a manual
    // association visible after a reload without importing the global TMDB
    // cache from another library that happens to contain the same file.
    public List<string> SynchronizedFiles { get; set; } = [];
    public List<string> Folders { get; set; } = [];
    // Fichiers ajoutés individuellement à cette médiathèque. Ils restent
    // distincts des dossiers afin qu'une modification de la médiathèque ne
    // les fasse pas disparaître de la liste.
    public List<string> Files { get; set; } = [];
    // La référence du catalogue est conservée dans FuzeCatalogDatabase afin
    // de ne pas recopier des centaines de milliers de chemins dans session.json.
    public bool HasCompletedInitialScan { get; set; }
    public bool IsTemporaryReorderTestLibrary { get; set; }
    public List<LibraryRecentMediaData> RecentlyAdded { get; set; } = [];
}

public sealed class LibraryRecentMediaData
{
    public string Path { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PendingLibrarySynchronizationData
{
    // A temporary manual pause resumes after restart, unlike a crash/interruption.
    public bool ResumeAfterRestart { get; set; }
    public bool AllLibraries { get; set; }
    public string LibraryName { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public List<string> Folders { get; set; } = [];
    public List<string> Files { get; set; } = [];
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    // Exact explicit selection; library sources above remain the owner identity.
    public List<string>? TargetFiles { get; set; }
    public bool ForceTargetFiles { get; set; }
}

/// <summary>
/// Périphérique audio associé à un moniteur pour le mode audio adaptatif.
/// L'identifiant du moniteur correspond au nom Windows (par exemple
/// \\.\DISPLAY1) et l'identifiant audio à celui exposé par mpv.
/// </summary>
public sealed class AdaptiveAudioDisplayMappingData
{
    public string DisplayId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AudioDevice { get; set; } = "auto";
    public string? AudioDeviceLabel { get; set; }
}

public sealed class MediaPlaybackPreferencesData
{
    public int? VideoTrackId { get; set; }
    public int? AudioTrackId { get; set; }
    public int? SubtitleTrackId { get; set; }
    public float PlaybackRate { get; set; } = 1f;
    public double VideoZoom { get; set; }
    public long VideoSyncMilliseconds { get; set; }
    public long AudioSyncMilliseconds { get; set; }
    public long SubtitleSyncMilliseconds { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class MediaWatchProgressData
{
    public long PositionMilliseconds { get; set; }
    public long DurationMilliseconds { get; set; }
    public bool IsWatched { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PlaylistItemData
{
    public required string Location { get; init; }
    public required string Title { get; init; }
    public bool IsNetwork { get; init; }
    public long DurationMilliseconds { get; init; }
    // Ces indicateurs permettent de restaurer la file telle qu'elle était,
    // y compris les éléments ajoutés par la lecture augmentée.
    public bool IsEnhancedQueued { get; init; }
    public bool IsEnhancedFolderStart { get; init; }
    public string EnhancedFolderTitle { get; init; } = string.Empty;
    public bool IsManualQueueItem { get; init; }
}

public sealed class CustomFileAssociationData
{
    public string Title { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public bool IsAudio { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed record CustomPlaylistResumeData(string[] Locations, int Index,
    long PositionMilliseconds, bool ItemCompleted);

public sealed class CustomPlaylistData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string LibraryName { get; set; } = string.Empty;
    public bool ShowInLibrary { get; set; } = true;
    public bool IsTemporaryTestPlaylist { get; set; }
    public string CustomImagePath { get; set; } = string.Empty;
    // Old playlists have no kind and remain ordinary, manually managed lists.
    public string Kind { get; set; } = "Normal";
    public SmartPlaylistRuleGroup? SmartRules { get; set; }
    public string SmartSortCriterion { get; set; } = "Aucun tri";
    public bool SmartSortDescending { get; set; }
    public List<string> MediaPaths { get; set; } = [];
    public List<CustomPlaylistMediaData> MediaItems { get; set; } = [];
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    // Date de la dernière modification de la playlist. Les anciennes
    // sessions qui ne possèdent pas encore ce champ retombent sur CreatedUtc.
    public DateTime ModifiedUtc { get; set; }
}

/// <summary>
/// Versioned, engine-independent rule tree. A group combines its conditions
/// and child groups with the selected logical operator; no SQL is persisted.
/// </summary>
public sealed class SmartPlaylistRuleGroup
{
    public int Version { get; set; } = 1;
    public string Join { get; set; } = "And";
    public List<SmartPlaylistRule> Rules { get; set; } = [];
    public List<SmartPlaylistRuleGroup> Groups { get; set; } = [];
}

public sealed class SmartPlaylistRule
{
    public string Field { get; set; } = string.Empty;
    public string Operator { get; set; } = "Is";
    public string Value { get; set; } = string.Empty;
    public string? SecondValue { get; set; }
}

public sealed class CustomPlaylistMediaData
{
    public string Path { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}
