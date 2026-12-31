using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed class ChapterSkipDialog : Window
{
    private const string KeyPrefix = "Settings.ChapterSkip.";
    private const string AllLanguages = "all";
    private readonly string[] _languageOptions;
    private readonly IReadOnlyDictionary<string, ChapterSkipName> _inherited;
    private readonly Dictionary<string, ChapterSkipName> _names;
    private readonly StackPanel _list = new();
    private readonly bool _mediaRules;
    private string _shownLanguage = AllLanguages;
    internal ChapterSkipProfile Result { get; private set; }

    internal ChapterSkipDialog(ChapterSkipSettings settings, string? mediaKey = null, string? mediaTitle = null)
    {
        Title = L(mediaKey is null ? "ConfigureLabel" : "Title");
        Width = 680; Height = 700; MinWidth = 510; MinHeight = 480;
        _mediaRules = mediaKey is not null;
        Result = mediaKey is null ? settings.Global ?? new() : settings.ForMedia(mediaKey);
        _inherited = settings.EffectiveNames(mediaKey, inheritedOnly: true);
        _names = new(settings.EffectiveNames(mediaKey), StringComparer.OrdinalIgnoreCase);
        _languageOptions = [AllLanguages, .. ChapterSkipVocabulary.ImportLanguages, ChapterSkipVocabulary.Unclassified];
        if (_names.Values.Any(name => name.Language == ChapterSkipVocabulary.Italian))
            _languageOptions = [AllLanguages, .. ChapterSkipVocabulary.ImportLanguages, ChapterSkipVocabulary.Italian, ChapterSkipVocabulary.Unclassified];

        var shell = new Grid { Margin = new Thickness(16) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            shell.RowDefinitions.Add(new RowDefinition { Height = height });
        SecondaryWindowService.SetAdaptiveContent(this, true);
        SecondaryWindowFrame.Attach(this, shell);

        var header = new StackPanel();
        shell.Children.Add(header);
        Func<bool?>? intro = null, recap = null, credits = null, protectedScenes = null;
        if (_mediaRules)
        {
            var title = new TextBlock { Text = mediaTitle, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            LocalizationService.SetPreserveUserText(title, true);
            header.Children.Add(title);
            intro = AddOverride(header, L("IntroOption"), Result.SkipIntro, settings.Global?.SkipIntro == true);
            recap = AddOverride(header, L("RecapOption"), Result.SkipRecap, settings.Global?.SkipRecap == true);
            credits = AddOverride(header, L("CreditsOption"), Result.SkipCredits, settings.Global?.SkipCredits == true);
            protectedScenes = AddOverride(header, L("ProtectedSceneOption"), Result.SkipProtectedScenes,
                settings.Global?.SkipProtectedScenes == true);
        }
        var guidance = new TextBlock { Text = L("RulesHelp"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 8) };
        guidance.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        header.Children.Add(guidance);
        header.Children.Add(new TextBlock { Text = L("Names"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) });
        var languageBar = new DockPanel { Margin = new Thickness(0, 1, 0, 6), LastChildFill = false };
        header.Children.Add(languageBar);
        var import = CreateButton("Settings.ChapterSkip.ImportLanguage");
        DockPanel.SetDock(import, Dock.Right);
        import.Margin = new Thickness(6, 0, 0, 0);
        languageBar.Children.Add(import);
        var languageLabel = new TextBlock { Text = L("LanguageList"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        languageBar.Children.Add(languageLabel);
        var languages = CreateCombo(_languageOptions.Select(LanguageLabel), L("LanguageList"));
        languages.Width = 144;
        languages.SelectedIndex = Array.IndexOf(_languageOptions, _shownLanguage);
        languageBar.Children.Add(languages);
        var languageNote = new TextBlock { Text = L("LanguageHelp"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        languageNote.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        header.Children.Add(languageNote);
        var form = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var add = CreateButton("Common.Add");
        DockPanel.SetDock(add, Dock.Right);
        add.Margin = new Thickness(6, 0, 0, 0);
        form.Children.Add(add);
        var kinds = CreateCombo(Enum.GetValues<ChapterSkipKind>().Select(KindLabel), L("Kind"));
        kinds.Width = 150; kinds.SelectedIndex = 0;
        DockPanel.SetDock(kinds, Dock.Right); kinds.Margin = new Thickness(6, 0, 0, 0);
        form.Children.Add(kinds);
        var input = new TextBox { MaxLength = 120, ToolTip = L("NameHint"), VerticalContentAlignment = VerticalAlignment.Center };
        input.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
        AutomationProperties.SetName(input, L("NameHint")); form.Children.Add(input);
        header.Children.Add(new TextBlock { Text = L("NameHint"), Margin = new Thickness(0, 0, 0, 3) });
        header.Children.Add(form);
        var warning = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        header.Children.Add(warning);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        feedback.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        header.Children.Add(feedback);

        var scroll = new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); shell.Children.Add(scroll);
        RenderNames();
        languages.SelectionChanged += (_, _) =>
        {
            if (languages.SelectedIndex < 0) return;
            _shownLanguage = _languageOptions[languages.SelectedIndex];
            feedback.Visibility = Visibility.Collapsed;
            RenderNames();
            scroll.ScrollToTop();
        };
        import.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = import, Placement = PlacementMode.Bottom };
            menu.SetResourceReference(StyleProperty, "FuzeContextMenuStyle");
            foreach (var language in ChapterSkipVocabulary.ImportLanguages)
            {
                var canAdd = ChapterSkipVocabulary.ImportableNames(language).Any(name => !_names.ContainsKey(name.Name));
                var choice = new MenuItem
                {
                    Header = canAdd ? LanguageLabel(language) :
                        LocalizationService.FormatKey("Settings.ChapterSkip.LanguageIncluded", LanguageLabel(language)),
                    IsEnabled = canAdd
                };
                choice.Click += (_, _) => ImportVocabulary(language);
                menu.Items.Add(choice);
            }
            menu.IsOpen = true;
        };
        add.Click += (_, _) => AddName();
        input.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter)
                return;
            e.Handled = true;
            AddName();
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        Grid.SetRow(actions, 2); shell.Children.Add(actions);
        var cancel = CreateButton("Common.Cancel"); cancel.IsCancel = true; actions.Children.Add(cancel);
        var save = CreateButton("Common.Save", accent: true); save.Margin = new Thickness(6, 0, 0, 0); actions.Children.Add(save);
        save.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(input.Text))
            {
                Warn("PendingName");
                input.Focus();
                return;
            }
            Result = (Result with
            {
                SkipIntro = intro is null ? Result.SkipIntro : intro(),
                SkipRecap = recap is null ? Result.SkipRecap : recap(),
                SkipCredits = credits is null ? Result.SkipCredits : credits(),
                SkipProtectedScenes = protectedScenes is null ? Result.SkipProtectedScenes : protectedScenes(),
                Names = _names.Values
                    .Where(name => !_inherited.TryGetValue(name.Name, out var original) || name != original).ToArray(),
                RemovedNames = (Result.RemovedNames ?? []).Concat(_inherited.Keys)
                    .Where(name => !_names.ContainsKey(name)).ToArray()
            }).ValidatedCopy();
            DialogResult = true;
        };

        void Warn(string key)
        {
            feedback.Visibility = Visibility.Collapsed;
            warning.Text = L(key); warning.Visibility = Visibility.Visible;
        }
        void AddName()
        {
            var name = ChapterSkipProfile.NormalizeName(input.Text);
            if (name.Length == 0) { Warn("EmptyName"); return; }
            if (_names.ContainsKey(name)) { Warn("DuplicateName"); return; }
            _names.Add(name, new(name, (ChapterSkipKind)Math.Max(0, kinds.SelectedIndex),
                Language: ChapterSkipVocabulary.Unclassified));
            input.Clear();
            warning.Visibility = Visibility.Collapsed;
            feedback.Visibility = Visibility.Collapsed;
            if (_shownLanguage is not (AllLanguages or ChapterSkipVocabulary.Unclassified))
                languages.SelectedIndex = Array.IndexOf(_languageOptions, ChapterSkipVocabulary.Unclassified);
            RenderNames();
            input.Focus();
        }

        void ImportVocabulary(string language)
        {
            int added = 0;
            foreach (var name in ChapterSkipVocabulary.ImportableNames(language))
                if (_names.TryAdd(name.Name, name)) ++added;
            warning.Visibility = Visibility.Collapsed;
            languages.SelectedIndex = Array.IndexOf(_languageOptions, language);
            if (added == 0) return;
            RenderNames();
            scroll.ScrollToTop();
            feedback.Text = LocalizationService.FormatKey("Settings.ChapterSkip.LanguageAdded", LanguageLabel(language), added);
            feedback.Visibility = Visibility.Visible;
        }
    }

    private void RenderNames()
    {
        _list.Children.Clear();
        var header = CreateNameRow();
        AddColumnLabel(header, 0, L("NameColumn"));
        AddColumnLabel(header, 1, L("KindColumn"));
        AddColumnLabel(header, 2, L("LanguageColumn"));
        _list.Children.Add(header);
        var names = _names.Values.Where(name => _shownLanguage == AllLanguages ||
                ChapterSkipVocabulary.IsInLanguage(name, _shownLanguage))
            .OrderBy(name => name.Kind).ThenBy(name => name.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        foreach (var name in names)
        {
            var row = CreateNameRow();
            _list.Children.Add(row);
            var title = new TextBlock
            {
                Text = name.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = !_mediaRules && !name.Enabled ? name.Name + " · " + L("Disabled") : name.Name,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
            };
            if (!_mediaRules && !name.Enabled)
                title.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            LocalizationService.SetPreserveUserText(title, true);
            row.Children.Add(title);
            var kind = new TextBlock { Text = KindLabel(name.Kind), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(kind, 1); row.Children.Add(kind);
            var language = new TextBlock
            {
                Text = name.Language switch
                {
                    ChapterSkipVocabulary.Shared => "FR / EN",
                    null or ChapterSkipVocabulary.Unclassified => "—",
                    _ => name.Language.ToUpperInvariant()
                },
                ToolTip = LanguageLabel(name.Language ?? ChapterSkipVocabulary.Unclassified),
                VerticalAlignment = VerticalAlignment.Center
            };
            language.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            LocalizationService.SetPreserveUserText(language, true);
            Grid.SetColumn(language, 2); row.Children.Add(language);
            if (_mediaRules)
            {
                var toggle = CreateToggle(name.Enabled, name.Name);
                LocalizationService.SetPreserveUserText(toggle, true);
                Grid.SetColumn(toggle, 3); row.Children.Add(toggle);
                toggle.Click += (_, _) => _names[name.Name] = name with { Enabled = toggle.IsChecked == true };
            }

            // Series may override inherited words with On/Off, without
            // deleting the global vocabulary. Their own words remain removable.
            if (_mediaRules && _inherited.ContainsKey(name.Name)) continue;
            var remove = new Button
            {
                Content = CardActionIconCatalog.DeleteGlyph, FontFamily = new FontFamily("Segoe Fluent Icons"),
                FontSize = 15, Padding = new Thickness(4), Width = 32, Height = 29,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = LocalizationService.FormatKey(KeyPrefix + "RemoveNamed", name.Name)
            };
            remove.SetResourceReference(StyleProperty, "FuseIconButton");
            AutomationProperties.SetName(remove, (string)remove.ToolTip);
            LocalizationService.SetPreserveUserText(remove, true);
            Grid.SetColumn(remove, _mediaRules ? 4 : 3); row.Children.Add(remove);
            remove.Click += (_, _) =>
            {
                _names.Remove(name.Name);
                RenderNames();
            };
        }
        if (names.Length == 0)
        {
            var empty = new TextBlock { Text = L("EmptyLanguage"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            _list.Children.Add(empty);
        }
    }

    private Grid CreateNameRow()
    {
        var row = new Grid { Margin = new Thickness(0, 3, 8, 3), MinHeight = 28 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        if (_mediaRules)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        return row;
    }

    private static void AddColumnLabel(Grid row, int column, string text)
    {
        var label = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Grid.SetColumn(label, column);
        row.Children.Add(label);
    }

    private static Func<bool?> AddOverride(Panel parent, string label, bool? value, bool globalValue)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        var combo = CreateCombo([L(globalValue ? "InheritOn" : "InheritOff"), L("Enabled"), L("Disabled")], label);
        combo.Width = 178;
        combo.SelectedIndex = value is null ? 0 : value.Value ? 1 : 2;
        DockPanel.SetDock(combo, Dock.Right); row.Children.Add(combo);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        parent.Children.Add(row);
        return () => combo.SelectedIndex == 0 ? null : combo.SelectedIndex == 1;
    }

    private static CheckBox CreateToggle(bool enabled, string label)
    {
        var toggle = new CheckBox { IsChecked = enabled, VerticalAlignment = VerticalAlignment.Center };
        toggle.SetResourceReference(StyleProperty, "FuseSettingsToggle");
        AutomationProperties.SetName(toggle, label);
        return toggle;
    }

    private static ComboBox CreateCombo(IEnumerable<string> options, string label)
    {
        var combo = new ComboBox { ItemsSource = options };
        combo.SetResourceReference(StyleProperty, "SecondaryDialogComboBox");
        AutomationProperties.SetName(combo, label);
        return combo;
    }

    private static Button CreateButton(string key, bool accent = false)
    {
        var button = new Button { Content = LocalizationService.GetKey(key), Padding = new Thickness(9, 5, 9, 5) };
        button.SetResourceReference(StyleProperty, accent ? "FuseAccentButton" : "FuseButton");
        return button;
    }

    private static string KindLabel(ChapterSkipKind kind) => L(kind.ToString());
    private static string LanguageLabel(string code) => code switch
    {
        AllLanguages => L("AllLanguages"),
        ChapterSkipVocabulary.Shared => L("LanguageShared"),
        ChapterSkipVocabulary.French => LocalizationService.GetKey("Settings.ChapterSkip.LanguageFrench"),
        ChapterSkipVocabulary.English => LocalizationService.GetKey("Settings.ChapterSkip.LanguageEnglish"),
        ChapterSkipVocabulary.Spanish => LocalizationService.GetKey("Settings.ChapterSkip.LanguageSpanish"),
        ChapterSkipVocabulary.Italian => LocalizationService.GetKey("Settings.ChapterSkip.LanguageItalian"),
        ChapterSkipVocabulary.Japanese => LocalizationService.GetKey("Settings.ChapterSkip.LanguageJapanese"),
        _ => LocalizationService.GetKey("Settings.ChapterSkip.LanguageUnclassified")
    };
    private static string L(string key) => LocalizationService.GetKey(KeyPrefix + key);
}
