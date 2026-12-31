namespace FusePlayer.Models;

public sealed class MediaLibraryData
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "other-video";
    public string Cover { get; set; } = "other-video";
    public string Language { get; set; } = "system";
    public string Visibility { get; set; } = "home-search";
    public string CertificationCountry { get; set; } = "US";
    public bool UseOriginalTitles { get; set; }
    public string ArtworkLanguagePreference { get; set; } = "library";
    public bool HideSingleSeason { get; set; }
    public bool AutoSynchronize { get; set; } = true;
    public bool? IsSynchronized { get; set; }
    public int? SynchronizedElementCount { get; set; }
    public List<string> SynchronizedFiles { get; set; } = [];
    public List<string> Folders { get; set; } = [];
    public List<string> Files { get; set; } = [];
    public bool HasCompletedInitialScan { get; set; }
    public List<LibraryRecentMediaData> RecentlyAdded { get; set; } = [];
}

public sealed class LibraryRecentMediaData
{
    public string Path { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}
