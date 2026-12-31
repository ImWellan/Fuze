using System.Globalization;
using System.Resources;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Models;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

internal sealed class SeriesTrackPreferencesDialog : Window
{
    private sealed record Choice(string? Key, string Label);
    private readonly ComboBox _scope = new();
    private readonly ComboBox _audio = new() { DisplayMemberPath = nameof(Choice.Label) };
    private readonly ComboBox _subtitles = new() { DisplayMemberPath = nameof(Choice.Label) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Func<bool, SeriesTrackPreference, bool> _save;
    private SeriesTrackPreference _series;
    private SeriesTrackPreference _episode;
    private static readonly ResourceManager Resources = new("FusePlayer.Resources.Strings", typeof(SeriesTrackPreferencesDialog).Assembly);
    internal static string Text(string key) => Resources.GetString("SeriesTracks." + key, LocalizationService.CurrentCulture) ?? key;

    internal SeriesTrackPreferencesDialog(string seriesName, MpvMediaTrack[] tracks, SeriesTrackPreference series,
        SeriesTrackPreference episode, Func<bool, SeriesTrackPreference, bool> save)
    {
        _series = series;
        _episode = episode;
        _save = save;
        Title = Text("Title"); Width = 510; MinWidth = 320; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStyle = WindowStyle.None; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; AllowsTransparency = true; Background = Brushes.Transparent;
        SetResourceReference(ForegroundProperty, "InkBrush");
#if !FUZE_LITE_PLAYER
        SecondaryWindowService.SetManaged(this, true);
#endif
        var border = new Border { CornerRadius = new(12), BorderThickness = new(1) };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = border;

        var body = new StackPanel { Margin = new Thickness(16) };
        border.Child = body;
        var heading = new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 18, Background = Brushes.Transparent };
        heading.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        body.Children.Add(heading);
        body.Children.Add(new TextBlock { Text = seriesName, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0,4,0,0) });
        body.Children.Add(new TextBlock { Text = Text("Help"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,4) });
        _scope.Items.Add(Text("WholeSeries"));
        _scope.Items.Add(Text("ThisEpisode"));
        AddControl("Scope", _scope);

        var custom = SeriesTrackLanguages.Suggested
            .Concat(tracks.Select(SeriesTrackLanguages.LanguageOf).OfType<string>())
            .Concat(new[] { series.Audio, series.Subtitles, episode.Audio, episode.Subtitles }
                .OfType<string>().Where(tag => tag != SeriesTrackLanguages.Forced && tag != SeriesTrackLanguages.Disabled))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(tag => new Choice(tag, DisplayLanguage(tag))).OrderBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _audio.ItemsSource = new[] { new Choice(null, Text("Inherit")) }.Concat(custom).ToArray();
        _subtitles.ItemsSource = new[] { new Choice(null, Text("Inherit")),
            new Choice(SeriesTrackLanguages.Disabled, Text("Off")), new Choice(SeriesTrackLanguages.Forced, Text("Forced")) }
            .Concat(custom).ToArray();
        AddControl("Audio", _audio);
        AddControl("Subtitles", _subtitles);
        _scope.SelectionChanged += (_, _) => LoadChoices();
        _scope.SelectedIndex = 0;
        body.Children.Add(_status);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        actions.Children.Add(ButtonFor("Reset", (_, _) => Commit(new())));
        actions.Children.Add(ButtonFor("Close", (_, _) => Close()));
        actions.Children.Add(ButtonFor("Save", (_, _) =>
            Commit(new((_audio.SelectedItem as Choice)?.Key, (_subtitles.SelectedItem as Choice)?.Key))));
        body.Children.Add(actions);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };

        void AddControl(string key, ComboBox control)
        {
            var label = Text(key);
            body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,7,0,4) });
            AutomationProperties.SetName(control, label);
            control.MinHeight = 30;
            body.Children.Add(control);
        }
    }

    private void LoadChoices()
    {
        var isSeries = _scope.SelectedIndex == 0;
        var preference = isSeries ? _series : _episode;
        _audio.SelectedItem = _audio.Items.Cast<Choice>().FirstOrDefault(item => item.Key == preference.Audio);
        _subtitles.SelectedItem = _subtitles.Items.Cast<Choice>().FirstOrDefault(item => item.Key == preference.Subtitles);
        _status.Text = Text(isSeries ? "SeriesHint" : "EpisodeHint");
    }

    private void Commit(SeriesTrackPreference wanted)
    {
        var wholeSeries = _scope.SelectedIndex == 0;
        if (!_save(wholeSeries, wanted)) return;
        if (wholeSeries) _series = wanted;
        else _episode = wanted;
        LoadChoices();
        _status.Text = Text(wanted is { Audio: null, Subtitles: null } ? "Cleared" : "Saved");
    }

    private static Button ButtonFor(string key, RoutedEventHandler action)
    {
        var button = new Button { Content = Text(key), Margin = new Thickness(5,0,0,0), Padding = new Thickness(10,5,10,5) };
        button.SetResourceReference(StyleProperty, "TextButton");
        button.Click += action;
        return button;
    }

    private static string DisplayLanguage(string tag)
    {
        if (tag == "fr-ca") return Text("FrenchCanada");
        if (tag == "fr-fr") return Text("FrenchFrance");
        try
        {
            var culture = CultureInfo.GetCultureInfo(tag);
            return LocalizationService.CurrentLanguage == "fr" ? culture.DisplayName : culture.EnglishName;
        }
        catch (CultureNotFoundException) { return tag; }
    }
}
