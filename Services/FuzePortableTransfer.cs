using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Transfer only explicitly portable preferences and a projection of associated
/// files. This is not a database restore and does not carry identities or secrets.
/// </summary>
internal static class FuzePortableTransfer
{
    internal const string Extension = ".fuzetransfer";
    private const int Version = 1;
    private const int MaxRoots = 256;
    private const int MaxEntries = 100_000;
    private const long MaxBytes = 128L * 1024 * 1024;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 32 };
    private const TmdbMediaEditedFields PortableEdits = TmdbMediaEditedFields.DisplayTitle |
        TmdbMediaEditedFields.SortTitle | TmdbMediaEditedFields.Overview |
        TmdbMediaEditedFields.ReleaseYear | TmdbMediaEditedFields.ContentRating |
        TmdbMediaEditedFields.SeriesOverview;

    // Default deny: newly added settings do not automatically become portable.
    private static readonly string[] PortableSettings =
    [
        nameof(PlayerSession.Theme), nameof(PlayerSession.StatisticsView), nameof(PlayerSession.TextDisclosure),
        nameof(PlayerSession.ContextMenus), nameof(PlayerSession.CardQuickActions), nameof(PlayerSession.InterfaceLanguage),
        nameof(PlayerSession.DisplayFilterOptions), nameof(PlayerSession.LibrarySortOptions),
        nameof(PlayerSession.PlaylistSortOptions), nameof(PlayerSession.LibraryDisplayFilter),
        nameof(PlayerSession.LibrarySortCriterion), nameof(PlayerSession.LibrarySortDescending),
        nameof(PlayerSession.PlaylistMediaSortCriterion), nameof(PlayerSession.PlaylistMediaSortDescending),
        nameof(PlayerSession.PlaylistOverviewSortCriterion), nameof(PlayerSession.PlaylistOverviewSortDescending),
        nameof(PlayerSession.KeyboardShortcuts), nameof(PlayerSession.RewindSeconds), nameof(PlayerSession.ForwardSeconds),
        nameof(PlayerSession.PrioritizeChapters), nameof(PlayerSession.PlayNextMediaAutomatically),
        nameof(PlayerSession.EnhancedPlaybackEnabled), nameof(PlayerSession.EnhancedFolderAdvanceEnabled),
        nameof(PlayerSession.EnhancedFolderShowNameEnabled), nameof(PlayerSession.ShowEnhancedUpcomingInPlaylist),
        nameof(PlayerSession.ShowEnhancedNextFolderInPlaylist), nameof(PlayerSession.ResumePlayback),
        nameof(PlayerSession.ResumePromptStartSkipPercent), nameof(PlayerSession.ResumePromptEndSkipPercent),
        nameof(PlayerSession.WatchedThresholdMode), nameof(PlayerSession.WatchedThresholdValue),
        nameof(PlayerSession.WatchedThresholdSettingsVersion), nameof(PlayerSession.StartedThresholdMode),
        nameof(PlayerSession.StartedThresholdValue), nameof(PlayerSession.MarkEpisodeWatchedOnNextEpisode),
        nameof(PlayerSession.NextEpisodeWatchedThresholdMode), nameof(PlayerSession.NextEpisodeWatchedThresholdValue),
        nameof(PlayerSession.AutoPlayOnOpen), nameof(PlayerSession.ConfirmClose),
        nameof(PlayerSession.PreventSleepDuringPlayback), nameof(PlayerSession.StartVideoFullscreen),
        nameof(PlayerSession.ResetVolumeOnStartup), nameof(PlayerSession.StartupVolume),
        nameof(PlayerSession.TopBarAutoHideDelayMilliseconds), nameof(PlayerSession.BottomBarAutoHideDelayMilliseconds),
        nameof(PlayerSession.AutoHideCursor), nameof(PlayerSession.CursorAutoHideDelayMilliseconds),
        nameof(PlayerSession.HideInterfaceOnVideoStart), nameof(PlayerSession.ShowControlsOnJump),
        nameof(PlayerSession.UseNormalControlsDelayForSeek), nameof(PlayerSession.SeekControlsAutoHideDelayMilliseconds),
        nameof(PlayerSession.DisableToolTips), nameof(PlayerSession.DisablePlayerToolTips),
        nameof(PlayerSession.AdaptiveInterfaceScale), nameof(PlayerSession.HideLibrarySidebarScrollbar),
        nameof(PlayerSession.HideLibraryHomeNavigation), nameof(PlayerSession.HideLibraryPlaylistsNavigation),
        nameof(PlayerSession.RememberMediaSettings), nameof(PlayerSession.RecentMediaFolderDepth),
        nameof(PlayerSession.PlaylistFolderDepth), nameof(PlayerSession.PlaylistScrollSpeed),
        nameof(PlayerSession.AutoCompactMissingBottomBarItems), nameof(PlayerSession.VolumeControlStyle),
        nameof(PlayerSession.VolumePopupHideDelayMilliseconds), nameof(PlayerSession.VolumeIndicatorHideDelayMilliseconds),
        nameof(PlayerSession.ShowSynchronizationButton), nameof(PlayerSession.ShowShuffleButton),
        nameof(PlayerSession.ShowRepeatButton), nameof(PlayerSession.ShowSpeedButton), nameof(PlayerSession.ShowPlaylistButton),
        nameof(PlayerSession.ShowVideoPanButton), nameof(PlayerSession.ShowScreenshotButton),
        nameof(PlayerSession.ShowAdditionalMediaInformation), nameof(PlayerSession.ShowMediaCast),
        nameof(PlayerSession.ShowOtherMedia), nameof(PlayerSession.ShowOtherMediaSameGenre),
        nameof(PlayerSession.ShowRelatedMedia), nameof(PlayerSession.ShowMediaTrailer),
        nameof(PlayerSession.PreferredCertificationCountry), nameof(PlayerSession.PreferSdhSubtitles),
        nameof(PlayerSession.AutoLoadExternalSubtitles), nameof(PlayerSession.SubtitleEncoding),
        nameof(PlayerSession.DefaultAudioDelayMilliseconds), nameof(PlayerSession.AudioNormalization),
        nameof(PlayerSession.ShowOsd), nameof(PlayerSession.BottomBarLayoutPresets),
        nameof(PlayerSession.ActiveBottomBarLayoutPreset), nameof(PlayerSession.ShowChapterNameInSeekPreview),
        nameof(PlayerSession.TogglePlaybackOnSingleClick), nameof(PlayerSession.ToggleFullscreenOnDoubleClick),
        nameof(PlayerSession.MouseWheelTimelineEnabled), nameof(PlayerSession.MouseWheelVolumeEnabled),
        nameof(PlayerSession.CenterWheelVolumeEnabled), nameof(PlayerSession.CenterWheelTimelineEnabled),
        nameof(PlayerSession.MouseWheelAudioTracksEnabled), nameof(PlayerSession.MouseWheelSubtitleTracksEnabled),
        nameof(PlayerSession.AutoSelectPreferredAudio), nameof(PlayerSession.PreferredAudioProfile),
        nameof(PlayerSession.PreferredAudioTitlePriorities), nameof(PlayerSession.DisableAudioByDefault),
        nameof(PlayerSession.AutoSelectPreferredSubtitle), nameof(PlayerSession.PreferredSubtitleProfile),
        nameof(PlayerSession.PreferredSubtitleTitlePriorities), nameof(PlayerSession.AlwaysPrioritizeForcedSubtitles),
        nameof(PlayerSession.PreferredForcedSubtitleProfile), nameof(PlayerSession.DisableSubtitlesByDefault),
        nameof(PlayerSession.SubtitleFont), nameof(PlayerSession.SubtitleFontSize), nameof(PlayerSession.SubtitleTextColor),
        nameof(PlayerSession.SubtitleBorderColor), nameof(PlayerSession.SubtitleBorderSize),
        nameof(PlayerSession.SubtitleShadow), nameof(PlayerSession.SubtitleForcePosition), nameof(PlayerSession.SubtitlePosition),
        nameof(PlayerSession.SubtitleMarginX), nameof(PlayerSession.SubtitleMarginY), nameof(PlayerSession.SubtitleScaleWithWindow),
        nameof(PlayerSession.StartupTitleOverlayEnabled), nameof(PlayerSession.PreferOriginalTitleForStartup),
        nameof(PlayerSession.StartupTitlePosition), nameof(PlayerSession.StartupTitleFont), nameof(PlayerSession.StartupTitleFontSize),
        nameof(PlayerSession.StartupTitleTextColor), nameof(PlayerSession.StartupTitleBorderColor),
        nameof(PlayerSession.StartupTitleBorderSize), nameof(PlayerSession.StartupTitleShadow),
        nameof(PlayerSession.StartupTitleMarginX), nameof(PlayerSession.StartupTitleMarginY),
        nameof(PlayerSession.StartupTitleScaleWithWindow), nameof(PlayerSession.StartupTitleDurationMilliseconds),
        nameof(PlayerSession.StartupTitleDelayMilliseconds)
    ];

    internal sealed record Association(string RelativePath, long Size, string SampleHash, int FingerprintVersion,
        string Type, int TmdbId, int? SeriesId, int? Season, int? Episode, int EpisodeAssociationVersion,
        bool Manual, string Title, string SortTitle, string OriginalTitle, string Year, string EpisodeTitle,
        string Overview, string SeriesOverview, string Certification, string Genres, int? RuntimeMinutes,
        int? CollectionId, string CollectionName, bool CollectionLoaded, string ReleaseDate,
        TmdbMediaEditedFields EditedFields);
    internal sealed record Source(string LibraryName, string FolderLabel, string LibraryType, List<Association> Entries);
    internal sealed record Package(int FormatVersion, DateTime CreatedUtc, JsonObject Settings, List<Source> Sources);
    internal sealed record Folder(string LibraryKey, string LibraryName, string LibraryType, string Path)
    {
        public string Display => $"{LibraryName} — {Path}";
    }
    internal sealed record ExportResult(int Exported, int Skipped);
    internal sealed record Candidate(Folder Folder, TmdbMediaMetadata Metadata, MediaFileFingerprint Fingerprint, bool AlreadyExists);
    internal sealed record Plan(Package Package, List<Candidate> Candidates, int MissingOrChanged, int Existing, int Conflicts, int NotMapped);
    internal sealed record ImportResult(int Imported, int Retained, bool SettingsSaved);

    internal static Folder[] Folders(PlayerSession session) => session.Libraries
        .Where(library => !library.IsTemporaryReorderTestLibrary)
        .SelectMany(library => (library.Folders ?? []).Concat((library.Files ?? []).Select(Path.GetDirectoryName))
            .Where(folder => folder is not null && Path.IsPathFullyQualified(folder))
            .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder!)))
            .Distinct(Paths)
            .Select(folder => new Folder(LibraryIndexStore.GetLibraryKey(library), library.Name, library.Type, folder)))
        .ToArray();

    private static MediaLibraryData Library(PlayerSession session, Folder folder) =>
        session.Libraries.First(library => Paths.Equals(LibraryIndexStore.GetLibraryKey(library), folder.LibraryKey));

    private static HashSet<string> IndexedFiles(MediaLibraryData library, LibraryIndexStore index)
    {
        index.TryLoadFast(library, out var indexed);
        return indexed.Concat(library.Files ?? []).Concat(library.SynchronizedFiles ?? [])
            .Where(Path.IsPathFullyQualified).Select(path => Path.GetFullPath(path)).ToHashSet(Paths);
    }

    private static bool IsDescendant(string root, string path)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidRelative(string value) => value is { Length: > 0 and <= 1024 } &&
        !Path.IsPathRooted(value) &&
        value.Split('\\', '/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            !segment.EndsWith(' ') && !segment.EndsWith('.') && segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);

    private static bool IsAssociation(string? type, int id, int? seriesId, int? season, int? episode) => type switch
    {
        "movie" => id > 0 && seriesId is null or 0 && season is null && episode is null,
        "tv" => (seriesId is > 0 || id > 0) && season is null && episode is null,
        "episode" => seriesId is > 0 && season is >= 0 && episode is >= 0,
        _ => false
    };

    internal static bool Supports(Folder folder, Source source) =>
        (LibraryMediaTypePolicy.ContentKinds(folder.LibraryType) &
            LibraryMediaTypePolicy.ContentKinds(source.LibraryType) & LibraryContentKinds.Mixed) != 0;

    private static bool Supports(Folder folder, Association association)
    {
        var kind = association.Type == "movie" ? LibraryContentKinds.Movies : LibraryContentKinds.Series;
        return (LibraryMediaTypePolicy.ContentKinds(folder.LibraryType) & kind) != 0;
    }

    private static JsonObject CaptureSettings(PlayerSession session)
    {
        var source = JsonSerializer.SerializeToNode(session, JsonOptions)!.AsObject();
        var settings = new JsonObject();
        foreach (var key in PortableSettings)
            if (source[key] is { } value) settings[key] = value.DeepClone();
        return settings;
    }

    internal static PlayerSession MergeSettings(PlayerSession current, Package package)
    {
        var merged = JsonSerializer.SerializeToNode(current, JsonOptions)!.AsObject();
        foreach (var key in PortableSettings)
            if (package.Settings[key] is { } value) merged[key] = value.DeepClone();
        return merged.Deserialize<PlayerSession>(JsonOptions) ?? throw new InvalidDataException();
    }

    internal static ExportResult Export(string destination, PlayerSession session, CancellationToken token)
    {
        var groups = Folders(session).GroupBy(folder => folder.LibraryKey, Paths);
        var index = new LibraryIndexStore();
        var sources = new List<Source>();
        var exported = 0;
        var skipped = 0;
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var folders = group.OrderByDescending(folder => folder.Path.Length).ToArray();
            var library = Library(session, folders[0]);
            var allowed = library.SynchronizedFiles is { Count: > 0 }
                ? library.SynchronizedFiles.ToHashSet(Paths) : null;
            if (allowed is null && library.IsSynchronized != true) continue;
            var sourcesByFolder = folders.ToDictionary(folder => folder,
                folder => new Source(folder.LibraryName,
                    Path.GetFileName(folder.Path) is { Length: > 0 } name ? name : folder.LibraryName,
                    folder.LibraryType, []));
            var files = IndexedFiles(library, index);
            if (allowed is not null) files.IntersectWith(allowed);
            foreach (var batch in files.Chunk(200))
            {
                token.ThrowIfCancellationRequested();
                foreach (var entry in TmdbMetadataStore.ReadPortableAssociationRows(batch).Values)
                {
                    if (!IsAssociation(entry.MediaType, entry.TmdbId, entry.SeriesTmdbId, entry.SeasonNumber, entry.EpisodeNumber))
                        continue;
                    var folder = folders.FirstOrDefault(item => IsDescendant(item.Path, entry.FilePath));
                    if (folder is null) { skipped++; continue; }
                    var relative = Path.GetRelativePath(folder.Path, entry.FilePath);
                    var fingerprint = IsValidRelative(relative) ? MediaFileFingerprint.Capture(entry.FilePath, true, token) : null;
                    if (fingerprint is not { Size: > 0, SampleHash.Length: 64 } ||
                        entry.FileLastWriteTimeUtc != DateTime.MinValue && entry.FileLastWriteTimeUtc.Ticks != fingerprint.WriteTicks)
                    { skipped++; continue; }
                    if (++exported > MaxEntries) throw new InvalidDataException("Trop d’associations pour un seul transfert.");
                    sourcesByFolder[folder].Entries.Add(new Association(relative,
                        fingerprint.Size, fingerprint.SampleHash, fingerprint.Version,
                        entry.MediaType, entry.TmdbId, entry.SeriesTmdbId, entry.SeasonNumber, entry.EpisodeNumber,
                        entry.EpisodeAssociationVersion, entry.IsManualAssociation,
                        entry.DisplayTitle, entry.SortTitle, entry.OriginalTitle, entry.ReleaseYear, entry.SecondaryText,
                        entry.Overview, entry.SeriesOverview, entry.ContentRating, entry.Genres, entry.RuntimeMinutes,
                        entry.CollectionId, entry.CollectionName, entry.MovieCollectionLoaded, entry.MovieReleaseDate,
                        entry.UserEditedFields & PortableEdits));
                }
            }
            sources.AddRange(sourcesByFolder.Values.Where(source => source.Entries.Count > 0));
            if (sources.Count > MaxRoots) throw new InvalidDataException("Trop de dossiers pour un seul transfert.");
        }
        var package = new Package(Version, DateTime.UtcNow, CaptureSettings(session), sources);
        if (!string.Equals(Path.GetExtension(destination), Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Extension de transfert invalide.");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, package, JsonOptions);
                if (stream.Length > MaxBytes) throw new InvalidDataException("Le fichier de transfert est trop grand.");
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new(exported, skipped);
    }

    internal static Package Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Taille du transfert invalide.");
        var package = JsonSerializer.Deserialize<Package>(stream, JsonOptions);
        if (package is not { FormatVersion: Version, Settings: not null, Sources: not null } ||
            !PortableSettings.Any(key => package.Settings[key] is not null) ||
            package.Sources.Count > MaxRoots ||
            package.Sources.Any(source => source is null || source.LibraryName is not { Length: > 0 and <= 512 } ||
                source.FolderLabel is not { Length: > 0 and <= 512 } || source.Entries is null) ||
            package.Sources.Sum(source => (long)source.Entries.Count) > MaxEntries ||
            package.Sources.SelectMany(source => source.Entries).Any(entry => entry is null ||
                !IsValidRelative(entry.RelativePath) || entry.Size <= 0 || entry.FingerprintVersion != 1 ||
                entry.SampleHash is not { Length: 64 } || !entry.SampleHash.All(Uri.IsHexDigit) ||
                !IsAssociation(entry.Type, entry.TmdbId, entry.SeriesId, entry.Season, entry.Episode)))
            throw new InvalidDataException("Le fichier de transfert n’est pas valide ou utilise un format incompatible.");
        return package;
    }

    internal static Plan Inspect(Package package, PlayerSession current, IReadOnlyList<Folder?> map, CancellationToken token)
    {
        if (map.Count != package.Sources.Count) throw new InvalidDataException();
        // Validate the typed preferences before creating any safety copy or writing anything.
        _ = MergeSettings(current, package);
        var index = new LibraryIndexStore();
        var indexByLibrary = new Dictionary<string, HashSet<string>>(Paths);
        var mapped = new List<(Folder Folder, string Path, Association Association)>();
        var missing = 0;
        var notMapped = 0;
        for (var i = 0; i < map.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = package.Sources[i];
            if (map[i] is not { } folder) { notMapped += source.Entries.Count; continue; }
            if (!indexByLibrary.TryGetValue(folder.LibraryKey, out var indexed))
                indexByLibrary[folder.LibraryKey] = indexed = IndexedFiles(Library(current, folder), index);
            foreach (var association in source.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(folder.Path, association.RelativePath));
                if (IsDescendant(folder.Path, target) && indexed.Contains(target) && Supports(folder, association))
                    mapped.Add((folder, target, association));
                else missing++;
            }
        }
        var existing = 0;
        var conflicts = 0;
        var candidates = new List<Candidate>();
        foreach (var batch in mapped.GroupBy(item => item.Path, Paths).Chunk(200))
        {
            token.ThrowIfCancellationRequested();
            var saved = TmdbMetadataStore.ReadPortableAssociationRows(batch.Select(group => group.Key).ToArray());
            foreach (var group in batch)
            {
                // Several libraries can contain the same physical file. Identical
                // entries are safe; distinct proposed identities are not.
                var first = group.First();
                if (group.Any(other => Identity(other.Association) != Identity(first.Association) ||
                    !Paths.Equals(first.Association.SampleHash, other.Association.SampleHash)))
                { conflicts += group.Count(); continue; }
                var value = first.Association;
                var alreadyExists = saved.TryGetValue(first.Path, out var local);
                if (alreadyExists && !SameIdentity(local!, value))
                {
                    conflicts += group.Count();
                    continue;
                }
                var fingerprint = MediaFileFingerprint.Capture(first.Path, true, token);
                if (fingerprint is null || fingerprint.Version != value.FingerprintVersion ||
                    fingerprint.Size != value.Size || !Paths.Equals(fingerprint.SampleHash, value.SampleHash))
                { missing += group.Count(); continue; }
                var metadata = BuildMetadata(value, first.Path, fingerprint);
                TmdbMetadataService.BindPortableAssociationToDestination(Library(current, first.Folder), metadata);
                if (alreadyExists) existing += group.Count();
                foreach (var item in group.DistinctBy(item => item.Folder.LibraryKey, Paths))
                    candidates.Add(new(item.Folder, metadata, fingerprint, alreadyExists));
            }
        }
        return new(package, candidates, missing, existing, conflicts, notMapped);
    }

    private static (string, int, int?, int?, int?) Identity(Association value) =>
        (value.Type, value.TmdbId, value.SeriesId, value.Season, value.Episode);

    private static bool SameIdentity(TmdbMediaMetadata value, Association incoming) =>
        (value.MediaType, value.TmdbId, value.SeriesTmdbId, value.SeasonNumber, value.EpisodeNumber) == Identity(incoming);

    private static TmdbMediaMetadata BuildMetadata(Association value, string path, MediaFileFingerprint fingerprint) => new()
    {
        FilePath = path,
        FileLastWriteTimeUtc = new DateTime(fingerprint.WriteTicks, DateTimeKind.Utc),
        MatchedUtc = DateTime.UtcNow,
        MediaType = value.Type, TmdbId = value.TmdbId, SeriesTmdbId = value.SeriesId,
        SeasonNumber = value.Season, EpisodeNumber = value.Episode,
        EpisodeAssociationVersion = Math.Clamp(value.EpisodeAssociationVersion, 0, 1),
        IsManualAssociation = value.Manual, DisplayTitle = value.Title ?? "",
        SortTitle = value.SortTitle ?? "", OriginalTitle = value.OriginalTitle ?? "",
        ReleaseYear = value.Year ?? "", SecondaryText = value.EpisodeTitle ?? "",
        Overview = value.Overview ?? "", SeriesOverview = value.SeriesOverview ?? "",
        ContentRating = value.Certification ?? "", Genres = value.Genres ?? "",
        RuntimeMinutes = value.RuntimeMinutes is > 0 ? value.RuntimeMinutes : null,
        CollectionId = value.Type == "movie" && value.CollectionId is > 0 ? value.CollectionId : null,
        CollectionName = value.Type == "movie" ? value.CollectionName ?? "" : "",
        MovieCollectionLoaded = value.Type == "movie" && value.CollectionLoaded,
        MovieReleaseDate = value.Type == "movie" ? value.ReleaseDate ?? "" : "",
        UserEditedFields = value.EditedFields & PortableEdits
    };

    internal static ImportResult Apply(Plan plan, SessionStore sessions, CancellationToken token)
    {
        var current = sessions.Load();
        var merged = MergeSettings(current, plan.Package);
        var existingFolders = Folders(current).ToHashSet();
        var wanted = plan.Candidates.Where(item => existingFolders.Contains(item.Folder)).ToArray();
        var groups = wanted.GroupBy(item => item.Metadata.FilePath, Paths).ToArray();
        var ready = new List<Candidate>();
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var first = group.First();
            if (MediaFileFingerprint.Capture(group.Key, true, token) is { } currentFile &&
                first.Fingerprint.MatchesSnapshot(currentFile))
                ready.AddRange(group);
        }
        var accepted = TmdbMetadataStore.InsertPortableAssociations(ready.Select(item => item.Metadata), token);
        foreach (var item in ready.Where(item => accepted.Available.Contains(item.Metadata.FilePath)))
        {
            var library = Library(merged, item.Folder);
            var manifest = library.SynchronizedFiles ??= [];
            if (library.IsSynchronized == true && manifest.Count == 0) continue;
            if (!manifest.Contains(item.Metadata.FilePath, Paths))
                manifest.Add(item.Metadata.FilePath);
        }
        // The two stores have separate atomic write boundaries. If the session
        // cannot be saved, remove only the exact rows this operation inserted;
        // a changed local record is never removed by compensation.
        if (!sessions.Save(merged))
        {
            var removed = TmdbMetadataStore.RollBackPortableAssociations(
                ready.Where(item => accepted.Inserted.Contains(item.Metadata.FilePath)).Select(item => item.Metadata));
            if (removed != accepted.Inserted.Count)
                throw new IOException("Les paramètres n’ont pas été enregistrés. Certaines associations ont changé entre-temps; la sauvegarde de sécurité est conservée.");
            throw new IOException("Les paramètres n’ont pas été enregistrés. L’importation a été annulée.");
        }
        return new(accepted.Inserted.Count, plan.Candidates.Select(item => item.Metadata.FilePath).Distinct(Paths).Count() -
            accepted.Available.Count, SettingsSaved: true);
    }
}
