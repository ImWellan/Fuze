using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FusePlayer.Services;

internal enum LocalDataValidationStatus { Complete, Incomplete, NeedsRecheck, TemporaryError, Checking, Obsolete }
internal sealed record LocalDataArtifact(string Path, long Length, long WrittenTicks);
internal sealed record LocalDataMedia(string MediaId, string Path, string Title, string MediaType,
    int? SeasonNumber = null, int? EpisodeNumber = null);
internal enum LocalDataCompletenessState { Complete, IncompleteActionable, TemporaryError, NeedsRecheck }
internal sealed record LocalDataIncompleteUnit(string Key, LocalDataCompletenessState State,
    LocalDataMedia[] Media, LocalAvailabilityItem[] Causes, string Explanation, DateTime CheckedUtc);
// Small display projection of the SAME verified entry, not a new completeness rule.
// Loaded with the summary: no per-media file/SQL/image reads on the dispatcher.
internal sealed record LocalDataMediaPreview(string Key, string[] Paths, LocalAvailabilityState State,
    string Explanation, DateTime CheckedUtc);
internal sealed record LocalDataValidationEntry(string Key, string Signature, int Version,
    LocalAvailabilityResult Result, string[] Paths, int[] People, LocalDataArtifact[] Artifacts,
    DateTime CheckedUtc, DateTime NextCheckUtc, int Failures, LocalDataValidationStatus Status,
    LocalDataArtifact[]? Directories = null, LocalDataMedia[]? Media = null);
internal sealed record LocalDataValidationView(string LibraryKey, string Language,
    LibraryAvailabilitySummary Summary, DateTime CheckedUtc, string? LastError = null, string ArtifactDirectoryStamp = "",
    LocalDataIncompleteUnit[]? IncompleteUnits = null, string LibraryName = "",
    LocalDataMediaPreview[]? MediaPreviews = null);

/// <summary>Reconstructible validation only. Never writes media, source evidence
/// or manual artwork. Each unit is independently atomic, so a cancelled scan
/// retains its verified prefix without rewriting the whole library per item.</summary>
internal sealed class LocalDataValidationStore
{
    private readonly ConcurrentDictionary<string, LocalDataValidationEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LocalDataValidationView> _views = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _viewGates = new(StringComparer.Ordinal);
    private static string DirectoryPath => Path.Combine(StorageRootService.MetadataRoot, "local-validation");
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string FilePath(string key, string suffix) => Path.Combine(DirectoryPath, Hash(key) + suffix);

