using System.IO;
using System.Windows;
using System.Windows.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private enum EpisodeGapKind { Missing, Upcoming, Undated, Unavailable, Unverified }
    private sealed record EpisodeGap(TmdbSeriesEpisodeMetadata Episode, EpisodeGapKind Kind, DateOnly? Date);
    private (int Series, int Season)? _episodeAvailabilityContext;
    private bool _showMissingSeasonEpisodes;

    private void ResetEpisodeAvailabilityFilter()
    {
        _episodeAvailabilityContext = null;
        _showMissingSeasonEpisodes = false;
        LibrarySeriesEpisodeAvailabilityHost?.Children.Clear();
        LibraryDetailEpisodeAvailabilityHost?.Children.Clear();
    }

    private void EpisodeAvailabilityFilter_OnClick(object sender, RoutedEventArgs e)
    {
        if (_episodeAvailabilityContext is not { } current ||
            _librarySelectedSeasonNumber != current.Season || _librarySeriesEpisodesSeriesId != current.Series ||
            sender is not RadioButton { Tag: string filter })
            return;
        var missing = filter == "missing";
        if (_showMissingSeasonEpisodes == missing) return;

        ResetLibraryMediaSelection();
        _showMissingSeasonEpisodes = missing;
        var refreshed = BuildCachedOfficialEpisodeCards(current.Series, current.Season);
        if (refreshed.Count > 0)
            _libraryDetailEpisodesBySeason[current.Season] = refreshed;
        BuildLibrarySeriesEpisodeCards(current.Series, current.Season);
    }

    private bool IsMissingEpisodeView(int series, int season) =>
        _episodeAvailabilityContext == (series, season) && _showMissingSeasonEpisodes;

    private StackPanel? PrepareEpisodeAvailabilityView(int series, int season, bool hasMissingEpisodes)
    {
        if (_episodeAvailabilityContext != (series, season))
        {
            _episodeAvailabilityContext = (series, season);
            _showMissingSeasonEpisodes = false;
        }
        if (!hasMissingEpisodes) _showMissingSeasonEpisodes = false;

        var page = _librarySeriesEpisodesPageVisible;
        var filters = page ? LibrarySeriesEpisodeAvailabilityFilters : LibraryDetailEpisodeAvailabilityFilters;
        if (filters is not null) filters.Visibility = hasMissingEpisodes ? Visibility.Visible : Visibility.Collapsed;
        var localFilter = page ? LibrarySeriesLocalEpisodesFilter : LibraryDetailLocalEpisodesFilter;
        var missingFilter = page ? LibrarySeriesMissingEpisodesFilter : LibraryDetailMissingEpisodesFilter;
        if (localFilter is not null) localFilter.IsChecked = !_showMissingSeasonEpisodes;
        if (missingFilter is not null) missingFilter.IsChecked = _showMissingSeasonEpisodes;
        return page ? LibrarySeriesEpisodeAvailabilityHost : LibraryDetailEpisodeAvailabilityHost;
    }

    private void AddEpisodeAvailabilityMessage(Panel? host, string key)
    {
        if (host is null) return;
        var message = new TextBlock
        {
            Text = LocalizationService.GetKey("Library.EpisodeAvailability." + key),
            Margin = new Thickness(0, 5, 0, 8),
            TextWrapping = TextWrapping.Wrap
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryShade035");
        host.Children.Add(message);
    }

    private void ShowMissingEpisodeRows(Panel? host, int seriesId, int season,
        IReadOnlyList<(TmdbSeriesEpisodeMetadata Episode, string? Path)> episodes)
    {
        if (host is null) return;
        var withoutFile = episodes.Where(entry => entry.Episode.IsOfficialListEntry && entry.Path is null).ToArray();
        if (withoutFile.Length == 0)
        {
            AddEpisodeAvailabilityMessage(host, "NothingMissing");
            return;
        }

        // An unverified index match may still be a real file. It may flag an
        // association to review, but never becomes a playable TMDB row here.
        var possibleMatches = GetLocalSeriesEntries(seriesId)
            .Where(item => item.SeasonNumber == season && !item.CustomSeason)
            .ToLookup(item => item.EpisodeNumber);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var result = new List<EpisodeGap>(withoutFile.Length);
        foreach (var (episode, _) in withoutFile)
        {
            var aired = SeriesCollectionCompleteness.TryAirDate(episode.AirDate, out var airDate);
            var kind = !string.IsNullOrWhiteSpace(episode.LocalFilePath) ? EpisodeGapKind.Unavailable :
                aired && airDate > today ? EpisodeGapKind.Upcoming :
                possibleMatches[episode.EpisodeNumber].Any(item => File.Exists(item.Path)) ? EpisodeGapKind.Unverified :
                aired ? EpisodeGapKind.Missing : EpisodeGapKind.Undated;
            result.Add(new(episode, kind, aired ? airDate : null));
        }

        AddEpisodeAvailabilityMessage(host, "Explanation");
        foreach (var group in result.GroupBy(item => item.Kind).OrderBy(item => item.Key))
        {
            var heading = new TextBlock
            {
                Text = LocalizationService.FormatKey("Library.EpisodeAvailability.Group." + group.Key, group.Count()),
                FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4)
            };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
            host.Children.Add(heading);
            foreach (var item in group.OrderBy(gap => gap.Episode.EpisodeNumber))
                host.Children.Add(CreateEpisodeAvailabilityRow(item));
        }
    }

    private static Border CreateEpisodeAvailabilityRow(EpisodeGap item)
    {
        var number = LocalizationService.Format("Épisode {0}", EpisodeTitleResolver.NumberLabel(item.Episode.EpisodeNumber));
        var title = EpisodeTitleResolver.NormalizeName(item.Episode.Name, item.Episode.EpisodeNumber);
        var label = title is null || string.Equals(title, number, StringComparison.CurrentCultureIgnoreCase)
            ? number : $"{number} — {title}";
        var dateLabel = item.Date is DateOnly date
            ? date.ToString("D", LocalizationService.CurrentCulture)
            : LocalizationService.GetKey("Library.EpisodeAvailability.NoAirDate");
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var episodeText = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) };
        episodeText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryShade023");
        var dateText = new TextBlock { Text = dateLabel, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right };
        dateText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryShade035");
        Grid.SetColumn(dateText, 1);
        row.Children.Add(episodeText);
        row.Children.Add(dateText);
        var card = new Border { Child = row, Padding = new Thickness(10, 6, 10, 6), BorderThickness = new Thickness(0, 0, 0, 1) };
        card.MaxWidth = 760;
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return card;
    }
}
