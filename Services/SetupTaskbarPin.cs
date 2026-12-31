using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace FusePlayer.Services;

// This mode is only built into the installer editions. It never opens the
// player, reads a profile, or modifies the user's taskbar through the registry.
internal static class SetupTaskbarPin
{
    private const string AppId = "ImWeLLaN.Fuze.Windows";
    private const string TaskbarRuntimeClass = "Windows.UI.Shell.TaskbarManager";
    private static readonly Guid TaskbarStatics = new("db32ab74-de52-4fe6-b7b6-95ff9f8395df");
    private static readonly Guid DesktopSupport = new("cdfefd63-e879-4134-b9a7-8283f05f9480");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-c000-000000000046");

    internal static bool Configure(string[] arguments)
    {
        bool requested = arguments.Length == 1 &&
            arguments[0] is "--setup-pin-taskbar-en" or "--setup-pin-taskbar-fr";
        string installedPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Fuze", "Fuze.exe");
        bool installed = string.Equals(Environment.ProcessPath, installedPath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "fuze-stable.install"));
        bool identityReady = installed && SetCurrentProcessExplicitAppUserModelID(AppId) >= 0;
        if (SetupStartMenuPin.Configure(arguments, installed, "Fuze")) return true;
        if (!requested) return false;
        if (installed) ShowPinWindow(arguments[0].EndsWith("-fr", StringComparison.Ordinal), identityReady);
        else Application.Current.Shutdown();
        return true;
    }

    private static void ShowPinWindow(bool french, bool identityReady)
    {
        string Text(string en, string fr) => french ? fr : en;
        var app = Application.Current;
        var state = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = Text("Waiting for Windows to confirm the pin…", "En attente de la confirmation de Windows…")
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var pin = new Button { Content = Text("Request pin", "Demander l’épinglage"), Padding = new Thickness(12, 4, 12, 4) };
        var close = new Button { Content = Text("Close", "Fermer"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
        buttons.Children.Add(pin);
        buttons.Children.Add(close);
        var panel = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.Margin = new Thickness(0, 18, 0, 0);
        panel.Children.Add(buttons);
        panel.Children.Add(state);
        var window = new Window
        {
            Title = Text("Pin Fuze to the taskbar", "Épingler Fuze à la barre des tâches"),
            Content = panel,
            Width = 445,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        var lifetime = new CancellationTokenSource();
        app.MainWindow = window;
        app.ShutdownMode = ShutdownMode.OnMainWindowClose;
        close.Click += (_, _) => window.Close();
        window.Closed += (_, _) => lifetime.Cancel();
        bool attempted = false;
        async Task RequestAsync()
        {
            attempted = true;
            pin.IsEnabled = false;
            if (!identityReady || !window.IsActive)
            {
                state.Text = identityReady
                    ? Text("Choose Request pin to ask Windows to pin Fuze.", "Clique sur Demander l’épinglage pour envoyer la demande à Windows.")
                    : Text("Windows could not identify this Fuze installation for pinning.", "Windows n’a pas pu identifier cette installation de Fuze pour l’épinglage.");
                pin.IsEnabled = identityReady;
                return;
            }
            try
            {
                state.Text = Text("Confirm the request in Windows.", "Confirme la demande de Windows.");
                var didPin = await RequestWindowsPinAsync(() => window.IsActive, lifetime.Token);
                if (didPin) window.Close();
                else state.Text = Text(
                    "Fuze was not pinned. If Windows did not show a request, this PC may not allow pinning from Fuze. You can pin it from Start.",
                    "Fuze n’a pas été épinglé. Si Windows n’a affiché aucune demande, tu peux encore épingler Fuze depuis le menu Démarrer.");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or NotSupportedException or TimeoutException)
            {
                state.Text = Text(
                    "Windows could not complete the request. You can pin Fuze from Start instead.",
                    "Windows n’a pas pu traiter la demande. Tu peux épingler Fuze depuis le menu Démarrer.");
            }
        }
        pin.Click += async (_, _) => await RequestAsync();
        window.ContentRendered += async (_, _) =>
        {
            if (!attempted) await RequestAsync(); // Explicitly selected on the setup finish page.
        };
        window.Show();
    }

    // WinRT ABI (IInspectable slots 0–5) for Windows.UI.Shell.TaskbarManager.
    // Using the OS interfaces avoids adding an SDK projection to the runtime.
    private static async Task<bool> RequestWindowsPinAsync(Func<bool> isForeground, CancellationToken cancellation)
    {
        Marshal.ThrowExceptionForHR(RoInitialize(0)); // RO_INIT_SINGLETHREADED
        nint name = 0, factory = 0, manager = 0;
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(TaskbarRuntimeClass, TaskbarRuntimeClass.Length, out name));
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, in TaskbarStatics, out factory));
            var desktop = DesktopSupport;
            if (Marshal.QueryInterface(factory, in desktop, out var desktopMarker) < 0) return false;
            Marshal.Release(desktopMarker);
            Marshal.ThrowExceptionForHR(Method<PointerResult>(factory, 6)(factory, out manager)); // GetDefault
            if (manager == 0 || !ReadBoolean(manager, 6) || !ReadBoolean(manager, 7)) return false;
            if (await ReadAsyncOperation(manager, 8, cancellation)) return true; // IsCurrentAppPinnedAsync
            if (!isForeground()) return false;
            return await ReadAsyncOperation(manager, 10, cancellation); // RequestPinCurrentAppAsync
        }
        finally
        {
            if (manager != 0) Marshal.Release(manager);
            if (factory != 0) Marshal.Release(factory);
            if (name != 0) WindowsDeleteString(name);
            RoUninitialize();
        }
    }

    private static async Task<bool> ReadAsyncOperation(nint manager, int slot, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Marshal.ThrowExceptionForHR(Method<PointerResult>(manager, slot)(manager, out var operation));
        if (operation == 0) return false;
        nint info = 0;
        try
        {
            var iid = AsyncInfo;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(operation, in iid, out info));
            var statusGetter = Method<IntResult>(info, 7);
            for (int attempt = 0; attempt < 600; attempt++)
            {
                Marshal.ThrowExceptionForHR(statusGetter(info, out int status));
                if (status == 1) return ReadBoolean(operation, 8); // Completed: IAsyncOperation<bool>.GetResults
                if (status != 0) return false; // Canceled or Error
                await Task.Delay(100, cancellation); // Continue on the WPF dispatcher.
            }
            throw new TimeoutException();
        }
        finally
        {
            if (info != 0) Marshal.Release(info);
            Marshal.Release(operation);
        }
    }

    private static bool ReadBoolean(nint instance, int slot)
    {
        Marshal.ThrowExceptionForHR(Method<BoolResult>(instance, slot)(instance, out byte result));
        return result != 0;
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PointerResult(nint instance, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int BoolResult(nint instance, out byte result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int IntResult(nint instance, out int result);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    [DllImport("combase.dll")] private static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string text, int length, out nint handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint handle);
}
