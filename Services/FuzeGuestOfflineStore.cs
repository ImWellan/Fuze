using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Per-host, per-guest download catalogue and durable progress outbox.</summary>
internal static class FuzeGuestOfflineStore
{
    internal enum SyncState { Local, Synced, Conflict, Unavailable }

    internal sealed record LocalFile(string Path, long Bytes, long Modified)
    {
        internal static LocalFile Inspect(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length <= 0) throw new FileNotFoundException();
            return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        }

        internal bool IsAvailable()
        {
            try { return Inspect(Path) == this; }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
        }
    }

    internal sealed record Checkpoint(Guid Id, long Position, long Duration, bool Completed);
    internal sealed record Download(Guid Id, string Library, Guid Media, string FileVersion, string Title,
        LocalFile Original, LocalFile? Converted, long Revision, long TrackingRevision, bool Tracking,
        long Position, long Duration, bool Watched, Checkpoint? Pending, SyncState State)
    {
        internal long ResumePosition => Position < Duration || Duration == 0 ? Position : 0;
        internal string? PlaybackFile() => Original.IsAvailable() ? Original.Path :
            Converted is { } copy && copy.IsAvailable() ? copy.Path : null;
        public string Label
        {
            get
            {
                static string L(string key) => LocalizationService.GetKey("Settings.GuestWindows." + key);
                var status = Pending is not null ? L("OfflinePending") : State switch
                {
                    SyncState.Conflict => L("OfflineConflict"),
                    SyncState.Unavailable => L("OfflineUnavailable"),
                    _ => ""
                };
                var progress = Watched ? L("Watched") : Position > 0 ? L("Resume") : "";
                return string.Join(" · ", new[] { Title, progress, status }.Where(value => value.Length > 0));
            }
        }
    }

    private static readonly object Gate = new();
    private static readonly byte[] Entropy = "Fuze.Windows.Guest.Offline.v1"u8.ToArray();

    private static string StorePath(string scope)
    {
        if (scope is not { Length: 97 } || scope[64] != ':' ||
            !scope.AsSpan(0, 64).ContainsOnlyHexDigits() || !Guid.TryParseExact(scope[65..], "N", out _))
            throw new InvalidDataException();
        return Path.Combine(StorageRootService.AppDataRoot, "guest-offline", scope.Replace(':', '-') + ".dat");
    }

    private static bool ContainsOnlyHexDigits(this ReadOnlySpan<char> text)
    {
        foreach (var c in text) if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    private static List<Download> Read(string file)
    {
        if (!File.Exists(file)) return [];
        var clear = ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<List<Download>>(clear) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static void Write(string file, List<Download> downloads)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var clear = JsonSerializer.SerializeToUtf8Bytes(downloads);
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser));
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static Download[] List(string scope)
    {
        lock (Gate)
            return Read(StorePath(scope)).AsEnumerable().Reverse().ToArray();
    }

    internal static Download Register(string scope, string library, Guid media, FuzeGuestWindowsClient.Video video, string path)
    {
        if (video.FileVersion is not { Length: 64 } version || !version.All(char.IsAsciiHexDigit) ||
            video.ProgressRevision < 0 || video.TrackingRevision < 0)
            throw new InvalidDataException();
        var local = LocalFile.Inspect(path);
        if (local.Bytes != video.Length) throw new InvalidDataException();
        lock (Gate)
        {
            var file = StorePath(scope);
            var entries = Read(file);
            var index = entries.FindIndex(x => x.Library == library && x.Media == media && x.FileVersion == version);
            if (index >= 0)
            {
                // Replacing the local copy never replaces unsynchronized viewing state.
                var prev = entries[index];
                var updated = prev with { Original = local, Title = video.Title };
                if (prev.State == SyncState.Unavailable)
                    updated = updated with { Revision = video.ProgressRevision, TrackingRevision = video.TrackingRevision,
                        Tracking = video.ProgressSupported, State = SyncState.Local };
                entries[index] = updated;
                Write(file, entries);
                return updated;
            }
            var item = new Download(Guid.NewGuid(), library, media, version, video.Title, local, null, video.ProgressRevision,
                video.TrackingRevision, video.ProgressSupported, Math.Max(0, video.PositionMilliseconds),
                Math.Max(0, video.DurationMilliseconds), video.Watched, null, SyncState.Local);
            entries.Add(item);
            Write(file, entries);
            return item;
        }
    }

    internal static void RegisterConverted(string scope, Guid id, string path)
    {
        var local = LocalFile.Inspect(path);
        Change(scope, id, item => item with { Converted = local });
    }

    internal static void Record(string scope, Guid id, long position, long duration, bool completed)
    {
        if (duration is <= 0 or > int.MaxValue || position < 0 || position > duration || (completed && position != duration))
            return;
        Change(scope, id, item =>
        {
            if (item.Position == position && item.Duration == duration && (!completed || item.Watched)) return item;
            var checkpoint = !item.Tracking || item.State is SyncState.Conflict or SyncState.Unavailable ? null :
                item.Pending is { Completed: true } && !completed ? item.Pending :
                new Checkpoint(Guid.NewGuid(), position, duration, completed);
            var state = item.State is SyncState.Conflict or SyncState.Unavailable ? item.State : SyncState.Local;
            return item with { Position = position, Duration = duration, Watched = item.Watched || completed,
                Pending = checkpoint, State = state };
        });
    }

    internal static bool RequestConflictSync(string scope, Guid id)
    {
        bool queued = false;
        Change(scope, id, item =>
        {
            if (item.State != SyncState.Conflict || !item.Tracking || item.Duration is <= 0 or > int.MaxValue ||
                item.Position < 0 || item.Position > item.Duration) return item;
            queued = true;
            return item with { Pending = new Checkpoint(Guid.NewGuid(), item.Position, item.Duration,
                item.Watched && item.Position == item.Duration), State = SyncState.Local };
        });
        return queued;
    }

    internal static void SetTracking(string scope, bool enabled, long trackingRevision)
    {
        lock (Gate)
        {
            var file = StorePath(scope);
            var entries = Read(file);
            bool changed = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                if (item.State == SyncState.Unavailable || item.TrackingRevision > trackingRevision ||
                    (item.Tracking == enabled && item.TrackingRevision == trackingRevision)) continue;
                // An old checkpoint may not be sent using newly granted permission.
                entries[i] = item with { Tracking = enabled, TrackingRevision = trackingRevision,
                    Pending = null, State = SyncState.Local };
                changed = true;
            }
            if (changed) Write(file, entries);
        }
    }

    internal static void Resolve(string scope, Download sent, SyncState result, long? hostRevision = null)
    {
        Change(scope, sent.Id, item =>
        {
            // A permission change or another synchronization may already have updated this entry.
            if (item.TrackingRevision != sent.TrackingRevision || item.Revision != sent.Revision || item.Pending is null)
                return item;
            var keep = result == SyncState.Synced && item.Pending.Id != sent.Pending?.Id;
            return item with
            {
                Pending = keep ? item.Pending : null, Revision = hostRevision ?? item.Revision,
                State = keep ? SyncState.Local : result,
                Tracking = result != SyncState.Unavailable && item.Tracking
            };
        });
    }

    private static void Change(string scope, Guid id, Func<Download, Download> change)
    {
        lock (Gate)
        {
            var file = StorePath(scope);
            var entries = Read(file);
            var index = entries.FindIndex(x => x.Id == id);
            if (index < 0) return;
            var changed = change(entries[index]);
            if (changed == entries[index]) return;
            entries[index] = changed;
            Write(file, entries);
        }
    }
}
