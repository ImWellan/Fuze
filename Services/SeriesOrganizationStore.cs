using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Shared in-process view preferences, atomically persisted off the UI thread.</summary>
internal static class SeriesOrganizationStore
{
    private sealed record Document(int Version, Dictionary<string, SeriesOrganizationOptions> Series);
    private static readonly object Gate = new();
    private static Dictionary<string, SeriesOrganizationOptions> _profiles = new(StringComparer.Ordinal);
    private static Dictionary<string, string?> _lookup = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loadFailed;
    private static long _revision;
    internal static long Revision => Interlocked.Read(ref _revision);
    private static string FilePath => Path.Combine(StorageRootService.ConfigRoot, "series-organization.json");
    internal static string Key(string library, string group) => library + "\n" + group;

    internal static void Load()
    {
        lock (Gate)
        {
            try
            {
                var loaded = new Dictionary<string, SeriesOrganizationOptions>(StringComparer.Ordinal);
                if (File.Exists(FilePath))
                {
                    if (new FileInfo(FilePath).Length > 4 * 1024 * 1024) throw new JsonException();
                    var data = JsonSerializer.Deserialize<Document>(File.ReadAllText(FilePath));
                    if (data is not { Version: 1, Series: not null } || data.Series.Count > 4096 ||
                        data.Series.Any(pair => !Valid(pair.Key, pair.Value))) throw new JsonException();
                    loaded = data.Series.ToDictionary(pair => pair.Key,
                        pair => new SeriesOrganizationOptions(pair.Value.PreserveEpisodeNumbers,
                            new(pair.Value.Folders, StringComparer.OrdinalIgnoreCase), pair.Value.Reference, pair.Value.Tracking), StringComparer.Ordinal);
                }
                Volatile.Write(ref _profiles, loaded);
                RebuildLookup(loaded);
                _loadFailed = false;
                Interlocked.Increment(ref _revision);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                _loadFailed = true;
                UiPerformanceTrace.Event("SERIES_ORGANIZATION_LOAD_FAILED", error.GetType().Name);
            }
        }
    }

