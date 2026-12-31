using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FusePlayer.Services;

/// <summary>
/// Maintient en activité les volumes locaux contenant des médiathèques par
/// une lecture minuscule et sans cache, uniquement à la demande de l’utilisateur.
/// Cette approche ne change pas le plan d’alimentation Windows.
/// </summary>
public sealed class LibraryDriveKeepAwakeService : IDisposable
{
    private const int ReadSize = 4096;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FileFlagRandomAccess = 0x10000000;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint PageReadWrite = 0x04;

    private readonly object _gate = new();
    private CancellationTokenSource? _cancellation;

    public void Configure(bool enabled, IEnumerable<string> libraryPaths)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? next = enabled ? new CancellationTokenSource() : null;
        string[] paths = enabled
            ? libraryPaths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(
                StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

        lock (_gate)
        {
            previous = _cancellation;
            _cancellation = next;
        }

        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }

        if (next is not null)
            _ = RunAsync(paths, next);
    }

    public void Dispose() => Configure(false, []);

    private static async Task RunAsync(string[] paths, CancellationTokenSource owner)
    {
        var cancellationToken = owner.Token;
        try
        {
            var targets = await ScheduleDiskReadAsync("library.drive-discovery",
                token => FindTargets(paths, token), cancellationToken).ConfigureAwait(false);
            long pulseIndex = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (targets.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(45), cancellationToken)
                        .ConfigureAwait(false);
                    targets = await ScheduleDiskReadAsync("library.drive-discovery",
                        token => FindTargets(paths, token), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                foreach (var target in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentIndex = pulseIndex++;
                    await ScheduleDiskReadAsync("library.drive-pulse", _ =>
                    {
                        Pulse(target, currentIndex);
                        return true;
                    }, cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // L’utilisateur a désactivé l’option ou Fuze se ferme.
        }
        finally
        {
            owner.Dispose();
        }
    }

    private static Task<T> ScheduleDiskReadAsync<T>(
        string kind, Func<CancellationToken, T> work, CancellationToken token)
    {
#if FUZE_LITE_PLAYER
        // Lite does not run the library scheduler. It uses the same probe
        // and interval, but never performs disk work on the UI or mpv thread.
        return Task.Run(() => work(token), token);
#else
        return BackgroundTaskScheduler.Shared.Schedule(kind, BackgroundWorkPriority.Maintenance,
            BackgroundResource.Disk, work, cancellationToken: token);
#endif
    }

    private static IReadOnlyList<DriveTarget> FindTargets(
        IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var sourcesByRoot = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var fullPath = Path.GetFullPath(path);
                var root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrWhiteSpace(root) || !IsDriveLetterRoot(root))
                    continue;

                if (!sourcesByRoot.TryGetValue(root, out var sources))
                    sourcesByRoot[root] = sources = [];
                sources.Add(fullPath);
            }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var targets = new List<DriveTarget>();
        foreach (var (root, sources) in sourcesByRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var drive = new DriveInfo(root);
                if (!drive.IsReady ||
                    drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;

                var incursSeekPenalty = GetVolumeSeekPenalty(root);
                if (incursSeekPenalty == false ||
                    (drive.DriveType == DriveType.Removable && incursSeekPenalty != true))
                    continue;

                var samplePath = sources
                    .Where(File.Exists)
                    .FirstOrDefault(path => HasReadableBlock(path));
                samplePath ??= sources
                    .Where(Directory.Exists)
                    .Select(path => FindSampleFile(path, cancellationToken))
                    .FirstOrDefault(path => path is not null);

                if (samplePath is not null)
                    targets.Add(new DriveTarget(samplePath));
            }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        return targets;
    }

    private static bool IsDriveLetterRoot(string root) =>
        root.Length >= 3 && char.IsLetter(root[0]) && root[1] == ':';

    private static bool HasReadableBlock(string path)
    {
        try { return new FileInfo(path).Length >= ReadSize; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? FindSampleFile(string root, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Directory, int Depth)>();
        pending.Push((root, 0));
        var inspectedDirectories = 0;

        while (pending.Count > 0 && inspectedDirectories < 240)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, depth) = pending.Pop();
            inspectedDirectories++;

            try
            {
                var file = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(HasReadableBlock);
                if (file is not null)
                    return file;

                if (depth >= 4)
                    continue;

                foreach (var child in Directory.EnumerateDirectories(directory,
                             "*", SearchOption.TopDirectoryOnly).Take(64))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push((child, depth + 1));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return null;
    }

    private static bool? GetVolumeSeekPenalty(string root)
    {
        using var volume = CreateFile(
            $"\\\\.\\{root.TrimEnd('\\')}", 0,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (volume.IsInvalid)
            return null;

        var query = new StoragePropertyQuery
        {
            PropertyId = StorageDeviceSeekPenaltyProperty,
            QueryType = 0
        };
        var input = Marshal.AllocHGlobal(Marshal.SizeOf<StoragePropertyQuery>());
        var output = Marshal.AllocHGlobal(Marshal.SizeOf<DeviceSeekPenaltyDescriptor>());
        try
        {
            Marshal.StructureToPtr(query, input, false);
            if (!DeviceIoControl(volume, IoctlStorageQueryProperty, input,
                    (uint)Marshal.SizeOf<StoragePropertyQuery>(), output,
                    (uint)Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(),
                    out var returned, IntPtr.Zero) ||
                returned < Marshal.SizeOf<DeviceSeekPenaltyDescriptor>())
                return null;

            var descriptor = Marshal.PtrToStructure<DeviceSeekPenaltyDescriptor>(output);
            return descriptor.IncursSeekPenalty != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    private static void Pulse(DriveTarget target, long pulseIndex)
    {
        using var file = CreateFile(target.FilePath, GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero, OpenExisting,
            FileFlagNoBuffering | FileFlagRandomAccess, IntPtr.Zero);
        if (file.IsInvalid)
            return;

        var blockCount = Math.Max(1, (target.FileLength - ReadSize) / ReadSize + 1);
        var offset = (pulseIndex % blockCount) * ReadSize;
        if (!SetFilePointerEx(file, offset, out _, 0))
            return;

        var buffer = VirtualAlloc(IntPtr.Zero, (UIntPtr)ReadSize,
            MemCommit | MemReserve, PageReadWrite);
        if (buffer == IntPtr.Zero)
            return;

        try
        {
            _ = ReadFile(file, buffer, ReadSize, out _, IntPtr.Zero);
        }
        finally
        {
            VirtualFree(buffer, UIntPtr.Zero, 0x8000);
        }
    }

    private sealed class DriveTarget(string filePath)
    {
        public string FilePath { get; } = filePath;
        public long FileLength { get; } = new FileInfo(filePath).Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        public uint AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
        public byte Reserved1;
        public byte Reserved2;
        public byte Reserved3;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess,
        uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        IntPtr inputBuffer, uint inputBufferSize, IntPtr outputBuffer,
        uint outputBufferSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(SafeFileHandle file, long distanceToMove,
        out long newFilePointer, uint moveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, IntPtr buffer,
        uint bytesToRead, out uint bytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size,
        uint allocationType, uint protection);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);
}
