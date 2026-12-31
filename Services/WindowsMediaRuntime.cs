using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FusePlayer.Services;

internal static class WindowsMediaRuntime
{
    private const string VulkanLoader = "vulkan-1.dll";
    private const uint SearchDllLoadDir = 0x00000100;
    private const uint SearchSystem32 = 0x00000800;
    private static readonly string VulkanFallbackFolder = Path.Combine(AppContext.BaseDirectory, "Runtime", "Vulkan");
    internal static readonly string BundledFfmpeg = Path.Combine(AppContext.BaseDirectory, "Tools", "ffmpeg.exe");

    internal static (nint Module, bool UsingBundledVulkanLoader) LoadMpv(string libraryName)
    {
        // libmpv imports the loader even when rendering in Direct3D. Prefer the
        // driver-maintained system copy; otherwise resolve the packaged DLL
        // by absolute path. The loaded modules stay alive for the process.
        var systemVulkan = LoadLibraryEx(VulkanLoader, 0, SearchSystem32);
        var fallbackVulkan = systemVulkan == 0
            ? LoadLibraryEx(Path.Combine(VulkanFallbackFolder, VulkanLoader), 0, SearchDllLoadDir | SearchSystem32)
            : 0;
        var mpv = LoadLibraryEx(Path.Combine(AppContext.BaseDirectory, libraryName), 0,
            SearchDllLoadDir | SearchSystem32);
        if (mpv == 0)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new DllNotFoundException(systemVulkan == 0 && fallbackVulkan == 0
                ? "The Fuze media engine could not load: the Vulkan loader was not found or could not be loaded. Reinstall Fuze or update the graphics driver."
                : "The Fuze media engine could not load.", error);
        }

        return (mpv, fallbackVulkan != 0);
    }

    internal static ProcessStartInfo CreateFfmpegStartInfo(string executable, string? workingDirectory = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;
        if (string.Equals(executable, BundledFfmpeg, StringComparison.OrdinalIgnoreCase))
        {
            // Windows resolves System32 before PATH. Expose only the package's
            // fallback directory to this child process, never the global PATH.
            start.WorkingDirectory = Path.GetDirectoryName(BundledFfmpeg)!;
            if (File.Exists(Path.Combine(VulkanFallbackFolder, VulkanLoader)))
            {
                start.Environment.TryGetValue("PATH", out string? path);
                start.Environment["PATH"] = string.IsNullOrEmpty(path)
                    ? VulkanFallbackFolder : VulkanFallbackFolder + Path.PathSeparator + path;
            }
        }
        return start;
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern nint LoadLibraryEx(string name, nint reserved, uint flags);
}
