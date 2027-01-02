using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public sealed class TmdbAssociationRuntimeLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[1] is "movie")
        {
            var text = values[2] switch
            {
                TmdbMovieRuntime { Source: TmdbMovieRuntimeSource.Unavailable } => LocalizationService.Get("Indisponible"),
                TmdbMovieRuntime { Minutes: int official } => MediaRuntimeFormat.Minutes(official, showMinuteUnit: true),
                TmdbMovieRuntime => LocalizationService.Get("Non renseignée"),
                _ => LocalizationService.Get("Chargement…")
            };
            return LocalizationService.Get("Durée TMDB :") + "\n" + text;
        }
        if (values[0] is not int minutes || minutes <= 0) return "—";
        var duration = MediaRuntimeFormat.Minutes(minutes, showMinuteUnit: true);
        return values[1] is "tv" ? LocalizationService.Format("{0} / épisode", duration) : duration;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class TmdbAssociationDialog : Window
{
    private readonly TmdbMetadataService _metadataService;
    private readonly string _filePath;
    private readonly string _language;
    private CancellationTokenSource? _searchCancellation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<TextBlock> _realizedRuntimeLabels = [];
    private readonly HashSet<(string Type, int Id)> _runtimeAttempts = [];
    private readonly Dictionary<(string Type, int Id), int> _seriesCandidateRuntimes = [];
    private CancellationTokenSource? _runtimeLookup;
    private bool _runtimeRateLimited;
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(30);
    private long _searchGeneration;
    private bool _isTmdbSearchRunning, _closed, _automaticSearchStarted;
    private SearchCriteria? _resultsCriteria;
    private readonly int _currentTmdbId;
    private string? _mediaId;
    private MediaDurationProbe.ActualMediaDuration? _actualDuration;
    private bool _durationLoadStarted;
    private bool _durationExplicitlyApplied;
    private readonly int? _initialDurationMinutes;
    private sealed record SearchCriteria(string Query, int? Year, int? Duration, string Type);
    private sealed class SearchTrace(long generation, bool automatic, SearchCriteria criteria)
    {
        internal readonly long Generation = generation;
        internal readonly bool Automatic = automatic;
        internal readonly SearchCriteria Criteria = criteria;
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal string Stage = "PrepareCriteria";
        internal string LastResponse = "NoResponse";
        internal void Progress(string stage, string? response)
        {
            Volatile.Write(ref Stage, stage);
            if (response is not null) Volatile.Write(ref LastResponse, response);
        }
    }

    public TmdbMediaMetadata? Result { get; private set; }
    public TmdbMediaSearchResult? SelectedResult { get; private set; }
    internal bool DoNotAssociate { get; private set; }
    // Draft only. MainWindow applies it to this movie after confirmation,
    // using the existing association journal/worker publication path.
    public int? RequestedRuntimeMinutes { get; private set; }
    // La fenêtre peut être affichée sans modalité afin que Fuse reste
    // utilisable pendant la recherche et le chargement des détails TMDB.
    public bool UseModelessPresentation { get; set; }

    /// <summary>Relaye l’état TMDB à la barre de synchronisation principale.</summary>
    public event Action<string>? StatusChanged;

    public TmdbAssociationDialog(TmdbMetadataService metadataService, string filePath,
        string initialTitle, string? language, string? associatedDisplayName = null,
        TmdbMediaMetadata? initialMetadata = null, string? initialMediaType = null, bool otherFile = false)
    {
        _metadataService = metadataService;
        _filePath = filePath;
        _language = string.IsNullOrWhiteSpace(language) ? "system" : language;
        _initialDurationMinutes = initialMetadata?.RuntimeMinutes;
        InitializeComponent();
        var type = initialMediaType ?? initialMetadata?.MediaType;
        // The old MatchedQuery can have lost a meaningful number or year.
        // A movie search starts from the real filename, not the old TMDB hit.
        var movieInput = string.Equals(type, "movie", StringComparison.OrdinalIgnoreCase)
            ? MovieAssociationMatchingService.Analyze(Path.GetFileNameWithoutExtension(filePath)) : null;
        TitleSearchTextBox.Text = movieInput?.OriginalTitle ?? initialTitle;
        var userEditedYear = initialMetadata?.UserEditedFields.HasFlag(TmdbMediaEditedFields.ReleaseYear) == true
            ? initialMetadata.ReleaseYear : null;
        YearTextBox.Text = movieInput is not null
            ? movieInput.ExplicitYear?.ToString(CultureInfo.InvariantCulture) ?? userEditedYear ?? string.Empty
            : initialMetadata?.ReleaseYear ?? string.Empty;
        DurationTextBox.Text = initialMetadata?.RuntimeMinutes is > 0
            ? initialMetadata.RuntimeMinutes.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        _currentTmdbId = initialMetadata?.SeriesTmdbId is > 0 ? initialMetadata.SeriesTmdbId.Value : initialMetadata?.TmdbId ?? 0;
        if (type is "episode" or "season") type = "tv";
        MediaTypeComboBox.SelectedItem = MediaTypeComboBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, type, StringComparison.OrdinalIgnoreCase))
            ?? MediaTypeComboBox.Items[0];
        // La recherche conserve le titre dans son propre champ. Dans le
        // résumé du média associé, afficher uniquement le nom réel du fichier
        // évite de confondre le titre TMDB avec le fichier local.
        CurrentMediaFileText.Text = string.IsNullOrWhiteSpace(associatedDisplayName)
            ? Path.GetFileName(_filePath)
            : associatedDisplayName.Trim();
        CurrentMediaFileText.ToolTip = _filePath;
        LocalizationService.SetPreserveUserText(CurrentMediaFileText, true);
        LocalizationService.ApplyToWindow(this);
        var associatedTitle = _currentTmdbId > 0 && !string.IsNullOrWhiteSpace(initialMetadata?.DisplayTitle)
            ? EpisodeTitleResolver.SeriesTitle(initialMetadata.DisplayTitle)
            : movieInput?.Title ?? associatedDisplayName ?? initialTitle;
        InitializeResultSorting(associatedTitle);
        TitleSearchTextBox.TextChanged += SearchCriteria_OnChanged;
        YearTextBox.TextChanged += SearchCriteria_OnChanged;
        DurationTextBox.TextChanged += SearchCriteria_OnChanged;
        MediaTypeComboBox.SelectionChanged += SearchCriteria_OnChanged;
        InitializeOtherPicker(otherFile);
    }

    private async void Window_OnLoaded(object sender, RoutedEventArgs e)
    {
        TitleSearchTextBox.Focus();
        TitleSearchTextBox.SelectAll();
        if (!_durationLoadStarted)
        {
            _durationLoadStarted = true;
            _ = LoadActualDurationAsync();
        }
        if (_automaticSearchStarted) return;
        _automaticSearchStarted = true;
        var generation = _searchGeneration;
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (!_closed && generation == _searchGeneration) await SearchAsync(automatic: true);
    }

    private async void SearchButton_OnClick(object sender, RoutedEventArgs e) =>
        await SearchAsync();

    private async Task LoadActualDurationAsync()
    {
        if (_closed) return;
        _actualDuration = null;
        QueueDurationSort();
        UseActualDurationButton.IsEnabled = false;
        ActualDurationText.Text = LocalizationService.Get("Durée réelle : détection…");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var duration = await BackgroundTaskScheduler.Shared.ScheduleAsync("media.association-duration",
                BackgroundWorkPriority.Visible, BackgroundResource.Disk,
                token => MediaDurationProbe.GetActualDurationAsync(_filePath, token),
                cancellationToken: deadline.Token).WaitAsync(deadline.Token);
            if (_closed) return;
            if (deadline.IsCancellationRequested) { ShowDurationUnavailable(); return; }
            var minutes = duration is null ? null : MediaRuntimeFormat.RoundedMinutes(duration.Seconds);
            if (minutes is null) { ShowDurationUnavailable(); return; }
            _actualDuration = duration;
            ActualDurationText.Text = LocalizationService.Format("Durée réelle : {0}", MediaRuntimeFormat.Minutes(minutes));
            UseActualDurationButton.IsEnabled = true;
            QueueDurationSort();
        }
        catch (OperationCanceledException) { if (!_closed) ShowDurationUnavailable(); }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("ASSOCIATION_ACTUAL_DURATION_FAILED", $"path={_filePath} {error}");
            if (!_closed) ShowDurationUnavailable();
        }
    }

    private void ShowDurationUnavailable()
    {
        _actualDuration = null;
        ActualDurationText.Text = LocalizationService.Get("Durée réelle indisponible");
        UseActualDurationButton.IsEnabled = false;
        QueueDurationSort();
    }

    private async void UseActualDuration_OnClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _actualDuration is not { } duration || !UseActualDurationButton.IsEnabled) return;
        UseActualDurationButton.IsEnabled = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        try
        {
            // A file can be replaced while this editor stays open. Revalidate
            // its identity off the dispatcher, never inject an obsolete value.
            var current = await BackgroundTaskScheduler.Shared.Schedule("media.duration-current",
                BackgroundWorkPriority.Visible, BackgroundResource.Disk, _ => MediaDurationProbe.IsCurrent(duration),
                cancellationToken: token).WaitAsync(token);
            if (_closed) return;
            if (!current) { await LoadActualDurationAsync(); return; }
            if (MediaRuntimeFormat.RoundedMinutes(duration.Seconds) is not { } minutes) { ShowDurationUnavailable(); return; }
            _durationExplicitlyApplied = true;
            if (CaptureCriteria().Duration == minutes) return;
            DurationTextBox.SetCurrentValue(TextBox.TextProperty, minutes.ToString(CultureInfo.InvariantCulture));
            DurationTextBox.Focus();
            DurationTextBox.SelectAll();
        }
        catch (OperationCanceledException) { if (!_closed) ShowDurationUnavailable(); }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("ASSOCIATION_ACTUAL_DURATION_APPLY_FAILED", $"path={_filePath} {error}");
            if (!_closed) ShowDurationUnavailable();
        }
        finally { if (!_closed) UseActualDurationButton.IsEnabled = _actualDuration is not null; }
    }

    private async void SearchTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await SearchAsync();
    }

    private SearchCriteria CaptureCriteria()
    {
        int? year = int.TryParse(YearTextBox.Text.Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var parsedYear) && parsedYear > 0
            ? parsedYear : null;
        int? duration = int.TryParse(DurationTextBox.Text.Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var parsedDuration) && parsedDuration > 0
            ? parsedDuration : null;
        return new(TitleSearchTextBox.Text.Trim(), year, duration,
            (MediaTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty);
    }

    private void SearchCriteria_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        InvalidateSearch();
        SetStatus(LocalizationService.Get("Critères modifiés. Cliquez sur Rechercher."));
    }

    private void InvalidateSearch()
    {
        ++_searchGeneration;
        var previous = _searchCancellation;
        _searchCancellation = null;
        previous?.Cancel(); // The owning request disposes its own CTS in finally.
        _resultsCriteria = null;
        _rankedResultRows = [];
        CancelDeferredResultSort();
        UpdateSortControls();
        _runtimeLookup?.Cancel();
        _runtimeAttempts.Clear();
        _runtimeRateLimited = false;
        SelectedResult = null;
        ResultsList.SelectedItem = null;
        ResultsList.ItemsSource = null;
        SetSearchBusy(false);
    }

    private async Task SearchAsync(bool automatic = false)
    {
        if (_closed) return;
        var criteria = CaptureCriteria();
        InvalidateSearch();
        if (criteria.Query.Length == 0)
        {
            SetStatus(LocalizationService.Get("Entrez un titre à rechercher."));
            return;
        }
        var trace = new SearchTrace(_searchGeneration, automatic, criteria);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cancellation.CancelAfter(SearchTimeout);
        _searchCancellation = cancellation;
        var token = cancellation.Token;
        var durationHint = _durationExplicitlyApplied || criteria.Duration != _initialDurationMinutes
            ? criteria.Duration : null;
        bool IsCurrent() => !_closed && trace.Generation == _searchGeneration;
        try
        {
            SetSearchBusy(true);
            SetStatus(LocalizationService.Get("Recherche TMDB en cours…"));
            TraceSearch("TmdbAssociationSearchBegin", trace, token);
            // The deadline includes scheduler admission, all title/language
            // variants, runtime filtering and parsing, not only one HTTP call.
            // WaitAsync also releases the editor if a downstream call ignores CT.
            var work = Task.Run(async () =>
            {
                _ = ResolveDiagnosticIdentityAsync(token);
                if (criteria.Type is "movie" or "")
                {
                    var movieWork = _metadataService.SearchMovieAssociationAsync(_filePath, criteria.Query,
                        criteria.Year, durationHint, _language, rows =>
                        {
                            PrepareRows(rows);
                            _ = Dispatcher.InvokeAsync(() =>
                            {
                                if (!IsCurrent() || !_isTmdbSearchRunning || token.IsCancellationRequested) return;
                                PublishRows(rows, criteria, resetScroll: _resultsCriteria is null);
                                SetStatus(LocalizationService.Get("Premiers résultats — vérification des correspondances…"));
                            }, DispatcherPriority.Normal, token);
                        }, trace.Progress, token);
                    if (criteria.Type == "movie")
                    {
                        var movies = await movieWork.ConfigureAwait(false);
                        PrepareRows(movies.Results);
                        return (Rows: movies.Results, movies.Complete);
                    }
                    // "Tous": keep the legacy series queries, in their
                    // original order, alongside the film-only ranking.
                    var tvWork = GatherSearchResultsAsync(criteria, trace, token, seriesOnly: true);
                    await Task.WhenAll(movieWork, tvWork).ConfigureAwait(false);
                    var mixedMovies = await movieWork.ConfigureAwait(false);
                    PrepareRows(mixedMovies.Results);
                    return (Rows: (IReadOnlyList<TmdbMediaSearchResult>)[.. mixedMovies.Results, .. await tvWork.ConfigureAwait(false)],
                        mixedMovies.Complete);
                }
                return (Rows: (IReadOnlyList<TmdbMediaSearchResult>)await GatherSearchResultsAsync(criteria, trace, token)
                    .ConfigureAwait(false), Complete: true);
            }, token);
            _ = work.ContinueWith(fault => UiPerformanceTrace.Event("TMDB_ASSOCIATION_SEARCH_LATE_FAILURE",
                $"request={trace.Generation} {fault.Exception}"), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var (results, complete) = await work.WaitAsync(token);
            if (!IsCurrent()) return;
            trace.Progress("RenderResults", null);
            PublishRows(results, criteria, resetScroll: _resultsCriteria is null);
            SetStatus(!complete
                ? LocalizationService.Get("Recherche TMDB partielle. Vous pouvez réessayer.")
                : results.Count == 0
                ? LocalizationService.Get("Aucun résultat trouvé")
                : LocalizationService.Format("{0} résultat(s) trouvé(s).", results.Count));
            trace.Progress("Completed", null);
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrent()) return;
            TraceSearch(token.IsCancellationRequested ? "TmdbAssociationSearchStall" : "TMDB_ASSOCIATION_SEARCH_CANCELLED",
                trace, token, token.IsCancellationRequested ? "OverallSearchDeadline" : "RemoteOperationCancelled");
            SetStatus(LocalizationService.Get(_resultsCriteria == criteria
                ? "Recherche TMDB partielle. Vous pouvez réessayer."
                : "La recherche TMDB n’a pas pu être complétée. Réessayez."));
        }
        catch (TmdbNotConfiguredException error)
        {
            TraceSearch("TMDB_ASSOCIATION_SEARCH_FAILED", trace, token, error.ToString());
            if (IsCurrent()) SetStatus(LocalizationService.Get("Ajoutez votre jeton TMDB avant de rechercher une association."));
        }
        catch (Exception error)
        {
            TraceSearch("TMDB_ASSOCIATION_SEARCH_FAILED", trace, token, error.ToString());
            if (IsCurrent()) SetStatus(LocalizationService.Get(_resultsCriteria == criteria
                ? "Recherche TMDB partielle. Vous pouvez réessayer."
                : "La recherche TMDB n’a pas pu être complétée. Réessayez."));
        }
        finally
        {
            // Unconditional for the owning generation, including timeout and
            // cancellation. An obsolete request cannot reset a newer search.
            if (IsCurrent())
            {
                _searchCancellation = null;
                SetSearchBusy(false);
            }
            TraceSearch("TmdbAssociationSearchEnd", trace, token);
        }
    }

    private async Task<List<TmdbMediaSearchResult>> GatherSearchResultsAsync(SearchCriteria criteria,
        SearchTrace trace, CancellationToken token, bool seriesOnly = false)
    {
        // Keep the existing full-title/variant matching order. Only the request
        // lifecycle and presentation are different; no poster is awaited here.
        var results = new List<TmdbMediaSearchResult>();
        var seenResults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var searchQuery in BuildSearchQueries(criteria.Query))
        {
            token.ThrowIfCancellationRequested();
            var batch = await _metadataService.SearchMediaAsync(searchQuery, criteria.Year, criteria.Type,
                _language, criteria.Duration, token, trace.Progress, seriesOnly).ConfigureAwait(false);
            foreach (var result in batch)
            {
                var key = $"{result.MediaType}:{result.TmdbId}";
                if (result.TmdbId > 0 && seenResults.Add(key)) results.Add(result);
            }
        }

        trace.Progress("BuildResults", null);
        PrepareRows(results);
        token.ThrowIfCancellationRequested();
        return results;
    }

    private static void PrepareRows(IEnumerable<TmdbMediaSearchResult> results)
    {
        foreach (var result in results)
        {
            result.TypeLabel = string.Equals(result.MediaType, "tv", StringComparison.OrdinalIgnoreCase)
                ? LocalizationService.Get("Série") : LocalizationService.Get("Film");
            result.PosterUrl = string.IsNullOrWhiteSpace(result.PosterPath)
                ? null : $"https://image.tmdb.org/t/p/w342{result.PosterPath}";
            UpdateMatchExplanation(result);
        }
    }

    private static void UpdateMatchExplanation(TmdbMediaSearchResult result)
    {
        if (result.MovieMatchEvidence is not { } evidence) return;
        var reasons = new List<string>();
        if (evidence.MatchedTitle is { } title)
        {
            var label = evidence.TitleMatch switch
            {
                "Exact" or "NumberedTitle" => "Titre reconnu : {0}",
                "WithoutNumber" => "Titre reconnu sans le numéro : {0}",
                "NearTitle" or "FinalSVariant" or "SingleLetterVariant" => "Titre proche : {0}",
                _ => null
            };
            if (label is not null) reasons.Add(LocalizationService.Format(label, title));
        }
        if (reasons.Count == 0 && evidence.TitleMatch is not "Collection")
            reasons.Add(LocalizationService.Get("Titre à confirmer"));
        if (evidence.YearMatches) reasons.Add(LocalizationService.Get("Année correspondante"));
        if (evidence.YearConflict) reasons.Add(LocalizationService.Get("Année différente"));
        if (evidence.RuntimeDifference(result.TmdbCandidateRuntime?.Minutes) is { } delta)
            reasons.Add(LocalizationService.Format(evidence.UsesActualDuration
                ? "Écart avec la durée réelle : {0:0.#} min" : "Écart avec la durée saisie : {0:0.#} min", delta));
        if (!string.IsNullOrWhiteSpace(evidence.Collection))
            reasons.Add(LocalizationService.Format("Collection TMDB : {0}", evidence.Collection));
        if (evidence.Number is { } number)
            reasons.Add(evidence.NumberConfirmed
                ? LocalizationService.Format("Numéro {0} reconnu dans le titre", number)
                : LocalizationService.Format("Numéro local {0} : indice de suite", number));
        if (evidence.ReleasePosition is { } position)
            reasons.Add(LocalizationService.Format("Position par date de sortie : {0}", position));
        if (evidence.NumberConflict) reasons.Add(LocalizationService.Get("Numéro de suite à vérifier"));
        result.MatchExplanation = string.Join(" · ", reasons);
    }

    private void PublishRows(IReadOnlyList<TmdbMediaSearchResult> rows, SearchCriteria criteria, bool resetScroll)
    {
        foreach (var row in rows)
        {
            if (row.MediaType == "movie")
            {
                if (row.TmdbCandidateRuntime is { } movieRuntime) TraceCandidateRuntime(row, movieRuntime);
                continue;
            }
            var key = (row.MediaType, row.TmdbId);
            if (row.RuntimeMinutes is > 0 and var minutes) _seriesCandidateRuntimes[key] = minutes;
            else if (_seriesCandidateRuntimes.TryGetValue(key, out var cached)) row.RuntimeMinutes = cached;
        }
        _resultsCriteria = criteria;
        _rankedResultRows = rows;
        CancelDeferredResultSort();
        UpdateSortControls();
        if (ActiveResultSort == ResultSort.Relevance && ResultsList.SelectedItem is TmdbMediaSearchResult &&
            !resetScroll && ResultsList.ItemsSource is IEnumerable<TmdbMediaSearchResult> previous)
        {
            // Once the user starts choosing, preserve their order and identity
            // rather than moving a different candidate under their pointer.
            var positions = previous.Select((row, index) => (Key: (row.MediaType, row.TmdbId), index))
                .ToDictionary(static row => row.Key, static row => row.index);
            rows = rows.OrderBy(row => positions.GetValueOrDefault((row.MediaType, row.TmdbId), int.MaxValue)).ToArray();
        }
        else rows = SortResultRows(rows);
        PresentResultRows(rows, resetScroll);
    }

    private void PresentResultRows(IReadOnlyList<TmdbMediaSearchResult> rows, bool resetScroll, bool explicitSort = false)
    {
        var selected = ResultsList.SelectedItem as TmdbMediaSearchResult;
        var scroll = FindScrollViewer(ResultsList);
        var offset = scroll?.VerticalOffset;
        if (ResultsList.ItemsSource is not IEnumerable<TmdbMediaSearchResult> current || !current.SequenceEqual(rows))
        {
            var retained = selected is null ? null : rows.FirstOrDefault(row =>
                row.TmdbId == selected.TmdbId && row.MediaType == selected.MediaType);
            // A background duration sort briefly clears the selection. Keep the
            // exact episode when the same TMDB series is still selected.
            _restoringOtherSelection = retained?.MediaType == "tv";
            try
            {
                ResultsList.ItemsSource = rows;
                ResultsList.SelectedItem = retained;
            }
            finally { _restoringOtherSelection = false; }
        }
        ResultsList.IsEnabled = true;
        AssociateButton.IsEnabled = CanAssociate;
        if (explicitSort && ResultsList.SelectedItem is { } selectedRow) ResultsList.ScrollIntoView(selectedRow);
        else if (resetScroll || explicitSort) ResetResultsScrollPosition();
        else if (offset is { } currentOffset) scroll?.ScrollToVerticalOffset(currentOffset);
    }

    private void TraceSearch(string name, SearchTrace trace, CancellationToken token, string? error = null) =>
        UiPerformanceTrace.Event(name, $"media={_mediaId ?? "unresolved"} path={_filePath} current_tmdb={_currentTmdbId} " +
            $"request={trace.Generation} automatic={trace.Automatic} type={trace.Criteria.Type} title={trace.Criteria.Query} " +
            $"year={trace.Criteria.Year} duration_minutes={trace.Criteria.Duration} stage={Volatile.Read(ref trace.Stage)} " +
            $"elapsed_ms={trace.Clock.ElapsedMilliseconds} cancellation={token.IsCancellationRequested} " +
            $"last_response={Volatile.Read(ref trace.LastResponse)} {error}");

    private void CancelSearch_OnClick(object sender, RoutedEventArgs e)
    {
        InvalidateSearch();
        SetStatus(LocalizationService.Get("Recherche annulée. Vous pouvez réessayer."));
    }

    private void Poster_OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_closed) { e.Handled = true; return; }
        if (sender is Image image) image.SetCurrentValue(Image.SourceProperty, null);
        UiPerformanceTrace.Event("TMDB_ASSOCIATION_POSTER_FAILED", e.ErrorException?.ToString());
        e.Handled = true;
    }

    private async Task ResolveDiagnosticIdentityAsync(CancellationToken token)
    {
        if (_mediaId is not null) return;
        try
        {
            var id = await BackgroundTaskScheduler.Shared.Schedule("tmdb.association-identity",
                BackgroundWorkPriority.Visible, BackgroundResource.Sql,
                _ => FuzeOperationJournal.MediaIdForPath(_filePath), cancellationToken: token).ConfigureAwait(false);
            if (!token.IsCancellationRequested) Interlocked.CompareExchange(ref _mediaId, id, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { UiPerformanceTrace.Event("TMDB_ASSOCIATION_IDENTITY_CANCELLED", _filePath); }
        catch (Exception error)
        { UiPerformanceTrace.Event("TMDB_ASSOCIATION_IDENTITY_FAILED", $"path={_filePath} {error}"); }
    }

    private void ResetResultsScrollPosition()
    {
        FindScrollViewer(ResultsList)?.ScrollToTop();
        var generation = _searchGeneration;

        // Le ListBox peut recréer son présentateur après l'affectation de la
        // source. Répéter l'opération après la mesure garantit que chaque
        // nouvelle recherche commence réellement au premier résultat, même si
        // la recherche précédente était restée scrollée plus bas.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (IsVisible && generation == _searchGeneration)
                FindScrollViewer(ResultsList)?.ScrollToTop();
        }));
    }

    private static IReadOnlyList<string> BuildSearchQueries(string query)
    {
        var normalized = string.Join(' ', query.Split(
            [' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length == 0)
            return [];

        var queries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value)
        {
            var candidate = value?.Trim(' ', ':', '-', '–', '—');
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                queries.Add(candidate);
        }

        Add(normalized);

        // TMDB indexe souvent les acronymes sans ponctuation. Ajouter une
        // variante compacte pour des dossiers comme « S.W.A.T. » afin que la
        // recherche ne dépende pas de la façon dont le titre a été écrit
        // localement (la variante originale reste prioritaire).
        if (System.Text.RegularExpressions.Regex.IsMatch(
                normalized, @"^[\p{L}](?:[.\s]+[\p{L}]){2,}[.]?$"))
        {
            Add(System.Text.RegularExpressions.Regex.Replace(normalized,
                @"[.\s]+", string.Empty));
        }

        // Les séparateurs de sous-titre sont une source fréquente de titres
        // trop ciblés (« titre : sous-titre » ou « titre - sous-titre »).
        foreach (var separator in new[] { ':', '–', '—' })
        {
            var index = normalized.IndexOf(separator);
            if (index > 0 && index < normalized.Length - 1)
            {
                Add(normalized[..index]);
                Add(normalized[(index + 1)..]);
            }
        }

        // Élargir les titres composés sans casser les mots (« Ant-Man »).
        foreach (var connector in new[] { " et ", " and ", " avec ", " with ", " & " })
        {
            var index = normalized.IndexOf(connector, StringComparison.OrdinalIgnoreCase);
            if (index <= 0 || index >= normalized.Length - connector.Length)
                continue;

            Add(normalized[..index]);
            var suffix = normalized[(index + connector.Length)..];
            Add(suffix);
            Add(RemoveLeadingArticle(suffix));
        }

        return queries;
    }

    private static string RemoveLeadingArticle(string value)
    {
        var articles = new[] { "le ", "la ", "les ", "l'", "the ", "a ", "an ",
            "un ", "une ", "des ", "du " };
        foreach (var article in articles)
        {
            if (value.StartsWith(article, StringComparison.OrdinalIgnoreCase) &&
                value.Length > article.Length)
                return value[article.Length..].Trim();
        }

        return value;
    }

    private async void AssociateButton_OnClick(object sender, RoutedEventArgs e) =>
        await AssociateSelectedAsync();

    private async void ResultsList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is TmdbMediaSearchResult { MediaType: "tv" })
        {
            OtherSeason.Focus();
            OtherSeason.IsDropDownOpen = true;
            return;
        }
        await AssociateSelectedAsync();
    }

    private Task AssociateSelectedAsync()
    {
        if (!CanAssociate || ResultsList.SelectedItem is not TmdbMediaSearchResult selected)
            return Task.CompletedTask;

        // Le chargement détaillé est effectué par MainWindow après la
        // fermeture de cette recherche. Cela laisse l'interface principale
        // réactive et permet d'afficher la progression dans son en-tête.
        if (selected.MediaType == "tv" && OtherSeason.SelectedItem is OtherChoice { Id: > 0 } season)
        {
            if (OtherEpisode.SelectedItem is not OtherChoice { Match: { Type: "episode" } match } episode ||
                match.SeriesId != selected.TmdbId || match.Season != season.Number ||
                match.Episode != episode.Number || match.Id != episode.Id) return Task.CompletedTask;
            OtherSelection = string.IsNullOrWhiteSpace(match.Subtitle) ? match with { Subtitle = episode.Label } : match;
        }
        else if (_otherFile)
            OtherSelection = new OtherSeasonMatch(selected.MediaType, selected.TmdbId,
                selected.MediaType == "tv" ? selected.TmdbId : null, null, null, selected.Title,
                "", selected.Overview, null, "", selected.RuntimeMinutes, selected.PosterPath);
        SelectedResult = selected;
        RequestedRuntimeMinutes = selected.MediaType == "movie" && CaptureCriteria().Duration is > 0 and var minutes &&
            (_durationExplicitlyApplied || minutes != _initialDurationMinutes) ? minutes : null;
        CloseAssociationDialog(accepted: true);
        return Task.CompletedTask;
    }

    private void ResultsList_OnSelectionChanged(object sender,
        SelectionChangedEventArgs e)
    {
        if (!_restoringOtherSelection && OtherPicker is not null) UpdateOtherSeries();
        AssociateButton.IsEnabled = CanAssociate;
    }

    private bool CanAssociate => !_closed && _resultsCriteria is not null && _resultsCriteria == CaptureCriteria() &&
        ResultsList.SelectedItem is TmdbMediaSearchResult selected && (!_isTmdbSearchRunning || selected.MediaType == "movie") &&
        (selected.MediaType != "tv" || OtherSeason.SelectedItem is OtherChoice { Id: 0 } ||
            (OtherSeason.SelectedItem is OtherChoice { Id: > 0 } season &&
             OtherEpisode.SelectedItem is OtherChoice { Match: { Type: "episode" } match } &&
             match.SeriesId == selected.TmdbId && match.Season == season.Number));

    /// <summary>
    /// Limite la liste à un seul élément par cran de roulette. Le comportement
    /// WPF par défaut avance de plusieurs lignes à la fois, ce qui faisait
    /// sauter directement des premiers résultats aux derniers lorsque la
    /// fenêtre n'affichait que trois résultats.
    /// </summary>
    private void ResultsList_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = FindScrollViewer(ResultsList);
        if (scrollViewer is null || scrollViewer.ScrollableHeight <= 0)
            return;

        if (e.Delta > 0)
            scrollViewer.LineUp();
        else if (e.Delta < 0)
            scrollViewer.LineDown();

        e.Handled = true;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer scrollViewer)
            return scrollViewer;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var result = FindScrollViewer(VisualTreeHelper.GetChild(root, index));
            if (result is not null)
                return result;
        }

        return null;
    }

    private void SetSearchBusy(bool busy)
    {
        _isTmdbSearchRunning = busy;
        ResultsList.IsEnabled = !busy;
        CancelSearchButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        AssociateButton.IsEnabled = CanAssociate;
        if (!busy) QueueCandidateRuntimes();
    }

    private void ResultRuntime_OnLoaded(object sender, RoutedEventArgs e)
    {
        _realizedRuntimeLabels.Add((TextBlock)sender);
        QueueCandidateRuntimes();
    }

    private void ResultRuntime_OnUnloaded(object sender, RoutedEventArgs e) =>
        _realizedRuntimeLabels.Remove((TextBlock)sender);

    private void ResultRuntime_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        QueueCandidateRuntimes();

    private void QueueCandidateRuntimes()
    {
        if (_closed || _isTmdbSearchRunning || _resultsCriteria is null || _runtimeLookup is not null) return;
        if (!_runtimeRateLimited) _ = FillCandidateRuntimesAsync();
        else foreach (var row in RealizedCandidates().Where(row => row.MediaType == "movie" && row.TmdbCandidateRuntime is null))
            ApplyMovieRuntime(row, new(row.TmdbId, null, TmdbMovieRuntimeSource.Unavailable));
    }

    private IEnumerable<TmdbMediaSearchResult> RealizedCandidates() => _realizedRuntimeLabels
        .Select(label => label.DataContext).OfType<TmdbMediaSearchResult>().Distinct()
        .Where(row => row.TmdbId > 0 && ResultsList.Items.Contains(row));

    private void ApplyMovieRuntime(TmdbMediaSearchResult row, TmdbMovieRuntime runtime)
    {
        var previous = row.TmdbCandidateRuntime?.Minutes;
        if (!row.SetTmdbCandidateRuntime(runtime)) return;
        TraceCandidateRuntime(row, runtime);
        if (previous != runtime.Minutes)
        {
            UpdateMatchExplanation(row);
            QueueDurationSort();
        }
    }

    private void TraceCandidateRuntime(TmdbMediaSearchResult row, TmdbMovieRuntime runtime)
    {
        var localMinutes = _actualDuration is { } actual ? actual.Seconds / 60d : (double?)null;
        var inputMinutes = CaptureCriteria().Duration;
        var custom = _durationExplicitlyApplied || inputMinutes != _initialDurationMinutes ? inputMinutes : null;
        var raw = runtime.Source == TmdbMovieRuntimeSource.Unavailable ? (int?)null : runtime.RawMinutes;
        UiPerformanceTrace.Event("TMDB_ASSOCIATION_CANDIDATE_RUNTIME",
            $"request={_searchGeneration} title={row.Title} year={row.Year} tmdb_id={runtime.MovieId} " +
            $"tmdb_runtime_raw={raw} local_minutes={localMinutes:F2} stored_minutes={_initialDurationMinutes} " +
            $"custom_minutes={custom} candidate_display_minutes={runtime.Minutes} " +
            $"runtime_source={(runtime.Source == TmdbMovieRuntimeSource.Unavailable ? "Unknown" : "TMDB")} lookup={runtime.Source} " +
            $"cache_key=movie:{runtime.MovieId}:{TmdbMetadataService.AssociationMovieRuntimeLanguage}");
    }

    private async Task FillCandidateRuntimesAsync()
    {
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var generation = _searchGeneration;
        _runtimeLookup = lookup;
        bool IsCurrent(TmdbMediaSearchResult row) => !_closed && !lookup.IsCancellationRequested &&
            generation == _searchGeneration && ResultsList.Items.Contains(row);
        try
        {
            // Let the virtualized list finish rebinding after a result batch or scroll.
            await Dispatcher.Yield(DispatcherPriority.Background);
            while (!lookup.IsCancellationRequested && !_isTmdbSearchRunning && _resultsCriteria is not null)
            {
                var row = RealizedCandidates().OrderByDescending(result => ReferenceEquals(result, ResultsList.SelectedItem))
                    .FirstOrDefault(result =>
                        (result.MediaType == "movie" ? result.TmdbCandidateRuntime is null : result.RuntimeMinutes is null) &&
                        !_runtimeAttempts.Contains((result.MediaType, result.TmdbId)));
                if (row is null) break;
                var key = (row.MediaType, row.TmdbId);
                _runtimeAttempts.Add(key);
                if (row.MediaType != "movie" && _seriesCandidateRuntimes.TryGetValue(key, out var cached))
                {
                    row.RuntimeMinutes = cached;
                    QueueDurationSort();
                    continue;
                }

                // One extra lookup at a time, only for realized rows. A slow or
                // unavailable runtime must never hold the search or selection.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(6));
                try
                {
                    if (row.MediaType == "movie")
                    {
                        var runtime = await _metadataService.GetAssociationMovieRuntimeAsync(row.TmdbId, deadline.Token);
                        if (IsCurrent(row)) ApplyMovieRuntime(row, runtime);
                    }
                    else
                    {
                        var minutes = await _metadataService.GetAssociationCandidateRuntimeAsync(row, _language, deadline.Token);
                        if (IsCurrent(row) && minutes is > 0)
                        {
                            _seriesCandidateRuntimes[key] = minutes.Value;
                            row.RuntimeMinutes = minutes;
                            QueueDurationSort();
                        }
                    }
                }
                catch (Exception error)
                {
                    if (!IsCurrent(row)) break;
                    if (row.MediaType == "movie") ApplyMovieRuntime(row, new(row.TmdbId, null, TmdbMovieRuntimeSource.Unavailable));
                    UiPerformanceTrace.Event("TMDB_ASSOCIATION_RUNTIME_UNAVAILABLE",
                        $"tmdb={row.TmdbId} type={row.MediaType} error={error.GetType().Name}");
                    if (error is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                    {
                        if (!lookup.IsCancellationRequested) _runtimeRateLimited = true;
                        break;
                    }
                }
            }
        }
        finally
        {
            _runtimeLookup = null;
            if (lookup.IsCancellationRequested || _runtimeRateLimited) QueueCandidateRuntimes();
        }
    }

    private void SetStatus(string status)
    {
        StatusText.Text = status;
        if (_closed || StatusChanged is null) return;
        foreach (Action<string> handler in StatusChanged.GetInvocationList())
            try { handler(status); }
            catch (Exception error) { UiPerformanceTrace.Event("TMDB_ASSOCIATION_STATUS_HANDLER_FAILED", error.ToString()); }
    }

    internal void CancelPendingSearch()
    {
        if (_closed) return;
        _automaticSearchStarted = true;
        InvalidateSearch();
        SetStatus(LocalizationService.Get("Recherche annulée. Vous pouvez réessayer."));
    }

    private void DoNotAssociate_OnClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        DoNotAssociate = true;
        CloseAssociationDialog(accepted: true);
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) =>
        CloseAssociationDialog(accepted: false);

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !ResultsSortComboBox.IsDropDownOpen &&
            !OtherSeason.IsDropDownOpen && !OtherEpisode.IsDropDownOpen)
        {
            CloseAssociationDialog(accepted: false);
            e.Handled = true;
        }
    }

    private void CloseAssociationDialog(bool accepted)
    {
        if (UseModelessPresentation)
        {
            if (!accepted)
                SelectedResult = null;
            Close();
            return;
        }

        DialogResult = accepted;
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        ++_searchGeneration;
        _isTmdbSearchRunning = false;
        _searchCancellation?.Cancel();
        _searchCancellation = null;
        _lifetime.Cancel();
        CancelDeferredResultSort();
        _realizedRuntimeLabels.Clear();
        _lifetime.Dispose();
        base.OnClosed(e);
    }
}
