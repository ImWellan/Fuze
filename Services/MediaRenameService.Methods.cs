using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FusePlayer.Services;

internal sealed record MediaRenameOptions
{
    public bool UseTemplate { get; init; } = true;
    public string Template { get; init; } = "{Titre}.{Extension}";
    public string Root { get; init; } = "";
    public string? CommonDestination { get; init; }
    public bool KeepLocation { get; init; } = true;
    public bool FoldersOnly { get; init; }
    public bool IncludeSubtitles { get; init; }
    public int Order { get; init; }
    public bool Numbering { get; init; }
    public int Start { get; init; } = 1;
    public int Increment { get; init; } = 1;
    public int Digits { get; init; } = 2;
    public bool ResetPerFolder { get; init; } = true;
    public string NumberPattern { get; init; } = "%name% - %num%";
    public string? NumberNameOverride { get; init; }
    public IReadOnlyDictionary<string, string>? TokenTextOverrides { get; init; }
    public IReadOnlyDictionary<string, int>? TokenNumberDigits { get; init; }
    public IReadOnlyDictionary<string, string>? TokenNumberPrefixes { get; init; }
    public string Prefix { get; init; } = "";
    public string Suffix { get; init; } = "";
    public bool Replace { get; init; }
    public bool Regex { get; init; }
    public string Find { get; init; } = "";
    public string Replacement { get; init; } = "";
    public bool Delete { get; init; }
    public int DeletePosition { get; init; }
    public int DeleteCount { get; init; } = 1;
    public bool DeleteFromEnd { get; init; }
    public int DeleteMode { get; init; }
    public string DeleteMarker { get; init; } = "";
    public bool Move { get; init; }
    public int MoveFrom { get; init; }
    public int MoveTo { get; init; }
    public int MoveCount { get; init; } = 1;
    public bool MoveFromEnd { get; init; }
    public bool MoveToEnd { get; init; }
}

