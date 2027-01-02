using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private readonly LocalAvailabilityService _localAvailability =
        LocalAvailabilityService.Shared;
    private CancellationTokenSource? _localLibraryAvailabilityCancellation;
    private int _localMediaAvailabilityGeneration;
    private CancellationTokenSource? _localMediaAvailabilityCancellation;
    private bool _isLocalMediaValidationRunning;
    private string? _availabilityRenderedMediaLanguage;
    private string? _availabilityRenderedMediaLibrary;
    private int _localPersonAvailabilityGeneration;
    private int _localLibraryAvailabilityGeneration;
    private int _localAvailabilityRefreshQueued;
    private int _localDialogAvailabilityGeneration;
    private string? _libraryPersonDisplayedPortraitPath;
    private int _personPortraitAssetDirty;
    private bool _localCompletionRunning;
    private bool _libraryAvailabilityRunning;
    private bool _libraryAvailabilityDirty;
    private bool _summaryRefreshScheduled;
    private long _summaryRefreshDue;
    private MediaLibraryData? _availabilityScheduledLibrary;
    private MediaLibraryData? _availabilityRenderedLibrary;
    private string? _availabilityRenderedMediaPath;
    private int _availabilityRenderedPersonId;
    private LocalAvailabilityDialog? _localAvailabilityDetailsDialog;
    private TextBlock? _localAvailabilityDetailsSource;
    private string? _localAvailabilityDetailsMediaPath;
    private int _localAvailabilityDetailsPersonId;
    private LocalDataCompletionService? _localDataCompletion;
    private LocalDataCompletionService LocalDataCompletion => _localDataCompletion ??=
        new(_tmdbMetadataService, _localAvailability, _backgroundTaskScheduler)
        {
            BeginAssociationWork = () => _healthCenterService.DeferAnalysisForAssociation()
        };

    private void InitializeLocalAvailability()
    {
        _localAvailability.ValidationProgress += LocalValidation_OnProgress;
        _localAvailability.Changed += LocalAvailability_OnChanged;
        _localAvailability.CacheFileChanged += LocalAvailability_OnCacheFileChanged;
        Closed += (_, _) =>
        {
            _localAvailability.ValidationProgress -= LocalValidation_OnProgress;
            _localAvailability.Changed -= LocalAvailability_OnChanged;
            _localAvailability.CacheFileChanged -= LocalAvailability_OnCacheFileChanged;
            _localLibraryAvailabilityCancellation?.Cancel();
            _localMediaAvailabilityCancellation?.Cancel();
            _localDataCompletion?.Stop();
        };
        LibraryDetailLocalAvailabilityText.MouseLeftButtonUp +=
            LocalAvailability_OnClick;
        LibraryPersonLocalAvailabilityText.MouseLeftButtonUp +=
            LocalAvailability_OnClick;
    }

    private void LocalValidation_OnProgress(LocalDataValidationView view, bool checking)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_isClosing || _selectedMediaLibrary is not { } library ||
                LibraryIndexStore.GetLibraryKey(library) != view.LibraryKey ||
                TmdbPersonStore.NormalizeLanguage(TmdbMetadataService.ResolveLanguage(library.Language)) != view.Language) return;
            ApplyLocalValidationView(view, checking);
        }));
    }

    private void ApplyLocalValidationView(LocalDataValidationView view, bool checking)
    {
        LibraryLocalAvailabilityText.Text = checking
            ? LocalizationService.FormatKey("Library.Availability.CheckingSummary", view.Summary.Label)
            : view.Summary.Label;
        LibraryLocalAvailabilityText.ToolTip = view.Summary.Details +
            "\n" + LocalizationService.FormatKey("Library.Availability.LastChecked", view.CheckedUtc.ToLocalTime()) +
            (view.LastError is null ? "" : "\n" + view.LastError);
        ApplyLocalCompletionButtonState(view.Summary);
    }

    private void ApplyLocalCompletionButtonState(LibraryAvailabilitySummary? summary)
    {
        // Use the same verified checkpoint as the counter/health findings.
        // Checking alone must not reveal a button for a previously complete library.
        var hasCompletionWork = summary is { Incomplete: > 0 };
        LibraryCompleteLocalDataButton.Visibility = hasCompletionWork
            ? Visibility.Visible : Visibility.Collapsed;
        LibraryCompleteLocalDataButton.IsEnabled = hasCompletionWork && !_localCompletionRunning;
    }

    private void LocalAvailability_OnCacheFileChanged(string path)
    {
        if (_artworkCache.Invalidate(path)) Interlocked.Exchange(ref _personPortraitAssetDirty, 1);
        if (Path.GetFileName(path).StartsWith("season-", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Exchange(ref _seasonPosterAssetDirty, 1);
            QueueSeasonArtworkUpdate();
        }
    }

    private void LocalAvailability_OnClick(object sender,
        MouseButtonEventArgs e)
    {
        if (sender is not TextBlock { Tag: LocalAvailabilityResult result } source)
            return;
        e.Handled = true;
        if (_localAvailabilityDetailsDialog is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var isMedia = ReferenceEquals(source, LibraryDetailLocalAvailabilityText);
        var mediaPath = isMedia ? _libraryDetailMediaPath : null;
        var entityName = isMedia ? LibraryDetailTitleText.Text : LibraryPersonNameText.Text;
        var dialog = new LocalAvailabilityDialog(result, entityName,
            targets => SynchronizeLocalAvailabilityAsync(targets, entityName));
        _localAvailabilityDetailsDialog = dialog;
        _localAvailabilityDetailsSource = source;
        _localAvailabilityDetailsMediaPath = mediaPath;
        _localAvailabilityDetailsPersonId = isMedia ? 0 : _libraryPersonTmdbId;
        try
        {
            // Preserve the modal behavior of the former message while using
            // the same Fuse owner / monitor / DPI policy as all secondary windows.
            ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, this));
        }
        finally
        {
            _localAvailabilityDetailsDialog = null;
            _localAvailabilityDetailsSource = null;
            _localAvailabilityDetailsMediaPath = null;
            _localAvailabilityDetailsPersonId = 0;
        }
        if (_isClosing) return;
        if (dialog.RequestedAction == LocalAvailabilityDialogAction.OpenTasks)
            LibraryTasksButton_OnClick(sender, new RoutedEventArgs());
    }

    private void LocalAvailability_OnChanged()
    {
        if (_isClosing || Interlocked.Exchange(
                ref _localAvailabilityRefreshQueued, 1) != 0) return;
        // Coalesce a burst of image-created events into one evaluation of the
        // currently visible view. No card performs filesystem I/O on render.
        _ = Task.Delay(300).ContinueWith(_ =>
        {
            if (_isClosing) return;
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() =>
                    {
                        Interlocked.Exchange(ref _localAvailabilityRefreshQueued, 0);
                        RefreshVisibleLocalAvailability();
                    }));
            }
            catch (InvalidOperationException)
            {
                Interlocked.Exchange(ref _localAvailabilityRefreshQueued, 0);
            }
        }, TaskScheduler.Default);
    }

    private async Task SynchronizeLocalAvailabilityAsync(IReadOnlyList<LocalAvailabilityTarget> requested, string entityName)
    {
        if (_isClosing) return;
        if (!_safeMode.IsEnabled(SafeModeComponent.Synchronization))
            throw new InvalidOperationException("Réactivez la synchronisation dans le mode sans échec.");
        try
        {
            var element = _localAvailabilityDetailsPersonId > 0
                ? BackgroundTaskElementResolver.Person(_localAvailabilityDetailsPersonId, entityName)
                : BackgroundTaskElementResolver.Media(_localAvailabilityDetailsMediaPath ?? "", entityName);
            var result = await LocalDataCompletion.SynchronizeAsync(requested, entityName, element);
            if (!_isClosing) ShowToast(result.Message);
        }
        catch (OperationCanceledException) { if (!_isClosing) ShowToast("Synchronisation suspendue ou annulée; consulter les tâches en arrière-plan."); }
        catch (Exception error) { UiPerformanceTrace.Event("LOCAL_DATA_ERROR", error.ToString()); throw; }
        finally
        {
            _localAvailability.Invalidate();
            if (!_isClosing)
            {
                // Await the fresh result, rather than redisplaying the snapshot
                // used before the click (watcher notifications are only hints).
                await RefreshOpenLocalAvailabilityAsync(forceApply: true);
                RefreshVisibleLocalAvailability();
            }
        }
    }

    private void RefreshVisibleLocalAvailability()
    {
        if (_isClosing) return;
        if (_localAvailabilityDetailsDialog is not null) _ = RefreshOpenLocalAvailabilityAsync();
        _smartPlaylistService.InvalidateAvailability(_customPlaylists);
        if (_isLibraryPlaylistsVisible)
        {
            if (_selectedCustomPlaylist?.Kind == "SmartPlaylist")
                RefreshCustomPlaylistMediaCards();
            else if (_selectedCustomPlaylist is null)
                RefreshLibraryPlaylistsCards();
        }
        if (LibraryPersonDetailsPanel.Visibility == Visibility.Visible &&
            _libraryPersonTmdbId > 0)
        {
            _ = RefreshDisplayedPersonPortraitAsync(_libraryPersonTmdbId, _libraryPersonViewGeneration);
            QueuePersonAvailability(new TmdbPersonMetadata
            {
                TmdbId = _libraryPersonTmdbId,
                ProfileLocalPath = _libraryPersonDisplayedPortraitPath
            });
        }
        else if (LibraryMediaDetailsPanel.Visibility == Visibility.Visible &&
                 !string.IsNullOrWhiteSpace(_libraryDetailMediaPath))
            QueueMediaAvailability(_libraryDetailMediaPath,
                _libraryDetailMetadata);
        else if (_selectedMediaLibrary is not null && LibraryFilterBar.Visibility == Visibility.Visible)
            ScheduleSettledSummary();
    }

    // Only automatic overview updates are debounced. A user opening a media
    // detail still gets an immediate targeted check. Never retain old file lists.
    private void ScheduleSettledSummary()
    {
        _summaryRefreshDue = Environment.TickCount64 + 60_000;
        if (_summaryRefreshScheduled || _isClosing) return;
        _summaryRefreshScheduled = true;
        ApplicationStartup.ObserveDiagnosticTask(RefreshWhenSettledAsync());
    }

    private async Task RefreshWhenSettledAsync()
    {
        try
        {
            while (!_isClosing && _summaryRefreshDue != 0)
            {
                var remaining = _summaryRefreshDue - Environment.TickCount64;
                if (remaining > 0 || _healthCenterService.CatalogSettling ||
                    _backgroundTaskScheduler.HasCatalogOrActorWork ||
                    _backgroundTaskScheduler.PlaybackMode == PlaybackPriorityMode.Active ||
                    _backgroundTaskScheduler.GetOperationsSnapshot("cache.profile-preparation").Any(t => t.IsOperational))
                {
                    await Task.Delay(remaining > 0 ? (int)Math.Min(60_000L, remaining) : 1000,
                        ApplicationStartup.Cancellation);
                    continue;
                }
                _summaryRefreshDue = 0;
                if (_selectedMediaLibrary is { } current && LibraryFilterBar.Visibility == Visibility.Visible)
                    QueueLibraryAvailabilitySummary(current, _libraryAllFiles);
            }
        }
        catch (OperationCanceledException) when (ApplicationStartup.Cancellation.IsCancellationRequested) { }
        finally { _summaryRefreshScheduled = false; }
    }

    private async Task RefreshOpenLocalAvailabilityAsync(bool forceApply = false)
    {
        var dialog = _localAvailabilityDetailsDialog;
        if (dialog is null || _isClosing) return;
        var generation = ++_localDialogAvailabilityGeneration;
        var personId = _localAvailabilityDetailsPersonId;
        var path = _localAvailabilityDetailsMediaPath;
        var language = personId > 0 ? _interfaceLanguage : _selectedMediaLibrary?.Language ?? _interfaceLanguage;
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(personId > 0
            ? BackgroundTaskElementResolver.Person(personId, LibraryPersonNameText.Text)
            : TmdbMetadataService.DisplayElement(_libraryDetailMetadata, path));
        var files = _libraryAllFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            var result = await _backgroundTaskScheduler.Schedule("local-availability.dialog", BackgroundWorkPriority.Visible,
                BackgroundResource.Disk, _ =>
                {
                    if (personId > 0) return _localAvailability.EvaluatePerson(personId,
                        _mediaRepository.LoadPerson(personId, language)?.Person, refresh: true, language: language);
                    var stored = _mediaRepository.LoadForFiles([path!]).GetValueOrDefault(path!);
                    var seriesId = stored?.SeriesTmdbId ?? (stored?.MediaType == "tv" ? stored.TmdbId : 0);
                    var members = seriesId > 0 ? _mediaRepository.LoadSeriesMembers(seriesId)
                        .Where(member => files.Count == 0 || files.Contains(member.FilePath)).ToArray() : [];
                    return _localAvailability.EvaluateMedia(stored, path!, language, members);
                });
            if (!_isClosing && (forceApply || generation == _localDialogAvailabilityGeneration) && ReferenceEquals(dialog, _localAvailabilityDetailsDialog))
                dialog.UpdateResult(result);
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("LOCAL_DATA_REVALIDATION_FAILED", error.ToString());
            if (!_isClosing && ReferenceEquals(dialog, _localAvailabilityDetailsDialog))
                dialog.UpdateResult(dialog.Result with { Explanation = "La réévaluation a échoué : " + error.Message });
        }
    }

    private async Task RefreshDisplayedPersonPortraitAsync(int personId, int generation)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Person(personId, LibraryPersonNameText.Text, "Portrait"));
        try
        {
            var resolution = await _backgroundTaskScheduler.Schedule("actor.portrait-resolution", BackgroundWorkPriority.Visible,
                BackgroundResource.Disk, _ => _mediaRepository.ResolvePersonPortrait(personId, _interfaceLanguage,
                    _libraryPersonDisplayedPortraitPath, path => _localAvailability.ImageValid(path)));
            if (_isClosing || generation != _libraryPersonViewGeneration || personId != _libraryPersonTmdbId ||
                LibraryPersonDetailsPanel.Visibility != Visibility.Visible) return;
            var assetChanged = Interlocked.Exchange(ref _personPortraitAssetDirty, 0) != 0;
            if (!assetChanged && resolution.Path == _libraryPersonDisplayedPortraitPath && LibraryPersonPortraitBorder.Child is not null) return;
            _libraryPersonDisplayedPortraitPath = resolution.Path;
            var portraitGeneration = ++_libraryPersonPortraitGeneration;
            LibraryPersonPortraitBorder.Child = null;
            if (resolution.Path is not null)
                await LoadLibraryPersonPortraitAsync(resolution.Path, generation, portraitGeneration);
        }
        catch (Exception error) { UiPerformanceTrace.Event("PERSON_PORTRAIT_DISPLAY_ERROR", error.ToString()); }
    }

    private void QueueMediaAvailability(string path,
        TmdbMediaMetadata? metadata)
    {
        if (_isClosing || LibraryDetailLocalAvailabilityText is null) return;
        var generation = ++_localMediaAvailabilityGeneration;
        _localMediaAvailabilityCancellation?.Cancel();
        _localMediaAvailabilityCancellation?.Dispose();
        _localMediaAvailabilityCancellation = CancellationTokenSource.CreateLinkedTokenSource(ApplicationStartup.Cancellation);
        var token = _localMediaAvailabilityCancellation.Token;
        var language = _selectedMediaLibrary?.Language ?? _interfaceLanguage;
        var libraryKey = _selectedMediaLibrary is { } library ? LibraryIndexStore.GetLibraryKey(library) : null;
        var sameEntity = string.Equals(_availabilityRenderedMediaPath, path, StringComparison.OrdinalIgnoreCase) &&
            _availabilityRenderedMediaLanguage == language && _availabilityRenderedMediaLibrary == libraryKey;
        if (!sameEntity)
        {
            _availabilityRenderedMediaPath = path;
            _availabilityRenderedMediaLanguage = language;
            _availabilityRenderedMediaLibrary = libraryKey;
            LibraryDetailLocalAvailabilityText.Tag = null;
            // A cold legacy entry is read asynchronously before presenting a
            // status. Never flash Checking or another media's result meanwhile.
            LibraryDetailLocalAvailabilityText.Visibility = Visibility.Hidden;
        }
        var seriesId = metadata?.SeriesTmdbId ??
            (metadata?.MediaType == "tv" ? metadata.TmdbId : 0);
        var episodes = seriesId > 0
            ? _libraryMetadataByFile.Values.Where(item =>
                item.SeriesTmdbId == seriesId).ToArray()
            : [];
        var cached = seriesId > 0 && episodes.Length == 0 ? null :
            _localAvailability.PeekMedia(path, episodes.Length, language);
        if (!sameEntity && libraryKey is not null &&
            _localAvailability.PeekMediaValidation(libraryKey, path, language) is { } previous)
        {
            // Compact projection loaded with the persistent library checkpoint.
            // Exact dialog contents arrive from the entry before revalidation.
            SetLocalAvailabilityText(LibraryDetailLocalAvailabilityText,
                new(previous.State, [], previous.Explanation));
            LibraryDetailLocalAvailabilityText.Tag = null;
            LibraryDetailLocalAvailabilityText.Cursor = Cursors.Arrow;
        }
        else if (cached is not null)
            SetLocalAvailabilityText(LibraryDetailLocalAvailabilityText, cached);
        _isLocalMediaValidationRunning = true;
        var selectedFiles = _libraryAllFiles.Contains(path, StringComparer.OrdinalIgnoreCase)
            ? _libraryAllFiles : [path];
        if (selectedFiles.Length == 1 && selectedFiles[0] == path && !_libraryAllFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
            libraryKey = null; // Do not publish an out-of-library media into its counter.
        _ = EvaluateMediaAvailabilityAsync(path, metadata, language, generation,
            selectedFiles, libraryKey, _selectedMediaLibrary?.Name ?? "", token);
    }

    private async Task EvaluateMediaAvailabilityAsync(string path,
        TmdbMediaMetadata? metadata,
        string language, int generation,
        IReadOnlyCollection<string> selectedFiles, string? libraryKey, string libraryName,
        CancellationToken cancellationToken)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(TmdbMetadataService.DisplayElement(metadata, path));
        try
        {
            void ApplyKnown(LocalAvailabilityResult? known)
            {
                if (_isClosing || cancellationToken.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_isClosing || cancellationToken.IsCancellationRequested || generation != _localMediaAvailabilityGeneration ||
                        !_isLocalMediaValidationRunning) return; // A queued old snapshot cannot overwrite the final result.
                    if (known is not null || LibraryDetailLocalAvailabilityText.Visibility != Visibility.Visible)
                        SetLocalAvailabilityText(LibraryDetailLocalAvailabilityText, known);
                }));
            }
            var evaluation = await _localAvailability.EvaluateLibraryAsync(selectedFiles, language,
                _backgroundTaskScheduler, BackgroundWorkPriority.Offscreen, cancellationToken,
                libraryKey: libraryKey, libraryName: libraryName, detailPath: path, knownMediaResult: ApplyKnown);
            if (!_isClosing && generation == _localMediaAvailabilityGeneration &&
                string.Equals(_libraryDetailMediaPath, path,
                    StringComparison.OrdinalIgnoreCase))
                SetLocalAvailabilityText(LibraryDetailLocalAvailabilityText,
                    evaluation.MediaResult);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("LOCAL_DATA_ERROR", error.ToString());
            if (!_isClosing && generation == _localMediaAvailabilityGeneration &&
                LibraryDetailLocalAvailabilityText.Visibility != Visibility.Visible)
                SetLocalAvailabilityText(LibraryDetailLocalAvailabilityText,
                    new(LocalAvailabilityState.Error, [], "La revérification locale a échoué : " + error.Message));
        }
        finally { if (generation == _localMediaAvailabilityGeneration) _isLocalMediaValidationRunning = false; }
    }

    private void QueuePersonAvailability(TmdbPersonMetadata person)
    {
        if (_isClosing || LibraryPersonLocalAvailabilityText is null ||
            person.TmdbId <= 0) return;
        var generation = ++_localPersonAvailabilityGeneration;
        if (_availabilityRenderedPersonId != person.TmdbId)
        {
            _availabilityRenderedPersonId = person.TmdbId;
            LibraryPersonLocalAvailabilityText.Tag = null;
        }
        var cached = _localAvailability.PeekPerson(person.TmdbId, _interfaceLanguage);
        if (cached is not null || LibraryPersonLocalAvailabilityText.Tag is null)
            SetLocalAvailabilityText(LibraryPersonLocalAvailabilityText, cached);
        if (cached is not null) return;
        _ = EvaluatePersonAvailabilityAsync(person, generation);
    }

    private async Task EvaluatePersonAvailabilityAsync(
        TmdbPersonMetadata fallback, int generation)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Person(fallback.TmdbId, fallback.Name));
        try
        {
            var result = await _backgroundTaskScheduler.Schedule(
                "local-availability.person", BackgroundWorkPriority.Visible,
                BackgroundResource.Disk, _ =>
                {
                    var stored = _mediaRepository.LoadPerson(fallback.TmdbId,
                        TmdbMetadataService.ResolveLanguage(
                            _interfaceLanguage))?.Person;
                    return _localAvailability.EvaluatePerson(fallback.TmdbId,
                        stored, language: _interfaceLanguage, fallbackPortrait: fallback.ProfileLocalPath);
                });
            if (!_isClosing && generation == _localPersonAvailabilityGeneration &&
                _libraryPersonTmdbId == fallback.TmdbId)
                SetLocalAvailabilityText(LibraryPersonLocalAvailabilityText,
                    result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("LOCAL_DATA_ERROR", error.ToString());
        }
    }

    private void SetLocalAvailabilityText(TextBlock text,
        LocalAvailabilityResult? result)
    {
        var label = result?.Label ?? LocalizationService.GetKey("Library.Availability.Checking");
        var details = result?.Details ?? LocalizationService.GetKey("Library.Availability.CheckingDetails");
        if (text.Text != label) text.Text = label;
        if (!Equals(text.ToolTip, details)) text.ToolTip = details;
        var foreground = result?.State == LocalAvailabilityState.Complete
            ? global::FusePlayer.Services.ThemeService.Brush("SuccessShade001")
            : global::FusePlayer.Services.ThemeService.Brush("IconAccentBrush");
        if (!ReferenceEquals(text.Foreground, foreground)) text.Foreground = foreground;
        text.Visibility = Visibility.Visible;
        text.Tag = result;
        text.Cursor = result is null ? Cursors.Arrow : Cursors.Hand;
        // Changed events are already coalesced by the existing view pipeline.
        // Forward that very same result to the open dialog, retaining its last
        // valid content while an asynchronous reevaluation is pending.
        var sameEntity = ReferenceEquals(text, LibraryPersonLocalAvailabilityText)
            ? _localAvailabilityDetailsPersonId == _libraryPersonTmdbId
            : string.Equals(_localAvailabilityDetailsMediaPath,
                _libraryDetailMediaPath, StringComparison.OrdinalIgnoreCase);
        if (result is not null && sameEntity && ReferenceEquals(text, _localAvailabilityDetailsSource) &&
            _localAvailabilityDetailsDialog is { } dialog &&
            (dialog.Result.Details != result.Details || !dialog.Result.Items.SequenceEqual(result.Items) ||
                !(dialog.Result.SynchronizationTargets ?? []).SequenceEqual(result.SynchronizationTargets ?? []) ||
                !(dialog.Result.VerificationTargets ?? []).SequenceEqual(result.VerificationTargets ?? [])))
            dialog.UpdateResult(result);
    }


    private void QueueLibraryAvailabilitySummary(MediaLibraryData library,
        IReadOnlyCollection<string> files)
    {
        if (_isClosing || LibraryLocalAvailabilityText is null) return;
        var previous = _localAvailability.PeekLibraryValidation(LibraryIndexStore.GetLibraryKey(library), library.Language);
        if (_backgroundTaskScheduler.HasCatalogOrActorWork || _healthCenterService.CatalogSettling)
        {
            _availabilityRenderedLibrary = library;
            if (previous is not null) ApplyLocalValidationView(previous, checking: false);
            else
            {
                LibraryLocalAvailabilityText.Text = LocalizationService.GetKey("Library.Availability.Checking");
                LibraryLocalAvailabilityText.ToolTip = null;
                ApplyLocalCompletionButtonState(null);
            }
            ScheduleSettledSummary();
            return;
        }
        _summaryRefreshDue = 0;
        if (_libraryAvailabilityRunning &&
            ReferenceEquals(_availabilityScheduledLibrary, library))
        {
            _libraryAvailabilityDirty = true;
            return;
        }
        var generation = ++_localLibraryAvailabilityGeneration;
        _localLibraryAvailabilityCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _localLibraryAvailabilityCancellation = cancellation;
        _availabilityScheduledLibrary = library;
        _libraryAvailabilityRunning = true;
        _libraryAvailabilityDirty = false;
        var paths = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!ReferenceEquals(_availabilityRenderedLibrary, library))
        {
            _availabilityRenderedLibrary = library;
            LibraryLocalAvailabilityText.Text = LocalizationService.GetKey("Library.Availability.Checking");
            LibraryLocalAvailabilityText.ToolTip = null;
        }
        if (previous is not null) ApplyLocalValidationView(previous, checking: true);
        else ApplyLocalCompletionButtonState(null);
        _ = EvaluateLibraryAvailabilityAsync(library, paths, generation,
            cancellation.Token);
    }

    private async Task EvaluateLibraryAvailabilityAsync(MediaLibraryData library,
        string[] files, int generation, CancellationToken cancellationToken)
    {
        using var elementScope = BackgroundTaskScheduler.EnterElementScope(
            BackgroundTaskElementResolver.Library(LibraryIndexStore.GetLibraryKey(library), library.Name));
        try
        {
            var evaluation = await _localAvailability.EvaluateLibraryAsync(
                files, library.Language, _backgroundTaskScheduler,
                BackgroundWorkPriority.Offscreen, cancellationToken, libraryKey: LibraryIndexStore.GetLibraryKey(library), libraryName: library.Name);
            var summary = evaluation.Summary;
            if (_isClosing || generation != _localLibraryAvailabilityGeneration ||
                !ReferenceEquals(_selectedMediaLibrary, library)) return;
            LibraryLocalAvailabilityText.Text = summary.Label;
            LibraryLocalAvailabilityText.ToolTip = summary.Details;
            ApplyLocalCompletionButtonState(summary);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("LOCAL_DATA_ERROR", error.ToString());
            if (generation == _localLibraryAvailabilityGeneration)
            {
                var previous = _localAvailability.PeekLibraryValidation(LibraryIndexStore.GetLibraryKey(library), library.Language);
                if (previous is not null) ApplyLocalValidationView(previous with { LastError = error.Message }, checking: false);
                else LibraryLocalAvailabilityText.Text = LocalizationService.GetKey("Library.Availability.CheckUnavailable");
            }
        }
        finally
        {
            if (generation == _localLibraryAvailabilityGeneration)
            {
                _libraryAvailabilityRunning = false;
                if (_libraryAvailabilityDirty && !_isClosing &&
                    ReferenceEquals(_selectedMediaLibrary, library))
                    QueueLibraryAvailabilitySummary(library, _libraryAllFiles);
            }
        }
    }

    private async void LibraryCompleteLocalDataButton_OnClick(object sender,
        RoutedEventArgs e)
    {
        if (_localCompletionRunning || _selectedMediaLibrary is not { } library)
            return;
        if (!_safeMode.IsEnabled(SafeModeComponent.Synchronization))
        { ShowToast("Réactivez la synchronisation dans le mode sans échec."); return; }
        var files = _libraryAllFiles.Distinct(
            StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return;
        _localCompletionRunning = true;
        LibraryCompleteLocalDataButton.IsEnabled = false;
        try
        {
            BackgroundSchedulerTrace.Event("LOCAL_DATA_COMPLETION_REQUESTED",
                $"library={library.Name} files={files.Length}");
            var result = await LocalDataCompletion.CompleteLibraryAsync(LibraryIndexStore.GetLibraryKey(library),
                library.Name, library.Language, files);
            if (!_isClosing) ShowToast(result.Message);
            BackgroundSchedulerTrace.Event("LOCAL_DATA_COMPLETION_COMPLETE",
                $"library={library.Name} failed={result.Failed} incomplete={result.Summary?.Incomplete}");
        }
        catch (OperationCanceledException) { if (!_isClosing) ShowToast("Vérification suspendue ou annulée; consulter les tâches en arrière-plan."); }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("LOCAL_DATA_ERROR", error.ToString());
            ShowToast(LocalizationService.Format("Impossible de compléter les données locales : {0}", error.Message));
        }
        finally
        {
            _localCompletionRunning = false;
            if (!_isClosing && ReferenceEquals(_selectedMediaLibrary, library))
                QueueLibraryAvailabilitySummary(library, _libraryAllFiles);
        }
    }

    private void QueueOpportunisticLocalDataCompletion(MediaLibraryData library, IReadOnlyCollection<string> files)
    {
        // Independent, observable checkpoint: never extend a manual sync's
        // global Busy lifetime while optional repairs wait for idle capacity.
        _ = ObserveAsync();
        async Task ObserveAsync()
        {
            try
            {
                await LocalDataCompletion.CompleteLibraryAsync(LibraryIndexStore.GetLibraryKey(library),
                    library.Name, library.Language, files).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { BackgroundSchedulerTrace.Event("LOCAL_DATA_BACKGROUND_COMPLETION_FAILED", error.ToString()); }
        }
    }

    private void QueueAssociatedMediaLocalDataCompletion(MediaLibraryData library, IReadOnlyCollection<string> files,
        IReadOnlyCollection<TmdbMediaMetadata> persisted)
    {
        if (_isClosing || !_safeMode.IsEnabled(SafeModeComponent.Synchronization) || persisted.Count == 0) return;
        // Capture before any navigation. This workflow is scoped to the committed
        // media identities, not to the window/page that happens to be visible.
        var completion = LocalDataCompletion;
        var libraryKey = LibraryIndexStore.GetLibraryKey(library);
        var name = library.Name;
        var language = library.Language;
        _ = ObserveAsync();
        async Task ObserveAsync()
        {
            using var association = _healthCenterService.DeferAnalysisForAssociation();
            try
            {
                var result = await completion.CompleteAssociationAsync(libraryKey, name, language, files, persisted,
                    ApplicationStartup.Cancellation).ConfigureAwait(false);
                BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_FINISHED",
                    $"library={libraryKey} failed={result.Failed} incomplete={result.Summary?.Incomplete} message={result.Message}");
            }
            catch (OperationCanceledException)
            { BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_CANCELLED", $"library={libraryKey}"); }
            catch (Exception error)
            {
                // The association remains confirmed even when its independent
                // local-data follow-up fails. Revalidation publishes real causes.
                BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_FAILED", $"library={libraryKey} error={error}");
                try
                {
                    foreach (var path in persisted.GroupBy(item => item.SeriesTmdbId is > 0 ? "series:" + item.SeriesTmdbId :
                        item.MediaType == "tv" ? "series:" + item.TmdbId : "file:" + item.FilePath).Select(group => group.First().FilePath))
                        await _localAvailability.EvaluateLibraryAsync(files, language, _backgroundTaskScheduler,
                            BackgroundWorkPriority.UserSynchronization, ApplicationStartup.Cancellation,
                            libraryKey: libraryKey, libraryName: name, forcePaths: [path], detailPath: path).ConfigureAwait(false);
                }
                catch (Exception validationError)
                { BackgroundSchedulerTrace.Event("ASSOCIATION_LOCAL_DATA_REVALIDATION_FAILED", validationError.ToString()); }
            }
        }
    }
}
