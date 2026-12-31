using System.Runtime.InteropServices;
using System.Windows;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private const int WirelessDisplayKey = 'K';
    private const uint InputKeyboard = 1;
    private const uint KeyExtended = 0x0001;
    private const uint KeyReleased = 0x0002;

    private void WirelessDisplay_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!IsFuzeForegroundWindow() || IsWindowsKeyPressed() || IsControlOrAltPressed() ||
            GetAsyncKeyState(VkShift) < 0 || GetAsyncKeyState(WirelessDisplayKey) < 0)
        {
            ShowToast(LocalizationService.Get("Ouvrez la diffusion Windows avec Windows + K."));
            return;
        }

        // Invoke the Windows Cast flyout. The user picks a display in Windows;
        // this command doesn't change the projection mode or open a media stream.
        var windowsUp = MakeWirelessDisplayKey(VkLeftWindows, KeyExtended | KeyReleased);
        var kUp = MakeWirelessDisplayKey(WirelessDisplayKey, KeyReleased);
        var sent = SendWirelessDisplayInput([
            MakeWirelessDisplayKey(VkLeftWindows, KeyExtended),
            MakeWirelessDisplayKey(WirelessDisplayKey, 0),
            kUp,
            windowsUp
        ]);
        if (sent == 4) return;

        // If the batch was interrupted, release only the keys it pressed.
        if (sent == 2) SendWirelessDisplayInput([kUp, windowsUp]);
        else if (sent is 1 or 3) SendWirelessDisplayInput([windowsUp]);
        ShowToast(LocalizationService.Get("Impossible d’ouvrir la diffusion Windows. Essayez Windows + K."));
    }

    private static uint SendWirelessDisplayInput(WirelessInput[] inputs) =>
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<WirelessInput>());

    private static WirelessInput MakeWirelessDisplayKey(int key, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new WirelessInputData { Keyboard = new WirelessKeyboardInput { VirtualKey = (ushort)key, Flags = flags } }
    };

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, [In] WirelessInput[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct WirelessInput
    {
        internal uint Type;
        internal WirelessInputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct WirelessInputData
    {
        // MOUSEINPUT is the largest member; keep the native INPUT stride.
        [FieldOffset(0)] internal WirelessMouseInput Mouse;
        [FieldOffset(0)] internal WirelessKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WirelessMouseInput
    {
        internal int X, Y;
        internal uint MouseData, Flags, Time;
        internal nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WirelessKeyboardInput
    {
        internal ushort VirtualKey, ScanCode;
        internal uint Flags, Time;
        internal nuint ExtraInfo;
    }
}