    internal void LoadViews()
    {
        try
        {
            if (!Directory.Exists(DirectoryPath)) return;
            foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*.summary.json"))
                if (Read<LocalDataValidationView>(file) is { LibraryKey: not null, Language: not null, Summary: not null } view &&
                    view.Summary.Complete >= 0 && view.Summary.Total >= view.Summary.Complete &&
                    view.Summary.Incomplete == view.Summary.Total - view.Summary.Complete)
                    _views[view.LibraryKey + "|" + view.Language] = ValidCauses(view) ? view : view with
                    { IncompleteUnits = null, MediaPreviews = null, LastError = "Les causes du dernier résultat doivent être revérifiées." };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { BackgroundSchedulerTrace.Event("LOCAL_VALIDATION_CACHE_READ_FAILED", error.ToString()); }
    }

    internal LocalDataValidationView? Peek(string libraryKey, string language) =>
        _views.GetValueOrDefault(libraryKey + "|" + language);

    internal LocalDataValidationView[] Views => _views.Values.ToArray();

    internal LocalDataMediaPreview? PeekMedia(string libraryKey, string language, string path) =>
        Peek(libraryKey, language)?.MediaPreviews?.FirstOrDefault(unit =>
            unit.Paths.Contains(path, StringComparer.OrdinalIgnoreCase));

    private static bool ValidCauses(LocalDataValidationView view) => (view.MediaPreviews is null ||
        view.MediaPreviews.Length == view.Summary.Total && view.MediaPreviews.All(unit =>
            unit is { Key: not null, Paths: not null, Explanation: not null } &&
            unit.Paths.Length > 0 && unit.Paths.All(path => path is not null) && Enum.IsDefined(unit.State)) &&
        view.MediaPreviews.Select(unit => unit.Key).Distinct(StringComparer.Ordinal).Count() == view.MediaPreviews.Length &&
        view.MediaPreviews.Count(unit => unit.State == LocalAvailabilityState.Complete) == view.Summary.Complete) &&
        (view.IncompleteUnits is null || view.IncompleteUnits.Length == view.Summary.Incomplete && view.IncompleteUnits.All(unit =>
            unit is { Key: not null, Explanation: not null, Media.Length: > 0, Causes.Length: > 0 } &&
            unit.Media.All(media => media is { MediaId: not null, Path: not null, Title: not null, MediaType: not null }) &&
            unit.Causes.All(ValidItem)));
    private static bool ValidItem(LocalAvailabilityItem? item) => item is { Name: not null, Detail: not null, ResourcePath: not null } &&
        (item.Target is null || item.Target is { Identity: not null, Field: not null, Language: not null, MediaPath: not null });

    internal LocalDataValidationEntry? ReadEntry(string key)
    {
        if (_entries.TryGetValue(key, out var entry)) return entry;
        entry = Read<LocalDataValidationEntry>(FilePath(key, ".entry.json"));
        if (entry is not { Result: { Items: not null }, Paths: not null, People: not null, Artifacts: not null } ||
            entry.Key != key || entry.Artifacts.Any(a => a is null || a.Path is null) ||
            entry.Directories?.Any(a => a is null || a.Path is null) == true ||
            entry.Result.Items.Any(item => !ValidItem(item)) ||
            entry.Result.BlockingItems?.Any(item => !ValidItem(item)) == true ||
            entry.Media?.Any(media => media is not { MediaId: not null, Path: not null, Title: not null, MediaType: not null }) == true ||
            entry.CheckedUtc > DateTime.UtcNow.AddMinutes(5) ||
            entry.NextCheckUtc > entry.CheckedUtc.AddDays(31) || entry.Paths.Any(p => p is null) ||
            (entry.Result.SynchronizationTargets ?? []).Concat(entry.Result.VerificationTargets ?? [])
                .Any(t => t is null || t.Identity is null || t.Field is null || t.Language is null || t.MediaPath is null)) return null;
        if (_entries.Count >= 2048) _entries.Clear(); // Bounded accelerator, files remain durable.
        _entries[key] = entry;
        return entry;
    }

    internal void Save(LocalDataValidationEntry entry)
    {
        Write(FilePath(entry.Key, ".entry.json"), entry);
        if (_entries.Count >= 2048) _entries.Clear();
        _entries[entry.Key] = entry;
    }

    internal void Save(LocalDataValidationView view)
    {
        lock (_viewGates.GetOrAdd(view.LibraryKey + "|" + view.Language, _ => new()))
        {
            Write(FilePath(view.LibraryKey + "|" + view.Language, ".summary.json"), view);
            _views[view.LibraryKey + "|" + view.Language] = view;
        }
    }

    internal LocalDataValidationView? UpdateView(string libraryKey, string language,
        Func<LocalDataValidationView?, LocalDataValidationView?> update)
    {
        // Only the short count/causes publication is serialized, never the scan.
        lock (_viewGates.GetOrAdd(libraryKey + "|" + language, _ => new()))
        {
            var view = update(Peek(libraryKey, language));
            if (view is not null) Save(view);
            return view;
        }
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length <= 33554432
                ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { BackgroundSchedulerTrace.Event("LOCAL_VALIDATION_CACHE_READ_FAILED", $"file={Path.GetFileName(path)} error={error.Message}"); return null; }
    }

    private static void Write<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, value); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { BackgroundSchedulerTrace.Event("LOCAL_VALIDATION_CACHE_SAVE_FAILED", error.ToString()); }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { BackgroundSchedulerTrace.Event("LOCAL_VALIDATION_CACHE_TEMP_FAILED", error.Message); }
        }
    }
}
