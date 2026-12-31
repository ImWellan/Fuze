namespace FusePlayer.Services;

internal enum CacheProfile
{
    LocalIntegral,
    LocalIntelligent,
    Balanced,
    SpaceSaving,
    Custom
}

/// <summary>Only reconstructible cache is subject to MaxCacheBytes. A value
/// of -1 for DeletedMediaRetentionDays means that removed-media artwork is
/// retained until the user explicitly cleans it.</summary>
internal sealed record CachePolicy
{
    public long? MaxCacheBytes { get; init; }
    public bool KeepOriginalImages { get; init; } = true;
    public bool PrepareMultipleThumbnailSizes { get; init; } = true;
    public bool DownloadBiographies { get; init; } = true;
    public bool DownloadFilmographies { get; init; } = true;
    public bool DownloadTrailers { get; init; }
    public int ActorPreloadDepth { get; init; } = 1;
    public bool ProtectOwnedMediaData { get; init; } = true;
    public int DeletedMediaRetentionDays { get; init; } = 90;
    public bool SuspendPrefetchDuringPlayback { get; init; } = true;
    public bool ReduceWorkOnBattery { get; init; } = true;
}

/// <summary>One durable policy shared by the UI, artwork store, synchronizer
/// and scheduler. Presets are immutable; manual edits use the Custom profile.</summary>
internal static class CacheProfileService
{
    private const long GiB = 1024L * 1024 * 1024;
    internal static event Action? Changed;

    internal static CacheProfile ActiveProfile =>
        FuzeStoragePaths.Current.ActiveProfile;

    internal static CachePolicy Current
    {
        get
        {
            var preferences = FuzeStoragePaths.Current;
            return preferences.ActiveProfile == CacheProfile.Custom
                ? Validate(preferences.CustomCachePolicy ??
                    Preset(CacheProfile.LocalIntelligent))
                : Preset(preferences.ActiveProfile);
        }
    }

    internal static string DisplayName(CacheProfile profile) => profile switch
    {
        CacheProfile.LocalIntegral => "Local intégral — Recommandé par Fuze",
        CacheProfile.LocalIntelligent => "Local intelligent",
        CacheProfile.Balanced => "Équilibré",
        CacheProfile.SpaceSaving => "Économie d’espace",
        _ => "Personnalisé"
    };

    internal static CachePolicy Preset(CacheProfile profile) => profile switch
    {
        CacheProfile.LocalIntegral => new CachePolicy
        {
            ActorPreloadDepth = 3, DeletedMediaRetentionDays = -1
        },
        CacheProfile.LocalIntelligent => new CachePolicy
        {
            DownloadFilmographies = false
        },
        CacheProfile.Balanced => new CachePolicy
        {
            KeepOriginalImages = false,
            PrepareMultipleThumbnailSizes = false,
            DownloadBiographies = false,
            DownloadFilmographies = false,
            ActorPreloadDepth = 0,
            DeletedMediaRetentionDays = 30
        },
        CacheProfile.SpaceSaving => new CachePolicy
        {
            MaxCacheBytes = 5 * GiB,
            KeepOriginalImages = false,
            PrepareMultipleThumbnailSizes = false,
            DownloadBiographies = false,
            DownloadFilmographies = false,
            ActorPreloadDepth = 0,
            DeletedMediaRetentionDays = 7
        },
        _ => new CachePolicy()
    };

    internal static CachePolicy Validate(CachePolicy policy) => policy with
    {
        MaxCacheBytes = policy.MaxCacheBytes is > 0
            ? Math.Clamp(policy.MaxCacheBytes.Value, GiB, 100_000 * GiB)
            : null,
        ActorPreloadDepth = Math.Clamp(policy.ActorPreloadDepth, 0, 3),
        DeletedMediaRetentionDays = policy.DeletedMediaRetentionDays < 0
            ? -1 : Math.Clamp(policy.DeletedMediaRetentionDays, 0, 3650)
    };

    internal static void Select(CacheProfile profile)
    {
        if (!Enum.IsDefined(profile))
            throw new ArgumentOutOfRangeException(nameof(profile));
        var preferences = FuzeStoragePaths.Current;
        if (preferences.ActiveProfile == profile) return;
        preferences.ActiveProfile = profile;
        FuzeStoragePaths.Save(preferences);
        BackgroundSchedulerTrace.Event("CACHE_PROFILE_CHANGED", $"profile={profile}");
        Changed?.Invoke();
    }

    internal static void Change(Func<CachePolicy, CachePolicy> edit)
    {
        var preferences = FuzeStoragePaths.Current;
        var previous = preferences.ActiveProfile == CacheProfile.Custom
            ? Validate(preferences.CustomCachePolicy ?? Preset(
                CacheProfile.LocalIntelligent))
            : Preset(preferences.ActiveProfile);
        var next = Validate(edit(previous));
        if (next == previous) return;
        preferences.CustomCachePolicy = next;
        preferences.ActiveProfile = CacheProfile.Custom;
        FuzeStoragePaths.Save(preferences);
        BackgroundSchedulerTrace.Event("CACHE_PROFILE_CHANGED", "profile=Custom");
        Changed?.Invoke();
    }
}
