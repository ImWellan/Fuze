using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

internal sealed record SkipperRange(long Start, long End)
{
    internal bool IsValid(long length) => Start >= 0 && End > Start && End < length && End - Start >= 250;
}

internal sealed record SkipperFile(string Key, string Path, string? Season)
{
    internal SkipperFileStamp? ReadStamp()
    {
        var info = new FileInfo(Path);
        return info.Exists ? new(info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }
}

internal sealed record SkipperFileStamp(long Size, long Modified);
internal sealed record SkipperManual(SkipperFileStamp Stamp, SkipperRange Range);
internal sealed record SkipperReference(Guid Id, string MediaKey, SkipperFileStamp Stamp, SkipperRange Range, uint[] Audio,
    bool Learned = false, int DetectorRevision = 0, bool Chromaprint = false);
internal sealed record SkipperMatch(Guid ReferenceId, SkipperFileStamp Stamp, SkipperRange? Range,
    int SearchMinutes = 0, bool Ignored = false);
internal sealed record SkipperData(SkipperManual? Manual, SkipperReference? Reference, SkipperMatch? Match);

internal sealed class SkipperCatalog
{
    private sealed record State(
        Dictionary<string, SkipperManual> Marks,
        Dictionary<string, SkipperReference> References,
        Dictionary<string, SkipperMatch> Matches);

    private readonly object _gate = new();
    private State? _state;
    private static string FilePath => Path.Combine(StorageRootService.ConfigRoot, "skipper.json");

    internal SkipperData Read(SkipperFile file, SkipperFileStamp stamp)
    {
        lock (_gate)
        {
            var state = Load();
            var manual = state.Marks.GetValueOrDefault(file.Key);
            var reference = CurrentReference(state, file.Season);
            var match = state.Matches.GetValueOrDefault(file.Key);
            return new(manual?.Stamp == stamp ? manual : null, reference,
                match is not null && match.Stamp == stamp && (match.Ignored || reference?.Id == match.ReferenceId) ? match : null);
        }
    }

    internal void SetMark(SkipperFile file, SkipperFileStamp stamp, SkipperRange? range)
    {
        lock (_gate)
        {
            var state = Load();
            var marks = Copy(state.Marks);
            var references = Copy(state.References);
            if (range is null) marks.Remove(file.Key); else marks[file.Key] = new(stamp, range);
            // An edited or erased source must not continue to teach its old range.
            foreach (var pair in state.References)
                if (string.Equals(pair.Value.MediaKey, file.Key, StringComparison.OrdinalIgnoreCase) &&
                    (pair.Value.Range != range || pair.Value.Stamp != stamp))
                    references.Remove(pair.Key);
            Save(state with { Marks = marks, References = references });
        }
    }

    internal bool SetReference(SkipperFile file, SkipperFileStamp stamp, SkipperRange range, uint[] audio)
    {
        if (file.Season is not { } season || audio.Length < SkipperAudio.MinimumFrames)
            return false;
        lock (_gate)
        {
            var state = Load();
            if (state.Marks.GetValueOrDefault(file.Key) != new SkipperManual(stamp, range))
                return false;
            var references = Copy(state.References);
            references[season] = new(Guid.NewGuid(), file.Key, stamp, range, audio);
            Save(state with { References = references });
            return true;
        }
    }

    internal SkipperReference? TryLearnReference(SkipperFile file, SkipperFileStamp stamp, SkipperAudio.LearnedIntro intro)
    {
        if (file.Season is not { } season || !SkipperAudio.CanUseLearnedReference(intro))
            return null;
        lock (_gate)
        {
            var state = Load();
            // A manually approved reference always wins over an analysis in flight.
            if (CurrentReference(state, season) is not null || state.Marks.ContainsKey(file.Key))
                return null;
            var reference = new SkipperReference(Guid.NewGuid(), file.Key, stamp, intro.Range, intro.Fingerprint,
                Learned: true, DetectorRevision: SkipperAudio.LearnedDetectorRevision, Chromaprint: intro.Chromaprint);
            var references = Copy(state.References);
            references[season] = reference;
            Save(state with { References = references });
            return reference;
        }
    }

    internal void SaveMatch(SkipperFile file, SkipperMatch match)
    {
        if (file.Season is not { } season) return;
        lock (_gate)
        {
            var state = Load();
            if (CurrentReference(state, season)?.Id != match.ReferenceId)
                return;
            if (!match.Ignored && state.Matches.GetValueOrDefault(file.Key) is { Ignored: true } ignored &&
                ignored.Stamp == match.Stamp)
                return;
            var matches = Copy(state.Matches);
            matches.Remove(file.Key);
            if (matches.Count >= 2048) matches.Remove(matches.Keys.First());
            matches[file.Key] = match;
            Save(state with { Matches = matches });
        }
    }

    private static SkipperReference? CurrentReference(State state, string? season) =>
        season is not null && state.References.GetValueOrDefault(season) is { } reference &&
        (!reference.Learned || reference.DetectorRevision == SkipperAudio.LearnedDetectorRevision) ? reference : null;

    private State Load()
    {
        if (_state is not null) return _state;
        if (!File.Exists(FilePath))
            return _state = new(Copy<SkipperManual>(null), Copy<SkipperReference>(null), Copy<SkipperMatch>(null));
        if (new FileInfo(FilePath).Length > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid Skipper catalog size.");
        var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(FilePath)) ??
            throw new InvalidDataException("Invalid Skipper catalog.");
        if (state.Marks is null || state.References is null || state.Matches is null ||
            state.References.Values.Any(item => item?.Audio is null || item.Audio.Length > SkipperAudio.MaximumFrames))
            throw new InvalidDataException("Invalid Skipper entries.");
        return _state = new(Copy(state.Marks), Copy(state.References), Copy(state.Matches));
    }

    private static Dictionary<string, T> Copy<T>(Dictionary<string, T>? items) =>
        new(items ?? [], StringComparer.OrdinalIgnoreCase);

    private void Save(State state)
    {
        var target = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(state));
            File.Move(temporary, target, overwrite: true);
            _state = state;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
