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
        _biographyDisclosure = new(LibraryPersonBiographyText,
            LibraryPersonBiographyExpandedTogglePanel, TextDisclosureKind.ActorBiography);
        Closed += (_, _) =>
        {
            _synopsisDisclosure.Dispose();
            _biographyDisclosure.Dispose();
        };
    }
}
