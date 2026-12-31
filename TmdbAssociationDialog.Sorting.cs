using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class TmdbAssociationDialog
{
    private enum ResultSort { Relevance, Title, Year, TmdbRuntime, EnteredDuration, ActualDuration, MatchScore, AssociatedTitle }

    private IReadOnlyList<TmdbMediaSearchResult> _rankedResultRows = [];
    private string _associatedSortTitle = string.Empty;
    private DispatcherTimer? _sortRefresh;
    private bool _sortRefreshPending, _reverseResultSort;

    private ResultSort ActiveResultSort => ResultsSortComboBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
        Enum.TryParse<ResultSort>(tag, out var mode) ? mode : ResultSort.Relevance;

    private static bool DefaultsToDescending(ResultSort mode) =>
        mode is ResultSort.Year or ResultSort.Title or ResultSort.MatchScore or ResultSort.AssociatedTitle;

    private static bool IsCorrespondenceSort(ResultSort mode) => mode is ResultSort.Title or ResultSort.MatchScore or
        ResultSort.AssociatedTitle or ResultSort.EnteredDuration or ResultSort.ActualDuration;

    private bool SortDescending => DefaultsToDescending(ActiveResultSort) != _reverseResultSort;
    private bool SortUsesDurations => ActiveResultSort is ResultSort.TmdbRuntime or ResultSort.EnteredDuration or ResultSort.ActualDuration or ResultSort.MatchScore;

    private void InitializeResultSorting(string referenceTitle)
    {
        _associatedSortTitle = MovieAssociationMatchingService.Key(referenceTitle);
        AutomationProperties.SetName(ResultsSortComboBox, LocalizationService.Get("Trier par"));
        ResultsSortComboBox.SelectionChanged += (_, _) =>
        {
            _reverseResultSort = false;
            ApplyResultSort();
        };
        _sortRefresh = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(220) };
        _sortRefresh.Tick += (_, _) =>
        {
            _sortRefresh.Stop();
            // Do not rearrange a virtualized row underneath a click or
            // discard keyboard focus while the user is choosing a match.
            if (_closed || !_sortRefreshPending || ResultsList.IsMouseOver || ResultsList.IsKeyboardFocusWithin) return;
            _sortRefreshPending = false;
            if (_resultsCriteria is not null && SortUsesDurations)
                PresentResultRows(SortResultRows(_rankedResultRows), resetScroll: false);
        };
        ResultsList.MouseLeave += (_, _) => ResumeDeferredResultSort();
        ResultsList.IsKeyboardFocusWithinChanged += (_, _) => ResumeDeferredResultSort();
        UpdateSortControls();
    }

    private void ResumeDeferredResultSort()
    {
        if (_sortRefreshPending && !ResultsList.IsMouseOver && !ResultsList.IsKeyboardFocusWithin)
            _sortRefresh?.Start();
    }

    private void QueueDurationSort()
    {
        UpdateSortControls();
        if (_closed || !SortUsesDurations || _resultsCriteria is null || _rankedResultRows.Count < 2) return;
        _sortRefreshPending = true;
        _sortRefresh?.Start();
    }

    private void CancelDeferredResultSort()
    {
        _sortRefresh?.Stop();
        _sortRefreshPending = false;
    }

    private void ReverseSort_OnClick(object sender, RoutedEventArgs e)
    {
        if (ActiveResultSort == ResultSort.Relevance) return;
        _reverseResultSort = !_reverseResultSort;
        ApplyResultSort();
    }

    private void ApplyResultSort()
    {
        CancelDeferredResultSort();
        UpdateSortControls();
        if (!_closed && _resultsCriteria is not null)
            PresentResultRows(SortResultRows(_rankedResultRows), resetScroll: false, explicitSort: true);
    }

    private void UpdateSortControls()
    {
        var mode = ActiveResultSort;
        ReverseSortButton.IsEnabled = mode != ResultSort.Relevance;
        var byCorrespondence = IsCorrespondenceSort(mode);
        ReverseSortButton.Content = (byCorrespondence ? _reverseResultSort : SortDescending) ? "↓" : "↑";
        var direction = LocalizationService.Get(byCorrespondence
            ? _reverseResultSort ? "Meilleures correspondances en bas" : "Meilleures correspondances en haut"
            : SortDescending ? "Ordre décroissant" : "Ordre croissant");
        ReverseSortButton.ToolTip = ReverseSortButton.IsEnabled ? LocalizationService.Format("{0} — inverser le tri", direction) : null;
        AutomationProperties.SetName(ReverseSortButton, ReverseSortButton.ToolTip as string ?? direction);
        var hint = mode switch
        {
            ResultSort.Title => "Compare les titres au texte saisi. Les titres qui commencent par ce texte sont prioritaires.",
            ResultSort.TmdbRuntime => "Les durées TMDB inconnues restent à la fin.",
            ResultSort.EnteredDuration when _resultsCriteria?.Duration is null => "Saisissez une durée et lancez la recherche pour comparer les résultats.",
            ResultSort.EnteredDuration => "Écart entre la durée TMDB et la durée saisie. Les valeurs inconnues restent à la fin.",
            ResultSort.ActualDuration when _actualDuration is null => "Aucune durée réelle du fichier n’est disponible pour la comparaison.",
            ResultSort.ActualDuration => "Écart entre la durée TMDB et la durée réelle du fichier. Les valeurs inconnues restent à la fin.",
            ResultSort.MatchScore => "Score de correspondance calculé par Fuze, distinct d’une note TMDB.",
            ResultSort.AssociatedTitle => "Compare les titres au titre associé ou, à défaut, au titre du fichier.",
            _ => null
        };
        var description = hint is null ? string.Empty : LocalizationService.Get(hint);
        ResultsSortComboBox.ToolTip = hint is null ? null : description;
        AutomationProperties.SetHelpText(ResultsSortComboBox, description);
    }

    private static int? CandidateRuntimeForSort(TmdbMediaSearchResult row) =>
        row.MediaType == "movie" ? row.TmdbCandidateRuntime?.Minutes :
        row.RuntimeMinutes is > 0 ? row.RuntimeMinutes : null;

    private IReadOnlyList<TmdbMediaSearchResult> SortResultRows(IReadOnlyList<TmdbMediaSearchResult> rows)
    {
        var mode = ActiveResultSort;
        if (mode == ResultSort.Relevance || rows.Count < 2) return rows;
        var descending = SortDescending;
        var searchTitle = MovieAssociationMatchingService.Key(_resultsCriteria?.Query);
        var actual = _actualDuration?.Seconds / 60d;
        var entered = _resultsCriteria?.Duration;
        static double? Gap(TmdbMediaSearchResult row, double? reference) => reference is > 0 &&
            CandidateRuntimeForSort(row) is int runtime ? Math.Abs(runtime - reference.Value) : null;
        double? Key(TmdbMediaSearchResult row) => mode switch
        {
            ResultSort.Year => row.Year is > 0 ? row.Year : null,
            ResultSort.TmdbRuntime => CandidateRuntimeForSort(row),
            ResultSort.EnteredDuration => Gap(row, entered),
            ResultSort.ActualDuration => Gap(row, actual),
            ResultSort.Title => MovieAssociationMatchingService.TitleProximity(searchTitle, row.Title, row.OriginalTitle),
            ResultSort.MatchScore => row.MovieMatchEvidence?.ScoreForRuntime(row.TmdbCandidateRuntime?.Minutes),
            ResultSort.AssociatedTitle => MovieAssociationMatchingService.TitleProximity(_associatedSortTitle, row.Title, row.OriginalTitle),
            _ => null
        };
        // Null is last in both directions. Stable ties keep the order from
        // the search; ordering the view never modifies matching evidence.
        return rows.Select(row => (Row: row, Key: Key(row)))
            .OrderBy(item => item.Key is null)
            .ThenBy(item => descending ? -item.Key : item.Key)
            .Select(item => item.Row).ToArray();
    }
}
