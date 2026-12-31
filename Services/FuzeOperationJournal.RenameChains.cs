using System.IO;

namespace FusePlayer.Services;

internal sealed partial class FuzeOperationJournal
{
    private static bool HasRenameChain(IReadOnlyList<FuzeJournalPathMove> moves)
    {
        var sources = moves.Select(move => Path.GetFullPath(move.OldPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return moves.Any(move => sources.Contains(Path.GetFullPath(move.NewPath)));
    }

    // A chain reuses names: "old exists / new missing" alone no longer proves
    // the state. New journals retain stable IDs and file signatures. The
    // dependency order is deterministic and persisted before the first move.
    private void RecoverRenameChain(FuzeJournalEntry entry, IReadOnlyList<FuzeJournalPathMove> moves)
    {
        if (moves.Any(move => move.IsDirectory))
            throw new IOException("Une chaîne de dossiers nécessite une vérification manuelle.");
        var identified = moves.Where(move => !string.IsNullOrWhiteSpace(move.MediaId)).ToArray();
        if (identified.Length == 0)
            throw new IOException("Identités absentes du journal de cette chaîne.");
        var actualPaths = identified.ToDictionary(move => move.MediaId!, move => PathForMediaId(move.MediaId!), StringComparer.Ordinal);
        var catalogAtOld = identified.All(move => string.Equals(actualPaths[move.MediaId!], move.OldPath, StringComparison.OrdinalIgnoreCase));
        var catalogAtNew = identified.All(move => string.Equals(actualPaths[move.MediaId!], move.NewPath, StringComparison.OrdinalIgnoreCase));
        if (catalogAtOld == catalogAtNew)
            throw new IOException("Les identités du catalogue ne déterminent pas un état unique du lot.");
        var undoing = entry.State == FuzeOperationState.UndoInProgress;
        if (!undoing && entry.State == FuzeOperationState.RecoveryRequired)
        {
            using var connection = FuzeCatalogDatabase.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM operation_journal WHERE operation_type='Undo' AND entity_id=$id AND state IN ('InProgress','RecoveryRequired'))";
            command.Parameters.AddWithValue("$id", entry.Id);
            undoing = Convert.ToInt64(command.ExecuteScalar()) != 0;
        }
        var operations = undoing
            ? moves.Reverse().Select(move => move with { OldPath = move.NewPath, NewPath = move.OldPath }).ToArray()
            : moves.ToArray();
        var ordered = RenameDependencyOrder.Order(operations, move => move.OldPath, move => move.NewPath);
        var applied = FindAppliedRenamePrefix(ordered);
        var catalogAtEnd = undoing ? catalogAtOld : catalogAtNew;
        if (catalogAtEnd)
        {
            if (applied != ordered.Length)
                throw new IOException("La transaction est publiée mais les fichiers ne sont pas tous à destination.");
            SetState(entry.Id, undoing ? FuzeOperationState.Undone : FuzeOperationState.UndoAvailable);
            UiPerformanceTrace.Event("OPERATION_RECOVERED", $"id={entry.Id} result=chain_committed undo={undoing}");
            return;
        }
        var inverse = ordered.Take(applied).Reverse().Select(move =>
            new MediaRenameMove(move.NewPath, move.OldPath, false, move.FileLength, move.WrittenUtcTicks)).ToArray();
        MediaRenameService.ApplyPhysical(inverse, CancellationToken.None);
        if (!RenamePrefixMatches(ordered, 0))
            throw new IOException("Le retour de la chaîne n’a pas pu être confirmé.");
        SetState(entry.Id, undoing ? FuzeOperationState.UndoAvailable : FuzeOperationState.Failed);
        UiPerformanceTrace.Event("OPERATION_RECOVERED", $"id={entry.Id} result=chain_rolled_back count={applied} undo={undoing}");
    }

    private static int FindAppliedRenamePrefix(IReadOnlyList<FuzeJournalPathMove> ordered)
    {
        var match = -1;
        for (var prefix = 0; prefix <= ordered.Count; prefix++)
        {
            if (!RenamePrefixMatches(ordered, prefix)) continue;
            if (match >= 0) throw new IOException("Plusieurs états physiques possibles : récupération manuelle nécessaire.");
            match = prefix;
        }
        if (match < 0) throw new IOException("Aucun état physique reconnu : les fichiers ont changé depuis l’opération.");
        return match;
    }

    private static bool RenamePrefixMatches(IReadOnlyList<FuzeJournalPathMove> ordered, int prefix)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < ordered.Count; index++)
        {
            var move = ordered[index];
            var path = index < prefix ? move.NewPath : move.OldPath;
            if (!expected.Add(Path.GetFullPath(path)) || !MatchesFingerprint(move, path)) return false;
        }
        // An unrelated file at a supposedly free endpoint is never guessed away.
        return ordered.SelectMany(move => new[] { move.OldPath, move.NewPath })
            .All(path => expected.Contains(Path.GetFullPath(path)) || !File.Exists(path) && !Directory.Exists(path));
    }
}
