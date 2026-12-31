using System.Numerics;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    // Persisted preferences are distinct from the settings dialog's temporary preview.
    private ThemeSettings _themeSettings = new();
    private bool _presentationSavePending;

    private async Task<bool> SaveInterfacePresentationOnlyAsync(ThemeSettings theme, ContextMenuSettings menus,
        CardQuickActionSettings quickActions, TextDisclosureSettings textDisclosure, BigInteger navigationHistoryRetentionDays)
    {
        _presentationSavePending = true;
        try
        {
            var accepted = theme.ValidatedCopy();
            var acceptedMenus = ContextMenuCatalog.Normalize(menus);
            var acceptedQuickActions = CardQuickActionCatalog.Normalize(quickActions);
            var saved = await _backgroundTaskScheduler.Schedule("settings.presentation",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ =>
                {
                    lock (_sessionSaveLock)
                    {
                        if (_isClosing || FuzeBackupService.RestorationInProgress ||
                            FuzeBackupService.RestorationAppliedThisProcess ||
                            !_sessionStore.SaveInterfacePresentation(accepted, acceptedMenus, acceptedQuickActions,
                                textDisclosure, navigationHistoryRetentionDays)) return false;
                        _themeSettings = accepted;
                        _contextMenus.Load(acceptedMenus);
                        _cardQuickActions = acceptedQuickActions;
                        _textDisclosureSettings = textDisclosure;
                        _navigationHistoryRetentionDays = BigInteger.Max(BigInteger.Zero, navigationHistoryRetentionDays);
                        Interlocked.Increment(ref _sessionSynchronousSaveGeneration);
                        return true;
                    }
                });
            if (_isClosing) return false;
            if (!saved)
            {
                ThemeService.Apply(_themeSettings);
                TextDisclosureService.Apply(_textDisclosureSettings);
                ShowToast("Les réglages d’interface n’ont pas pu être enregistrés. Les réglages précédents sont conservés.");
            }
            else
            {
                _navigationService.SetRecentRetentionDays(_navigationHistoryRetentionDays);
                ApplyCardQuickActionSettings();
                UiPerformanceTrace.Event("ACCENT_PREFERENCE_SAVED", $"accent={accepted.Effective.Accent} source=session.json atomic=true");
                UiPerformanceTrace.Event("CONTEXT_MENU_SETTINGS_SAVED", "contexts=7");
            }
            return saved;
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("INTERFACE_PRESENTATION_SAVE_FAILED", error.GetType().Name + ": " + error.Message);
            if (!_isClosing)
            {
                ThemeService.Apply(_themeSettings);
                TextDisclosureService.Apply(_textDisclosureSettings);
                ShowToast("Les réglages d’interface n’ont pas pu être enregistrés. Les réglages précédents sont conservés.");
            }
            return false;
        }
        finally { _presentationSavePending = false; }
    }
}
