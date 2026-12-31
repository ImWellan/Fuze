using System.IO;
using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Petit instantané validé des sections d'Accueil. Il ne remplace pas SQL ni
/// Fuse Library : il sert uniquement à réafficher immédiatement le dernier
/// état complet pendant que ces sources sont réconciliées en arrière-plan.
/// </summary>
public sealed class LibraryHomeSnapshotStore
{
    // La version 3 utilise le chemin canonique de la carte de médiathèque et
    // restitue son état visuel validé avant le chargement de l'index. Les
    // instantanés antérieurs mélangeaient parfois le dernier épisode regardé
    // avec la fiche du premier épisode et ne doivent plus être affichés.
    public const int CurrentSchemaVersion = 3;

    private readonly string _filePath = Path.Combine(
        StorageRootService.HomeRoot, "home-snapshot.json");
    private readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = false
    };
    private readonly object _gate = new();

    public bool TryLoad(out LibraryHomeSnapshotDocument? document)
    {
        document = null;
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_filePath))
                    return false;

                using var stream = new FileStream(_filePath, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 32 * 1024, FileOptions.SequentialScan);
                document = JsonSerializer.Deserialize<LibraryHomeSnapshotDocument>(
                    stream, _options);
                return document is not null &&
                       document.SchemaVersion == CurrentSchemaVersion &&
                       document.Sections is not null;
            }
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          JsonException)
        {
            document = null;
            UiPerformanceTrace.Event("STARTUP_HOME_SNAPSHOT_INVALID", $"file={_filePath} error={exception}");
            if (exception is JsonException)
            {
                // Derived projection only: retain the corrupt bytes and let
                // the next authoritative Home rebuild this one snapshot.
                try { if (File.Exists(_filePath)) File.Move(_filePath, _filePath + ".invalid-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"), false); }
                catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException)
                { UiPerformanceTrace.Event("STARTUP_HOME_SNAPSHOT_ISOLATION_FAILED", recoveryError.ToString()); }
            }
            return false;
        }
    }

    public bool Save(LibraryHomeSnapshotDocument document)
    {
        var temporaryPath = string.Empty;
        try
        {
            lock (_gate)
            {
                var directory = Path.GetDirectoryName(_filePath)!;
                Directory.CreateDirectory(directory);
                temporaryPath = _filePath + ".tmp";
                using (var stream = new FileStream(temporaryPath, FileMode.Create,
                           FileAccess.Write, FileShare.None, bufferSize: 32 * 1024,
                           FileOptions.WriteThrough))
                {
                    JsonSerializer.Serialize(stream, document, _options);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporaryPath, _filePath, overwrite: true);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or
                                          UnauthorizedAccessException or
                                          JsonException)
        {
            if (!string.IsNullOrWhiteSpace(temporaryPath))
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
            }
            return false;
        }
    }
}

public sealed class LibraryHomeSnapshotDocument
{
    public int SchemaVersion { get; set; } = LibraryHomeSnapshotStore.CurrentSchemaVersion;
    public string LibraryConfigurationFingerprint { get; set; } = string.Empty;
    public string ProgressFingerprint { get; set; } = string.Empty;
    public string MetadataRevision { get; set; } = string.Empty;
    public string DisplayFingerprint { get; set; } = string.Empty;
    public DateTime SavedUtc { get; set; }
    public List<LibraryHomeSnapshotSection> Sections { get; set; } = [];
}

public sealed class LibraryHomeSnapshotSection
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public List<LibraryHomeSnapshotEntry> Entries { get; set; } = [];
}

public sealed class LibraryHomeSnapshotEntry
{
    public string LibraryKey { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public TmdbMediaMetadata? Metadata { get; set; }
    public LibraryHomeCardState? CardState { get; set; }
    public string RenderFingerprint { get; set; } = string.Empty;
    public DateTime ActivityUtc { get; set; }
    public string? SourcePath { get; set; }
    public string SelectionKind { get; set; } = string.Empty;
    public int SeriesTmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public long MediaLength { get; set; }
    public long MediaLastWriteUtcTicks { get; set; }
    public long SourceLength { get; set; }
    public long SourceLastWriteUtcTicks { get; set; }
    public long PosterLength { get; set; }
    public long PosterLastWriteUtcTicks { get; set; }
}

/// <summary>
/// État affiché par la carte au dernier rendu complet de l'Accueil. Il permet
/// de reproduire le compteur et la progression avant le chargement de l'index
/// des épisodes, sans en faire une nouvelle source de vérité durable.
/// </summary>
public sealed class LibraryHomeCardState
{
    public string? ViewedBadgeText { get; set; }
    public double? ProgressPercent { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public long DurationMilliseconds { get; set; }
    public string? EpisodeLabel { get; set; }
}
