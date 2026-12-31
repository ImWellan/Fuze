using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace FusePlayer;

public partial class MainWindow
{
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkD = 0x44;
    private const int VkM = 0x4D;
    private const uint KeyeventfKeyup = 0x0002;
    private static readonly IntPtr DesktopShortcutReplayMarker = new(0x46555A45);
    private const int SwMinimize = 6;
    private const int ScMinimize = 0xF020;
    private const int ScRestore = 0xF120;
    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008L;

    private bool _pendingWindowsMinimizeAfterFullscreenExit;
    private bool _pendingWindowsDesktopToggleAfterFullscreenExit;
    private bool _windowsCommandMinimizedFromFullscreen;
    private bool _windowsCommandTopmostSuspended;
    private bool _windowsCommandObservedInactive;
    private bool _windowsCommandRestorePending;
    private long _windowsCommandResumeNotBeforeTick;
    private WindowState _lastObservedWindowState = WindowState.Normal;
    private readonly HashSet<int> _windowsGlobalShortcutKeysDown = [];

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode,
        uint flags, IntPtr extraInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    private IntPtr WindowMoveKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && lParam != IntPtr.Zero)
        {
            var data = Marshal.PtrToStructure<LowLevelKeyboardData>(lParam);
            var virtualKey = (int)data.VirtualKeyCode;
            // KensingtonWorks peut produire Win+D comme frappe injectée.
            // L'ignorer globalement empêchait l'action de passer par le
            // contournement plein écran. Ignorer seulement notre propre
            // rejeu, identifié par dwExtraInfo, évite une boucle sans bloquer
            // les raccourcis envoyés par les pilotes et logiciels de souris.
            var isFuseDesktopReplay =
                (data.Flags & LlKbdInjected) != 0 &&
                data.ExtraInfo == DesktopShortcutReplayMarker;
            if (!isFuseDesktopReplay)
            {
                var keyMessage = wParam.ToInt32();
                if (keyMessage is LlKeyUp or LlSysKeyUp)
                {
                    if (virtualKey is VkD or VkM or VkDown)
                        _windowsGlobalShortcutKeysDown.Remove(virtualKey);
                }
                else if (keyMessage is LlKeyDown or LlSysKeyDown)
                {
                    var firstKeyDown = (virtualKey is VkD or VkM or VkDown) &&
                                       _windowsGlobalShortcutKeysDown.Add(virtualKey);
                    if ((firstKeyDown || virtualKey == VkM) &&
                        IsWindowsKeyPressed() && !IsControlOrAltPressed())
                    {
                        var shiftPressed = IsWindowsShiftPressed();
                        if (virtualKey == VkM)
                        {
                            // Laisser Windows traiter Win+M / Win+Maj+M. En
                            // plein écran, le shell ne réduit toutefois pas
                            // toujours la fenêtre Topmost de Fuse. Dans ce
                            // seul cas, sortir d'abord du plein écran puis
                            // demander la réduction après la transition.
                            if (!shiftPressed && _isFullscreen &&
                                IsFuzeForegroundWindow())
                                ScheduleWindowsMinimizeAfterFullscreenExit();
                            else if (shiftPressed || IsFuzeForegroundWindow())
                                Dispatcher.BeginInvoke(new Action(() =>
                                    SuspendTopmostForWindowsCommand(
                                        restorePending: false)),
                                    DispatcherPriority.Input);
                        }
                        else if (virtualKey == VkD && !shiftPressed)
                        {
                            // Si Fuse est au premier plan en plein écran,
                            // remettre d'abord ses fenêtres dans un état normal,
                            // puis rejouer Win+D pour que le shell fasse son
                            // vrai basculement du Bureau. En fenêtre normale,
                            // on laisse Win+D passer directement à Windows.
                            if (_isFullscreen && IsFuzeForegroundWindow())
                            {
                                ScheduleWindowsDesktopToggleAfterFullscreenExit();
                                return new IntPtr(1);
                            }

                            Dispatcher.BeginInvoke(new Action(() =>
                                SuspendTopmostForWindowsCommand(
                                    restorePending: false)),
                                DispatcherPriority.Input);
                        }
                        else if (virtualKey == VkDown && !shiftPressed &&
                                 _isFullscreen && IsFuzeForegroundWindow())
                        {
                            // Win+Bas réduit normalement la fenêtre active.
                            // En plein écran, appliquer la même sortie différée
                            // que Win+M puis laisser Windows effectuer la
                            // minimisation native.
                            ScheduleWindowsMinimizeAfterFullscreenExit();
                        }
                    }

                    if ((keyMessage is LlKeyDown or LlSysKeyDown) &&
                        IsWindowsShiftPressed() &&
                        TryGetVirtualKeyDirection(virtualKey, out var direction) &&
                        IsFuzeForegroundWindow())
                    {
                        if (Dispatcher.CheckAccess())
                        {
                            // Le hook bas niveau est installé depuis le thread WPF.
                            // Déplacer immédiatement la fenêtre évite de laisser le
                            // shell traiter la combinaison avant le Dispatcher. Si le
                            // déplacement est impossible, on laisse passer la touche.
                            if (!_isClosing && MoveWindowToAdjacentMonitor(direction))
                                return new IntPtr(1);
                        }
                        else
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (!_isClosing)
                                    MoveWindowToAdjacentMonitor(direction);
                            }, DispatcherPriority.Input);
                            return new IntPtr(1);
                        }
                    }
                }
            }
        }

        return CallNextHookEx(_windowMoveKeyboardHook, code, wParam, lParam);
    }

    private void ScheduleWindowsMinimizeAfterFullscreenExit()
    {
        if (_isClosing || !_isFullscreen ||
            _pendingWindowsMinimizeAfterFullscreenExit)
            return;

        // Un hook clavier bas niveau doit répondre immédiatement. Effectuer
        // ToggleFullscreen dans son callback peut faire expirer le hook sous
        // Windows, auquel cas les Win+M suivants ne sont plus vus par Fuse.
        Dispatcher.BeginInvoke(new Action(QueueWindowsMinimizeAfterFullscreenExit),
            DispatcherPriority.Input);
    }

    private void ScheduleWindowsDesktopToggleAfterFullscreenExit()
    {
        if (_isClosing || !_isFullscreen ||
            _pendingWindowsDesktopToggleAfterFullscreenExit)
            return;

        _pendingWindowsDesktopToggleAfterFullscreenExit = true;
        Dispatcher.BeginInvoke(
            new Action(QueueWindowsDesktopToggleAfterFullscreenExit),
            DispatcherPriority.Input);
    }

    private static bool IsWindowsKeyPressed() =>
        GetAsyncKeyState(VkLeftWindows) < 0 || GetAsyncKeyState(VkRightWindows) < 0;

    private static bool IsControlOrAltPressed() =>
        GetAsyncKeyState(VkControl) < 0 || GetAsyncKeyState(VkMenu) < 0;

    private void QueueWindowsMinimizeAfterFullscreenExit()
    {
        if (_isClosing || !_isFullscreen ||
            _pendingWindowsMinimizeAfterFullscreenExit)
            return;

        _pendingWindowsMinimizeAfterFullscreenExit = true;
        _windowsCommandMinimizedFromFullscreen = true;

        // ToggleFullscreen effectue la transition et programme sa dernière
        // passe de géométrie sur le Dispatcher. Le traitement différé appelé
        // dans cette passe appliquera ensuite SW_MINIMIZE, sans laisser le
        // shell tenter une seconde action inverse.
        if (!_fullscreenTransitionInProgress && _isFullscreen)
            ToggleFullscreen();
        else if (!_fullscreenTransitionInProgress && !_isFullscreen)
            CompleteWindowsMinimizeAfterFullscreenExit();
    }

    private void QueueWindowsDesktopToggleAfterFullscreenExit()
    {
        if (_isClosing || !_pendingWindowsDesktopToggleAfterFullscreenExit ||
            _fullscreenTransitionInProgress)
            return;

        if (_isFullscreen)
            ToggleFullscreen();
        else
            CompleteWindowsDesktopToggleAfterFullscreenExit();
    }

    private void CompleteWindowsMinimizeAfterFullscreenExit()
    {
        if (_isClosing || !_pendingWindowsMinimizeAfterFullscreenExit)
            return;

        if (_fullscreenTransitionInProgress)
            return;

        if (_isFullscreen)
        {
            ToggleFullscreen();
            return;
        }

        _pendingWindowsMinimizeAfterFullscreenExit = false;
        SuspendTopmostForWindowsCommand(restorePending: false);
        if (_windowHandle != IntPtr.Zero)
            ShowWindow(_windowHandle, SwMinimize);
    }

    private void CompleteWindowsDesktopToggleAfterFullscreenExit()
    {
        if (_isClosing || !_pendingWindowsDesktopToggleAfterFullscreenExit ||
            _fullscreenTransitionInProgress)
            return;

        if (_isFullscreen)
        {
            ToggleFullscreen();
            return;
        }

        _pendingWindowsDesktopToggleAfterFullscreenExit = false;
        SuspendTopmostForWindowsCommand(restorePending: false);

        // Réémettre la combinaison uniquement après la sortie complète du
        // plein écran. Le hook ignore les frappes injectées, donc cette touche
        // atteint le shell sans relancer la transition de Fuse.
        keybd_event((byte)VkLeftWindows, 0, 0, DesktopShortcutReplayMarker);
        keybd_event((byte)VkD, 0, 0, DesktopShortcutReplayMarker);
        keybd_event((byte)VkD, 0, KeyeventfKeyup, DesktopShortcutReplayMarker);
        keybd_event((byte)VkLeftWindows, 0, KeyeventfKeyup,
            DesktopShortcutReplayMarker);
    }

    private void SuspendTopmostForWindowsCommand(bool restorePending)
    {
        if (_isClosing || _minimizingPrimaryForFloatingVideo)
            return;

        if (!_windowsCommandTopmostSuspended)
            _windowsCommandObservedInactive = false;

        _windowsCommandTopmostSuspended = true;
        _windowsCommandRestorePending = restorePending;
        _windowsCommandResumeNotBeforeTick = Environment.TickCount64 + 850;
        DemoteAllFuseWindowsForSystemCommand();
    }

    private void DemoteAllFuseWindowsForSystemCommand()
    {
        const uint flags = SwpNoMove | SwpNoSize | SwpNoRedraw | SwpNoActivate | SwpNoOwnerZOrder;
        ReleaseActiveTopmost();

        // Certains dialogues Fuse ont leur propre Topmost WPF, indépendamment
        // de la fenêtre principale. Les démoter aussi permet à Win+M et Win+D
        // de traiter l'application comme un seul groupe de fenêtres normal.
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var processId);
            if (processId == (uint)Environment.ProcessId &&
                (GetWindowLongPtr(window, GwlExStyle).ToInt64() & WsExTopmost) != 0)
                SetWindowPos(window, HwndNotTopmost, 0, 0, 0, 0, flags);
            return true;
        }, IntPtr.Zero);
    }

    private void RequestTopmostRestoreAfterWindowsCommand()
    {
        _windowsCommandTopmostSuspended = true;
        _windowsCommandRestorePending = true;
        _windowsCommandResumeNotBeforeTick = Environment.TickCount64 + 850;
    }
}
