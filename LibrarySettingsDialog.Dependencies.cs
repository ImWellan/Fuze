using FusePlayer.Controls;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private readonly SettingDependencies _settingDependencies = new();

    private void InitializeSettingDependencies(PrimaryApplicationSettingsData settings)
    {
        _settingDependencies.Add(CustomFileAssociationPanel, () => FileAssociationsEnabled,
            FileAssociationsEnabledCheckBox);
        _settingDependencies.Add(NextEpisodeWatchedThresholdControlsPanel,
            () => MarkEpisodeWatchedOnNextEpisode, MarkEpisodeWatchedOnNextEpisodeCheckBox);
        _settingDependencies.Add(SettingDependencies.Item(AutoSelectPreferredAudioCheckBox),
            () => !settings.DisableAudioByDefault);
        _settingDependencies.Add(SettingDependencies.Item(PreferredAudioComboBox),
            () => !settings.DisableAudioByDefault && AutoSelectPreferredAudio, AutoSelectPreferredAudioCheckBox);
        _settingDependencies.Add(SettingDependencies.Item(AutoSelectPreferredSubtitleCheckBox),
            () => !settings.DisableSubtitlesByDefault);
        _settingDependencies.Add(SettingDependencies.Item(PreferredSubtitleComboBox),
            () => !settings.DisableSubtitlesByDefault && AutoSelectPreferredSubtitle, AutoSelectPreferredSubtitleCheckBox);
        _settingDependencies.Add(SettingDependencies.Item(AlwaysPrioritizeForcedSubtitlesCheckBox),
            () => !settings.DisableSubtitlesByDefault);
        _settingDependencies.Add(SettingDependencies.Item(PreferredForcedSubtitleComboBox),
            () => !settings.DisableSubtitlesByDefault && AlwaysPrioritizeForcedSubtitles,
            AlwaysPrioritizeForcedSubtitlesCheckBox);
        Closed += (_, _) => _settingDependencies.Dispose();
    }
}
