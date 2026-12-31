using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private static readonly int SetupCloseMessage =
        RegisterWindowMessage("ImWeLLaN.Fuze.Setup.PrepareClose.v1");
    private Window? _setupSettingsEditor;
    private bool _setupSettingsSaveRequested;
    private bool _setupCloseConfirmed;
    // 0: no settings editor, 1: pending, 2: cancelled, 3: not saved.
    private int _setupCloseState;

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll", EntryPoint = "IsWindowEnabled", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsSetupEditorEnabled(IntPtr window);

    private static bool CanCompleteSetupEditor(Window editor) =>
        editor.IsVisible && editor.IsEnabled && IsSetupEditorEnabled(new WindowInteropHelper(editor).Handle);

    private IntPtr HandleSetupCloseRequest(IntPtr action)
    {
        if (action == (IntPtr)2)
            return (IntPtr)_setupCloseState;
        if (action == (IntPtr)4 && _setupCloseState == 1)
        {
            _setupSettingsSaveRequested = false;
            _setupCloseState = 2;
            return (IntPtr)2;
        }
        if (action != (IntPtr)1 || !_applicationStartupReady || _isClosing)
            return IntPtr.Zero;
        if (_setupCloseState == 1)
            return (IntPtr)1;

        if (FuzeMobileApi.GetCloseActivities().Length != 0)
        {
            _setupCloseState = 2;
            Dispatcher.BeginInvoke(new Action(() => ShowToast(PairedCloseText("SetupBusy"))), DispatcherPriority.Background);
            return (IntPtr)2;
        }

        if (_presentationSavePending)
        {
            _setupCloseState = 1;
            _setupSettingsSaveRequested = true;
            return (IntPtr)1;
        }
        if (_setupSettingsEditor is not { } editor)
        {
            _setupCloseState = 1;
            CloseForSetup();
            return (IntPtr)2; // A normal close was queued; no settings confirmation is pending.
        }
        if (!CanCompleteSetupEditor(editor))
            return IntPtr.Zero;

        _setupCloseState = 1;
        Dispatcher.BeginInvoke(new Action(() => PromptToCloseSettingsForSetup(editor)),
            DispatcherPriority.Normal);
        return (IntPtr)1;
    }

    private void PromptToCloseSettingsForSetup(Window editor)
    {
        if (_setupCloseState != 1 || !CanCompleteSetupEditor(editor))
        {
            _setupCloseState = 2;
            return;
        }

        try
        {
            editor.Activate();
            var answer = SecondaryWindowService.ShowMessage(editor,
                LocalizationService.GetKey("Setup.CloseSettings.Prompt"),
                LocalizationService.GetKey("Setup.CloseSettings.Title"),
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (_setupCloseState != 1 || (answer != MessageBoxResult.Yes && answer != MessageBoxResult.No))
            {
                _setupCloseState = 2;
                return;
            }

            var save = answer == MessageBoxResult.Yes;
            _setupSettingsSaveRequested = save;
            if (editor is SettingsDialog settings)
                settings.CompleteForSetup(save);
            else if (editor is LibrarySettingsDialog librarySettings)
                librarySettings.CompleteForSetup(save);

            if (editor.IsVisible)
            {
                _setupSettingsSaveRequested = false;
                _setupCloseState = 3;
            }
            else if (!save)
                CloseForSetup();
        }
        catch (Exception error)
        {
            WriteDiagnosticLog($"Fuze setup settings close: {error}");
            _setupSettingsSaveRequested = false;
            _setupCloseState = 3;
        }
    }

    private bool? ShowSetupAwareSettings(Window editor)
    {
        _setupSettingsEditor = editor;
        try { return ShowModalDialog(() => SecondaryWindowService.ShowDialog(editor, this)); }
        finally { _setupSettingsEditor = null; }
    }

    // Called by the owning settings workflow only after ordinary validation and persistence.
    private void FinishSetupSettingsSave(bool saved)
    {
        if (!_setupSettingsSaveRequested)
            return;
        _setupSettingsSaveRequested = false;
        if (saved)
            CloseForSetup();
        else
            _setupCloseState = 3;
    }

    private void CloseForSetup() =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_setupCloseState != 1)
                return;
            _setupCloseConfirmed = true;
            try { Close(); }
            finally { _setupCloseConfirmed = false; }
            if (!_displayRefreshCloseInProgress && !_isClosing)
                _setupCloseState = 2;
        }), DispatcherPriority.ContextIdle);
}
