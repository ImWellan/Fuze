using System.ComponentModel;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private readonly DispatcherTimer _settingsTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private Task<bool> _settingsWrite = Task.FromResult(true);
    private string? _queuedSettingsSignature;
    private long _settingsRevision;
    private bool _settingsComposing, _settingsClosePending, _settingsCanClose;

    private void InitializePreferencePersistence()
    {
        _settingsTimer.Tick += async (_, _) =>
        {
            _settingsTimer.Stop();
            if (!_settingsComposing) await PersistPreferencesAsync();
        };
        _formatFamily.SelectionChanged += (_, _) => SchedulePreferenceSave();
        AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler((_, _) =>
        { _settingsComposing = true; _settingsTimer.Stop(); }), true);
        AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler((_, _) =>
        { _settingsComposing = false; SchedulePreferenceSave(); }), true);
        LostKeyboardFocus += (_, _) => { _settingsComposing = false; SchedulePreferenceSave(); };
        Closing += PreferencesOnClosing;
    }

    private void UpdatePreferenceScope(int? count = null)
    {
        _scope.Text = LocalizationService.Format(On("folders") ? "Dossiers à renommer · {0}" : "Fichiers à renommer · {0}", count ?? CurrentSources().Count());
        if (_settingsNotice is not null) _scope.Text += " · " + _settingsNotice;
    }

    private void SchedulePreferenceSave()
    {
        if (_initializing || _restoringSettings || _loadingPresets || _closed || _settingsClosePending) return;
        _settingsTimer.Stop();
        if (!_settingsComposing) _settingsTimer.Start();
    }

    // Capture controls only on the UI thread. Every write waits for its
    // predecessor, so an older snapshot can never win a completion race.
    private async Task<bool> PersistPreferencesAsync()
    {
        if (_initializing || _restoringSettings || _closed) return true;
        try
        {
            var snapshot = CapturePreferences();
            var signature = JsonSerializer.Serialize(snapshot);
            if (signature == _queuedSettingsSignature &&
                (!_settingsWrite.IsCompleted || _settingsWrite.IsCompletedSuccessfully && _settingsWrite.Result))
                return await _settingsWrite;
            var previous = _settingsWrite;
            _queuedSettingsSignature = signature;
            var revision = ++_settingsRevision;
            _settingsNotice = L("Mémorisation des réglages…"); UpdatePreferenceScope();
            _settingsWrite = WritePreferencesAfterAsync(previous, snapshot, revision);
            return await _settingsWrite;
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("RENAME_SETTINGS_CAPTURE_FAILED", $"error={error.GetType().Name}");
            _settingsNotice = L("Réglages non mémorisés — réessayez en fermant");
            if (!_closed) UpdatePreferenceScope();
            return false;
        }
    }

    private async Task<bool> WritePreferencesAfterAsync(Task<bool> previous, MediaRenamePreferences snapshot, long revision)
    {
        bool saved;
        try
        {
            await previous;
            saved = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.settings.autosave", BackgroundWorkPriority.Interaction,
                BackgroundResource.Disk, _ => Task.FromResult(MediaRenamePreferenceStore.Save(snapshot)));
        }
        catch (Exception error)
        {
            saved = false;
            UiPerformanceTrace.Event("RENAME_SETTINGS_AUTOSAVE_FAILED", $"context={snapshot.Context} error={error.GetType().Name}");
        }
        if (!_closed && revision == _settingsRevision)
        {
            _settingsNotice = L(saved ? "Réglages mémorisés" : "Réglages non mémorisés — réessayez en fermant");
            UpdatePreferenceScope();
        }
        return saved;
    }

    private void PreferencesOnClosing(object? sender, CancelEventArgs e)
    {
        if (_settingsCanClose || _initializing || _closed) return;
        e.Cancel = true;
        if (_settingsClosePending) return;
        _settingsClosePending = true;
        var result = DialogResult;
        _settingsTimer.Stop();
        // Defer until WPF has finished cancelling this close (and resetting
        // DialogResult). Preserve approval vs Cancel/X for the eventual close.
        Dispatcher.BeginInvoke(new Action(async () => await SavePreferencesAndCloseAsync(result)));
    }

    private async Task SavePreferencesAndCloseAsync(bool? result)
    {
        try
        {
            IsEnabled = false;
            _settingsComposing = false;
            var saved = await PersistPreferencesAsync();
            if (_closed) return;
            IsEnabled = true;
            if (!saved)
            {
                var confirm = new ConfirmCloseDialog("Réglages non enregistrés", "Continuer sans mémoriser les réglages ?",
                    "Vos derniers réglages n’ont pas pu être enregistrés. Annulez pour réessayer, ou continuez sans les mémoriser. Cette sauvegarde ne renomme aucun fichier.",
                    result == true ? "Continuer sans mémoriser" : "Fermer sans mémoriser", requireExplicitConfirmation: true);
                if (SecondaryWindowService.ShowDialog(confirm, this) != true) return;
            }
            _settingsCanClose = true;
            if (result is { } value) DialogResult = value;
            if (!_closed) Close();
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("RENAME_SETTINGS_CLOSE_FAILED", $"error={error.GetType().Name}");
            if (!_closed)
            {
                IsEnabled = true;
                _settingsNotice = L("Réglages non mémorisés — réessayez en fermant"); UpdatePreferenceScope();
            }
        }
        finally { _settingsClosePending = false; }
    }
}
