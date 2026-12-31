using System.Windows;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private string _preferenceContext = "files";
    private bool _restoringSettings;
    private bool _settingsLoaded;
    private string? _settingsNotice;

    private readonly Dictionary<string, string> _restoredDigitText = [];

    private MediaRenamePreferences CapturePreferences() => new()
    {
        Context = _preferenceContext,
        Text = _text.ToDictionary(pair => pair.Key, pair => pair.Value.Text),
        Toggles = _toggles.ToDictionary(pair => pair.Key, pair => pair.Value.IsChecked == true),
        TokenOverrides = new(_tokenTextOverrides, StringComparer.OrdinalIgnoreCase),
        NumberDigits = new(_templateNumberDigits, StringComparer.OrdinalIgnoreCase),
        NumberDigitText = _templateFields.Where(pair => pair.Value.Digits is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Digits!.Text, StringComparer.OrdinalIgnoreCase),
        NumberPrefixes = new(_templateNumberPrefixes, StringComparer.OrdinalIgnoreCase),
        Order = _order.SelectedIndex, DeleteMode = _deleteMode.SelectedIndex,
        Preset = (_preset.SelectedItem as PresetChoice)?.Value ?? MediaRenamePreset.Custom,
        PresetId = (_preset.SelectedItem as PresetChoice)?.Id,
        Family = (_formatFamily.SelectedItem as FormatFamily)?.Key ?? "movie",
        LastCommonDestination = _lastCommonDestination,
        FilePattern = On("folders") ? _filePattern : Value("pattern"),
        FolderPattern = On("folders") ? Value("pattern") : _folderPattern
    };

    private async Task LoadSettingsAsync(MediaRenamePreset initialPreset)
    {
        if (_settingsLoaded) return;
        _settingsLoaded = true;
        try
        {
            var loaded = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.settings.load", BackgroundWorkPriority.Visible,
                BackgroundResource.Disk, _ => Task.FromResult(MediaRenamePreferenceStore.Load(_preferenceContext)));
            if (_closed) return;
            await LoadPresetsAsync(initialPreset);
            if (_closed) return;
            if (loaded.State is { } saved)
            {
                _restoringSettings = true;
                try
                {
                    _lastCommonDestination = saved.LastCommonDestination;
                    // The invocation owns its file/folder context, not a previous operation.
                    foreach (var (key, value) in saved.Toggles)
                        if (key != "folders" && _toggles.TryGetValue(key, out var toggle)) toggle.IsChecked = value;
                    foreach (var (key, value) in saved.Text)
                        if (key != "pattern" && _text.TryGetValue(key, out var text)) text.Text = value;
                    foreach (var (key, digits) in saved.NumberDigits) _templateNumberDigits[key] = digits;
                    _filePattern = PrepareTemplateForEditor(saved.FilePattern, importLegacyLabels: saved.NumberPrefixes.Count == 0);
                    _folderPattern = PrepareTemplateForEditor(saved.FolderPattern, importLegacyLabels: saved.NumberPrefixes.Count == 0);
                    foreach (var (key, prefix) in saved.NumberPrefixes) _templateNumberPrefixes[key] = prefix;
                    foreach (var (key, text) in saved.NumberDigitText) _restoredDigitText[key] = text;
                    foreach (var field in _templateFields.Values) if (field.Digits is { } digits) digits.Tag = null;
                    _text["pattern"].Text = On("folders") ? _folderPattern : _filePattern;
                    _tokenTextOverrides.Clear();
                    foreach (var (key, value) in saved.TokenOverrides) _tokenTextOverrides[key] = value;
                    _order.SelectedIndex = saved.Order; _deleteMode.SelectedIndex = saved.DeleteMode;
                    _formatFamily.SelectedItem = _formatFamily.Items.OfType<FormatFamily>().FirstOrDefault(item => item.Key == saved.Family);
                    _loadingPresets = true;
                    try
                    {
                        var choices = _preset.Items.OfType<PresetChoice>();
                        _preset.SelectedItem = choices.FirstOrDefault(item => saved.PresetId is not null
                            ? item.Id == saved.PresetId : item.Id is null && item.Value == saved.Preset)
                            ?? choices.First(item => item.Value == MediaRenamePreset.Custom && item.Id is null);
                    }
                    finally { _loadingPresets = false; }
                    _settingsNotice = L("Réglages mémorisés");
                }
                finally { _restoringSettings = false; }
            }
            else if (loaded.ReadFailed) _settingsNotice = L("Mémoire des réglages indisponible — valeurs par défaut");
        }
        catch (Exception error)
        {
            _settingsNotice = L("Réglages ou modèles mémorisés indisponibles");
            UiPerformanceTrace.Event("RENAME_SETTINGS_RESTORE_FAILED", $"error={error.GetType().Name}");
        }
        finally
        {
            if (!_closed)
            {
                _initializing = false; _optionContent.IsEnabled = _grid.IsEnabled = _preview.IsEnabled = true;
                if (_seasonPicker is not null) _seasonPicker.IsEnabled = true;
                UpdateDependencies(); RefreshOptionIndicators(); RefreshFormatLabels(); ShowInitialRows(); InvalidatePreview();
            }
        }
    }
}
