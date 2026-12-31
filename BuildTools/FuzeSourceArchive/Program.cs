// Original Fuze contributions: Copyright (c) 2026 ImWeLLaN.
using System.Diagnostics;
using System.IO.Compression;

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: FuzeSourceArchive <windows-snapshot> <native-reference> <destination.zip>");
    return 2;
}

var archivedNativeSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "Third-Party Source/mpv-master",
    "Third-Party Source/mpv-release",
    "Third-Party Source/mpv-7b8915bc1d-source.zip",
    "Third-Party Source/ffmpeg-1d7b14f61-source.zip",
};
var enumeration = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
var destination = Path.GetFullPath(args[2]);
var files = new List<SourceFile>();
var progress = Stopwatch.StartNew();
var progressInterval = TimeSpan.FromSeconds(5);
var readOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) };
const int filesPerBatch = 64;
const int bufferedFileLimit = 256 * 1024;
long totalBytes = 0;
bool created = false;
try
{
    Console.WriteLine("Inventaire des sources Windows et natives...");
    AddDirectory(args[0], "", isNative: false);
    foreach (var item in new[] { "BUILD-INFO.txt", "Native Build Logs", "Licences Open", "Third-Party Source" })
        AddEntry(Path.Combine(args[1], item), item, isNative: true);

    Console.WriteLine($"Compression : {files.Count:N0} fichiers, {totalBytes / 1_000_000d:N0} Mo de sources.");
    progress.Restart();
    long processedBytes = 0;
    int processedFiles = 0;
    using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                      bufferSize: 256 * 1024))
    {
        created = true;
        using var zip = new ZipArchive(output, ZipArchiveMode.Create);
        foreach (var batch in files.Chunk(filesPerBatch))
        {
            // Read small Windows files concurrently while keeping ZIP writes ordered.
            // The batch limit bounds the amount of source data buffered at once.
            var bufferedFiles = new byte[]?[batch.Length];
            if (OperatingSystem.IsWindows())
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length), readOptions, (index, _) =>
                {
                    var file = batch[index];
                    if (file.Length < bufferedFileLimit)
                    {
                        using var input = File.OpenRead(file.FullPath);
                        if (input.Length != file.Length)
                            throw new IOException($"Source file changed during packaging: {file.ArchivePath}");

                        var contents = new byte[(int)file.Length];
                        input.ReadExactly(contents);
                        bufferedFiles[index] = contents;
                    }
                    return ValueTask.CompletedTask;
                });
            }

            for (int index = 0; index < batch.Length; index++)
            {
                var file = batch[index];
                WriteSourceFile(zip, file, bufferedFiles[index]);
                processedBytes += file.Length;
                processedFiles++;
                if (progress.Elapsed < progressInterval && processedFiles != files.Count)
                    continue;

                double fraction = totalBytes == 0
                    ? (double)processedFiles / files.Count
                    : (double)processedBytes / totalBytes;
                string percent = processedFiles == files.Count ? "100" : Math.Min(99.9, fraction * 100).ToString("F1");
                Console.WriteLine($"  {percent} % | {processedFiles:N0}/{files.Count:N0} fichiers | " +
                    $"{processedBytes / 1_000_000d:N0}/{totalBytes / 1_000_000d:N0} Mo traites");
                progress.Restart();
            }
        }
        Console.WriteLine("Finalisation du ZIP...");
    }
    Console.WriteLine($"ZIP termine : {new FileInfo(destination).Length / 1_000_000d:N0} Mo.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
{
    if (created)
        File.Delete(destination);
    Console.Error.WriteLine(ex.Message);
    return 1;
}

void AddDirectory(string directory, string prefix, bool isNative)
{
    foreach (var file in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", enumeration)
                 .OrderBy(item => item.Name, StringComparer.Ordinal))
    {
        string path = prefix.Length == 0 ? file.Name : $"{prefix}/{file.Name}";
        AddFileSystemEntry(file, path, isNative);
    }
}

void AddEntry(string fullPath, string path, bool isNative)
{
    FileSystemInfo entry = Directory.Exists(fullPath)
        ? new DirectoryInfo(fullPath)
        : new FileInfo(fullPath);
    AddFileSystemEntry(entry, path, isNative);
}

void AddFileSystemEntry(FileSystemInfo entry, string path, bool isNative)
{
    if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        (isNative && archivedNativeSources.Contains(path)))
        return;

    var attributes = entry.Attributes;
    if (attributes == (FileAttributes)(-1))
        throw new FileNotFoundException($"Missing source entry: {path}");
    if ((attributes & FileAttributes.ReparsePoint) != 0)
        throw new IOException($"Linked source entry is not packaged: {path}");
    if ((attributes & FileAttributes.Directory) != 0)
        AddDirectory(entry.FullName, path, isNative);
    else
    {
        var file = (FileInfo)entry;
        files.Add(new SourceFile(file.FullName, path, file.Length, file.LastWriteTime));
        totalBytes += file.Length;
        if (progress.Elapsed >= progressInterval)
        {
            Console.WriteLine($"  Inventaire : {files.Count:N0} fichiers reperes...");
            progress.Restart();
        }
    }
}

static void WriteSourceFile(ZipArchive zip, SourceFile file, byte[]? contents)
{
    var compression = Path.GetExtension(file.ArchivePath).ToLowerInvariant() switch
    {
        ".7z" or ".bz2" or ".gz" or ".xz" or ".zip" or ".zst" => CompressionLevel.NoCompression,
        _ => CompressionLevel.Fastest,
    };
    if (contents is null)
    {
        zip.CreateEntryFromFile(file.FullPath, file.ArchivePath, compression);
        return;
    }

    var entry = zip.CreateEntry(file.ArchivePath, compression);
    entry.LastWriteTime = file.LastWriteTime.Year is < 1980 or > 2107
        ? new DateTime(1980, 1, 1)
        : file.LastWriteTime;
    using var output = entry.Open();
    output.Write(contents);
}

readonly record struct SourceFile(string FullPath, string ArchivePath, long Length, DateTime LastWriteTime);
