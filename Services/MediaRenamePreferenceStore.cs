using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>UI defaults only. Never stores media IDs, source selections or an executable plan.</summary>
internal sealed record MediaRenamePreferences
{
    public MediaRenamePreferences() { }
    public string Context { get; init; } = "files";
    public Dictionary<string, string> Text { get; init; } = [];
    public Dictionary<string, bool> Toggles { get; init; } = [];
    public Dictionary<string, string> TokenOverrides { get; init; } = [];
    public Dictionary<string, int> NumberDigits { get; init; } = [];
    public Dictionary<string, string> NumberDigitText { get; init; } = [];
    public Dictionary<string, string> NumberPrefixes { get; init; } = [];
    public int Order { get; init; }
    public int DeleteMode { get; init; }
    public MediaRenamePreset Preset { get; init; }
    public string? PresetId { get; init; }
    public string Family { get; init; } = "movie";
    public string LastCommonDestination { get; init; } = "";
    public string FilePattern { get; init; } = "";
    public string FolderPattern { get; init; } = "";
}

// The stored template remains a self-contained, backwards-compatible pattern.
// This UI metadata separates editable labels from automatic digits on reopening.
internal sealed record MediaRenameTemplatePresentation
{
    public MediaRenameTemplatePresentation() { }
    public string Pattern { get; init; } = "";
    public string EditorPattern { get; init; } = "";
    public Dictionary<string, int> Digits { get; init; } = [];
    public Dictionary<string, string> Prefixes { get; init; } = [];
}

internal static class MediaRenamePreferenceStore
{
    private sealed record Document
    {
        public Document() { }
        public int Version { get; init; } = 1;
        public Dictionary<string, MediaRenamePreferences> Contexts { get; init; } = [];
        public Dictionary<string, MediaRenameTemplatePresentation> TemplatePresentations { get; init; } = [];
    }
    private static readonly object Gate = new();
    private static string PathName => Path.Combine(StorageRootService.ConfigRoot, "rename-manager.json");

    private static bool Valid(MediaRenamePreferences state) => state.Context is "files" or "series" or "folders"
        && state.Text is { Count: <= 64 } && state.Text.All(pair => pair.Value is { Length: <= 16384 })
        && state.Toggles is { Count: <= 64 } && state.TokenOverrides is { Count: <= 16 }
        && state.TokenOverrides.All(pair => MediaRenameService.CanCustomizeTokenText(pair.Key) && pair.Value is { Length: <= 220 })
        && state.NumberDigits is { Count: <= 3 } && state.NumberDigits.All(pair => MediaRenameService.CanFormatNumber(pair.Key) && pair.Value is >= 1 and <= 12)
        && state.NumberDigitText is { Count: <= 3 } && state.NumberDigitText.All(pair => MediaRenameService.CanFormatNumber(pair.Key) && pair.Value is { Length: <= 64 })
        && state.NumberPrefixes is { Count: <= 3 } && state.NumberPrefixes.All(pair => MediaRenameService.CanFormatNumber(pair.Key) && pair.Value is { Length: <= 64 })
        && state.Order is >= 0 and <= 2 && state.DeleteMode is >= 0 and <= 2 && Enum.IsDefined(state.Preset)
        && state.Family is "movie" or "series" or "anime" or "music" or "photo"
        && state.LastCommonDestination is { Length: <= 32768 }
        && state.FilePattern is { Length: <= 16384 } && state.FolderPattern is { Length: <= 16384 }
        && (state.PresetId is null or { Length: <= 128 });

    private static Document Read()
    {
        if (!File.Exists(PathName)) return new();
        if (new FileInfo(PathName).Length > 256 * 1024) throw new JsonException("Rename preference file exceeds limits.");
        var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(PathName));
        if (document is not { Version: 1, Contexts.Count: <= 3, TemplatePresentations.Count: <= 128 } ||
            document.TemplatePresentations.Any(pair => pair.Key.Length > 128 || pair.Value is null || !ValidPresentation(pair.Value)) ||
            document.Contexts.Any(pair => pair.Value is null || pair.Key != pair.Value.Context || !Valid(pair.Value)))
            throw new JsonException("Unsupported rename preferences.");
        return document;
    }

    internal static (MediaRenamePreferences? State, bool ReadFailed) Load(string context)
    {
        lock (Gate)
        {
            try { return (Read().Contexts.GetValueOrDefault(context), false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UiPerformanceTrace.Event("RENAME_SETTINGS_LOAD_FAILED", $"error={error.GetType().Name}");
                return (null, true);
            }
        }
    }

    private static bool ValidPresentation(MediaRenameTemplatePresentation value) =>
        value.Pattern is { Length: > 0 and <= 16384 } && value.EditorPattern is { Length: > 0 and <= 16384 }
        && value.Digits is { Count: <= 3 } && value.Digits.All(pair => MediaRenameService.CanFormatNumber(pair.Key) && pair.Value is >= 1 and <= 12)
        && value.Prefixes is { Count: <= 3 } && value.Prefixes.All(pair => MediaRenameService.ValidNumberPrefix(pair.Key, pair.Value))
        && MediaRenameService.ValidateTemplate(value.EditorPattern) is null
        && MediaRenameService.CaptureNumberPresentation(value.EditorPattern, value.Digits, value.Prefixes) == value.Pattern;

    internal static IReadOnlyDictionary<string, MediaRenameTemplatePresentation> LoadTemplatePresentations()
    {
        lock (Gate)
        {
            try { return Read().TemplatePresentations; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UiPerformanceTrace.Event("RENAME_TEMPLATE_PRESENTATION_LOAD_FAILED", $"error={error.GetType().Name}");
                return new Dictionary<string, MediaRenameTemplatePresentation>();
            }
        }
    }

    internal static bool SaveTemplatePresentation(string id, MediaRenameTemplatePresentation presentation)
    {
        if (id.Length is < 1 or > 128 || !ValidPresentation(presentation)) return false;
        return Write(document =>
        {
            if (!document.TemplatePresentations.ContainsKey(id) && document.TemplatePresentations.Count >= 128)
                document.TemplatePresentations.Remove(document.TemplatePresentations.Keys.First());
            document.TemplatePresentations[id] = presentation;
        });
    }

    internal static bool Save(MediaRenamePreferences state) => Valid(state) && Write(document => document.Contexts[state.Context] = state);

    private static bool Write(Action<Document> update)
    {
        lock (Gate)
        {
            string? temporary = null;
            try
            {
                var document = Read(); update(document);
                var json = JsonSerializer.Serialize(document);
                if (System.Text.Encoding.UTF8.GetByteCount(json) > 256 * 1024)
                    throw new JsonException("Rename preference document exceeds limits.");
                var path = PathName; Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, json);
                if (File.Exists(path)) File.Replace(temporary, path, path + ".previous");
                else File.Move(temporary, path);
                temporary = null;
                UiPerformanceTrace.Event("RENAME_SETTINGS_SAVED", "storage=rename-manager");
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UiPerformanceTrace.Event("RENAME_SETTINGS_SAVE_FAILED", $"error={error.GetType().Name}");
                return false;
            }
            finally
            {
                if (temporary is not null)
                    try { File.Delete(temporary); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { UiPerformanceTrace.Event("RENAME_SETTINGS_TEMP_CLEANUP_FAILED", $"error={error.GetType().Name}"); }
            }
        }
    }
}
