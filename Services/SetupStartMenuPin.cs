using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace FusePlayer.Services;

/// <summary>Runs the current user's Windows Start verb for this installation's own shortcut.</summary>
internal static class SetupStartMenuPin
{
    internal const string Argument = "--setup-pin-start";
    private const int PinStartResource = 51201;
    private const int UnpinStartResource = 51394;

    internal static bool Configure(string[] arguments, bool installed, string appName)
    {
        if (arguments is not [Argument]) return false;
        Application.Current.Shutdown(installed && TryPin(appName) ? 0 : 1);
        return true;
    }

    private static bool TryPin(string appName)
    {
        try
        {
            var executable = Environment.ProcessPath;
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(programs)) return false;
            var name = appName + ".lnk";
            var shortcut = Path.Combine(programs, name);
            if (!File.Exists(shortcut) || File.GetAttributes(shortcut).HasFlag(FileAttributes.ReparsePoint) ||
                !OwnsShortcut(shortcut, executable)) return false;

            var pin = LoadShellLabel(PinStartResource);
            var unpin = LoadShellLabel(UnpinStartResource);
            if (pin is null || unpin is null || LabelEquals(pin, unpin)) return false;
            if (ReadShellAction(programs, name, unpin, invoke: false)) return true;
            if (!ReadShellAction(programs, name, pin, invoke: true)) return false;

            // DoIt returns no result. Only report success when the Shell now offers Unpin.
            // This bounded wait runs in the dedicated setup process, not in the player.
            for (var attempt = 0; attempt < 12; attempt++)
            {
                if (attempt > 0) Thread.Sleep(150);
                if (ReadShellAction(programs, name, unpin, invoke: false)) return true;
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException
            or UnauthorizedAccessException or ArgumentException or
            Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { }
        return false;
    }

    private static object? CreateShellObject(string progId) =>
        Type.GetTypeFromProgID(progId) is { } type ? Activator.CreateInstance(type) : null;

    private static bool OwnsShortcut(string shortcut, string executable)
    {
        var shell = CreateShellObject("WScript.Shell");
        if (shell is null) return false;
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(shortcut);
            if (link is null) return false;
            var target = (string)((dynamic)link).TargetPath;
            return Path.IsPathFullyQualified(target) && string.Equals(Path.GetFullPath(target), executable,
                StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty((string)((dynamic)link).Arguments);
        }
        finally { Release(link); Release(shell); }
    }

    private static bool ReadShellAction(string folderPath, string shortcutName, string action, bool invoke)
    {
        // Shell.Application resolves the registered shortcut and its localized Windows commands.
        var shell = CreateShellObject("Shell.Application");
        if (shell is null) return false;
        object? folder = null, shortcut = null, verbs = null;
        try
        {
            folder = ((dynamic)shell).NameSpace(folderPath);
            if (folder is null) return false;
            shortcut = ((dynamic)folder).ParseName(shortcutName);
            if (shortcut is null) return false;
            verbs = ((dynamic)shortcut).Verbs();
            if (verbs is null) return false;
            var count = (int)((dynamic)verbs).Count;
            for (var index = 0; index < count; index++)
            {
                object? verb = ((dynamic)verbs).Item(index);
                if (verb is null) continue;
                try
                {
                    if (!LabelEquals((string)((dynamic)verb).Name, action)) continue;
                    if (invoke) ((dynamic)verb).DoIt();
                    return true;
                }
                finally { Release(verb); }
            }
            return false;
        }
        finally { Release(verbs); Release(shortcut); Release(folder); Release(shell); }
    }

    private static bool LabelEquals(string first, string second) =>
        string.Equals(first.Replace("&", "").Trim(), second.Replace("&", "").Trim(), StringComparison.Ordinal);

    private static string? LoadShellLabel(int id)
    {
        var path = Path.Combine(Environment.SystemDirectory, "shell32.dll");
        var label = new StringBuilder(256);
        return SHLoadIndirectString($"@{path},-{id}", label, (uint)label.Capacity, IntPtr.Zero) == 0 &&
            label.Length > 0 ? label.ToString() : null;
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string source, StringBuilder output, uint capacity, IntPtr reserved);
}
