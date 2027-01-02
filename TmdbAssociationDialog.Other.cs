using System.IO;
using System.Windows;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class TmdbAssociationDialog
{
    private sealed record OtherChoice(int Id, int Number, string Label, OtherSeasonMatch? Match = null)
    {
        // The closed Fuze combo presents the selected object directly.
        public override string ToString() => Label;
    }
    private bool _otherFile;
    private bool _restoringOtherSelection;
    private CancellationTokenSource? _otherLookup;
    internal OtherSeasonMatch? OtherSelection { get; private set; }

    private string WholeSeriesHint => LocalizationService.GetKey(
        _otherFile ? "Association.Other.Choose" : "Association.Series.Choose");

    private void InitializeOtherPicker(bool otherFile)
    {
        _otherFile = otherFile;
        OtherSeason.ToolTip = LocalizationService.GetKey("Association.Other.Season");
        OtherEpisode.ToolTip = LocalizationService.GetKey("Association.Other.Episode");
        OtherSeason.SelectionChanged += (_, _) =>
        {
            OtherEpisode.ItemsSource = null;
            OtherEpisode.IsEnabled = false;
            AssociateButton.IsEnabled = CanAssociate;
            if (OtherSeason.SelectedItem is not OtherChoice season ||
                ResultsList.SelectedItem is not TmdbMediaSearchResult { MediaType: "tv" } series) return;
            if (season.Id == 0)
            {
                OtherHint.Text = WholeSeriesHint;
                CancelOtherLookup();
                return;
            }
            _ = LoadOtherChoicesAsync(series.TmdbId, series.Title, season);
        };
        OtherEpisode.SelectionChanged += (_, _) => AssociateButton.IsEnabled = CanAssociate;
    }

    private void CancelOtherLookup()
    {
        var lookup = _otherLookup;
        _otherLookup = null;
        lookup?.Cancel();
    }

    private void UpdateOtherSeries()
    {
        CancelOtherLookup();
        OtherEpisode.ItemsSource = null;
        OtherSeason.ItemsSource = null;
        OtherEpisode.IsEnabled = false;
        OtherPicker.Visibility = Visibility.Collapsed;
        if (_closed || ResultsList.SelectedItem is not TmdbMediaSearchResult { MediaType: "tv" } series) return;
        OtherPicker.Visibility = Visibility.Visible;
        OtherSeason.ItemsSource = new[] { new OtherChoice(0, -1, LocalizationService.GetKey("Association.Other.Whole")) };
        OtherSeason.SelectedIndex = 0;
        _ = LoadOtherChoicesAsync(series.TmdbId, series.Title, null);
    }

    private async Task LoadOtherChoicesAsync(int seriesId, string seriesTitle, OtherChoice? season)
    {
        CancelOtherLookup();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _otherLookup = lookup;
        lookup.CancelAfter(TimeSpan.FromSeconds(25));
        OtherHint.Text = season is null ? WholeSeriesHint : LocalizationService.Get("Chargement…");
        bool Current() => !_closed && ReferenceEquals(_otherLookup, lookup) &&
            ResultsList.SelectedItem is TmdbMediaSearchResult { MediaType: "tv" } selected &&
            selected.TmdbId == seriesId && (season is null || ReferenceEquals(season, OtherSeason.SelectedItem));
        try
        {
            var rows = await Task.Run(() => season is null
                ? _metadataService.AssociationSeasonsAsync(seriesId, _language, lookup.Token)
                : _metadataService.AssociationEpisodesAsync(seriesId, seriesTitle, season.Id, season.Number, _language, lookup.Token),
                lookup.Token);
            if (!Current()) return;
            lookup.Token.ThrowIfCancellationRequested();
            var choices = rows.Select(row =>
            {
                var label = season is null
                    ? row.Number == 0 ? LocalizationService.GetKey("Library.Season.Specials") : LocalizationService.Format("Saison {0}", row.Number)
                    : LocalizationService.Format("Épisode {0}", row.Number);
                if (!string.IsNullOrWhiteSpace(row.Name) && !string.Equals(label, row.Name, StringComparison.CurrentCultureIgnoreCase))
                    label += " — " + row.Name;
                return new OtherChoice(row.Id, row.Number, label, row.Match);
            }).ToArray();
            if (choices.Length == 0)
            {
                OtherHint.Text = LocalizationService.GetKey("Association.Other.Empty");
                return;
            }
            if (season is null)
            {
                var whole = (OtherChoice)OtherSeason.Items[0];
                OtherSeason.ItemsSource = new[] { whole }.Concat(choices).ToArray();
                OtherSeason.SelectedIndex = 0;
            }
            else
            {
                OtherEpisode.ItemsSource = choices;
                OtherEpisode.IsEnabled = true;
            }
            OtherHint.Text = season is null ? WholeSeriesHint : _otherFile
                ? LocalizationService.GetKey("Association.Other.PickEpisode")
                : LocalizationService.FormatKey("Association.Series.PickEpisode",
                    Path.Combine(Path.GetFileName(Path.GetDirectoryName(_filePath)) ?? "", Path.GetFileName(_filePath)));
        }
        catch (Exception error)
        {
            if (!Current()) return;
            UiPerformanceTrace.Event("OTHER_SEASON_LOOKUP_FAILED", error.GetType().Name);
            OtherHint.Text = LocalizationService.GetKey("Association.Other.LoadFailed");
        }
        finally
        {
            if (ReferenceEquals(_otherLookup, lookup)) _otherLookup = null;
        }
    }
}
