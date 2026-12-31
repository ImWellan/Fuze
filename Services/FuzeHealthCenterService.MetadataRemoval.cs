using System.IO;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    // Explicit catalogue-object rules. Shared actors/artwork, arbitrary cache
    // files, index maintenance and ambiguous associations are not delete targets.
    internal static bool CanRemoveMetadata(FuzeHealthIssue issue) => Path.IsPathFullyQualified(issue.Path) &&
        issue.Rule is "library-reference-orphan" or "metadata-without-identity" or "progress-identity-orphan" or
            "progress-file-orphan" or "cast-media-orphan" or "media-file-missing" or "media-relocation-possible" or "media-relocation-incomplete";
}
