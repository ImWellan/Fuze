using System.IO;
using System.Text.Json;

namespace FusePlayer.Services;

internal enum SkipperMarkKind { Intro, Recap, Credits, SecondCredits, ProtectedScene }

internal sealed record TypedSkipperFile(string Key, string Path, string? Season)
{
    internal TypedSkipperStamp? ReadStamp()
    {
        var info = new FileInfo(Path);
        return info.Exists ? new(info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }
}

internal sealed record TypedSkipperStamp(long Size, long Modified);
internal sealed record TypedSkipperMark(TypedSkipperStamp Stamp, SkipperRange? Range);
internal sealed record TypedSkipperReference(string MediaKey, TypedSkipperStamp Stamp, SkipperRange Range, uint[] Audio);

internal sealed class SkipperTypedMarks(string directory)
{
    private sealed record State(Dictionary<string, TypedSkipperMark> Marks, Dictionary<string, TypedSkipperReference> References);
    private readonly object _gate = new();
    private readonly string _path = Path.Combine(directory, "skipper-marks.json");
    private State? _state;

    private static string Key(string mediaOrSeason, SkipperMarkKind kind) => $"{kind}\n{mediaOrSeason}";
    internal static bool Overlaps(SkipperRange first, SkipperRange second) => first.Start < second.End && second.Start < first.End;
    internal static bool IsEnding(SkipperMarkKind kind) => kind is SkipperMarkKind.Credits or SkipperMarkKind.SecondCredits;
    internal static bool IsValid(SkipperMarkKind kind, SkipperRange range, long length) =>
        range.Start >= 0 && range.End <= length && range.End > range.Start &&
        range.End - range.Start >= 500 && (kind == SkipperMarkKind.ProtectedScene ||
            range.End - range.Start <= (IsEnding(kind) ? 600_000 : 300_000));

    internal (Dictionary<SkipperMarkKind, TypedSkipperMark> Marks, Dictionary<SkipperMarkKind, TypedSkipperReference> References)
        Read(TypedSkipperFile file, TypedSkipperStamp stamp)
    {
        lock (_gate)
        {
            var state = Load();
            var marks = new Dictionary<SkipperMarkKind, TypedSkipperMark>();
            var references = new Dictionary<SkipperMarkKind, TypedSkipperReference>();
            foreach (var kind in Enum.GetValues<SkipperMarkKind>())
            {
                if (state.Marks.GetValueOrDefault(Key(file.Key, kind)) is { } mark && mark.Stamp == stamp)
                    marks[kind] = mark;
                if (file.Season is { } season && state.References.GetValueOrDefault(Key(season, kind)) is { } reference &&
                    !string.Equals(reference.MediaKey, file.Key, StringComparison.OrdinalIgnoreCase))
                    references[kind] = reference;
            }
            return (marks, references);
        }
    }

    internal void Write(TypedSkipperFile file, TypedSkipperStamp stamp, SkipperMarkKind kind, SkipperRange? range)
    {
        lock (_gate)
        {
            var state = Load();
            var marks = new Dictionary<string, TypedSkipperMark>(state.Marks, StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, TypedSkipperReference>(state.References, StringComparer.OrdinalIgnoreCase);
            var key = Key(file.Key, kind);
            // A null marker explicitly forgets a legacy Lite intro or dismisses a match for this file.
            marks[key] = new(stamp, range);
            if (file.Season is { } season && references.TryGetValue(Key(season, kind), out var reference) &&
                string.Equals(reference.MediaKey, file.Key, StringComparison.OrdinalIgnoreCase) &&
                (stamp != reference.Stamp || range != reference.Range))
                references.Remove(Key(season, kind));
            Save(new(marks, references));
        }
    }

    internal bool Teach(TypedSkipperFile file, TypedSkipperStamp stamp, SkipperMarkKind kind, SkipperRange range, uint[] audio)
    {
        if (file.Season is not { } season || !SkipperAudio.CanUseReference(audio)) return false;
        lock (_gate)
        {
            var state = Load();
            if (state.Marks.GetValueOrDefault(Key(file.Key, kind)) != new TypedSkipperMark(stamp, range)) return false;
            var references = new Dictionary<string, TypedSkipperReference>(state.References, StringComparer.OrdinalIgnoreCase)
            {
                [Key(season, kind)] = new(file.Key, stamp, range, audio)
            };
            Save(state with { References = references });
            return true;
        }
    }

    private State Load()
    {
        if (_state is not null) return _state;
        var stored = File.Exists(_path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) : null;
        return _state = new(
            new(stored?.Marks ?? [], StringComparer.OrdinalIgnoreCase),
            new(stored?.References ?? [], StringComparer.OrdinalIgnoreCase));
    }

    private void Save(State state)
    {
        Directory.CreateDirectory(directory);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, _path, overwrite: true);
            _state = state;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
