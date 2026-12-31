using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace FusePlayer.Services;

// The signature survives replacement of a library baseline. Sample hashes are
// evidence, not proof of a unique episode: health moves additionally require
// one-to-one library matching and compatible current associations. The stricter
// physical matcher remains in use by the general identity migration pipeline.
public sealed record MediaFileFingerprint(long Size, long CreatedTicks, long WriteTicks,
    string PhysicalId, string SampleHash, int Version = 1)
{
    public static MediaFileFingerprint? Capture(string path, bool hash, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var before = new FileInfo(path);
            if (!before.Exists) return null;
            var size = before.Length;
            var created = before.CreationTimeUtc.Ticks;
            var written = before.LastWriteTimeUtc.Ticks;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.RandomAccess | FileOptions.Asynchronous);
            var physical = GetFileInformationByHandle(stream.SafeFileHandle, out var info) &&
                info.VolumeSerialNumber != 0 && (info.FileIndexHigh != 0 || info.FileIndexLow != 0)
                ? $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}" : "";
            var digest = "";
            if (hash)
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha.AppendData(BitConverter.GetBytes(size));
                var buffer = new byte[65536];
                foreach (var offset in new[] { 0L, Math.Max(0, size / 2 - 32768), Math.Max(0, size - 65536) }.Distinct())
                {
                    token.ThrowIfCancellationRequested();
                    stream.Position = offset;
                    var count = (int)Math.Min(buffer.Length, size - offset);
                    var read = 0;
                    while (read < count)
                    {
                        token.ThrowIfCancellationRequested();
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        int n;
                        try { n = stream.ReadAsync(buffer.AsMemory(read, count - read), timeout.Token).AsTask().WaitAsync(timeout.Token).GetAwaiter().GetResult(); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
                        if (n == 0) return null;
                        read += n;
                    }
                    sha.AppendData(BitConverter.GetBytes(offset));
                    sha.AppendData(buffer.AsSpan(0, read));
                }
                digest = Convert.ToHexString(sha.GetHashAndReset());
            }
            var after = new FileInfo(path);
            if (!after.Exists || after.Length != size || after.LastWriteTimeUtc.Ticks != written ||
                after.CreationTimeUtc.Ticks != created) return null;
            return new(size, created, written, physical, digest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; } // Offline/locked files are never interpreted as deleted.
    }

    public bool CertainMatch(MediaFileFingerprint other) => Version == other.Version &&
        Size == other.Size && CreatedTicks == other.CreatedTicks && PhysicalId.Length > 0 &&
        PhysicalId == other.PhysicalId && SampleHash.Length > 0 && SampleHash == other.SampleHash;

    // Health reconciliation also handles byte-preserving copies between
    // volumes. The caller must separately prove a unique one-to-one candidate
    // and reject conflicting current associations / destination user data.
    public bool ReliableRelocationMatch(MediaFileFingerprint other) => Version == other.Version && Size > 0 && Size == other.Size &&
        (SampleHash.Length > 0 && SampleHash == other.SampleHash ||
         PhysicalId.Length > 0 && PhysicalId == other.PhysicalId && CreatedTicks == other.CreatedTicks &&
         WriteTicks == other.WriteTicks && (SampleHash.Length == 0 || SampleHash == other.SampleHash));

    public bool MatchesSnapshot(MediaFileFingerprint other) => Version == other.Version && Size == other.Size &&
        CreatedTicks == other.CreatedTicks && WriteTicks == other.WriteTicks && PhysicalId == other.PhysicalId &&
        (SampleHash.Length == 0 || SampleHash == other.SampleHash);

    internal static Dictionary<string, MediaFileFingerprint> Load()
    {
        using var connection = FuzeCatalogDatabase.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT media_id,size,created_ticks,write_ticks,physical_id,sample_hash,version FROM media_file_fingerprints";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, MediaFileFingerprint>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) result[reader.GetString(0)] = new(reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6));
        return result;
    }

    internal static void Store(SqliteConnection connection, SqliteTransaction transaction, string mediaId, MediaFileFingerprint value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO media_file_fingerprints(media_id,size,created_ticks,write_ticks,physical_id,sample_hash,version)
            VALUES($id,$size,$created,$written,$physical,$hash,$version)
            ON CONFLICT(media_id) DO UPDATE SET size=excluded.size,created_ticks=excluded.created_ticks,
              write_ticks=excluded.write_ticks,physical_id=excluded.physical_id,sample_hash=excluded.sample_hash,version=excluded.version
            """;
        command.Parameters.AddWithValue("$id", mediaId);
        command.Parameters.AddWithValue("$size", value.Size);
        command.Parameters.AddWithValue("$created", value.CreatedTicks);
        command.Parameters.AddWithValue("$written", value.WriteTicks);
        command.Parameters.AddWithValue("$physical", value.PhysicalId);
        command.Parameters.AddWithValue("$hash", value.SampleHash);
        command.Parameters.AddWithValue("$version", value.Version);
        command.ExecuteNonQuery();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
