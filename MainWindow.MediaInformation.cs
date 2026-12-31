using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly MediaInformationPreference _mediaInformationPreference = new();
    private long _mediaInformationPreferenceRevision;
    private bool _lastSavedAdditionalMediaInformation;
    private bool _showAdditionalMediaInformation => _mediaInformationPreference.ShowAdditionalInformation;

    private void RestoreMediaInformationPreference(bool savedValue)
    {
        _lastSavedAdditionalMediaInformation = savedValue;
        _mediaInformationPreference.Initialize(savedValue, value => _ = SaveMediaInformationPreferenceAsync(value));
    }

    private async Task SaveMediaInformationPreferenceAsync(bool value)
    {
        var revision = Interlocked.Increment(ref _mediaInformationPreferenceRevision);
        var saved = false;
        try
        {
            saved = await _backgroundTaskScheduler.Schedule("settings.media-information",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ =>
                {
                    lock (_sessionSaveLock)
                    {
                        if (revision != Volatile.Read(ref _mediaInformationPreferenceRevision)) return true;
                        if (_isClosing || !_applicationStartupReady || FuzeBackupService.RestorationInProgress ||
                            FuzeBackupService.RestorationAppliedThisProcess ||
                            (_safeMode.IsSafeMode && !_safeModeSettingsApproved)) return false;
                        if (!_sessionStore.SaveMediaInformationPresentation(value)) return false;
                        _lastSavedAdditionalMediaInformation = value;
                        // Do not allow an older, already captured full session
                        // checkpoint to overwrite this presentation-only commit.
                        Interlocked.Increment(ref _sessionSynchronousSaveGeneration);
                        return true;
                    }
                });
        }
        catch (Exception error)
        { UiPerformanceTrace.Event("MEDIA_INFORMATION_PREFERENCE_SAVE_FAILED", error.GetType().Name); }
        if (_isClosing || revision != Volatile.Read(ref _mediaInformationPreferenceRevision)) return;
        if (!saved)
        {
            _mediaInformationPreference.Restore(_lastSavedAdditionalMediaInformation);
            ShowToast(LocalizationService.Get("Le choix d’informations supplémentaires n’a pas pu être enregistré. Le choix précédent est conservé."));
        }
    }
}