    internal static SeriesOrganizationOptions? Get(string key) => Volatile.Read(ref _profiles).GetValueOrDefault(key);
    private static string LibraryToken(string navigationId, string libraryKey) =>
        string.IsNullOrWhiteSpace(navigationId) ? "key:" + libraryKey : "nav:" + navigationId;
    private static void RebuildLookup(Dictionary<string, SeriesOrganizationOptions> profiles)
    {
        var lookup = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void Add(string address, string owner)
        {
            if (lookup.TryGetValue(address, out var previous) && previous != owner) lookup[address] = null;
            else if (!lookup.ContainsKey(address)) lookup[address] = owner;
        }
        foreach (var pair in profiles)
            if (pair.Value.Tracking is { } tracking)
            {
                var token = LibraryToken(tracking.LibraryId, tracking.LibraryKey);
                foreach (var group in tracking.Groups) Add(token + "\ngroup:" + group, pair.Key);
                foreach (var member in tracking.Members.Where(member => member.Present)) Add(token + "\npath:" + member.Source.Path, pair.Key);
            }
        Volatile.Write(ref _lookup, lookup);
    }
    internal static string ResolveKey(string navigationId, string libraryKey, string group, string path, int seriesId)
    {
        var profiles = Volatile.Read(ref _profiles);
        bool Compatible(string key) => profiles.TryGetValue(key, out var options) &&
            (seriesId <= 0 || (options.Tracking?.SeriesId ?? options.Reference?.SeriesId ?? seriesId) == seriesId ||
                options.Reference is null && options.Tracking?.Members.Any(member => member.Present && member.Source.TmdbSeries == seriesId) == true);
        var lookup = Volatile.Read(ref _lookup);
        var token = LibraryToken(navigationId, libraryKey);
        foreach (var address in new[] { token + "\npath:" + path, token + "\ngroup:" + group })
            if (lookup.TryGetValue(address, out var key) && key is not null && Compatible(key)) return key;
        var original = Key(libraryKey, group);
        if (!profiles.TryGetValue(original, out var previous)) return original;
        if (previous.Tracking is null && Compatible(original)) return original;
        // Do not let an unrelated series reusing a former folder overwrite its preference.
        return original + "\nseries:" + seriesId;
    }
    internal static bool SaveIfCurrent(string key, SeriesOrganizationOptions? expected, SeriesOrganizationOptions? options)
    {
        lock (Gate) return ReferenceEquals(_profiles.GetValueOrDefault(key), expected) && Save(key, options);
    }
    internal static KeyValuePair<string, SeriesOrganizationOptions>[] Snapshot() => Volatile.Read(ref _profiles).ToArray();
    internal static void WithSnapshot(Action<KeyValuePair<string, SeriesOrganizationOptions>[]> action)
    {
        lock (Gate) { if (!_loadFailed) action(_profiles.ToArray()); }
    }
    internal static bool WhileCurrent(string key, SeriesOrganizationOptions? expected, Action action)
    {
        lock (Gate)
        {
            if (_loadFailed || !ReferenceEquals(_profiles.GetValueOrDefault(key), expected)) return false;
            action();
            return true;
        }
    }
    internal static bool Save(string key, SeriesOrganizationOptions? options)
    {
        lock (Gate)
        {
            if (_loadFailed || options is not null && !Valid(key, options)) return false;
            var updated = new Dictionary<string, SeriesOrganizationOptions>(_profiles, StringComparer.Ordinal);
            if (options is null) updated.Remove(key);
            else updated[key] = new(options.PreserveEpisodeNumbers, new(options.Folders, StringComparer.OrdinalIgnoreCase), options.Reference, options.Tracking);
            if (updated.Count > 4096) return false;
            var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var json = JsonSerializer.Serialize(new Document(1, updated));
                if (System.Text.Encoding.UTF8.GetByteCount(json) > 4 * 1024 * 1024) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(temporary, json);
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, FilePath + ".previous");
                else File.Move(temporary, FilePath);
                Volatile.Write(ref _profiles, updated);
                RebuildLookup(updated);
                Interlocked.Increment(ref _revision);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UiPerformanceTrace.Event("SERIES_ORGANIZATION_SAVE_FAILED", error.GetType().Name);
                return false;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static bool Valid(string key, SeriesOrganizationOptions value) => key.Length is > 0 and <= 2048 &&
        value is { Folders: not null } && value.Folders.Count <= 1024 &&
        value.Folders.All(pair => pair.Key.Length is > 0 and <= 32768 && pair.Value is not null &&
            pair.Value.Season is >= 0 and <= 9999 && pair.Value.Name is { Length: > 0 and <= 120 }) &&
        (value.Reference is null || value.Reference is { SeriesId: > 0, Episodes: { Length: > 0 and <= 50000 } } reference &&
            reference.ObservedUtc != default && reference.Episodes.All(item => item is { Season: > 0 and <= 9999, Episode: > 0, TmdbId: > 0 }) &&
            reference.Episodes.Select(item => item.TmdbId).Distinct().Count() == reference.Episodes.Length &&
            reference.Episodes.Select(item => (item.Season, item.Episode)).Distinct().Count() == reference.Episodes.Length) &&
        (value.Tracking is null || value.Tracking is { LibraryId: not null, LibraryKey: not null, SeriesId: > 0, Groups: not null, Members: not null } tracking &&
            tracking.LibraryId.Length <= 128 && tracking.LibraryKey.Length is > 0 and <= 128 &&
            tracking.Groups.Length <= 1024 && tracking.Groups.All(group => group is { Length: > 0 and <= 2048 }) &&
            tracking.Members.Length <= 50000 && tracking.Members.All(member => member is { Source: not null, Assignment: not null } &&
                Guid.TryParse(member.MediaId, out _) && member.Source.Path is { Length: > 0 and <= 32768 } &&
                string.Equals(member.Source.Path, member.Assignment.Path, StringComparison.OrdinalIgnoreCase) &&
                member.Assignment.Season is >= 0 and <= 9999 && member.Assignment.Episode >= 0 &&
                member.Assignment.SeasonName is { Length: > 0 and <= 120 }) &&
            tracking.Members.Select(member => member.MediaId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == tracking.Members.Length);
}
