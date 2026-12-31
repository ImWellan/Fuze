using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>All durable paths resolve through the active storage root. The
/// legacy cache move setting may still point to a separate disk.</summary>
internal static class FuzeStoragePaths
{
    internal static string DataRoot => StorageRootService.Root;
    internal static string DefaultCacheRoot => Path.Combine(DataRoot, "metadata");
    internal static string PreferencesPath => Path.Combine(DataRoot,
        "storage-preferences.json");
    private static readonly object Gate = new();
    private static StoragePreferences? _preferences;
    private static DateTime _checkedUtc;

    internal static StoragePreferences Current
    {
        get
        {
            lock (Gate)
            {
                if (_preferences is null || DateTime.UtcNow - _checkedUtc >
                    TimeSpan.FromSeconds(2))
                {
                    _checkedUtc = DateTime.UtcNow;
                    try
                    {
                        var json = File.Exists(PreferencesPath) ? File.ReadAllText(PreferencesPath) : null;
                        var loaded = json is null ? null : JsonSerializer.Deserialize<StoragePreferences>(json);
                        if (loaded is { CachePolicyVersion: 1 } && json is not null)
                        {
                            // Read the retired NAME once, not a favorite state.
                            // Preserve an inactive Custom profile too: the outer
                            // mirror describes the active preset, not that draft.
                            using var document = JsonDocument.Parse(json);
                            var protectOwned = loaded.KeepOwnedMediaData;
                            if (document.RootElement.TryGetProperty("CustomCachePolicy", out var policyJson) &&
                                policyJson.ValueKind == JsonValueKind.Object &&
                                policyJson.TryGetProperty("ProtectOwnedAndFavorites", out var legacyProtection) &&
                                legacyProtection.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                protectOwned = legacyProtection.GetBoolean();
                            loaded.CustomCachePolicy = (loaded.CustomCachePolicy ?? CacheProfileService.Preset(
                                CacheProfile.LocalIntelligent)) with
                            { ProtectOwnedMediaData = protectOwned };
                            loaded.CachePolicyVersion = 2;
                        }
                        _preferences = Normalize(loaded ?? new());
                    }
                    catch (Exception error) when (error is IOException or
                                                   UnauthorizedAccessException or
                                                   JsonException or ArgumentException)
                    {
                        _preferences ??= new StoragePreferences();
                    }
                }
                return new StoragePreferences
                {
                    CacheRoot = StorageRootService.ResolveCachePreference(
                        _preferences.CacheRoot),
                    KeepOwnedMediaData = _preferences.KeepOwnedMediaData,
                    CachePolicyVersion = _preferences.CachePolicyVersion,
                    ActiveProfile = _preferences.ActiveProfile,
                    CustomCachePolicy = _preferences.CustomCachePolicy is { } policy
                        ? policy with { } : null
                };
            }
        }
    }

    internal static string CacheRoot => Current.CacheRoot;
    internal static string ImagesDirectory => Path.Combine(CacheRoot, "images");
    internal static string ThumbnailsDirectory => Path.Combine(CacheRoot, "thumbnails");

    internal static void Save(StoragePreferences preferences)
    {
        var normalized = Normalize(preferences);
        var serialized = new StoragePreferences
        {
            CacheRoot = StorageRootService.PersistCachePreference(normalized.CacheRoot),
            KeepOwnedMediaData = normalized.KeepOwnedMediaData,
            CachePolicyVersion = normalized.CachePolicyVersion,
            ActiveProfile = normalized.ActiveProfile,
            CustomCachePolicy = normalized.CustomCachePolicy
        };
        Directory.CreateDirectory(DataRoot);
        var temporary = PreferencesPath + ".pending";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(serialized));
            File.Move(temporary, PreferencesPath, true);
            lock (Gate)
            {
                _preferences = normalized;
                _checkedUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static StoragePreferences Normalize(StoragePreferences value)
    {
        try
        {
            var root = StorageRootService.ResolveCachePreference(value.CacheRoot);
            value.CacheRoot = root.TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or
                                       NotSupportedException or PathTooLongException)
        {
            value.CacheRoot = DefaultCacheRoot;
        }
        if (value.CachePolicyVersion == 0)
        {
            // Existing installs only had this one cache preference. Preserve
            // it instead of silently selecting a preset with another value.
            value.ActiveProfile = value.KeepOwnedMediaData
                ? CacheProfile.LocalIntelligent : CacheProfile.Custom;
            value.CustomCachePolicy = CacheProfileService.Preset(
                CacheProfile.LocalIntelligent) with
            { ProtectOwnedMediaData = value.KeepOwnedMediaData };
            value.CachePolicyVersion = 2;
        }
        else if (value.CachePolicyVersion == 1)
        {
            // v1 persisted the owned-media protection in this mirrored field.
            // Preserve both true and false when retiring its old policy name.
            value.CustomCachePolicy = (value.CustomCachePolicy ?? CacheProfileService.Preset(
                CacheProfile.LocalIntelligent)) with
            { ProtectOwnedMediaData = value.KeepOwnedMediaData };
            value.CachePolicyVersion = 2;
        }
        if (!Enum.IsDefined(value.ActiveProfile))
            value.ActiveProfile = CacheProfile.LocalIntelligent;
        value.CustomCachePolicy = CacheProfileService.Validate(
            value.CustomCachePolicy ?? CacheProfileService.Preset(
                CacheProfile.LocalIntelligent));
        value.KeepOwnedMediaData = (value.ActiveProfile == CacheProfile.Custom
            ? value.CustomCachePolicy : CacheProfileService.Preset(value.ActiveProfile))
            .ProtectOwnedMediaData;
        return value;
    }
}

internal sealed class StoragePreferences
{
    public string CacheRoot { get; set; } = string.Empty;
    public bool KeepOwnedMediaData { get; set; } = true;
    public int CachePolicyVersion { get; set; }
    public CacheProfile ActiveProfile { get; set; } = CacheProfile.LocalIntelligent;
    public CachePolicy? CustomCachePolicy { get; set; }
}
