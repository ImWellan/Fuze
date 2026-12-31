using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    // Accepted preferences, separate from reversible preview and per-page expansion.
    private TextDisclosureSettings _textDisclosureSettings = new();
    private ExpandableTextController _synopsisDisclosure = null!, _biographyDisclosure = null!;

    private void InitializeTextDisclosure()
    {
        _synopsisDisclosure = new(LibraryDetailOverviewText,
            LibraryDetailOverviewTogglePanel, TextDisclosureKind.MediaSynopsis);
        LibraryDetailPosterFrame.SizeChanged += (_, _) => FitSeriesSynopsis();
        LibraryDetailMetadataHeader.SizeChanged += (_, _) => FitSeriesSynopsis();
        LibraryDetailSeasonsHeading.IsVisibleChanged += (_, _) => FitSeriesSynopsis();
        FitSeriesSynopsis();
        _biographyDisclosure = new(LibraryPersonBiographyText,
            LibraryPersonBiographyExpandedTogglePanel, TextDisclosureKind.ActorBiography);
        Closed += (_, _) =>
        {
            _synopsisDisclosure.Dispose();
            _biographyDisclosure.Dispose();
        };
    }

    private void FitSeriesSynopsis()
    {
        // Measure only the information above the text, never the expanded row.
        // Wrapping titles, studios and controls can change this height independently.
        _synopsisDisclosure.FitSynopsisToPoster(
            LibraryDetailSeasonsHeading.IsVisible && LibraryDetailPosterFrame.ActualHeight > 0
                ? LibraryDetailPosterFrame.ActualHeight - LibraryDetailMetadataHeader.ActualHeight
                : null);
    }
}