internal static partial class MediaRenameService
{
    // Adapted from Wellan Batch tool.cpp 7450–7713. No Qt, registry or remuxing.
    internal static List<MediaRenameRow> CreatePreview(IReadOnlyList<MediaRenameCandidate> candidates,
        MediaRenameOptions options, IReadOnlySet<string>? excluded = null, CancellationToken token = default,
        IReadOnlyDictionary<string, string>? overrides = null, bool addSuffix = false)
    {
        if (options.Start < 0 || options.Increment < 1 || options.Digits is < 1 or > 12 ||
            options.DeleteCount < 0 || options.MoveCount < 0)
            throw new ArgumentException("Paramètres numériques invalides.");
        if (options.CommonDestination is { } sharedFolder)
        {
            if (options.FoldersOnly || !Path.IsPathFullyQualified(sharedFolder) || !Directory.Exists(sharedFolder))
                throw new ArgumentException(LocalizationService.Get("Le dossier commun n’est plus accessible. Choisissez un autre dossier."));
            // This is one destination, not a root into which the template can
            // recreate its own directory hierarchy. Keep the final name only.
            options = options with
            {
                Root = Path.GetFullPath(sharedFolder),
                KeepLocation = false,
                Template = options.Template.Split('\\', '/')[^1],
                ResetPerFolder = false
            };
        }
        if (!options.KeepLocation && !string.IsNullOrWhiteSpace(options.Root) && !Path.IsPathFullyQualified(options.Root))
            throw new ArgumentException("Le dossier de destination doit être un chemin absolu.");
        var input = candidates.Where(item => item.IsDirectory == options.FoldersOnly && !item.IsAssociated)
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (options.Order != 0)
        {
            var sorted = input.OrderBy(item => Path.GetFileName(item.Path), NaturalTextComparer.Instance)
                .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase);
            input = (options.Order == 2 ? sorted.Reverse() : sorted).ToArray();
        }
        var rows = options.UseTemplate ? CreatePreview(input, options.Template, options.Root, options.KeepLocation, token, options.TokenTextOverrides, options.TokenNumberDigits, options.TokenNumberPrefixes)
            : input.Select(item =>
            {
                var row = new MediaRenameRow
                {
                    Source = item,
                    ProposedPath = string.IsNullOrWhiteSpace(options.Root) || options.KeepLocation
                    ? item.Path : Path.Combine(Path.GetFullPath(options.Root), Path.GetFileName(item.Path))
                };
                CaptureStamp(row);
                return row;
            }).ToList();
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var global = 0;
        Regex? replacement = options.Replace && options.Regex
            ? new Regex(options.Find, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)) : null;
        if (options.Replace && options.Find.Length == 0) throw new ArgumentException("La recherche est vide.");
        for (var index = 0; index < rows.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[index];
            row.Order = index + 1;
            row.Included = excluded?.Contains(row.CurrentPath) != true;
            if (!row.Included || row.ProposedPath.Length == 0) continue;
            try
            {
                var directory = Path.GetDirectoryName(row.CurrentPath)!;
                var ordinal = options.ResetPerFolder ? counters.GetValueOrDefault(directory) : global;
                counters[directory] = ordinal + 1; global++;
                var extension = row.Source.IsDirectory ? "" : Path.GetExtension(row.ProposedPath);
                var name = row.Source.IsDirectory ? Path.GetFileName(row.ProposedPath) : Path.GetFileNameWithoutExtension(row.ProposedPath);
                if (options.Replace) name = replacement is null
                    ? name.Replace(options.Find, options.Replacement, StringComparison.Ordinal)
                    : replacement.Replace(name, options.Replacement);
                if (options.Numbering)
                {
                    var number = checked(options.Start + ordinal * options.Increment).ToString("D" + options.Digits, CultureInfo.InvariantCulture);
                    var numberName = options.NumberNameOverride ?? name;
                    // Replace only placeholders present in the format. A literal
                    // %num% inside the chosen name must not be expanded again.
                    name = Regex.Replace(options.NumberPattern, "%name%|%num%",
                        match => match.Value == "%name%" ? numberName : number);
                }
                if (options.Delete) name = DeleteText(name, options);
                if (options.Move) name = MoveText(name, options);
                name = options.Prefix + name + options.Suffix;
                if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    name.EndsWith(' ') || name.EndsWith('.'))
                    throw new ArgumentException("Le nom généré est invalide.");
                row.ProposedPath = Path.Combine(Path.GetDirectoryName(row.ProposedPath)!, name + extension);
            }
            catch (Exception error) when (error is ArgumentException or OverflowException or RegexMatchTimeoutException)
            { row.ProposedPath = ""; row.Status = error.Message; }
        }
        foreach (var row in rows) ApplyOverride(row, options, overrides);
        if (options.IncludeSubtitles && !options.FoldersOnly) AddSubtitles(rows, token);
        foreach (var row in rows.Where(row => row.Source.IsAssociated))
        {
            row.Included = excluded?.Contains(row.CurrentPath) != true;
            ApplyOverride(row, options, overrides);
        }
        if (addSuffix) AddSafeSuffixes(rows, token);
        Validate(rows, token);
        foreach (var row in rows.Where(row => row.Included && row.CanApply && row.Source.IsDirectory))
        {
            try { row.FolderMembers = ReadFolderMembers(row, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                row.CanApply = false;
                row.Status = LocalizationService.FormatKey("Library.Rename.FolderInaccessible", error.Message);
            }
        }
        return rows;
    }

    private static void ApplyOverride(MediaRenameRow row, MediaRenameOptions options,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (!row.Included || overrides?.TryGetValue(row.CurrentPath, out var value) != true ||
            string.IsNullOrWhiteSpace(value)) return;
        try
        {
            value = value.Trim();
            if (options.CommonDestination is not null)
            {
                // Preserve the per-file name without letting its old folder
                // escape the common destination selected for this lot.
                value = Path.GetFileName(value);
                if (string.IsNullOrWhiteSpace(value))
                    throw new ArgumentException("Le nom personnalisé est invalide.");
            }
            var sourceFolder = Path.GetDirectoryName(row.CurrentPath)!;
            if (options.KeepLocation && value.IndexOfAny(['\\', '/']) >= 0)
                throw new ArgumentException("Saisissez seulement un nom ou autorisez un changement de dossier.");
            if (value is "." or ".." || value.EndsWith('.'))
                throw new ArgumentException("Le nom personnalisé est invalide.");
            var targetFolder = options.KeepLocation ? sourceFolder :
                Path.GetDirectoryName(row.ProposedPath) ??
                (string.IsNullOrWhiteSpace(options.Root) ? sourceFolder : Path.GetFullPath(options.Root));
            var destination = Path.IsPathFullyQualified(value) ? value :
                value.IndexOfAny(['\\', '/']) < 0 ? Path.Combine(targetFolder, value) :
                throw new ArgumentException("Utilisez un chemin cible absolu.");
            if (!row.Source.IsDirectory && Path.GetExtension(destination).Length == 0)
                destination += Path.GetExtension(row.CurrentPath);
            row.ProposedPath = Path.GetFullPath(destination);
            row.Status = "";
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            row.ProposedPath = "";
            row.Status = error.Message;
        }
    }

    private static MediaRenameFolderMember[] ReadFolderMembers(MediaRenameRow row, CancellationToken token)
    {
        var members = new List<MediaRenameFolderMember>();
        if ((File.GetAttributes(row.CurrentPath) & FileAttributes.ReparsePoint) != 0) return [];
        var folders = new Stack<string>();
        folders.Push(row.CurrentPath);
        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var attributes = entry.Attributes;
                var directory = (attributes & FileAttributes.Directory) != 0;
                var relative = Path.GetRelativePath(row.CurrentPath, entry.FullName);
                members.Add(new(entry.FullName, Path.Combine(row.ProposedPath, relative), directory,
                    entry is FileInfo file && (attributes & FileAttributes.ReparsePoint) == 0 ? file.Length : -1,
                    entry.LastWriteTimeUtc.Ticks));
                // Moving a link does not move the files in the linked directory.
                if (directory && (attributes & FileAttributes.ReparsePoint) == 0) folders.Push(entry.FullName);
            }
        }
        return members.OrderBy(item => item.SourcePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool ApprovedPreviewStillMatches(IReadOnlyList<MediaRenameRow> approved,
        CancellationToken token = default)
    {
        var checkedRows = approved.Select(CopyRow).ToArray();
        Validate(checkedRows, token);
        for (var i = 0; i < checkedRows.Length; i++)
        {
            var row = checkedRows[i];
            var original = approved[i];
            if (row.Included != original.Included || row.CanApply != original.CanApply ||
                row.Status != original.Status || row.ProposedPath != original.ProposedPath) return false;
            if (row.Included && row.CanApply && row.Source.IsDirectory)
            {
                try
                {
                    if (!original.FolderMembers.SequenceEqual(ReadFolderMembers(row, token))) return false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                { return false; }
            }
        }
        return true;
    }

    private static string NormalizeToken(string key) => new string(key.Normalize(NormalizationForm.FormD)
        .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();

    private static string[] Characters(string value)
    {
        var positions = StringInfo.ParseCombiningCharacters(value);
        return positions.Select((start, index) =>
            value[start..(index + 1 < positions.Length ? positions[index + 1] : value.Length)]).ToArray();
    }
    private static int RemovalIndex(int length, int position, int count, bool end) =>
        Math.Clamp(end ? length - Math.Max(0, position) - count : Math.Max(0, position), 0, length);

    private static string DeleteText(string value, MediaRenameOptions options)
    {
        var chars = Characters(value).ToList();
        var index = RemovalIndex(chars.Count, options.DeletePosition, options.DeleteCount, options.DeleteFromEnd);
        if (options.DeleteMode != 0)
        {
            if (options.DeleteMarker.Length == 0) throw new ArgumentException("Le marqueur de suppression est vide.");
            var marker = value.IndexOf(options.DeleteMarker, StringComparison.Ordinal);
            if (marker < 0) return value;
            var start = StringInfo.ParseCombiningCharacters(value[..marker]).Length;
            index = options.DeleteMode == 1 ? Math.Max(0, start - options.DeleteCount)
                : start + Characters(options.DeleteMarker).Length;
        }
        index = Math.Clamp(index, 0, chars.Count);
        chars.RemoveRange(index, Math.Min(options.DeleteCount, chars.Count - index));
        return string.Concat(chars);
    }
    private static string MoveText(string value, MediaRenameOptions options)
    {
        var chars = Characters(value).ToList();
        var from = RemovalIndex(chars.Count, options.MoveFrom, options.MoveCount, options.MoveFromEnd);
        var count = Math.Min(options.MoveCount, chars.Count - from);
        var moved = chars.GetRange(from, count);
        chars.RemoveRange(from, count);
        var to = Math.Clamp(options.MoveToEnd ? chars.Count - options.MoveTo : options.MoveTo, 0, chars.Count);
        chars.InsertRange(to, moved);
        return string.Concat(chars);
    }

    private static void AddSubtitles(List<MediaRenameRow> rows, CancellationToken token)
    {
        var additions = new List<MediaRenameRow>();
        var extensions = new HashSet<string>([".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup"], StringComparer.OrdinalIgnoreCase);
        foreach (var directory in rows.Where(row => row.Included && row.ProposedPath.Length > 0)
            .GroupBy(row => Path.GetDirectoryName(row.CurrentPath)!, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var files = Directory.EnumerateFiles(directory.Key).ToArray();
            var videos = files.Where(path =>
                new[] { ".3gp", ".asf", ".avi", ".divx", ".flv", ".m2ts", ".m4v", ".mkv", ".mov",
                    ".mp4", ".mpeg", ".mpg", ".mts", ".ogm", ".ogv", ".ts", ".vob", ".webm", ".wmv" }
                    .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToArray();
            foreach (var subtitle in files.Where(path => extensions.Contains(Path.GetExtension(path))))
            {
                token.ThrowIfCancellationRequested();
                var stem = Path.GetFileNameWithoutExtension(subtitle);
                var owners = videos.Where(video => stem.Equals(Path.GetFileNameWithoutExtension(video), StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith(Path.GetFileNameWithoutExtension(video) + ".", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(video => Path.GetFileNameWithoutExtension(video).Length).ToArray();
                if (owners.Length == 0) continue;
                var source = directory.FirstOrDefault(row => owners.Contains(row.CurrentPath, StringComparer.OrdinalIgnoreCase));
                if (source is null) continue;
                var oldStem = Path.GetFileNameWithoutExtension(source.CurrentPath);
                var suffix = stem[oldStem.Length..];
                var ambiguous = owners.Length > 1 || suffix.Split('.', StringSplitOptions.RemoveEmptyEntries)
                    .Any(part => !Regex.IsMatch(part, @"^(?:[a-z]{2,3}(?:-[a-z]{2,4})?|forced|sdh|cc|default|commentary)$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));
                var row = new MediaRenameRow
                {
                    Source = source.Source with { Path = subtitle, MediaId = "", IsAssociated = true, ParentPath = source.CurrentPath },
                    ProposedPath = ambiguous ? "" : Path.Combine(Path.GetDirectoryName(source.ProposedPath)!,
                        Path.GetFileNameWithoutExtension(source.ProposedPath) + suffix + Path.GetExtension(subtitle)),
                    Status = ambiguous ? "Sous-titre ambigu : excluez-le ou précisez sa cible" : "",
                    Order = source.Order,
                    AssociatedParentTarget = source.ProposedPath
                };
                CaptureStamp(row); additions.Add(row);
            }
        }
        rows.AddRange(additions);
        var ordered = rows.OrderBy(row => row.Order).ThenBy(row => row.Source.IsAssociated)
            .ThenBy(row => row.CurrentPath, StringComparer.OrdinalIgnoreCase).ToArray();
        rows.Clear(); rows.AddRange(ordered);
    }

    internal static void CaptureStamp(MediaRenameRow row)
    {
        if (row.Source.IsDirectory) { row.ExpectedWrittenTicks = Directory.GetLastWriteTimeUtc(row.CurrentPath).Ticks; return; }
        var file = new FileInfo(row.CurrentPath);
        if (file.Exists) { row.ExpectedLength = file.Length; row.ExpectedWrittenTicks = file.LastWriteTimeUtc.Ticks; }
    }
    internal static bool StampMatches(MediaRenameRow row) => row.Source.IsDirectory
        ? Directory.GetLastWriteTimeUtc(row.CurrentPath).Ticks == row.ExpectedWrittenTicks
        : new FileInfo(row.CurrentPath) is { Exists: true } file &&
            file.Length == row.ExpectedLength && file.LastWriteTimeUtc.Ticks == row.ExpectedWrittenTicks;
    internal static bool IsBelow(string path, string folder) => path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    private static bool CanRenameSource(string path)
    {
        using var handle = CreateFile(path, 0x10000, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        return !handle.IsInvalid;
    }

    internal static MediaRenameRow CopyRow(MediaRenameRow row) => new()
    {
        Source = row.Source,
        ProposedPath = row.ProposedPath,
        Included = row.Included,
        Status = row.Status,
        CanApply = row.CanApply,
        Order = row.Order,
        ExpectedLength = row.ExpectedLength,
        ExpectedWrittenTicks = row.ExpectedWrittenTicks,
        FolderMembers = row.FolderMembers,
        AssociatedParentTarget = row.AssociatedParentTarget
    };

    internal static void AddSafeSuffixes(IReadOnlyList<MediaRenameRow> rows, CancellationToken token)
    {
        Validate(rows, token);
        var occupied = rows.Where(row => row.Included).Select(row => row.ProposedPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = rows.Select(row => row.CurrentPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Where(row => row.Included && !row.Source.IsAssociated &&
            row.Status is "Destination déjà occupée" or "Plusieurs fichiers ciblent ce chemin"))
        {
            token.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(row.ProposedPath);
            if (parent is null) continue;
            var stem = row.Source.IsDirectory ? Path.GetFileName(row.ProposedPath) : Path.GetFileNameWithoutExtension(row.ProposedPath);
            var extension = row.Source.IsDirectory ? "" : Path.GetExtension(row.ProposedPath);
            for (var number = 2; number <= 999; number++)
            {
                var candidate = Path.Combine(parent, $"{stem} ({number}){extension}");
                if (occupied.Contains(candidate) || sources.Contains(candidate) || File.Exists(candidate) || Directory.Exists(candidate)) continue;
                row.ProposedPath = candidate; occupied.Add(candidate); break;
            }
        }
    }
}
