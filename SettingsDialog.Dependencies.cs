using FusePlayer.Controls;

namespace FusePlayer;

public partial class SettingsDialog
{
    private readonly SettingDependencies _settingDependencies = new();

    private void InitializeSettingDependencies()
    {
        bool AudioSelection() => DisableAudioByDefaultCheckBox.IsChecked != true && AutoSelectPreferredAudioCheckBox.IsChecked == true;
        bool SubtitleSelection() => DisableSubtitlesByDefaultCheckBox.IsChecked != true && AutoSelectPreferredSubtitleCheckBox.IsChecked == true;
        bool TitleEditable() => _editTarget != EditTarget.Title || StartupTitleOverlayCheckBox.IsChecked == true;
        int VolumeStyle() => int.TryParse(GetSelectedTag(VolumeControlStyleComboBox, "3"), out var style) ? style : 3;

        _settingDependencies.Add(ResumeStartSetting, () => ResumePlaybackCheckBox.IsChecked == true, ResumePlaybackCheckBox);
        _settingDependencies.Add(ResumeEndSetting, () => ResumePlaybackCheckBox.IsChecked == true, ResumePlaybackCheckBox);
        // Folder advance is a separate feature, not a child of next-file playback.
        _settingDependencies.Add(EnhancedFolderTitleSetting, () => EnhancedFolderAdvanceCheckBox.IsChecked == true, EnhancedFolderAdvanceCheckBox);
        _settingDependencies.Add(EnhancedUpcomingSetting, () => EnhancedPlaybackCheckBox.IsChecked == true, EnhancedPlaybackCheckBox);
        _settingDependencies.Add(EnhancedNextFolderSetting,
            () => EnhancedPlaybackCheckBox.IsChecked == true && EnhancedFolderAdvanceCheckBox.IsChecked == true,
            EnhancedPlaybackCheckBox, EnhancedFolderAdvanceCheckBox);
        _settingDependencies.Add(SeekNormalDelaySetting, () => ShowControlsOnJumpCheckBox.IsChecked == true, ShowControlsOnJumpCheckBox);
        _settingDependencies.Add(SeekCustomDelaySetting,
            () => ShowControlsOnJumpCheckBox.IsChecked == true && UseNormalControlsDelayForSeekCheckBox.IsChecked != true,
            ShowControlsOnJumpCheckBox, UseNormalControlsDelayForSeekCheckBox);
        _settingDependencies.Add(VolumeIndicatorDelaySetting, () => VolumeStyle() is 1 or 2, VolumeControlStyleComboBox);
        _settingDependencies.Add(VolumePopupDelaySetting, () => VolumeStyle() == 2, VolumeControlStyleComboBox);
        _settingDependencies.Add(CursorAutoHideDelaySetting, () => AutoHideCursorCheckBox.IsChecked == true, AutoHideCursorCheckBox);
        _settingDependencies.Add(StartupVolumeControls, () => ResetVolumeCheckBox.IsChecked == true, ResetVolumeCheckBox);
        _settingDependencies.Add(AdaptiveAudioSettingsCard, IsAdaptiveAudioDeviceSelected, AudioDeviceComboBox);
        _settingDependencies.Add(AutoSwitchAudioDeviceSetting, () => !IsAdaptiveAudioDeviceSelected(), AudioDeviceComboBox);
        // Automatic output forces "auto" in the player. Keep the selector usable
        // for Auto/Adaptive, but do not offer ignored concrete-device choices.
        foreach (var device in AudioDeviceComboBox.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                     .Where(item => item.Tag is string id && id != "auto" && id != AdaptiveAudioDeviceTag))
            _settingDependencies.Add(device, () => AutoSwitchAudioDeviceCheckBox.IsChecked != true,
                AutoSwitchAudioDeviceCheckBox);
        _settingDependencies.Add(PreferredAudioAutoSetting, () => DisableAudioByDefaultCheckBox.IsChecked != true, DisableAudioByDefaultCheckBox);
        _settingDependencies.Add(PreferredAudioComboBox, AudioSelection, DisableAudioByDefaultCheckBox, AutoSelectPreferredAudioCheckBox);
        _settingDependencies.Add(PreferredAudioCustomControls,
            () => AudioSelection() && GetSelectedTag(PreferredAudioComboBox, "disabled") == "custom",
            DisableAudioByDefaultCheckBox, AutoSelectPreferredAudioCheckBox, PreferredAudioComboBox);
        _settingDependencies.Add(DecodedAudioControls, () => AudioPassthroughCheckBox.IsChecked != true, AudioPassthroughCheckBox);
        _settingDependencies.Add(AudioNormalizationSetting, () => AudioPassthroughCheckBox.IsChecked != true, AudioPassthroughCheckBox);
        _settingDependencies.Add(StartupTitleControls, () => StartupTitleOverlayCheckBox.IsChecked == true, StartupTitleOverlayCheckBox);
        _settingDependencies.Add(ModifyTitleButton, () => StartupTitleOverlayCheckBox.IsChecked == true, StartupTitleOverlayCheckBox);
        _settingDependencies.Add(PreferredSubtitleAutoSetting, () => DisableSubtitlesByDefaultCheckBox.IsChecked != true, DisableSubtitlesByDefaultCheckBox);
        _settingDependencies.Add(PreferredSubtitleComboBox, SubtitleSelection, DisableSubtitlesByDefaultCheckBox, AutoSelectPreferredSubtitleCheckBox);
        _settingDependencies.Add(PreferredSubtitleCustomControls,
            () => SubtitleSelection() && GetSelectedTag(PreferredSubtitleComboBox, "default") == "custom",
            DisableSubtitlesByDefaultCheckBox, AutoSelectPreferredSubtitleCheckBox, PreferredSubtitleComboBox);
        _settingDependencies.Add(PreferSdhSubtitleSetting,
            () => SubtitleSelection() && GetSelectedTag(PreferredSubtitleComboBox, "default") is not ("default" or "custom"),
            DisableSubtitlesByDefaultCheckBox, AutoSelectPreferredSubtitleCheckBox, PreferredSubtitleComboBox);
        _settingDependencies.Add(ForcedSubtitleAutoSetting, () => DisableSubtitlesByDefaultCheckBox.IsChecked != true, DisableSubtitlesByDefaultCheckBox);
        bool ForcedLanguage() => DisableSubtitlesByDefaultCheckBox.IsChecked != true && AlwaysPrioritizeForcedSubtitlesCheckBox.IsChecked == true;
        _settingDependencies.Add(PreferredForcedSubtitleComboBox, ForcedLanguage, DisableSubtitlesByDefaultCheckBox, AlwaysPrioritizeForcedSubtitlesCheckBox);
        _settingDependencies.Add(PreferredForcedLanguageLabel, ForcedLanguage, DisableSubtitlesByDefaultCheckBox, AlwaysPrioritizeForcedSubtitlesCheckBox);
        _settingDependencies.Add(AppearanceControls, () => _editTarget != EditTarget.None && TitleEditable(), StartupTitleOverlayCheckBox);
        _settingDependencies.Add(PositionCardBorder, () => _editTarget != EditTarget.None && TitleEditable(), StartupTitleOverlayCheckBox);
        _settingDependencies.Add(SubtitlePositionControls,
            () => TitleEditable() && (_editTarget == EditTarget.Title || _editTarget == EditTarget.Subtitle && SubtitleForcePositionCheckBox.IsChecked == true),
            StartupTitleOverlayCheckBox, SubtitleForcePositionCheckBox);
        _settingDependencies.Add(SubtitleBorderColorSetting,
            () => _editTarget != EditTarget.None && TitleEditable() &&
                (GetSelectedTag(SubtitleBorderSizeComboBox, 2.5) > 0 || SubtitleShadowCheckBox.IsChecked == true),
            StartupTitleOverlayCheckBox, SubtitleBorderSizeComboBox, SubtitleShadowCheckBox);
        Closed += (_, _) => _settingDependencies.Dispose();
    }
}
