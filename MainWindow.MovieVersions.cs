using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private string? _selectedMovieVersionId;
    private string? _selectedMovieWorkId;
    private bool _updatingMovieVersionSelector;
    private bool _selectedMovieVersionWasExplicit;
    private string? _deferredMovieVersionRefreshPath;
    private readonly HashSet<string> _requestedMovieVersionProbes = new(StringComparer.OrdinalIgnoreCase);

    private sealed record MovieVersionChoice(MovieVersionData Version, string ShortName, string Heading,
        string FormatLine, string LanguagesLine, string ToolTip, bool IsPinned)
    {
        public string VersionId => Version.VersionId;
    }

    private bool IsLibraryMovieVersionPickerOpen =>
        LibraryMovieVersionComboBox?.IsDropDownOpen == true;

    private bool HasOpenMenuOrVersionPicker =>
        _openContextMenuCount > 0 || IsLibraryMovieVersionPickerOpen;

    private Models.TmdbMediaMetadata? ResolveMovieWorkMetadata(string path,
        Models.TmdbMediaMetadata? fallback)
    {
        var canonical = _mediaRepository.GetMovieWork(path)?.Canonical;
        if (canonical is null || string.Equals(canonical.Path, path,
                StringComparison.OrdinalIgnoreCase)) return fallback;
        try
        {
            var common = _mediaRepository.LoadForFiles([canonical.Path]);
            if (!common.TryGetValue(canonical.Path, out var metadata))
                return fallback;
            metadata.FilePath = path;
            return metadata;
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("MOVIE_WORK_METADATA_FALLBACK",
                $"path={path} error={error}");
            return fallback;
        }
    }

    private string? GetMovieWorkPlaybackTitle(string path)
    {
        var canonical = _mediaRepository.GetMovieWork(path)?.Canonical;
        if (canonical is null) return null;
        if (_libraryMetadataByFile.TryGetValue(canonical.Path, out var ready) &&
            !string.IsNullOrWhiteSpace(ready.DisplayTitle))
            return ready.DisplayTitle.Trim();
        try
        {
            var summaries = _mediaRepository.LoadSummariesForFiles(
                [canonical.Path]);
            return summaries.TryGetValue(canonical.Path, out var metadata) &&
                   !string.IsNullOrWhiteSpace(metadata.DisplayTitle)
                ? metadata.DisplayTitle.Trim()
                : System.IO.Path.GetFileNameWithoutExtension(canonical.Path);
        }
        catch (Exception error)
        {
            UiPerformanceTrace.Event("MOVIE_WORK_TITLE_FALLBACK",
                $"path={canonical.Path} error={error}");
            return System.IO.Path.GetFileNameWithoutExtension(canonical.Path);
        }
    }

    private bool IsMovieWorkWatched(string path) =>
        _mediaRepository.GetMovieWork(path) is { } work
            ? work.Versions.Any(version => IsLibraryMediaWatched(version.Path))
            : IsLibraryMediaWatched(path);

    private bool IsMovieWorkInProgress(string path) =>
        _mediaRepository.GetMovieWork(path) is { } work
            ? work.Versions.Any(version => IsLibraryMediaInProgress(version.Path))
            : IsLibraryMediaInProgress(path);

    private bool IsMovieWorkToWatch(string path) =>
        !IsMovieWorkWatched(path) && !IsMovieWorkInProgress(path);

    private (string Path, Models.TmdbMediaMetadata? Metadata)
        ResolveHomeMovieCardSource(
            IEnumerable<(string Path, Models.TmdbMediaMetadata? Metadata)> candidates)
    {
        var entries = candidates.ToArray();
        var preferred = _mediaRepository.GetMoviePresentationPath(entries[0].Path);
        return entries.FirstOrDefault(item => string.Equals(item.Path,
            preferred, StringComparison.OrdinalIgnoreCase)) is { Path: not null } found
            ? found : entries[0];
    }

    private void RefreshLibraryMovieVersionSelector(string path, bool isSeries,
        bool selectExactPath = false, bool resetSelection = false)
    {
        if (LibraryMovieVersionPanel is null) return;
        if (!selectExactPath && HasOpenMenuOrVersionPicker &&
            string.Equals(path, _libraryDetailMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            _deferredMovieVersionRefreshPath = path;
            return;
        }
        if (IsLibraryMovieVersionPickerOpen)
            LibraryMovieVersionComboBox.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        _deferredMovieVersionRefreshPath = null;
        var work = isSeries ? null : _mediaRepository.GetMovieWork(path);
        if (work is null || work.Versions.Count < 2)
        {
            _selectedMovieWorkId = null;
            _selectedMovieVersionId = null;
            _selectedMovieVersionWasExplicit = false;
            LibraryMovieVersionPanel.Visibility = Visibility.Collapsed;
            return;
        }

        _updatingMovieVersionSelector = true;
        try
        {
            var exact = selectExactPath ? work.Versions.FirstOrDefault(item =>
                string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase))?.VersionId : null;
            var keepExplicit = !resetSelection && _selectedMovieVersionWasExplicit &&
                _selectedMovieWorkId == work.WorkId &&
                work.Versions.Any(item => item.VersionId == _selectedMovieVersionId);
            var selected = exact ?? (keepExplicit ? _selectedMovieVersionId :
                work.Preferred?.VersionId ?? work.Canonical?.VersionId);
            _selectedMovieWorkId = work.WorkId;
            _selectedMovieVersionId = selected;
            _selectedMovieVersionWasExplicit = exact is not null || keepExplicit;
            LibraryMovieVersionComboBox.ItemsSource = BuildMovieVersionChoices(work);
            LibraryMovieVersionComboBox.SelectedValue = selected;
            LibraryMovieVersionPanel.Visibility = Visibility.Visible;
            RefreshMovieVersionActions(work);
            var missingTechnical = work.Versions.Where(item => item.TechnicalJson == "{}" &&
                    item.IsAvailable && _requestedMovieVersionProbes.Add(item.VersionId))
                .Select(item => (item.MediaId, item.Path)).ToArray();
            if (missingTechnical.Length != 0)
                _ = _mediaRepository.PopulateMovieVersionTechnicalDataAsync(missingTechnical);
        }
        finally { _updatingMovieVersionSelector = false; }
    }

    private string? SelectedLibraryMovieVersionPath()
    {
        if (LibraryMovieVersionPanel?.Visibility != Visibility.Visible ||
            string.IsNullOrWhiteSpace(_libraryDetailMediaPath)) return null;
        var work = _mediaRepository.GetMovieWork(_libraryDetailMediaPath);
        return work?.Versions.FirstOrDefault(item =>
            item.VersionId == _selectedMovieVersionId)?.Path;
    }

    private void LibraryMovieVersionComboBox_OnSelectionChanged(object sender,
        SelectionChangedEventArgs e)
    {
        if (_updatingMovieVersionSelector) return;
        _selectedMovieVersionId =
            LibraryMovieVersionComboBox.SelectedValue as string;
        _selectedMovieVersionWasExplicit = _selectedMovieVersionId is not null;
        if (_libraryDetailMediaPath is { } path && _mediaRepository.GetMovieWork(path) is { } work)
            RefreshMovieVersionActions(work);
    }

    private void LibraryMovieVersionComboBox_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ComboBox { IsDropDownOpen: false } || e.Delta == 0)
            return;

        // A closed picker must not consume the wheel to select another edition.
        e.Handled = true;
        LibraryMediaDetailsScrollViewer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent
        });
    }

    private static string MovieVersionText(string key) =>
        LocalizationService.GetKey("MediaDetail.MovieVersions." + key);

    private static string GetMovieVersionEdition(MovieVersionData version)
    {
        // Legacy hints also stored source/quality words here. They are not cuts.
        static string[] Editions(string hint) =>
            hint.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !Regex.IsMatch(part, @"^(?:\d{3,4}p|[48]k|remux|blu[ -]?ray|b[dr]rip|web[ -]?(?:dl|rip)|hdr10\+?|dolby vision)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Select(part => part.ToLowerInvariant() switch
            {
                "theatrical" or "theatrical cut" or "theatrical edition" or "version cinéma" => MovieVersionText("Theatrical"),
                "alternate" or "alternative" or "alternate cut" or "alternative cut" or
                    "alternate ending" or "alternative ending" or "version alternative" => MovieVersionText("Alternate"),
                "extended" or "extended cut" or "version longue" => MovieVersionText("Extended"),
                _ => part
            }).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var parts = Editions(version.Edition);
        // Older entries may predate the detection of explicit alternate cuts.
        // Never infer an edition from runtime, resolution or track metadata.
        if (parts.Length == 0)
            parts = Editions(DuplicateAssistantService.ExtractEditionHint(version.Path));
        return parts.Length == 0 ? MovieVersionText("UnspecifiedEdition") : string.Join(", ", parts);
    }

    private static MovieVersionChoice[] BuildMovieVersionChoices(MovieWorkData work)
    {
        var choices = work.Versions
            .Select(item => BuildMovieVersionChoice(item, item.VersionId == work.PinnedVersionId))
            .ToArray();
        // Keep identical editions distinct without exposing long filenames in the picker.
        foreach (var group in choices.Select((choice, index) => (choice, index))
                     .GroupBy(item => item.choice.ShortName, StringComparer.CurrentCultureIgnoreCase))
        {
            if (group.Count() < 2) continue;
            var number = 0;
            foreach (var (choice, index) in group)
                choices[index] = choice with { ShortName = $"{choice.ShortName} · {++number}" };
        }
        return choices;
    }

    private static MovieVersionChoice BuildMovieVersionChoice(MovieVersionData version, bool pinned)
    {
        MovieVersionTechnicalData? technical = null;
        try { technical = JsonSerializer.Deserialize<MovieVersionTechnicalData>(version.TechnicalJson); }
        catch (JsonException) { }
        var fileName = Path.GetFileName(version.Path);
        var edition = GetMovieVersionEdition(version);
        var label = string.IsNullOrWhiteSpace(version.Label)
            ? edition == MovieVersionText("UnspecifiedEdition") ? Path.GetFileNameWithoutExtension(version.Path) : ""
            : version.Label.Trim();
        var heading = label.Length == 0 || label.Equals(edition, StringComparison.CurrentCultureIgnoreCase)
            ? edition : $"{edition} — {label}";
        // A custom label is the visible name; the known edition can still appear in the details.
        var shortName = string.IsNullOrWhiteSpace(version.Label) ? edition : version.Label.Trim();
        var durationMs = version.DurationMilliseconds > 0 ? version.DurationMilliseconds :
            technical?.DurationMilliseconds ?? 0;
        var time = durationMs > 0 && durationMs <= TimeSpan.MaxValue.TotalMilliseconds
            ? FormatTime(durationMs) : "—";
        var resolution = technical is { Width: > 0, Height: > 0 }
            ? $"{technical.Width} × {technical.Height}" : "—";
        if (technical is { Width: >= 3800, Height: > 0 }) resolution += " (4K)";
        if (technical?.DolbyVision == true) resolution += " · Dolby Vision";
        else if (technical?.Hdr == true) resolution += " · HDR";
        static string Languages(IReadOnlyList<string>? tracks)
        {
            var names = (tracks ?? []).Select(SeriesTrackLanguages.Normalize).OfType<string>()
                .Select(code => code.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            return names.Length == 0 ? "—" : string.Join(", ", names);
        }
        var format = LocalizationService.FormatKey("MediaDetail.MovieVersions.FormatLine", time, resolution);
        if (!version.IsAvailable) format += " · " + MovieVersionText("Unavailable");
        var languages = LocalizationService.FormatKey("MediaDetail.MovieVersions.LanguagesLine",
            Languages(technical?.AudioLanguages), Languages(technical?.SubtitleLanguages));
        var tip = string.Join("\n", pinned ? $"★ {heading}" : heading, format, languages, fileName);
        return new MovieVersionChoice(version, shortName, heading, format, languages, tip, pinned);
    }

    private void RefreshMovieVersionActions(MovieWorkData work)
    {
        var selected = work.Versions.FirstOrDefault(item => item.VersionId == _selectedMovieVersionId);
        var pinned = selected is not null && selected.VersionId == work.PinnedVersionId;
        LibraryMovieVersionPinButton.IsEnabled = pinned || selected?.IsAvailable == true;
        LibraryMovieVersionPinButton.Tag = pinned;
        var pinAction = MovieVersionText(pinned ? "Unpin" : "Pin");
        LibraryMovieVersionPinButton.ToolTip = pinAction;
        AutomationProperties.SetName(LibraryMovieVersionPinButton, pinAction);
        LibraryMovieVersionUnavailablePin.Visibility = work.Pinned is { IsAvailable: false }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LibraryMovieVersionPinButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (SelectedLibraryMovieVersionPath() is not { } path ||
            _mediaRepository.GetMovieWork(path) is not { } work) return;
        try
        {
            var pin = work.Pinned?.VersionId != _selectedMovieVersionId;
            _mediaRepository.SetMovieVersionPinned(path, pin);
            _selectedMovieVersionWasExplicit = true;
            if (_libraryDetailMediaPath is { } detailPath)
                RefreshLibraryMovieVersionSelector(detailPath, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            UiPerformanceTrace.Event("MOVIE_VERSION_PIN_FAILED", error.Message);
            ShowToast(MovieVersionText("PinFailed"));
        }
    }

    private void ResumeExactMovieVersion(string path, Models.MediaLibraryData? library = null,
        PlaybackLaunchOrigin? origin = null)
    {
        if (!File.Exists(path))
        {
            ShowToast(MovieVersionText("ResumeUnavailable"));
            return;
        }
        if (!TryGetSavedMediaResumePosition(path, out var position))
        {
            ShowToast(MovieVersionText("ResumeNoProgress"));
            return;
        }
        var alreadyActive = _activeCustomPlaylist is null && _currentIndex >= 0 &&
            string.Equals(_currentMedia?.Location, path, StringComparison.OrdinalIgnoreCase) &&
            _mediaPlayer.State is Playback.PlaybackState.Playing or Playback.PlaybackState.Paused or Playback.PlaybackState.Buffering;
        OpenOrResumeLibraryMedia(path, library, playbackOriginOverride: origin,
            versionSelectedExplicitly: true, explicitStartPosition: alreadyActive ? null : position);
    }

    private void LibraryMovieVersionComboBox_OnDropDownClosed(object? sender, EventArgs e)
    {
        if (_isClosing) return;
        // Let WPF commit the choice and release capture before refreshing.
        Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(() =>
            {
                if (_isClosing || IsLibraryMovieVersionPickerOpen) return;
                FlushDeferredLibraryDetailCards();
                FlushDeferredLibraryDetailUpdates();
                UpdateActiveTopmostProtection();
            }));
    }

    private void FlushDeferredMovieVersionRefresh()
    {
        var path = _deferredMovieVersionRefreshPath;
        _deferredMovieVersionRefreshPath = null;
        if (path is not null &&
            LibraryMediaDetailsPanel?.IsVisible == true &&
            string.Equals(path, _libraryDetailMediaPath, StringComparison.OrdinalIgnoreCase))
            RefreshLibraryMovieVersionSelector(path,
                IsSeriesMedia(_libraryDetailMetadata, _selectedMediaLibrary));
    }

    private void AddMovieVersionManagementMenu(ContextMenu menu, string detailPath)
    {
        if (LibraryMovieVersionPanel.Visibility != Visibility.Visible ||
            _mediaRepository.GetMovieWork(detailPath) is not { Versions.Count: >= 2 } work ||
            work.WorkId != _selectedMovieWorkId ||
            work.Versions.FirstOrDefault(item => item.VersionId == _selectedMovieVersionId) is not { } version)
            return;

        var group = new MenuItem
        {
            Header = LocalizationService.Get("Gérer les versions"),
            ToolTip = BuildMovieVersionChoice(version, version.VersionId == work.PinnedVersionId).Heading
        };
        group.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FuzeContextMenuItemStyle");
        ContextMenuConfigurationService.Identify(group, ContextActionIds.ManageMovieVersions);
        SetContextActionIcon(group, ContextActionIds.ManageMovieVersions, active: false);
        menu.Items.Add(group);

        AddContextAction(menu, LocalizationService.GetKey("MediaDetail.MovieVersions.RenameLabel"), () =>
            AfterMenuClose(() => RenameMovieVersionLabel(work, version)),
            iconActionId: ContextActionIds.Rename, parent: group);
        AddContextAction(menu, "Ouvrir l’emplacement",
            () => AfterMenuClose(() => OpenLibraryMediaLocation(version.Path)),
            iconActionId: ContextActionIds.OpenLocation, parent: group);
        group.Items.Add(CreateFuzeContextMenuSeparator());
        AddContextAction(menu, LocalizationService.GetKey("MediaDetail.MovieVersions.AttachIndexedFile"), () =>
            AfterMenuClose(() => _ = AttachMovieVersionAsync(work)), parent: group);
        AddContextAction(menu, LocalizationService.GetKey("MediaDetail.MovieVersions.Detach"), () =>
            AfterMenuClose(() => _ = DetachMovieVersionAsync(version)), parent: group);

        void AfterMenuClose(Action action) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_isClosing && LibraryMediaDetailsPanel.IsVisible &&
                string.Equals(_libraryDetailMediaPath, detailPath, StringComparison.OrdinalIgnoreCase))
                action();
        }));
    }

    private void RenameMovieVersionLabel(MovieWorkData work, MovieVersionData version)
    {
        var choices = BuildMovieVersionChoices(work);
        if (choices.FirstOrDefault(choice => choice.VersionId == version.VersionId) is not { } initial)
        {
            ShowToast(MovieVersionText("EditTargetChanged"));
            return;
        }
        var targetVersion = initial.Version;
        var dialog = new Window
        {
            Title = MovieVersionText("LabelTitle"),
            Width = 380, MinWidth = 340, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        SecondaryWindowService.SetStableContentHeight(dialog, true);
        var layout = new StackPanel { Margin = new Thickness(16, 12, 16, 8) };
        SecondaryWindowFrame.Attach(dialog, layout);
        var picker = new ComboBox
        {
            ItemsSource = choices.Select(choice => new ComboBoxItem
            {
                Content = choice.ShortName, Tag = choice
            }).ToArray(),
            SelectedIndex = Array.IndexOf(choices, initial), MaxDropDownHeight = 250
        };
        AddLabeledControl(layout, picker, "LabelTarget");

        var context = new StackPanel { Margin = new Thickness(0, 6, 0, 11) };
        layout.Children.Add(context);
        var file = AddVersionDetail();
        var format = AddVersionDetail();
        var languages = AddVersionDetail();

        var kinds = Enum.GetValues<MovieVersionLabelKind>();
        var kindPicker = new ComboBox
        {
            ItemsSource = kinds.Select(kind => new ComboBoxItem { Content = MovieVersionText(kind.ToString()), Tag = kind }).ToArray(),
            MaxDropDownHeight = 200
        };
        AddLabeledControl(layout, kindPicker, "LabelKind");
        var customEditor = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        layout.Children.Add(customEditor);
        var input = new TextBox();
        input.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryDialogTextBox");
        LocalizationService.SetPreserveUserText(input, true);
        AddLabeledControl(customEditor, input, "DisplayLabel");

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        layout.Children.Add(footer);
        var cancel = new Button
        {
            Content = LocalizationService.GetKey("Common.Cancel"), MinWidth = 90, MinHeight = 36,
            Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 4, 14, 4), IsCancel = true
        };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "FuseSecondaryButton");
        footer.Children.Add(cancel);
        var save = new Button
        {
            Content = LocalizationService.GetKey("Common.Save"), MinWidth = 110, MinHeight = 36,
            Padding = new Thickness(14, 4, 14, 4), IsDefault = true
        };
        save.SetResourceReference(FrameworkElement.StyleProperty, "FuseAccentButton");
        save.Click += (_, _) => dialog.DialogResult = true;
        footer.Children.Add(save);

        var drafts = new Dictionary<string, (MovieVersionLabelKind Kind, string Text)>(StringComparer.Ordinal);
        var switchingVersion = false;
        SelectTarget(initial);
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: MovieVersionChoice choice } ||
                choice.VersionId == targetVersion.VersionId)
                return;
            drafts[targetVersion.VersionId] = (SelectedKind(), input.Text);
            SelectTarget(choice);
        };
        kindPicker.SelectionChanged += (_, _) =>
        {
            UpdateEditor();
            if (!switchingVersion && customEditor.Visibility == Visibility.Visible)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (dialog.IsVisible && input.IsVisible && !kindPicker.IsDropDownOpen) input.Focus();
                }));
        };
        input.TextChanged += (_, _) => UpdateEditor();
        dialog.Loaded += (_, _) => kindPicker.Focus();
        if (ShowModalDialog(() => SecondaryWindowService.ShowDialog(dialog, DialogOwnerWindow)) != true) return;

        try
        {
            if (!_mediaRepository.SetMovieVersionLabel(targetVersion, SelectedKind(), input.Text))
            {
                ShowToast(MovieVersionText("EditTargetChanged"));
                return;
            }
            if (_libraryDetailMediaPath is { } path)
                RefreshLibraryMovieVersionSelector(path, false);
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(DialogOwnerWindow, error.Message,
                LocalizationService.GetKey("MediaDetail.MovieVersions.Title"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        MovieVersionLabelKind SelectedKind() => kindPicker.SelectedItem is ComboBoxItem { Tag: MovieVersionLabelKind kind }
            ? kind : MovieVersionLabelKind.Other;

        void UpdateEditor()
        {
            var custom = SelectedKind() == MovieVersionLabelKind.Other;
            var visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            if (customEditor.Visibility != visibility)
            {
                customEditor.Visibility = visibility;
                // The popup's content, rather than the previous window size,
                // must set the height after disclosing or hiding this field.
                dialog.SetCurrentValue(Window.SizeToContentProperty, SizeToContent.Height);
            }
            save.IsEnabled = !custom || !string.IsNullOrWhiteSpace(input.Text);
        }

        void SelectTarget(MovieVersionChoice choice)
        {
            targetVersion = choice.Version;
            if (!drafts.TryGetValue(choice.VersionId, out var draft))
            {
                var detected = GetMovieVersionEdition(targetVersion);
                var kind = MovieVersionLabelKind.Other;
                var text = targetVersion.Label;
                if (string.IsNullOrWhiteSpace(text))
                {
                    kind = kinds.FirstOrDefault(candidate => candidate != MovieVersionLabelKind.Other &&
                        string.Equals(MovieVersionText(candidate.ToString()), detected, StringComparison.CurrentCultureIgnoreCase),
                        MovieVersionLabelKind.Other);
                    if (kind == MovieVersionLabelKind.Other && detected != MovieVersionText("UnspecifiedEdition"))
                        text = detected;
                }
                draft = (kind, text);
            }
            switchingVersion = true;
            input.Text = draft.Text;
            kindPicker.SelectedIndex = Array.IndexOf(kinds, draft.Kind);
            switchingVersion = false;
            UpdateEditor();
            file.Text = Path.GetFileName(targetVersion.Path);
            format.Text = choice.FormatLine;
            languages.Text = choice.LanguagesLine;
        }

        static void AddLabeledControl(Panel parent, Control control, string key)
        {
            var label = new TextBlock { Text = MovieVersionText(key), Margin = new Thickness(0, 0, 0, 5) };
            parent.Children.Add(label);
            if (control is ComboBox)
                control.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryDialogComboBox");
            AutomationProperties.SetLabeledBy(control, label);
            parent.Children.Add(control);
        }

        TextBlock AddVersionDetail()
        {
            var line = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            line.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryShade013");
            LocalizationService.SetPreserveUserText(line, true);
            context.Children.Add(line);
            return line;
        }
    }

    private async Task AttachMovieVersionAsync(MovieWorkData work)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Get("Choisir un film déjà indexé dans Fuze"),
            Filter = $"{LocalizationService.Get("Films")}|*.mkv;*.mp4;*.avi;*.mov;*.m4v;*.wmv|{LocalizationService.Get("Tous les fichiers")}|*.*"
        };
        if (FusePlayer.Services.SecondaryWindowService.ShowDialog(picker, DialogOwnerWindow) != true) return;
        try
        {
            var candidatePath = picker.FileName;
            var candidateId = _mediaRepository.FindMediaId(candidatePath);
            var canonical = work.Preferred ?? work.Canonical ??
                throw new InvalidOperationException(
                    LocalizationService.GetKey("MediaDetail.MovieVersions.NoReferenceVersion"));
            if (candidateId is null)
                throw new InvalidOperationException(
                    LocalizationService.GetKey("MediaDetail.MovieVersions.FileNotIndexed"));
            if (work.Versions.Any(item => item.VersionId == candidateId))
                return;
            var info = _mediaRepository.LoadForFiles(
                [canonical.Path, candidatePath]);
            DuplicateMediaItem Build(string id, string path)
            {
                info.TryGetValue(path, out var metadata);
                return new DuplicateMediaItem(id, path,
                    metadata?.DisplayTitle ?? Path.GetFileNameWithoutExtension(path),
                    metadata?.ReleaseYear ?? "", metadata?.TmdbId ?? 0,
                    metadata?.MediaType ?? "", new FileInfo(path).Length,
                    true, []);
            }
            var group = new DuplicateGroup(Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"), DuplicateKind.SameWork,
                DuplicateConfidence.Possible, "Rattachement manuel",
                "Choix explicite de l’utilisateur", "", [
                    Build(canonical.MediaId, canonical.Path),
                    Build(candidateId, candidatePath)]);
            var confirm = new ConfirmCloseDialog(
                LocalizationService.GetKey("MediaDetail.MovieVersions.AttachTitle"),
                LocalizationService.GetKey("MediaDetail.MovieVersions.AttachQuestion"),
                _mediaRepository.BuildMovieVersionGroupingPreview(group),
                LocalizationService.GetKey("MediaDetail.MovieVersions.AttachAction"),
                expandForLongDescription: true);
            if (FusePlayer.Services.SecondaryWindowService.ShowDialog(confirm, this) != true) return;
            var backup = await new FuzeBackupService().CreateAsync(
                FuzeBackupKind.PreOperation,
                "Rattachement d’une version de film");
            _mediaRepository.GroupMovieVersions(group, backup.Manifest.Id);
            if (_libraryDetailMediaPath is { } path)
                RefreshLibraryMovieVersionSelector(path, false);
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(DialogOwnerWindow, error.Message,
                LocalizationService.GetKey("MediaDetail.MovieVersions.AttachFailed"), MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async Task DetachMovieVersionAsync(MovieVersionData version)
    {
        var confirm = new ConfirmCloseDialog(
            LocalizationService.GetKey("MediaDetail.MovieVersions.DetachTitle"),
            LocalizationService.FormatKey("MediaDetail.MovieVersions.DetachQuestion", version.DisplayLabel),
            LocalizationService.GetKey("MediaDetail.MovieVersions.DetachDescription"),
            LocalizationService.GetKey("MediaDetail.MovieVersions.DetachAction"),
            requireExplicitConfirmation: true);
        if (SecondaryWindowService.ShowDialog(confirm, DialogOwnerWindow) != true) return;
        try
        {
            var backup = await new FuzeBackupService().CreateAsync(
                FuzeBackupKind.PreOperation,
                "Détachement d’une version de film");
            _mediaRepository.DetachMovieVersion(version.Path,
                backup.Manifest.Id);
            if (_libraryDetailMediaPath is { } path)
                RefreshLibraryMovieVersionSelector(path, false);
        }
        catch (Exception error)
        {
            FuzeMessageBox.Show(DialogOwnerWindow, error.Message,
                LocalizationService.GetKey("MediaDetail.MovieVersions.DetachFailed"), MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
