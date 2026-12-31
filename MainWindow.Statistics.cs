using System.Windows;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private WatchSessionRecorder? _watchSessionRecorder;
    private StatisticsDialog? _statisticsDialog;
    private StatisticsViewSettings _statisticsViewSettings = new();
    private DispatcherTimer? _statisticsPreferencesSaveTimer;
    private bool _statisticsPreferencesSavePending;

    private void InitializeWatchSessionRecording()
    {
        _watchSessionRecorder = new WatchSessionRecorder(_mediaRepository);
        _mediaPlayer.PlaybackSample += _watchSessionRecorder.Sample;
        _mediaPlayer.PlaybackSourceChanging += (_, _) => _watchSessionRecorder.SetPlaying(false);
        _mediaPlayer.PlaybackPositionDiscontinuity += (_, _) => _watchSessionRecorder.Discontinuity();
        _mediaPlayer.PlaybackRestarted += (_, _) => _watchSessionRecorder.ResumeAfterDiscontinuity();
        _mediaPlayer.FileLoaded += (_, _) => _watchSessionRecorder.Begin(_mediaPlayer.LoadedLocation,
            _mediaPlayer.State == PlaybackState.Playing);
        _mediaPlayer.Playing += (_, _) => _watchSessionRecorder.SetPlaying(true);
        _mediaPlayer.Paused += (_, _) => _watchSessionRecorder.SetPlaying(false);
        _mediaPlayer.Buffering += (_, _) => _watchSessionRecorder.SetPlaying(false);
        _mediaPlayer.Stopped += (_, _) => _watchSessionRecorder.SetPlaying(false);
        _mediaPlayer.EndReached += (_, _) => _watchSessionRecorder.EndOfFile();
        _mediaPlayer.SessionLost += (_, _) => _watchSessionRecorder.SetPlaying(false);
        _mediaPlayer.EncounteredError += (_, _) => _watchSessionRecorder.SetPlaying(false);
    }

    private void StatisticsPreferencesChanged(StatisticsViewSettings settings)
    {
        // Replace, never mutate, the snapshot read by the session writer.
        _statisticsViewSettings = settings.ValidatedCopy();
        if (_statisticsPreferencesSaveTimer is null)
        {
            _statisticsPreferencesSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(500) };
            _statisticsPreferencesSaveTimer.Tick += async (_, _) =>
            {
                _statisticsPreferencesSaveTimer.Stop();
                await SaveStatisticsPreferencesAsync();
            };
            Closed += (_, _) => _statisticsPreferencesSaveTimer.Stop();
        }
        _statisticsPreferencesSaveTimer.Stop(); _statisticsPreferencesSaveTimer.Start();
    }

    private async Task SaveStatisticsPreferencesAsync()
    {
        if (_isClosing || (_safeMode.IsSafeMode && !_safeModeSettingsApproved)) return;
        if (_statisticsPreferencesSavePending)
        { _statisticsPreferencesSaveTimer?.Start(); return; }
        _statisticsPreferencesSavePending = true;
        try
        {
            var saved = await _backgroundTaskScheduler.Schedule("Préférences des statistiques locales",
                BackgroundWorkPriority.Interaction, BackgroundResource.Disk, _ =>
                {
                    lock (_sessionSaveLock)
                    {
                        if (_isClosing || FuzeBackupService.RestorationInProgress ||
                            FuzeBackupService.RestorationAppliedThisProcess) return false;
                        if (!_sessionStore.SaveStatisticsPresentation(_statisticsViewSettings)) return false;
                        Interlocked.Increment(ref _sessionSynchronousSaveGeneration);
                        return true;
                    }
                });
            if (!saved && !_isClosing) ShowToast("Les préférences des statistiques n’ont pas pu être enregistrées.");
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("STATISTICS_PREFERENCES_SAVE_FAILED", error.ToString());
            if (!_isClosing) ShowToast("Les préférences des statistiques n’ont pas pu être enregistrées.");
        }
        finally { _statisticsPreferencesSavePending = false; }
    }

    private void LibraryStatisticsButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isClosing) return;
        if (_statisticsDialog is { IsVisible: true } existing) { existing.Activate(); return; }
        var dialog = new StatisticsDialog(_mediaRepository,
            () => _mediaLibraries.Select(CloneMediaLibrary).ToArray(),
            _statisticsViewSettings, StatisticsPreferencesChanged);
        _statisticsDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(_statisticsDialog, dialog)) _statisticsDialog = null; };
        dialog.Loaded += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
        dialog.Activated += (_, _) => BringAuxiliaryDialogAboveVideo(dialog);
        FusePlayer.Services.SecondaryWindowService.Show(dialog, this);
    }
}
