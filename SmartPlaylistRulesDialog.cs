using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

/// <summary>Editable ET/OU rule tree for a smart playlist.</summary>
internal sealed class SmartPlaylistRulesDialog : Window
{
    private readonly SmartPlaylistRuleGroup _working;
    private readonly SmartPlaylistService.Field[] _displayFields = SmartPlaylistService.Fields
        .Select(field => field with { Label = LocalizationService.Get(field.Label) }).ToArray();
    private readonly StackPanel _rulesHost = new();
    private readonly TextBlock _error = new()
    {
        Foreground = global::FusePlayer.Services.ThemeService.Brush("AccentPrimaryShade022"), Margin = new Thickness(0, 8, 0, 0),
        TextWrapping = TextWrapping.Wrap
    };
    internal SmartPlaylistRuleGroup Rules => _working;

    internal SmartPlaylistRulesDialog(SmartPlaylistRuleGroup? existing)
    {
        _working = existing is null ? NewGroup() :
            JsonSerializer.Deserialize<SmartPlaylistRuleGroup>(
                JsonSerializer.Serialize(existing)) ?? NewGroup();
        Title = LocalizationService.Get("Règles de playlist intelligente");
        Width = 760;
        Height = 610;
        MinWidth = 650;
        MinHeight = 450;
        Background = global::FusePlayer.Services.ThemeService.Brush("BackgroundSecondaryShade002");
        Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade001");
        FontFamily = new FontFamily("Segoe UI Variable Text");


        var root = new DockPanel { Margin = new Thickness(18) };
        Content = root;
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(new TextBlock
        {
            Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold,
            Foreground = global::FusePlayer.Services.ThemeService.Brush("IconAccentBrush")
        });
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.Get("Combinez des conditions et des groupes. Les données absentes ne correspondent pas."),
            Margin = new Thickness(0, 6, 0, 14),
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade029"), TextWrapping = TextWrapping.Wrap
        });
        var presets = new ComboBox
        {
            Height = 35, Margin = new Thickness(0, 0, 0, 12),
            Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade001"), Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005")
        };
        presets.DisplayMemberPath = nameof(RuleChoice.Label);
        presets.Items.Add(new RuleChoice("", LocalizationService.Get("Modèle prédéfini (optionnel)")));
        foreach (var name in Presets.Keys)
            presets.Items.Add(new RuleChoice(name, LocalizationService.Get(name)));
        presets.SelectedIndex = 0;
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedItem is not RuleChoice { Key: var name } ||
                !Presets.TryGetValue(name, out var factory)) return;
            var preset = factory();
            _working.Join = preset.Join;
            _working.Rules = preset.Rules;
            _working.Groups = preset.Groups;
            Render();
        };
        header.Children.Add(presets);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        footer.Children.Add(Button("Annuler", () => DialogResult = false));
        var save = Button("Enregistrer", () =>
        {
            if (!SmartPlaylistService.Validate(_working, out var error))
            {
                _error.Text = LocalizationService.Get(error);
                return;
            }
            DialogResult = true;
        });
        save.Background = global::FusePlayer.Services.ThemeService.Brush("AccentPrimaryShade001");
        save.Foreground = global::FusePlayer.Services.ThemeService.Brush("TextOnAccentShade003");
        save.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(save);
        DockPanel.SetDock(_error, Dock.Bottom);
        root.Children.Add(_error);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rulesHost
        };
        root.Children.Add(scroll);
        Render();
    }

    private static SmartPlaylistRuleGroup NewGroup() => new()
    {
        Rules = [new SmartPlaylistRule
        {
            Field = "WatchState", Operator = "Is", Value = "Non vu"
        }]
    };

    private static readonly Dictionary<string, Func<SmartPlaylistRuleGroup>> Presets =
        new(StringComparer.Ordinal)
        {
            ["Non vus"] = () => Group(Rule("WatchState", "Is", "Non vu")),
            ["En cours"] = () => Group(Rule("WatchState", "Is", "En cours")),
            ["Très bien notés"] = () => Group(Rule("TmdbRating", "GreaterOrEqual", "8")),
            ["Films courts"] = () => Group(Rule("Type", "Is", "Film"),
                Rule("Runtime", "Less", "100")),
            ["Séries terminées"] = () => Group(Rule("Type", "Is", "Série"),
                Rule("SeriesStatus", "Is", "Ended")),
            ["Ajouts récents"] = () => Group(Rule("Added", "LastDays", "30")),
            ["Animation"] = () => Group(Rule("Genre", "Contains", "Animation")),
            ["Années 1990"] = () => Group(Rule("Year", "Between", "1990", "1999")),
            ["Médias non associés"] = () => Group(Rule("TmdbAssociation", "Is", "False")),
            ["Médias sans affiche"] = () => Group(Rule("Poster", "Is", "False")),
            ["Épisodes non vus d’une série commencée"] = () => Group(
                Rule("UnwatchedStartedEpisode", "Is", "True"))
        };

    private static SmartPlaylistRuleGroup Group(params SmartPlaylistRule[] rules) =>
        new() { Rules = [.. rules] };
    private sealed record RuleChoice(string Key, string Label);

    private static string OperatorLabel(string key) => LocalizationService.Get(key switch
    {
        "Is" => "Est", "IsNot" => "N’est pas", "Greater" => "Supérieur à",
        "GreaterOrEqual" => "Supérieur ou égal à", "Less" => "Inférieur à",
        "LessOrEqual" => "Inférieur ou égal à", "Between" => "Entre",
        "Before" => "Avant", "After" => "Après", "LastDays" => "Dans les N derniers jours",
        "OlderDays" => "Il y a plus de N jours", "Contains" => "Contient",
        "NotContains" => "Ne contient pas", "ContainsAny" => "Contient au moins un",
        "ContainsAll" => "Contient tous", "StartsWith" => "Commence par",
        _ => key
    });
    private static SmartPlaylistRule Rule(string field, string op, string value,
        string? second = null) => new()
        { Field = field, Operator = op, Value = value, SecondValue = second };

    private void Render()
    {
        _error.Text = string.Empty;
        _rulesHost.Children.Clear();
        RenderGroup(_working, _rulesHost, 0, null);
        if (!SmartPlaylistService.Validate(_working, out var error)) _error.Text = LocalizationService.Get(error);
    }

    private void RenderGroup(SmartPlaylistRuleGroup group, Panel parent,
        int depth, SmartPlaylistRuleGroup? owner)
    {
        var border = new Border
        {
            BorderBrush = global::FusePlayer.Services.ThemeService.Brush("BorderDefaultShade030"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10),
            Margin = new Thickness(depth == 0 ? 0 : 18, 0, 0, 9),
            Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade005")
        };
        parent.Children.Add(border);
        var stack = new StackPanel();
        border.Child = stack;
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        stack.Children.Add(heading);
        heading.Children.Add(new TextBlock
        {
            Text = LocalizationService.Get(depth == 0 ? "Toutes les règles" : "Groupe"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        var join = new ComboBox
        {
            Width = 90, Height = 30,
            ItemsSource = new[] { "ET", "OU" }.Select(LocalizationService.Get).ToArray(),
            SelectedIndex = group.Join == "Or" ? 1 : 0
        };
        join.SelectionChanged += (_, _) => group.Join = join.SelectedIndex == 1 ?
            "Or" : "And";
        heading.Children.Add(join);
        if (owner is not null)
        {
            var remove = Button("Retirer le groupe", () =>
            {
                owner.Groups.Remove(group);
                Render();
            });
            remove.Margin = new Thickness(12, 0, 0, 0);
            heading.Children.Add(remove);
        }
        foreach (var rule in group.Rules.ToArray())
            RenderRule(group, rule, stack);
        foreach (var child in group.Groups.ToArray())
            RenderGroup(child, stack, depth + 1, group);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0)
        };
        stack.Children.Add(actions);
        actions.Children.Add(Button("+ Condition", () =>
        {
            group.Rules.Add(Rule("WatchState", "Is", "Non vu"));
            Render();
        }));
        if (depth < 5)
        {
            var addGroup = Button("+ Groupe ET/OU", () =>
            {
                group.Groups.Add(NewGroup());
                Render();
            });
            addGroup.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(addGroup);
        }
    }

    private void RenderRule(SmartPlaylistRuleGroup group,
        SmartPlaylistRule rule, Panel parent)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
        parent.Children.Add(row);
        var selectedField = _displayFields.FirstOrDefault(item => item.Key == rule.Field);
        var unavailableField = new SmartPlaylistService.Field("", LocalizationService.Get("Critère indisponible"), "");
        var field = new ComboBox
        {
            Width = 205,
            Height = 31,
            ItemsSource = selectedField is null ? new[] { unavailableField }.Concat(_displayFields).ToArray()
                : _displayFields,
            DisplayMemberPath = "Label",
            SelectedItem = selectedField ?? unavailableField
        };
        row.Children.Add(field);
        var op = new ComboBox
        {
            DisplayMemberPath = nameof(RuleChoice.Label),
            SelectedValuePath = nameof(RuleChoice.Key),
            Width = 135,
            Height = 31,
            Margin = new Thickness(6, 0, 0, 0)
        };
        row.Children.Add(op);
        var value = new TextBox
        {
            Width = 180,
            Height = 31,
            Text = rule.Value,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(6, 3, 6, 3)
        };
        row.Children.Add(value);
        var choices = new ComboBox
        {
            DisplayMemberPath = nameof(RuleChoice.Label),
            SelectedValuePath = nameof(RuleChoice.Key),
            Width = 180,
            Height = 31,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = Visibility.Collapsed
        };
        row.Children.Add(choices);
        var second = new TextBox
        {
            Width = 95,
            Height = 31,
            Text = rule.SecondValue ?? string.Empty,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(6, 3, 6, 3),
            Visibility = rule.Operator == "Between" ? Visibility.Visible :
                Visibility.Collapsed
        };
        row.Children.Add(second);
        var remove = Button("×", () => { group.Rules.Remove(rule); Render(); });
        remove.Width = 32;
        remove.Margin = new Thickness(6, 0, 0, 0);
        row.Children.Add(remove);
        var chooseActor = Button("Choisir l’acteur…", () =>
        {
            var actor = ChooseActor();
            if (actor is not null) value.Text = actor.Value.ToString();
        });
        chooseActor.Margin = new Thickness(6, 0, 0, 0);
        row.Children.Add(chooseActor);
        void RefreshValueEditor()
        {
            var supported = SmartPlaylistService.Fields.Any(item => item.Key == rule.Field);
            value.IsEnabled = choices.IsEnabled = second.IsEnabled = op.IsEnabled = supported;
            string[]? values = rule.Field switch
            {
                "Type" => ["Film", "Série", "Saison", "Épisode", "Autre"],
                "WatchState" => ["Non vu", "En cours", "Vu"],
                "TmdbAssociation" or "Poster" or "Backdrop" or
                    "LocalComplete" or "LocalIncomplete" or "LocalError" or
                    "Watchlist" or "Hidden" or
                    "NeverStarted" or "SeriesStarted" or
                    "UnwatchedStartedEpisode" => ["True", "False"],
                _ => null
            };
            chooseActor.Visibility = rule.Field == "Actor" ?
                Visibility.Visible : Visibility.Collapsed;
            value.Visibility = values is null ? Visibility.Visible :
                Visibility.Collapsed;
            choices.Visibility = values is null ? Visibility.Collapsed :
                Visibility.Visible;
            choices.ItemsSource = values?.Select(key => new RuleChoice(key,
                LocalizationService.Get(key switch { "True" => "Oui", "False" => "Non", _ => key }))).ToArray();
            if (values is not null)
                choices.SelectedValue = values.Contains(rule.Value) ? rule.Value :
                    values[0];
        }
        void RefreshOperators()
        {
            var options = SmartPlaylistService.Operators(rule.Field);
            op.ItemsSource = options.Select(key => new RuleChoice(key, OperatorLabel(key))).ToArray();
            op.SelectedValue = options.Contains(rule.Operator) ? rule.Operator :
                options.FirstOrDefault();
        }
        field.SelectionChanged += (_, _) =>
        {
            if (field.SelectedItem is not SmartPlaylistService.Field { Key.Length: > 0 } selected)
                return;
            if (!ReferenceEquals(field.ItemsSource, _displayFields))
            {
                // The legacy placeholder is display-only. Remove it once a
                // supported field is chosen so it cannot be selected anew.
                field.ItemsSource = _displayFields;
                field.SelectedItem = selected;
                return;
            }
            rule.Field = selected.Key;
            rule.Operator = SmartPlaylistService.Operators(rule.Field)
                .FirstOrDefault() ?? "Is";
            rule.Value = rule.Field switch
            {
                "Type" => "Film",
                "WatchState" => "Non vu",
                "TmdbAssociation" or "Poster" or "Backdrop" or
                    "LocalComplete" or "LocalIncomplete" or "LocalError" or
                    "NeverStarted" or "SeriesStarted" or
                    "UnwatchedStartedEpisode" => "True",
                _ => string.Empty
            };
            value.Text = rule.Value;
            RefreshOperators();
            RefreshValueEditor();
        };
        op.SelectionChanged += (_, _) =>
        {
            if (op.SelectedItem is not RuleChoice { Key: var key }) return;
            rule.Operator = key;
            second.Visibility = rule.Operator == "Between" ?
                Visibility.Visible : Visibility.Collapsed;
        };
        value.TextChanged += (_, _) => rule.Value = value.Text.Trim();
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedItem is RuleChoice { Key: var choice })
                rule.Value = choice;
        };
        second.TextChanged += (_, _) => rule.SecondValue = second.Text.Trim();
        RefreshOperators();
        RefreshValueEditor();
    }

    private int? ChooseActor()
    {
        var actors = MediaRepository.Shared.Load().Values
            .SelectMany(item => item.Cast ?? [])
            .Where(item => item.TmdbId > 0)
            .GroupBy(item => item.TmdbId)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var dialog = new Window
        {
            Title = LocalizationService.Get("Choisir un acteur connu de Fuze"),
            Width = 450, Height = 520,
            
            Background = global::FusePlayer.Services.ThemeService.Brush("BackgroundSecondaryShade002"), Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005")
        };
        var layout = new DockPanel { Margin = new Thickness(12) };
        dialog.Content = layout;
        var search = new TextBox
        {
            Height = 33, Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(7, 4, 7, 4)
        };
        DockPanel.SetDock(search, Dock.Top);
        layout.Children.Add(search);
        var list = new ListBox
        {
            DisplayMemberPath = "Name", Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade005"),
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005")
        };
        var accept = Button("Choisir", () =>
        {
            if (list.SelectedItem is TmdbCastMemberMetadata)
                dialog.DialogResult = true;
        });
        accept.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(accept, Dock.Bottom);
        layout.Children.Add(accept);
        layout.Children.Add(list);
        search.TextChanged += (_, _) => list.ItemsSource = actors
            .Where(actor => actor.Name.Contains(search.Text,
                StringComparison.CurrentCultureIgnoreCase))
            .Take(300).ToArray();
        list.ItemsSource = actors.Take(300).ToArray();
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedItem is TmdbCastMemberMetadata)
                dialog.DialogResult = true;
        };
        return FusePlayer.Services.SecondaryWindowService.ShowDialog(dialog, this) == true &&
            list.SelectedItem is TmdbCastMemberMetadata selected
            ? selected.TmdbId : null;
    }

    private static Button Button(string text, Action onClick)
    {
        var button = new Button
        {
            Content = LocalizationService.Get(text), MinWidth = 90, Height = 31,
            Padding = new Thickness(8, 0, 8, 0),
            Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade004"), Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005"),
            BorderBrush = global::FusePlayer.Services.ThemeService.Brush("BorderDefaultShade030")
        };
        button.Click += (_, _) => onClick();
        return button;
    }

}
