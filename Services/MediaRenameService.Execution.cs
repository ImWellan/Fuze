using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FusePlayer.Services;

internal sealed record MediaRenameMove(string OldPath, string NewPath, bool IsDirectory,
    long ExpectedLength = -1, long ExpectedWrittenTicks = 0);

internal static partial class MediaRenameService
{
    /// <summary>No overwrite, no remux, no long SQL lock. Cancellation is only
    /// observed between operations; rollback must finish even after cancellation.
    /// Acyclic file chains are dependency-ordered. Cycles and nested source
    /// directories remain explicitly rejected.</summary>
    internal static void ApplyPhysical(IReadOnlyList<MediaRenameMove> operations,
        CancellationToken cancellationToken, Action<int, int>? progress = null)
    {
        var ordered = RenameDependencyOrder.Order(operations, move => move.OldPath, move => move.NewPath);
        var sources = operations.Select(move => Path.GetFullPath(move.OldPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencies = operations.Count(move => sources.Contains(Path.GetFullPath(move.NewPath)));
        if (dependencies > 0) UiPerformanceTrace.Event("RENAME_CHAIN_ORDERED", $"operations={ordered.Length} dependencies={dependencies}");
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var move in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(move.OldPath) || !Path.IsPathFullyQualified(move.NewPath) ||
                !targets.Add(Path.GetFullPath(move.NewPath))) throw new IOException("Plan de renommage invalide.");
            if (operations.Any(other => other != move && ((move.IsDirectory || other.IsDirectory) && string.Equals(other.OldPath, move.NewPath, StringComparison.OrdinalIgnoreCase) ||
                other.IsDirectory && IsBelow(move.OldPath, other.OldPath))))
                throw new IOException("Échanges ou dossiers imbriqués : séparez les opérations.");
            CheckSource(move, sources.Contains(Path.GetFullPath(move.NewPath)));
        }
        var completed = new List<MediaRenameMove>();
        var created = new List<string>();
        try
        {
            foreach (var move in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckSource(move);
                var length = move.IsDirectory ? -1 : new FileInfo(move.OldPath).Length;
                var written = move.IsDirectory ? Directory.GetLastWriteTimeUtc(move.OldPath) : File.GetLastWriteTimeUtc(move.OldPath);
                var parent = Path.GetDirectoryName(move.NewPath) ?? throw new IOException("Dossier cible invalide.");
                var missing = new Stack<string>();
                for (var cursor = parent; !Directory.Exists(cursor); cursor = Path.GetDirectoryName(cursor)
                    ?? throw new IOException("Dossier cible inaccessible.")) missing.Push(cursor);
                while (missing.Count > 0)
                {
                    var path = missing.Pop();
                    // An external creator may have won the race; never remove
                    // a pre-existing directory during rollback.
                    if (CreateDirectory(path, IntPtr.Zero)) created.Add(path);
                    else if (Marshal.GetLastWin32Error() != 183 || !Directory.Exists(path))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Création du dossier cible impossible.");
                }
                UiPerformanceTrace.Event("RENAME_FILE_START", $"old={move.OldPath} new={move.NewPath}");
                if (move.IsDirectory) Directory.Move(move.OldPath, move.NewPath);
                else File.Move(move.OldPath, move.NewPath, overwrite: false);
                completed.Add(move with { ExpectedLength = length, ExpectedWrittenTicks = written.Ticks });
                if (move.IsDirectory ? !Directory.Exists(move.NewPath) :
                    new FileInfo(move.NewPath) is not { Exists: true } file || file.Length != length || file.LastWriteTimeUtc != written)
                    throw new IOException("La vérification du fichier renommé a échoué.");
                UiPerformanceTrace.Event("RENAME_FILE_COMPLETE", $"old={move.OldPath} new={move.NewPath}");
                progress?.Invoke(completed.Count, operations.Count);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            UiPerformanceTrace.Event("RENAME_ROLLBACK_START", $"count={completed.Count}");
            foreach (var move in completed.AsEnumerable().Reverse())
            {
                try
                {
                    if (File.Exists(move.OldPath) || Directory.Exists(move.OldPath))
                        throw new IOException("Retour impossible : source réoccupée : " + move.OldPath);
                    CheckSource(move with { OldPath = move.NewPath, NewPath = move.OldPath });
                    if (move.IsDirectory) Directory.Move(move.NewPath, move.OldPath);
                    else File.Move(move.NewPath, move.OldPath, overwrite: false);
                }
                catch (Exception rollback) { errors.Add(rollback); }
            }
            foreach (var directory in created.AsEnumerable().Reverse())
            {
                try { if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            UiPerformanceTrace.Event(errors.Count == 1 ? "RENAME_ROLLBACK_COMPLETE" : "RENAME_RECOVERY_REQUIRED", $"errors={errors.Count - 1}");
            if (errors.Count > 1) throw new AggregateException("Renommage interrompu; récupération requise depuis le journal.", errors);
            throw;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);

    internal static bool OriginalPathsIntact(IReadOnlyList<MediaRenameRow> rows)
    {
        try
        {
            var moving = rows.Where(row => row.Included && row.CanApply).ToArray();
            var sources = moving.Select(row => Path.GetFullPath(row.CurrentPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return moving.All(row => (row.Source.IsDirectory ? Directory.Exists(row.CurrentPath) : File.Exists(row.CurrentPath)) && StampMatches(row)) &&
                moving.All(row => sources.Contains(Path.GetFullPath(row.ProposedPath)) ||
                    !File.Exists(row.ProposedPath) && !Directory.Exists(row.ProposedPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static void CheckSource(MediaRenameMove move, bool destinationWillVacate = false)
    {
        if (move.IsDirectory ? !Directory.Exists(move.OldPath) : !File.Exists(move.OldPath))
            throw new IOException("Source absente : " + move.OldPath);
        if (!destinationWillVacate && (File.Exists(move.NewPath) || Directory.Exists(move.NewPath)))
            throw new IOException("Destination occupée : " + move.NewPath);
        if (!CanRenameSource(move.OldPath)) throw new IOException("Source verrouillée : " + move.OldPath);
        if (move.IsDirectory && IsBelow(move.NewPath, move.OldPath)) throw new IOException("Dossier cible imbriqué dans sa source.");
        if (move.ExpectedWrittenTicks == 0) return; // Legacy journal undo has its own fingerprint validation.
        if (move.IsDirectory ? Directory.GetLastWriteTimeUtc(move.OldPath).Ticks != move.ExpectedWrittenTicks :
            new FileInfo(move.OldPath) is not { Exists: true } file || file.Length != move.ExpectedLength || file.LastWriteTimeUtc.Ticks != move.ExpectedWrittenTicks)
            throw new IOException("Source modifiée depuis l’aperçu : " + move.OldPath);
    }
}
