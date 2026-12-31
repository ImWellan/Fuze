using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    // These three selections live only in the central PlayerSession, not in
    // MediaLibraryData, a LibraryId dictionary or a navigation destination.
    private string _libraryDisplayFilterKey = "Tous";
    private bool _libraryViewPreferenceMigrationNeeded;

    private void RestoreGlobalLibraryViewPreferences(PlayerSession session)
    {
        _libraryViewPreferenceMigrationNeeded = session.LibraryDisplayFilter is null;
        // Older releases persisted the current filter only in recent-page
        // snapshots. Import the latest known library selection once.
        var legacy = _libraryViewPreferenceMigrationNeeded
            ? _navigationService.LastKnownLibraryFilterForMigration : null;
        var candidate = ResolveLibraryFilterKey(session.LibraryDisplayFilter ?? legacy, LibraryStatusFilterKeys);
        _libraryDisplayFilterKey = LibraryStatusFilterKeys.Contains(candidate, StringComparer.Ordinal)
            ? candidate : "Tous";
        if (_libraryViewPreferenceMigrationNeeded)
            UiPerformanceTrace.Event("LIBRARY_VIEW_PREFERENCES_MIGRATED",
                $"source={(legacy is null ? "defaults" : "latest-library-history")} filter={_libraryDisplayFilterKey} sort={_librarySortCriterionKey} descending={_librarySortDescending}");
    }

    private void QueueGlobalLibraryViewPreferenceMigration()
    {
        if (!_libraryViewPreferenceMigrationNeeded) return;
        _libraryViewPreferenceMigrationNeeded = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_isClosing) PersistSession(saveAsynchronously: true);
        }));
    }

    private bool CurrentLibrarySortDescending() =>
        string.Equals(CurrentLibrarySortKey(), _librarySortCriterionKey, StringComparison.Ordinal)
            ? _librarySortDescending : GetDefaultSortDescending(CurrentLibrarySortKey());

    private void ApplyGlobalLibraryFilterControls(LibraryNavigationState? navigation = null)
    {
        var previousGuard = _isUpdatingLibraryFilters;
        _isUpdatingLibraryFilters = true;
        try
        {
            var filters = GetAvailableLibraryStatusFilterKeys();
            var sorts = GetAvailableLibrarySortCriterionKeys();
            var effectiveFilter = LibraryDisplayFilterCatalog.ResolveSelection(_libraryDisplayFilterKey, filters);
            var filterIndex = Array.IndexOf(filters, effectiveFilter);
            var sortIndex = Array.IndexOf(sorts, _librarySortCriterionKey);
            if (sortIndex < 0) sortIndex = Array.IndexOf(sorts, "Aucun tri");
            LibraryStatusFilterCombo.ItemsSource = filters.Select(LocalizationService.Get).ToArray();
            LibrarySortCriterionCombo.ItemsSource = sorts.Select(LocalizationService.Get).ToArray();
            LibraryStatusFilterCombo.SelectedIndex = filterIndex >= 0 ? filterIndex : filters.Length > 0 ? 0 : -1;
            LibrarySortCriterionCombo.SelectedIndex = sortIndex >= 0 ? sortIndex : sorts.Length > 0 ? 0 : -1;
            UpdateLibraryFilterValueChoices();
            _isUpdatingLibraryFilters = true; // Keep the outer guard while applying the snapshot.
            if (navigation is not null && CurrentLibrarySortKey() != "Genre")
                LibraryFilterValueCombo.SelectedItem =
                    string.Equals(navigation.Sort, CurrentLibrarySortKey(), StringComparison.Ordinal) &&
                    _libraryFilterValues.Contains(navigation.FilterValue) ? navigation.FilterValue : null;
            // A temporary incompatible/hidden choice never changes the globals.
        }
        finally { _isUpdatingLibraryFilters = previousGuard; }
        UpdateSortDirectionControls();
    }
}
