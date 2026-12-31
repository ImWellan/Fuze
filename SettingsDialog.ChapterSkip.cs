using System.Windows;
using FusePlayer.Dialogs;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class SettingsDialog
{
    internal ChapterSkipSettings ChapterSkipDraft { get; private set; } = new();
    internal bool HasChapterSkipChanges { get; private set; }

    private void RefreshChapterSkipSwitches()
    {
        ChapterSkipIntroCheckBox.IsChecked = ChapterSkipDraft.Global?.SkipIntro == true;
        ChapterSkipRecapCheckBox.IsChecked = ChapterSkipDraft.Global?.SkipRecap == true;
        ChapterSkipCreditsCheckBox.IsChecked = ChapterSkipDraft.Global?.SkipCredits == true;
        ChapterSkipSilentCreditsCheckBox.IsChecked = ChapterSkipDraft.DoubleCredits == true;
        ChapterSkipProtectedScenesCheckBox.IsChecked = ChapterSkipDraft.Global?.SkipProtectedScenes == true;
        ChapterSkipAudioCheckBox.IsChecked = ChapterSkipDraft.DetectByAudio == true;
        ChapterSkipChaptersCheckBox.IsChecked = ChapterSkipDraft.DetectByChapters != false;
        ChapterSkipChaptersPanel.Visibility = ChapterSkipChaptersCheckBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChapterSkipSwitch_OnClick(object sender, RoutedEventArgs args)
    {
        var global = ChapterSkipDraft.Global ?? new ChapterSkipProfile();
        var updated = sender switch
        {
            _ when ReferenceEquals(sender, ChapterSkipIntroCheckBox) =>
                global with { SkipIntro = ChapterSkipIntroCheckBox.IsChecked == true },
            _ when ReferenceEquals(sender, ChapterSkipRecapCheckBox) =>
                global with { SkipRecap = ChapterSkipRecapCheckBox.IsChecked == true },
            _ when ReferenceEquals(sender, ChapterSkipCreditsCheckBox) =>
                global with { SkipCredits = ChapterSkipCreditsCheckBox.IsChecked == true },
            _ when ReferenceEquals(sender, ChapterSkipProtectedScenesCheckBox) =>
                global with { SkipProtectedScenes = ChapterSkipProtectedScenesCheckBox.IsChecked == true },
            _ => global
        };
        ChapterSkipDraft = ChapterSkipDraft with { Global = updated };
        HasChapterSkipChanges = true;
    }

    private void ChapterSkipMode_OnClick(object sender, RoutedEventArgs args)
    {
        ChapterSkipDraft = sender switch
        {
            _ when ReferenceEquals(sender, ChapterSkipSilentCreditsCheckBox) =>
                ChapterSkipDraft with { DoubleCredits = ChapterSkipSilentCreditsCheckBox.IsChecked == true },
            _ when ReferenceEquals(sender, ChapterSkipAudioCheckBox) =>
                ChapterSkipDraft with { DetectByAudio = ChapterSkipAudioCheckBox.IsChecked == true },
            _ => ChapterSkipDraft with { DetectByChapters = ChapterSkipChaptersCheckBox.IsChecked == true }
        };
        HasChapterSkipChanges = true;
        RefreshChapterSkipSwitches();
    }

    private void ConfigureChapterSkip_OnClick(object sender, RoutedEventArgs args)
    {
        var dialog = new ChapterSkipDialog(ChapterSkipDraft);
        if (SecondaryWindowService.ShowDialog(dialog, this) == true)
        {
            ChapterSkipDraft = ChapterSkipDraft with { Global = dialog.Result };
            HasChapterSkipChanges = true;
            RefreshChapterSkipSwitches();
        }
    }
}
