using System.IO;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    internal LocalAccounts.MobileWatchItem[] CaptureMobileOwnerWatch(LocalAccounts.MobileWatchSelection selection) =>
        selection.Items.Select(item =>
        {
            _libraryMediaProgress.TryGetValue(item.Path, out var state);
            return item with { HasProgress = state is not null, Position = state?.PositionMilliseconds ?? 0,
                Duration = state?.DurationMilliseconds ?? 0, Watched = _libraryWatchedMedia.Contains(item.Path) || state?.IsWatched == true,
                Version = state?.UpdatedUtc.Ticks ?? 0 };
        }).ToArray();

    internal LocalAccounts.MobileWatchItem[]? ApplyMobileOwnerWatch(string bearer,
        LocalAccounts.MobileWatchSelection selection, LocalAccounts.MobileWatchItem[] expected,
        LocalAccounts.MobileWatchItem[] desired, Action<string> recordJournal, string? undoJournal)
    {
        if (_isClosing || !IsEnabled || FuzeBackupService.IsBusy || _modalDialogDepth > 0 ||
            _activeRenamePaths.Any(move => selection.Items.Any(item => IsPathAffectedByPhysicalRename(item.Path, move)))) return null;
        if (!LocalAccounts.AuthorizeMobileWatch(bearer, selection, true)) throw new UnauthorizedAccessException();
        if (!CaptureMobileOwnerWatch(selection).SequenceEqual(expected)) return null;
        FuzeWatchSnapshot[] Snap(LocalAccounts.MobileWatchItem[] items) => items.Select(item =>
            new FuzeWatchSnapshot(item.Id, item.Path, item.HasProgress, item.Position, item.Duration, item.Watched)).ToArray();
        var changed = Enumerable.Range(0, expected.Length).Where(index => expected[index] != desired[index]).ToArray();
        FuzeJournalEntry? entry = null;
        try
        {
            if (undoJournal is not null)
            {
                var original = _operationJournal.Get(undoJournal);
                if (original?.State != FuzeOperationState.UndoAvailable || _operationJournal.HasLaterAppliedOperation(original)) return null;
                _operationJournal.BeginUndo(undoJournal);
            }
            else
            {
                entry = _operationJournal.Create("WatchState", "État de visionnement modifié depuis Fuze Mobile",
                    "batch:" + Guid.NewGuid().ToString("N"), Snap(expected), null,
                    selection.Items.Select(item => item.Path).ToArray(), undoable: true);
                _operationJournal.Start(entry.Id);
                recordJournal(entry.Id);
            }
            ApplyWatchState(Snap(changed.Select(index => desired[index]).ToArray()));
            if (!PersistSession()) throw new IOException("La progression n’a pas pu être enregistrée.");
            var after = CaptureMobileOwnerWatch(selection);
            if (undoJournal is not null) _operationJournal.CompleteUndo(undoJournal);
            else
            {
                _operationJournal.UpdateAfter(entry!.Id, Snap(after));
                _operationJournal.Complete(entry.Id, undoable: true);
            }
            RefreshLibraryWatchStatePresentation([]);
            UiPerformanceTrace.Event("MOBILE_WATCH_COMMIT", $"owner=true undo={undoJournal is not null} count={after.Length}");
            return after;
        }
        catch (Exception error)
        {
            ApplyWatchState(Snap(changed.Select(index => expected[index]).ToArray()));
            var restored = PersistSession();
            if (undoJournal is not null) _operationJournal.FailUndo(undoJournal, error, !restored);
            else if (entry is not null)
            {
                if (restored) _operationJournal.Fail(entry.Id, error);
                else _operationJournal.RequireRecovery(entry.Id, error.ToString());
            }
            UiPerformanceTrace.Event("MOBILE_WATCH_FAILED", error.ToString());
            throw;
        }
    }
}
