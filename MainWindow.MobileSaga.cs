using System.IO;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record MobileSagaNavigation(MediaLibraryData Library, string? Previous, string? Next);

    // Remote status is polled frequently. Do not walk the catalogue on every
    // poll; command execution still resolves against the latest snapshot.
    private (string Path, long Until, MobileSagaNavigation? Value) _mobileSagaCache = ("", 0, null);

    private MobileSagaNavigation? GetMobilePlaybackSaga(string path, bool refresh = false)
    {
        if (_activeCustomPlaylist is not null ||
            (_playbackLaunchOrigin == PlaybackLaunchOrigin.PersonalFolder && Playlist.Count > 1))
            return null;
        var now = Environment.TickCount64;
        if (!refresh && now < _mobileSagaCache.Until && MediaLocationsMatch(_mobileSagaCache.Path, path))
            return _mobileSagaCache.Value;
        var library = _playbackReturnLibrary ?? FindOwningMediaLibrary(path, null);
        var saga = library is null ? null : GetMobileMovieSaga(path, library, guest: false);
        _mobileSagaCache = (path, now + 12000, saga);
        return saga;
    }

    private MobileSagaNavigation? GetMobileMovieSaga(string path, MediaLibraryData library, bool guest)
    {
        if (!MovieSagaSort.AppliesToLibrary(library.Type)) return null;
        string[] files;
        IReadOnlyDictionary<string, TmdbMediaMetadata> metadata;
        if (ReferenceEquals(library, _selectedMediaLibrary) && _libraryAllFiles.Length > 0)
        {
            files = _libraryAllFiles;
            metadata = _libraryMetadataByFile;
        }
        else if (!TryGetLibraryHomeSnapshot(library, out files, out metadata)) return null;

        MovieSagaSort.Entry Describe(string file, TmdbMediaMetadata? details) => new(file,
            details?.DisplayTitle ?? "", file, details,
            details is not null ? _movieSagaFacts.GetValueOrDefault(details.TmdbId) : null);

        var canonical = _mediaRepository.GetMovieWork(path)?.Canonical?.Path;
        var current = Describe(path, (canonical is null ? null : metadata.GetValueOrDefault(canonical)) ??
            metadata.GetValueOrDefault(path));
        if (MovieSagaSort.CollectionId(current) is not { } collection || current.Metadata is not { } movie)
            return null;

        var indexed = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        bool Playable(string file) => indexed.Contains(file) && IsPhoneVideoConversionCandidate(file) && File.Exists(file);
        var candidates = new List<MovieSagaSort.Entry>();
        var added = new HashSet<int> { movie.TmdbId };
        foreach (var file in files)
        {
            if (!metadata.TryGetValue(file, out var details) || added.Contains(details.TmdbId)) continue;
            var candidate = Describe(file, details);
            if (MovieSagaSort.CollectionId(candidate) != collection) continue;
            var work = _mediaRepository.GetMovieWork(file);
            // Guest navigation doesn't read or reuse the owner's pinned/last
            // version. Neither profile can choose a version outside this library.
            var preferred = (guest ? work?.Canonical : work?.Preferred)?.Path;
            var target = preferred is not null && Playable(preferred) ? preferred : Playable(file) ? file : null;
            if (target is null) continue;
            candidates.Add(candidate with { Path = target });
            added.Add(details.TmdbId);
        }
        var (previous, next) = MovieSagaSort.PlaybackNeighbours(current, candidates);
        return new(library, previous, next);
    }
}
