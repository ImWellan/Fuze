using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

/// <summary>One editor for all file/folder rename entry points. Only previews
/// are computed here; confirmed mutations belong to the journaled service.</summary>
internal sealed partial class RenameManagerDialog : Window
{
    private sealed record PresetChoice(MediaRenamePreset Value, string Name,
        string? Id = null, string? Pattern = null, MediaRenameTemplatePresentation? Presentation = null)
    {
        public override string ToString() => Name;
    }
    private readonly IReadOnlyList<MediaRenameCandidate> _candidates;
    private readonly ComboBox _preset = new(), _order = new(), _deleteMode = new();
    private readonly Dictionary<string, TextBox> _text = new();
    private readonly Dictionary<string, CheckBox> _toggles = new();
    private readonly DataGrid _grid = new();
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _scope = new(), _location = new(), _previewHeader = new(),
        _detailStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _sourcePath = new(), _targetPath = new(), _override = new();
    private readonly TextBox _sourceName = new(), _targetName = new();
    private readonly TextBlock _overrideCaption = new();
    private readonly Button _apply, _preview;
    private readonly Button _browse;
    private readonly DockPanel _destinationEditor = new();
    private readonly TextBox _commonDestinationPath = new();
    private readonly StackPanel _commonDestinationSection = new();
    private readonly Button _chooseCommonDestination = CompactButton("Dossier commun…");
    private readonly Button _clearCommonDestination = CompactButton("Retirer le dossier commun");
    private string? _commonDestination;
    private string _lastCommonDestination = "";
    private string _filePattern, _folderPattern = "{Titre}";
    private readonly HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unavailable = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);
    private List<MediaRenameRow> _rows = [];
    private CancellationTokenSource? _request;
    private int _generation;
    private bool _busy, _closed, _validPreview, _initializing = true;
    private bool _updatingDetail;
    private string? _detailPath;

    private sealed record PreviewLine(MediaRenameRow Row, MediaRenameFolderMember? Member = null)
    {
        public bool IsOperation => Member is null;
        public bool CanInclude => IsOperation && !Row.Source.MissingSource;
        public string SourcePath => Member?.SourcePath ?? Row.CurrentPath;
        public string Before => Path.GetFileName(SourcePath);
        public string TargetPath => Member?.DestinationPath ?? (Row.Included ? Row.ProposedPath : "");
        public string After => TargetPath.Length > 0 ? Path.GetFileName(TargetPath) : "—";
        public string Kind => Member is null ? Row.Kind : L(Member.IsDirectory ? "Sous-dossier inclus" : "Fichier du dossier");
        public string Sequence => IsOperation ? Row.Order.ToString(CultureInfo.CurrentCulture) : "—";
        public string Season => IsSeriesSource(Row.Source) && Row.Source.Season is >= 0
            ? Row.Source.Season.Value.ToString("D2", CultureInfo.CurrentCulture) : "—";
        public bool Included => Row.Included;
        public string Status => Row.Source.MissingSource ? L("Fichier introuvable — exclu") : !Row.Included ? L("Exclu") : Member is not null ? L("Suit le dossier") : Row.StatusLabel;
        public bool HasError => IsOperation && (Row.Source.MissingSource || Row.Included && !Row.CanApply && Row.Status is not ("Inchangé" or ""));
    }

    internal IReadOnlyList<MediaRenameRow> ApprovedRows { get; private set; } = [];

    internal RenameManagerDialog(IReadOnlyList<MediaRenameCandidate> candidates,
        MediaRenamePreset initialPreset = MediaRenamePreset.Movie, bool foldersOnly = false, string? contextTitle = null)
    {
        _candidates = candidates;
        _preferenceContext = foldersOnly ? "folders" : candidates.Any(item => IsSeriesSource(item)) ? "series" : "files";
        foreach (var candidate in candidates.Where(item => item.MissingSource)) { _excluded.Add(candidate.Path); _unavailable.Add(candidate.Path); }
        _filePattern = PrepareTemplateForEditor(MediaRenameService.TemplateFor(initialPreset));
        _folderPattern = PrepareTemplateForEditor(_folderPattern);
        Title = string.IsNullOrWhiteSpace(contextTitle) ? L("Gestionnaire de renommage") : L("Renommer") + " — " + contextTitle;
        Width = 1120; Height = 700; MinWidth = 610; MinHeight = 480;
        UseLayoutRounding = true;
        SecondaryWindowService.SetOpeningWidthRatio(this, .9);
        SecondaryWindowService.SetOpeningHeightRatio(this, .9);
        SecondaryWindowService.SetSizePreferenceKey(this, "RenameManager");
        SecondaryWindowService.SetAdaptiveContent(this, true);
        _apply = Button("Renommer", "FuseAccentButton");
        _apply.IsEnabled = false; _apply.MinWidth = 180;
        _preview = Button("Actualiser l’aperçu");

        _browse = Button("Choisir un dossier…");
        var layout = BuildLayout(contextTitle, foldersOnly, initialPreset);
        layout.Suffix.Click += async (_, _) => await GeneratePreviewAsync(addSuffix: true);

        _preset.SelectionChanged += (_, _) =>
        {
            if (_loadingPresets || _preset.SelectedItem is not PresetChoice choice) return;
            // "Personnalisé" enables editing; it must not erase the format being edited.
            if (choice.Value == MediaRenamePreset.Custom && choice.Id is null) { SchedulePreferenceSave(); return; }
            if (choice.Presentation is { } presentation)
            {
                foreach (var key in _templateNumberPrefixes.Keys.ToArray()) _templateNumberPrefixes[key] = DefaultNumberPrefix(key);
                foreach (var (key, digits) in presentation.Digits) _templateNumberDigits[key] = digits;
                foreach (var (key, prefix) in presentation.Prefixes) _templateNumberPrefixes[key] = prefix;
                _text["pattern"].Text = PrepareTemplateForEditor(presentation.EditorPattern);
            }
            else _text["pattern"].Text = PrepareTemplateForEditor(choice.Pattern ?? MediaRenameService.TemplateFor(choice.Value), importLegacyLabels: choice.Id is not null);
            RefreshTemplateValues(); InvalidatePreview();
        };
        _order.SelectionChanged += (_, _) => InvalidatePreview();
        _deleteMode.SelectionChanged += (_, _) => { UpdateDependencies(); InvalidatePreview(); };
        foreach (var input in _text.Values) input.TextChanged += (_, _) => { RefreshOptionIndicators(); InvalidatePreview(); };
        foreach (var (key, toggle) in _toggles)
        {
            toggle.Checked += (_, _) => Changed(key);
            toggle.Unchecked += (_, _) => Changed(key);
        }
        _grid.SelectionChanged += (_, _) => UpdateDetail();
        _grid.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, args) =>
        {
            if (args.OriginalSource is not CheckBox { DataContext: PreviewLine { CanInclude: true } line } check) return;
            if (check.IsChecked == true) _excluded.Remove(line.SourcePath); else _excluded.Add(line.SourcePath);
            InvalidatePreview();
        }));
        _override.TextChanged += (_, _) =>
        {
            if (_updatingDetail || _detailPath is not { } path) return;
            if (string.IsNullOrWhiteSpace(_override.Text)) _overrides.Remove(path); else _overrides[path] = _override.Text;
            InvalidatePreview();
        };
        _preview.Click += async (_, _) => await GeneratePreviewAsync();
        _apply.Click += async (_, _) => await ApproveAsync();
        _browse.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = L("Dossier de destination") };
            if (SecondaryWindowService.ShowDialog(picker, this) == true) _text["root"].Text = picker.FolderName;
        };
        _chooseCommonDestination.Click += (_, _) => ChooseCommonDestination();
        _clearCommonDestination.Click += (_, _) => SetCommonDestination(null);
        layout.Save.Click += async (_, _) => await SaveTemplateAsync();
        layout.Delete.Click += async (_, _) => await DeleteTemplateAsync();
        Loaded += async (_, _) => await LoadSettingsAsync(initialPreset);
        InitializePreferencePersistence();
        Closed += (_, _) => { _closed = true; _settingsTimer.Stop(); CloseSeasonPicker(); _generation++; _request?.Cancel(); };
        _optionContent.IsEnabled = _grid.IsEnabled = _preview.IsEnabled = false;
        if (_seasonPicker is not null) _seasonPicker.IsEnabled = false;
        _summary.Text = L("Chargement des réglages mémorisés…");
        UpdateDependencies(); ShowInitialRows();
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static WrapPanel Wrap() => new() { VerticalAlignment = VerticalAlignment.Center };
    private static Button Button(string text, string style = "FuseButton")
    {
        var button = new Button { Content = L(text), MinWidth = 105, Margin = new Thickness(0, 6, 10, 0), Padding = new Thickness(12, 6, 12, 6) };
        button.SetResourceReference(StyleProperty, style); return button;
    }
    private static TextBlock Label(string value, double size = 12)
    {
        var label = new TextBlock
        {
            Text = L(value),
            TextWrapping = TextWrapping.Wrap,
            FontSize = size,
            Margin = new Thickness(0, 4, 10, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(SettingPresentation.ForegroundProperty, "TextSecondary"); return label;
    }
    private static void ConfigureCombo(ComboBox combo, string[] values)
    {
        combo.SetResourceReference(StyleProperty, "SecondaryDialogComboBox");
        combo.MinWidth = 190; combo.ItemsSource = values.Select(L).ToArray(); combo.SelectedIndex = 0;
    }
    private static void Field(Panel panel, string caption, FrameworkElement control)
    {
        AutomationProperties.SetName(control, L(caption));
        var field = new StackPanel { Margin = new Thickness(0, 0, 14, 6) };
        field.Children.Add(Label(caption)); field.Children.Add(control); panel.Children.Add(field);
    }
    private void Text(Panel panel, string key, string caption, string value, double width)
    {
        var input = new TextBox { Text = value, Width = width };
        input.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
        AutomationProperties.SetName(input, L(caption)); _text[key] = input; Field(panel, caption, input);
    }
    private void Number(Panel panel, string key, string caption, int value)
    {
        Text(panel, key, caption, value.ToString(CultureInfo.InvariantCulture), 94);
        _text[key].SetResourceReference(StyleProperty, "FuseSettingsNumberBox");
    }
    private void Toggle(Panel panel, string key, string caption, bool value)
    {
        var toggle = new CheckBox { Content = L(caption), IsChecked = value, Margin = new Thickness(0, 8, 18, 8) };
        toggle.SetResourceReference(StyleProperty, "FuseSettingsToggle");
        _toggles[key] = toggle; panel.Children.Add(toggle);
    }
    private FrameworkElement BuildDetail()
    {
        var panel = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        var source = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        var target = new StackPanel { Margin = new Thickness(10, 0, 0, 0) }; Grid.SetColumn(target, 2);
        var divider = new Border { BorderThickness = new Thickness(1, 0, 0, 0), Margin = new Thickness(0, 4, 0, 6) };
        divider.SetResourceReference(Border.BorderBrushProperty, "BorderDefaultShade003");
        Grid.SetColumn(divider, 1); panel.Children.Add(divider);
        panel.Children.Add(source); panel.Children.Add(target);
        foreach (var input in new[] { _sourcePath, _targetPath, _sourceName, _targetName, _override })
        {
            input.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
            input.Height = 28; input.FontSize = 12; input.Padding = new Thickness(6, 3, 6, 3);
            input.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            input.MinWidth = 0;
            if (!ReferenceEquals(input, _override)) input.SetBinding(ToolTipProperty, new Binding(nameof(TextBox.Text)) { Source = input });
        }
        _sourceName.IsReadOnly = _targetName.IsReadOnly = _sourcePath.IsReadOnly = _targetPath.IsReadOnly = true;
        var before = Label("Avant", 13);
        var after = Label("Destination", 13);
        before.FontWeight = after.FontWeight = FontWeights.SemiBold;
        after.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
        source.Children.Add(before); target.Children.Add(after);
        source.Children.Add(RenameConfirmationDetails.ValueRow("Nom", _sourceName, 58));
        source.Children.Add(RenameConfirmationDetails.ValueRow("Dossier", _sourcePath, 58));
        target.Children.Add(RenameConfirmationDetails.ValueRow("Nom", _targetName, 58));
        target.Children.Add(RenameConfirmationDetails.ValueRow("Dossier", _targetPath, 58));
        AutomationProperties.SetName(_sourceName, L("Nom actuel"));
        AutomationProperties.SetName(_targetName, L("Nom proposé"));
        AutomationProperties.SetName(_sourcePath, L("Dossier actuel"));
        AutomationProperties.SetName(_targetPath, L("Dossier de destination"));
        _detailStatus.Margin = new Thickness(0, 3, 0, 5);
        AutomationProperties.SetLiveSetting(_detailStatus, AutomationLiveSetting.Polite);
        _overrideCaption.Margin = new Thickness(0, 0, 0, 3);
        _overrideCaption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _override.ToolTip = L("Laissez ce champ vide pour utiliser le résultat du modèle.");
        var detail = new StackPanel();
        detail.Children.Add(panel);
        detail.Children.Add(_detailStatus);
        detail.Children.Add(_overrideCaption);
        detail.Children.Add(_override);
        var actions = Wrap();
        actions.Margin = new Thickness(0, 6, 0, 0);
        actions.Children.Add(_chooseCommonDestination);
        actions.Children.Add(_clearCommonDestination);
        _commonDestinationSection.Children.Add(actions);
        _chooseCommonDestination.ToolTip = L("Choisir un seul dossier de destination pour tous les fichiers inclus.");
        _commonDestinationPath.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
        _commonDestinationPath.IsReadOnly = true;
        _commonDestinationPath.Height = 30;
        _commonDestinationPath.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _commonDestinationPath.Margin = new Thickness(0, 5, 0, 4);
        AutomationProperties.SetName(_commonDestinationPath, L("Dossier commun"));
        _commonDestinationSection.Children.Add(_commonDestinationPath);
        var hint = Label("Tous les fichiers inclus iront dans ce dossier, sans sous-dossier. La numérotation, si elle est active, continue sur tout le lot.");
        hint.Margin = new Thickness(0, 4, 0, 5);
        _commonDestinationSection.Children.Add(hint);
        // Keep the explanation and full path collapsed until a folder is chosen.
        hint.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = _commonDestinationPath });
        detail.Children.Add(_commonDestinationSection);
        return detail;
    }

    private string? EffectiveCommonDestination => !On("folders") ? _commonDestination : null;

    private void ChooseCommonDestination()
    {
        if (_initializing || On("folders")) return;
        var selectedFolder = (_grid.SelectedItem as PreviewLine) is { } selected
            ? Path.GetDirectoryName(selected.SourcePath) : null;
        var initial = new[] { EffectiveCommonDestination, selectedFolder, _lastCommonDestination }
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path));
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = L("Choisir le dossier commun") };
        if (initial is not null) picker.InitialDirectory = initial;
        if (SecondaryWindowService.ShowDialog(picker, this) == true) SetCommonDestination(picker.FolderName);
    }

    private void SetCommonDestination(string? path)
    {
        _commonDestination = path;
        if (path is not null) _lastCommonDestination = path;
        UpdateDependencies();
        UpdateDetail();
        InvalidatePreview();
    }

    private void ConfigureGrid()
    {
        _grid.SetResourceReference(StyleProperty, "FuseStatisticsDataGrid");
        AutomationProperties.SetName(_grid, L("Fichiers à renommer et aperçu du résultat"));
        _grid.AutoGenerateColumns = false;
        _grid.IsReadOnly = true;
        _grid.FontSize = 12;
        _grid.MinHeight = 110;
        _grid.CanUserAddRows = _grid.CanUserDeleteRows = _grid.CanUserSortColumns = _grid.CanUserReorderColumns = false;
        _grid.EnableRowVirtualization = _grid.EnableColumnVirtualization = true;
        _grid.SelectionMode = DataGridSelectionMode.Single;
        _grid.SelectionUnit = DataGridSelectionUnit.FullRow;
        _grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        _grid.GridLinesVisibility = DataGridGridLinesVisibility.None;
        VirtualizingPanel.SetVirtualizationMode(_grid, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_grid, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_grid, ScrollBarVisibility.Auto);
        var include = new FrameworkElementFactory(typeof(CheckBox));
        include.SetResourceReference(StyleProperty, "FuseSettingsToggle");
        include.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(PreviewLine.Included)) { Mode = BindingMode.OneWay });
        include.SetBinding(IsEnabledProperty, new Binding(nameof(PreviewLine.CanInclude)));
        include.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(PreviewLine.Before))
        { StringFormat = L("Inclure : {0}") });
        _grid.Columns.Add(new DataGridTemplateColumn { Header = L("Inclure"), Width = 80,
            CellTemplate = new DataTemplate { VisualTree = include } });
        Column("N°", nameof(PreviewLine.Sequence), 44);
        _seasonColumn = Column("Saison", nameof(PreviewLine.Season), 62);
        _seasonColumn.Visibility = Visibility.Collapsed;
        var source = new FrameworkElementFactory(typeof(StackPanel));
        source.SetBinding(ToolTipProperty, new Binding(nameof(PreviewLine.SourcePath)));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(PreviewLine.Before)));
        name.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap); source.AppendChild(name);
        var kind = new FrameworkElementFactory(typeof(TextBlock));
        kind.SetBinding(TextBlock.TextProperty, new Binding(nameof(PreviewLine.Kind)));
        kind.SetValue(TextBlock.FontSizeProperty, 11d); kind.SetValue(MarginProperty, new Thickness(0, 3, 0, 0));
        kind.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary"); source.AppendChild(kind);
        _grid.Columns.Add(new DataGridTemplateColumn { Header = L("Avant"), MinWidth = 110,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star), CellTemplate = new DataTemplate { VisualTree = source } });
        Column("Après", nameof(PreviewLine.After), 1.3, nameof(PreviewLine.TargetPath), star: true, wrap: true);
        Column("Résultat", nameof(PreviewLine.Status), 150, nameof(PreviewLine.Status), wrap: true, status: true);
    }

    private DataGridTextColumn Column(string header, string property, double width, string? tooltip = null,
        bool star = false, bool wrap = false, bool accent = false, bool status = false)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis));
        if (wrap) style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        if (tooltip is not null) style.Setters.Add(new Setter(ToolTipProperty, new Binding(tooltip)));
        if (accent) style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("IconAccentBrush")));
        if (status)
        {
            var error = new DataTrigger { Binding = new Binding(nameof(PreviewLine.HasError)), Value = true };
            error.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Warning")));
            style.Triggers.Add(error);
        }
        var column = new DataGridTextColumn { Header = L(header), Binding = new Binding(property),
            Width = new DataGridLength(width, star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel),
            MinWidth = star ? 90 : 0, ElementStyle = style };
        _grid.Columns.Add(column);
        return column;
    }

    private void UpdateDetail()
    {
        var line = _grid.SelectedItem as PreviewLine;
        var path = line?.SourcePath;
        _updatingDetail = true;
        try
        {
            var final = _validPreview ? line?.TargetPath : null;
            _sourceName.Text = line?.Before ?? "—";
            _sourcePath.Text = string.IsNullOrWhiteSpace(path) ? "—" : Path.GetDirectoryName(path) ?? path;
            _targetName.Text = string.IsNullOrWhiteSpace(final) ? "—" : Path.GetFileName(final);
            _targetPath.Text = string.IsNullOrWhiteSpace(final) ? "—" : Path.GetDirectoryName(final) ?? final;
            var sameFolder = !string.IsNullOrWhiteSpace(final) &&
                string.Equals(_sourcePath.Text, _targetPath.Text, StringComparison.OrdinalIgnoreCase);
            _detailStatus.Text = line is null ? "" : !_validPreview ? L("Aperçu du résultat — actualisation…") :
                line.Status + (sameFolder ? " · " + L("Dossier inchangé") : "");
            _overrideCaption.Text = L(On("keep") || EffectiveCommonDestination is not null ? "Nom personnalisé (facultatif)" : "Nom ou chemin personnalisé (facultatif)");
            _override.ToolTip = L(EffectiveCommonDestination is not null
                ? "Le nom personnalisé est conservé, mais le dossier commun remplace les chemins individuels."
                : "Laissez ce champ vide pour utiliser le résultat du modèle.");
            AutomationProperties.SetName(_override, _overrideCaption.Text);
            _override.IsEnabled = line is { IsOperation: true, Included: true };
            if (_detailPath != path)
            {
                _detailPath = path;
                _override.Text = path is not null ? _overrides.GetValueOrDefault(path, "") : "";
            }
        }
        finally { _updatingDetail = false; }
        UpdateLiveResult();
    }

    private void ShowRows(IEnumerable<MediaRenameRow> rows)
    {
        var selected = (_grid.SelectedItem as PreviewLine)?.SourcePath;
        var snapshot = rows.ToArray();
        foreach (var row in snapshot.Where(row => row.Source.IsAssociated))
            _knownSeasonSidecars[row.CurrentPath] = row.Source;
        var lines = snapshot.SelectMany(row => new[] { new PreviewLine(row) }
            .Concat(row.FolderMembers.Select(member => new PreviewLine(row, member)))).ToArray();
        var retained = lines.FirstOrDefault(line => string.Equals(line.SourcePath, selected, StringComparison.OrdinalIgnoreCase));
        _grid.ItemsSource = lines;
        _grid.SelectedItem = retained ?? lines.FirstOrDefault();
        if (retained is not null) _grid.ScrollIntoView(retained);
        UpdateDetail();
        RefreshSeasonSelection();
    }

    private void ShowInitialRows()
    {
        var sources = CurrentSources().Select((source, index) => new MediaRenameRow
            { Source = source, Included = !_excluded.Contains(source.Path), Order = index + 1 }).ToArray();
        UpdatePreferenceScope(sources.Length);
        ShowRows(sources);
    }

    private IEnumerable<MediaRenameCandidate> CurrentSources() => _candidates
        .Where(source => !source.IsAssociated && source.IsDirectory == On("folders"))
        .DistinctBy(source => source.Path, StringComparer.OrdinalIgnoreCase);

    private void SelectAll(bool included)
    {
        foreach (var path in CurrentSources().Select(source => source.Path)
            .Concat(_rows.Where(row => row.Source.IsAssociated).Select(row => row.CurrentPath)))
        {
            if (included && !_unavailable.Contains(path))
                _excluded.Remove(path); else _excluded.Add(path);
        }
        // When parents are excluded, their sidecars aren't regenerated. Clear
        // their prior exclusions as well when explicitly selecting the whole lot.
        if (included)
        {
            _excluded.Clear();
            _excluded.UnionWith(_unavailable);
        }
        InvalidatePreview();
    }
    private bool On(string key) => _toggles[key].IsChecked == true;
    private string Value(string key) => _text[key].Text;
    private int Numeric(string key, int min = 0, int max = 1000000)
    {
        if (int.TryParse(Value(key), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max) return number;
        throw new ArgumentException($"{AutomationProperties.GetName(_text[key])} : {min}–{max}.");
    }
    private void Changed(string key)
    {
        if (_restoringSettings) return;
        if (key == "folders")
        {
            if (On("folders")) { _filePattern = Value("pattern"); _text["pattern"].Text = _folderPattern; }
            else { _folderPattern = Value("pattern"); _text["pattern"].Text = _filePattern; }
            ShowInitialRows();
        }
        UpdateDependencies(); RefreshOptionIndicators();
        if (key == "simulation") UpdateSummary();
        else InvalidatePreview();
        SchedulePreferenceSave();
    }
    private void UpdateDependencies()
    {
        void Enabled(string key, bool value)
        {
            var control = _text.GetValueOrDefault(key) as FrameworkElement ?? _toggles.GetValueOrDefault(key);
            if (control is null) return;
            // Disable the labelled field, not just its editor.
            if (control.Parent is StackPanel field && _text.ContainsKey(key)) field.IsEnabled = value;
            else control.IsEnabled = value;
        }
        foreach (var key in new[] { "start", "step", "digits", "reset", "sequence", "numberName" }) Enabled(key, On("number"));
        foreach (var key in new[] { "find", "replacement", "regex" }) Enabled(key, On("replace"));
        Enabled("pattern", On("template")); ((FrameworkElement)_preset.Parent).IsEnabled = On("template");
        var common = EffectiveCommonDestination;
        _commonDestinationSection.Visibility = On("folders") ? Visibility.Collapsed : Visibility.Visible;
        _chooseCommonDestination.IsEnabled = !_initializing;
        _commonDestinationPath.Visibility = _clearCommonDestination.Visibility = common is null ? Visibility.Collapsed : Visibility.Visible;
        _commonDestinationPath.Text = common ?? "";
        _commonDestinationPath.ToolTip = common;
        Enabled("reset", On("number") && common is null);
        Enabled("keep", common is null);
        _destinationEditor.Visibility = On("keep") || common is not null ? Visibility.Collapsed : Visibility.Visible;
        _location.Text = common is null
            ? L(On("keep") ? "Destination : dossier actuel" : "Changement de dossier autorisé — voir les chemins finaux.")
            : LocalizationService.Format("Dossier commun : {0}", Path.GetFileName(Path.TrimEndingDirectorySeparator(common)) is { Length: > 0 } name ? name : common);
        _location.ToolTip = common;
        Enabled("subtitles", !On("folders"));
        Enabled("deleteCount", On("delete")); ((FrameworkElement)_deleteMode.Parent).IsEnabled = On("delete");
        Enabled("deletePosition", On("delete") && _deleteMode.SelectedIndex == 0);
        Enabled("deleteEnd", On("delete") && _deleteMode.SelectedIndex == 0);
        Enabled("marker", On("delete") && _deleteMode.SelectedIndex != 0);
        foreach (var key in new[] { "moveFrom", "moveCount", "moveTo", "moveFromEnd", "moveToEnd" }) Enabled(key, On("move"));
    }
    private MediaRenameOptions Options() => new()
    {
        UseTemplate = On("template"),
        Template = Value("pattern"),
        Root = On("keep") ? "" : Value("root"),
        CommonDestination = EffectiveCommonDestination,
        KeepLocation = On("keep"),
        FoldersOnly = On("folders"),
        IncludeSubtitles = On("subtitles") && !On("folders"),
        Order = _order.SelectedIndex,
        Numbering = On("number"),
        Start = On("number") ? Numeric("start") : 1,
        Increment = On("number") ? Numeric("step", 1) : 1,
        Digits = On("number") ? Numeric("digits", 1, 12) : 2,
        ResetPerFolder = On("reset"),
        NumberPattern = Value("sequence"),
        NumberNameOverride = Value("numberName"),
        TokenTextOverrides = TemplateValueOverrides(),
        TokenNumberDigits = TemplateNumberPresentation(),
        TokenNumberPrefixes = TemplateNumberPrefixes(),
        Prefix = Value("prefix"),
        Suffix = Value("suffix"),
        Replace = On("replace"),
        Regex = On("regex"),
        Find = Value("find"),
        Replacement = Value("replacement"),
        Delete = On("delete"),
        DeletePosition = On("delete") && _deleteMode.SelectedIndex == 0 ? Numeric("deletePosition") : 0,
        DeleteCount = On("delete") ? Numeric("deleteCount") : 0,
        DeleteFromEnd = On("deleteEnd"),
        DeleteMode = _deleteMode.SelectedIndex,
        DeleteMarker = Value("marker"),
        Move = On("move"),
        MoveFrom = On("move") ? Numeric("moveFrom") : 0,
        MoveCount = On("move") ? Numeric("moveCount") : 0,
        MoveTo = On("move") ? Numeric("moveTo") : 0,
        MoveFromEnd = On("moveFromEnd"),
        MoveToEnd = On("moveToEnd")
    };
    private void InvalidatePreview()
    {
        if (_initializing || _closed) return;
        SchedulePreferenceSave();
        RefreshSeasonSelection();
        _ = GeneratePreviewAsync(debounce: true);
    }

    private async Task GeneratePreviewAsync(bool addSuffix = false, bool debounce = false)
    {
        if (_closed) return;
        var generation = ++_generation;
        _request?.Cancel();
        using var request = new CancellationTokenSource();
        _request = request;
        _busy = true; _validPreview = false; _apply.IsEnabled = false;
        _previewHeader.Text = L("Aperçu du résultat — actualisation…");
        _summary.Text = L("Mise à jour de l’aperçu… Les anciens résultats ne peuvent pas être appliqués.");
        UpdateDetail();
        try
        {
            if (debounce) await Task.Delay(160, request.Token);
            var options = Options();
            var excluded = new HashSet<string>(_excluded, StringComparer.OrdinalIgnoreCase);
            var overrides = new Dictionary<string, string>(_overrides, StringComparer.OrdinalIgnoreCase);
            var rows = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.preview",
                BackgroundWorkPriority.Visible, BackgroundResource.Disk, token =>
                {
                    var proposed = MediaRenameService.CreatePreview(_candidates, options, excluded, token, overrides);
                    if (!addSuffix) return Task.FromResult((Rows: proposed, Changes: new Dictionary<string, string>()));
                    var resolved = MediaRenameService.CreatePreview(_candidates, options, excluded, token, overrides, addSuffix: true);
                    var originalPaths = proposed.ToDictionary(row => row.CurrentPath, row => row.ProposedPath, StringComparer.OrdinalIgnoreCase);
                    var changes = resolved.Where(row => !row.Source.IsAssociated &&
                        originalPaths.GetValueOrDefault(row.CurrentPath) != row.ProposedPath)
                        .ToDictionary(row => row.CurrentPath,
                            row => options.KeepLocation ? row.ProposedName : row.ProposedPath, StringComparer.OrdinalIgnoreCase);
                    return Task.FromResult((Rows: resolved, Changes: changes));
                }, cancellationToken: request.Token);
            if (_closed || generation != _generation) return;
            _rows = rows.Rows;
            foreach (var (path, value) in rows.Changes) _overrides[path] = value;
            if (rows.Changes.Count > 0) _detailPath = null;
            _validPreview = true;
            _previewHeader.Text = L("Aperçu du résultat");
            ShowRows(_rows);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_closed && generation == _generation)
            {
                ShowInitialRows();
                _previewHeader.Text = L("Aperçu du résultat — à corriger");
                _summary.Text = L("Aperçu impossible : ") + L(error.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            if (!_closed && generation == _generation)
            {
                _busy = false;
                if (_validPreview) UpdateSummary();
                UpdateLiveResult();
            }
        }
    }

    private async Task ApproveAsync()
    {
        if (_closed || _busy || !_validPreview || !_apply.IsEnabled || _activeOption is not null) return;
        var generation = ++_generation;
        var approved = _rows.Where(row => row.Included).Select(MediaRenameService.CopyRow).ToArray();
        using var request = new CancellationTokenSource();
        _request = request;
        _busy = true; _apply.IsEnabled = false;
        _summary.Text = L("Vérification des fichiers avant confirmation…");
        try
        {
            var matches = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.preview.recheck",
                BackgroundWorkPriority.Visible, BackgroundResource.Disk,
                token => Task.FromResult(MediaRenameService.ApprovedPreviewStillMatches(approved, token)),
                cancellationToken: request.Token);
            if (_closed || generation != _generation) return;
            if (matches)
            {
                if (On("simulation")) return;
                var accepted = approved.Where(row => row.CanApply).ToArray();
                if (accepted.Length == 0 || approved.Any(row => !row.CanApply && row.Status != "Inchangé")) return;
                var confirmation = new ConfirmCloseDialog("Valider le renommage",
                    LocalizationService.Format("Appliquer {0} renommage(s) ?", accepted.Length),
                    "Une sauvegarde et une entrée du journal seront créées. Annulation possible tant que les chemins restent disponibles.",
                    accepted.Length == 1 ? "Confirmer le renommage" : LocalizationService.Format("Renommer {0} éléments", accepted.Length),
                    destructive: true, requireExplicitConfirmation: true);
                confirmation.SetReturnAction();
                confirmation.SetStructuredDetails(RenameConfirmationDetails.Create(accepted));
                if (SecondaryWindowService.ShowDialog(confirmation, this) != true || _closed || generation != _generation)
                    return;

                ApprovedRows = approved;
                DialogResult = true;
                return;
            }
            await GeneratePreviewAsync();
            if (!_closed && _generation == generation + 1)
                _summary.Text = L("Les fichiers ou les destinations ont changé. Vérifiez le nouvel aperçu avant de confirmer.") + "\n" + _summary.Text;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_closed && generation == _generation)
            {
                _validPreview = false;
                _summary.Text = L("Vérification impossible : ") + L(error.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            if (!_closed && generation == _generation)
            {
                _busy = false;
                if (_validPreview) UpdateSummary();
            }
        }
    }

    private void UpdateSummary()
    {
        if (!_validPreview) { _apply.IsEnabled = false; return; }
        var included = _rows.Where(row => row.Included).ToArray();
        var files = included.Count(row => !row.Source.IsDirectory);
        var folders = included.Length - files;
        var readyFiles = included.Count(row => row.CanApply && !row.Source.IsDirectory);
        var readyFolders = included.Count(row => row.CanApply && row.Source.IsDirectory);
        var unchanged = included.Count(row => row.Status == "Inchangé");
        var conflicts = included.Length - readyFiles - readyFolders - unchanged;
        var members = included.Sum(row => row.FolderMembers.Count(member => !member.IsDirectory));
        var selected = On("folders") ? folders : files;
        _summary.Text = LocalizationService.Format(On("folders") ? "{0} dossier(s) sélectionné(s)" : "{0} fichier(s) sélectionné(s)", selected)
            + " · " + LocalizationService.Format("{0} prêt(s) · {1} inchangé(s) · {2} conflit(s)", readyFiles + readyFolders, unchanged, conflicts);
        if (members > 0) _summary.Text += " · " + LocalizationService.Format("{0} fichier(s) suivent leur dossier", members);
        var missing = CurrentSources().Count(source => source.MissingSource);
        if (missing > 0) _summary.Text += " · " + LocalizationService.Format("{0} introuvable(s), exclu(s)", missing);
        if (_rows.Count == 0) _summary.Text += "\n" + L("Aucun élément pour ce mode.");
        else if (On("simulation")) _summary.Text += "\n" + L("Simulation active. Désactivez-la dans Paramètres › Simulation et validation pour renommer.");
        if (_activeOption is not null) _summary.Text += "\n" + L("Fermez le panneau pour vérifier le résultat Avant / Après.");
        _apply.Content = readyFolders > 0
            ? readyFolders == 1 ? L("Renommer le dossier") : LocalizationService.Format("Renommer {0} dossiers", readyFolders)
            : readyFiles == 1 ? L("Renommer le fichier") : readyFiles > 1
                ? LocalizationService.Format("Renommer {0} fichiers", readyFiles) : L("Renommer");
        _apply.IsEnabled = !_busy && !On("simulation") && _activeOption is null && readyFiles + readyFolders > 0 && conflicts == 0;
    }
    private async Task LoadPresetsAsync(MediaRenamePreset initial = MediaRenamePreset.Custom, string? selectedId = null)
    {
        var saved = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.templates", BackgroundWorkPriority.Visible,
            BackgroundResource.Sql, _ => Task.FromResult(MediaRenameTemplateStore.Load()));
        var presentations = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.template.presentation", BackgroundWorkPriority.Visible,
            BackgroundResource.Disk, _ => Task.FromResult(MediaRenamePreferenceStore.LoadTemplatePresentations()));
        if (_closed) return;
        var choices = new List<PresetChoice> { new(MediaRenamePreset.Movie, L("Film")), new(MediaRenamePreset.Series, L("Série")),
            new(MediaRenamePreset.AnimeSeasons, L("Anime — saisons")), new(MediaRenamePreset.AnimeAbsolute, L("Anime — numérotation absolue")),
            new(MediaRenamePreset.Custom, L("Personnalisé")) };
        choices.AddRange(saved.Select(item => new PresetChoice(MediaRenamePreset.Custom, item.Name, item.Id, item.Pattern,
            presentations.TryGetValue(item.Id, out var presentation) && presentation.Pattern == item.Pattern ? presentation : null)));
        _loadingPresets = true;
        try
        {
            // Replacing the list must not feed an intermediate preset back into
            // the user's format, even during an asynchronous save/load.
            _preset.ItemsSource = choices;
            _preset.SelectedItem = choices.FirstOrDefault(item => selectedId is null ? item.Value == initial && item.Id is null : item.Id == selectedId);
        }
        finally { _loadingPresets = false; }
        SchedulePreferenceSave();
    }
    private async Task SaveTemplateAsync()
    {
        if (MediaRenameService.ValidateTemplate(Value("pattern")) is { } error) { _summary.Text = L(error); return; }
        string pattern;
        MediaRenameTemplatePresentation presentation;
        try
        {
            var editorPattern = Value("pattern");
            var digits = TemplateNumberPresentation(validateInactive: true);
            var prefixes = TemplateNumberPrefixes(validateInactive: true);
            pattern = MediaRenameService.CaptureNumberPresentation(editorPattern, digits, prefixes);
            presentation = new() { Pattern = pattern, EditorPattern = editorPattern, Digits = digits, Prefixes = prefixes };
        }
        catch (ArgumentException invalid) { _summary.Text = L(invalid.Message); return; }
        var selected = _preset.SelectedItem as PresetChoice;
        var prompt = new Window { Title = L("Enregistrer le modèle de renommage"), Width = 480, Height = 260, ResizeMode = ResizeMode.NoResize };
        var layout = new StackPanel { Margin = new Thickness(18) }; SecondaryWindowFrame.Attach(prompt, layout);
        layout.Children.Add(Label("Nom dans la liste des modèles"));
        Hint(layout, "Ce libellé sert à retrouver le modèle. Il ne fait pas partie du nom des fichiers.");
        var input = new TextBox { Text = selected?.Id is not null ? selected.Name : "" };
        input.MaxLength = 80;
        input.SetResourceReference(StyleProperty, "SecondaryDialogTextBox"); layout.Children.Add(input);
        var save = Button("Enregistrer", "FuseAccentButton"); layout.Children.Add(save);
        save.Click += (_, _) => { if (input.Text.Trim().Length is >= 1 and <= 80) prompt.DialogResult = true; else input.Focus(); };
        prompt.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (SecondaryWindowService.ShowDialog(prompt, this) != true) return;
        var name = input.Text;
        try
        {
            var saved = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.template.save", BackgroundWorkPriority.Visible,
                BackgroundResource.Sql, _ => Task.FromResult(MediaRenameTemplateStore.Save(selected?.Id, name, pattern)));
            var remembered = await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.template.presentation.save", BackgroundWorkPriority.Visible,
                BackgroundResource.Disk, _ => Task.FromResult(MediaRenamePreferenceStore.SaveTemplatePresentation(saved.Id, presentation)));
            await LoadPresetsAsync(selectedId: saved.Id);
            if (!remembered && !_closed) _summary.Text = L("Modèle enregistré. La séparation des libellés n’a pas pu être mémorisée ; le format complet reste conservé.");
        }
        catch (Exception failure) { if (!_closed) _summary.Text = L("Enregistrement impossible : ") + failure.Message; }
    }
    private async Task DeleteTemplateAsync()
    {
        if (_preset.SelectedItem is not PresetChoice { Id: not null } choice) { _summary.Text = L("Sélectionnez d’abord un modèle personnel."); return; }
        var confirm = new ConfirmCloseDialog(L("Supprimer un modèle"), choice.Name,
            L("Les fichiers ne seront pas modifiés."), L("Supprimer"), destructive: true);
        if (SecondaryWindowService.ShowDialog(confirm, this) != true) return;
        try
        {
            await BackgroundTaskScheduler.Shared.ScheduleAsync("rename.template.delete", BackgroundWorkPriority.Visible,
                BackgroundResource.Sql, _ => { MediaRenameTemplateStore.Delete(choice.Id); return Task.CompletedTask; });
            await LoadPresetsAsync();
        }
        catch (Exception error) { if (!_closed) _summary.Text = L("Suppression impossible : ") + error.Message; }
    }
}
