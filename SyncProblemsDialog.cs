using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public sealed class SyncProblemsDialog : Window
{
    private readonly StackPanel _groupsPanel = new();
    private readonly TextBlock _countText = new();
    private readonly Button _syncButton = new();
    private readonly Button _ignoreButton = new();
    private readonly Action<TmdbSynchronizationProblem> _activateProblem;
    private readonly Action _synchronizeProblems;
    private readonly Action<IReadOnlyCollection<TmdbSynchronizationProblem>> _ignoreProblems;
    private TmdbSynchronizationProblem[] _visibleProblems = [];

    public SyncProblemsDialog(Window owner,
        Action<TmdbSynchronizationProblem> activateProblem,
        Action synchronizeProblems,
        Action<IReadOnlyCollection<TmdbSynchronizationProblem>> ignoreProblems)
    {
        SecondaryWindowService.Prepare(this, owner);
        _activateProblem = activateProblem;
        _synchronizeProblems = synchronizeProblems;
        _ignoreProblems = ignoreProblems;
        Title = L("Problèmes de synchronisation");
        Width = 650;
        Height = 560;
        MinWidth = 520;
        MinHeight = 360;
        ResizeMode = ResizeMode.NoResize;

        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade027");

        var root = new Border
        {
            Style = (Style)Application.Current.FindResource("SecondaryDialogSurface"),
            SnapsToDevicePixels = true
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new Grid { Background = Brushes.Transparent };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        heading.Children.Add(new TextBlock
        {
            Text = Title,
            Style = (Style)Application.Current.FindResource("SecondaryDialogTitle"),
            Margin = new Thickness(18, 0, 8, 0)
        });
        var closeButton = new Button
        {
            Width = 44,
            Height = 42,
            Content = "\uE8BB",
            Style = (Style)Application.Current.FindResource("DialogCloseWindowButton")
        };
        closeButton.ToolTip = L("Fermer");
        closeButton.Click += (_, _) => Hide();
        Grid.SetColumn(closeButton, 1);
        heading.Children.Add(closeButton);
        var header = new Border
        {
            Style = (Style)Application.Current.FindResource("SecondaryDialogHeader"),
            Child = heading
        };
        Grid.SetRow(header, 0);
        layout.Children.Add(header);
        _countText.Margin = new Thickness(16, 12, 16, 8);
        Grid.SetRow(_countText, 1);
        layout.Children.Add(_countText);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _groupsPanel,
            Margin = new Thickness(16, 0, 16, 0)
        };
        Grid.SetRow(scroll, 2);
        layout.Children.Add(scroll);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 14, 16, 16)
        };
        _syncButton.Content = L("Synchroniser les problèmes");
        _syncButton.Padding = new Thickness(12, 7, 12, 7);
        _syncButton.Margin = new Thickness(0, 0, 8, 0);
        ApplyFuzeButtonStyle(_syncButton, accent: true);
        _syncButton.Click += (_, _) => _synchronizeProblems();
        footer.Children.Add(_syncButton);
        _ignoreButton.Content = L("Ignorer ces problèmes");
        _ignoreButton.Padding = new Thickness(12, 7, 12, 7);
        _ignoreButton.Margin = new Thickness(0, 0, 8, 0);
        ApplyFuzeButtonStyle(_ignoreButton);
        _ignoreButton.Click += (_, _) => _ignoreProblems(_visibleProblems);
        footer.Children.Add(_ignoreButton);
        var dismissButton = CreateFuzeButton(L("Fermer"), 0);
        dismissButton.Padding = new Thickness(12, 7, 12, 7);
        dismissButton.Click += (_, _) => Hide();
        footer.Children.Add(dismissButton);
        Grid.SetRow(footer, 3);
        layout.Children.Add(footer);

        root.Child = layout;
        Content = root;
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
                DragMove();
        };
        Loaded += (_, _) => Activate();
    }

    public void Refresh(IReadOnlyCollection<TmdbSynchronizationProblem> problems)
    {
        _groupsPanel.Children.Clear();
        var ordered = problems
            .Where(problem => problem is not null &&
                              !string.IsNullOrWhiteSpace(problem.FilePath))
            .OrderBy(problem => problem.LibraryName,
                NaturalTextComparer.Instance)
            .ThenBy(problem => problem.MediaTitle,
                NaturalTextComparer.Instance)
            .ThenBy(problem => problem.SeasonNumber)
            .ThenBy(problem => problem.EpisodeNumber)
            .ToArray();
        _countText.Text = ordered.Length == 1
            ? L("1 problème détecté")
            : F("{0} problèmes détectés", ordered.Length);
        _syncButton.IsEnabled = ordered.Length > 0;
        _ignoreButton.IsEnabled = ordered.Length > 0;
        _visibleProblems = ordered;

        foreach (var group in ordered.GroupBy(problem =>
                     $"{problem.LibraryName}\u001F{problem.MediaTitle}\u001F{problem.SeasonNumber?.ToString() ?? string.Empty}"))
        {
            var entries = group.ToArray();
            var first = entries[0];
            var header = new StackPanel();
            header.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(first.MediaTitle)
                    ? System.IO.Path.GetFileNameWithoutExtension(first.FilePath)
                    : first.MediaTitle,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005")
            });
            header.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(first.LibraryName)
                    ? F("{0} problème(s)", entries.Length)
                    : $"{first.LibraryName} · {FormatGroupSummary(entries)}",
                FontSize = 11,
                Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade046")
            });
            var expander = new Expander
            {
                Header = header,
                IsExpanded = true,
                Margin = new Thickness(0, 0, 0, 7),
                Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005"),
                Background = global::FusePlayer.Services.ThemeService.Brush("SurfacePrimaryShade048"),
                Padding = new Thickness(9, 7, 9, 7)
            };
            var problemsPanel = new StackPanel();
            foreach (var problem in entries)
            {
                var button = new Button
                {
                    Tag = problem,
                    Content = BuildProblemContent(problem),
                    ToolTip = problem.FilePath,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(8, 6, 8, 6),
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = global::FusePlayer.Services.ThemeService.Brush("TextPrimaryShade005")
                };
                ApplyFuzeButtonStyle(button, listItem: true);
                button.Click += ProblemButton_OnClick;
                problemsPanel.Children.Add(button);
            }
            expander.Content = problemsPanel;
            _groupsPanel.Children.Add(expander);
        }

        if (ordered.Length == 0)
        {
            _groupsPanel.Children.Add(new TextBlock
            {
                Text = L("Aucun problème de synchronisation détecté."),
                Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade046"),
                Margin = new Thickness(8, 18, 8, 18),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private void ProblemButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TmdbSynchronizationProblem problem })
        {
            Hide();
            _activateProblem(problem);
        }
    }

    private static FrameworkElement BuildProblemContent(
        TmdbSynchronizationProblem problem)
    {
        var location = problem.EpisodeNumber is >= 0
            ? F("Saison {0} · Épisode {1}", problem.SeasonNumber ?? 0, problem.EpisodeNumber)
            : problem.SeasonNumber is >= 0
                ? F("Saison {0}", problem.SeasonNumber)
                : System.IO.Path.GetFileName(problem.FilePath);
        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = $"{location} — {L(problem.ProblemType)}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = System.IO.Path.GetFileName(problem.FilePath),
            FontSize = 11,
            Foreground = global::FusePlayer.Services.ThemeService.Brush("TextSecondaryShade046"),
            TextWrapping = TextWrapping.Wrap
        });
        return content;
    }

    private static string FormatGroupSummary(IReadOnlyCollection<TmdbSynchronizationProblem> entries)
    {
        var episodeCount = entries.Count(entry => entry.EpisodeNumber is >= 0);
        return episodeCount > 0
            ? F("{0} épisode(s) problématique(s)", episodeCount)
            : F("{0} problème(s)", entries.Count);
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static string F(string text, params object?[] args) => LocalizationService.Format(text, args);

    private static Button CreateFuzeButton(string content, double width,
        bool danger = false)
    {
        var button = new Button
        {
            Content = content,
            Width = width > 0 ? width : double.NaN,
            Height = 34,
            Padding = new Thickness(7, 0, 7, 0)
        };
        ApplyFuzeButtonStyle(button, danger: danger);
        return button;
    }

    private static void ApplyFuzeButtonStyle(Button button, bool accent = false,
        bool listItem = false, bool danger = false)
    {
        // One shared renderer: no independent hover handlers or template snapshots.
        button.Style = (Style)Application.Current.FindResource(danger ? "DestructiveTextButton" : "TextButton");
        if (accent && !danger)
        {
            button.SetResourceReference(BackgroundProperty, "ButtonAccentBackground");
            button.SetResourceReference(BorderBrushProperty, "ButtonAccentBorder");
            button.SetResourceReference(ForegroundProperty, "ButtonAccentForeground");
            button.FontWeight = FontWeights.SemiBold;
        }
        if (listItem || danger)
        {
            if (!danger && !accent) button.SetResourceReference(BackgroundProperty, "SurfacePrimaryShade049");
            button.BorderThickness = new Thickness(1);
            button.Cursor = System.Windows.Input.Cursors.Hand;
            button.HorizontalContentAlignment = listItem ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
        }
    }
}
