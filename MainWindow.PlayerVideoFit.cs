using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MainWindow
{
    private bool IsVideoFitToResolution => _videoAspectOverride == MpvPlayer.FitToResolutionAspect;

    private void UpdateVideoFitControls()
    {
        var fit = IsVideoFitToResolution;
        if (fit)
        {
            // Reset old manual presentation, including a session restored with
            // a legacy zoom. Only the mode persists; no numeric fit factor does.
            _videoZoom = 0;
            _videoPanX = _videoPanY = 0;
            SetVideoPanMode(false);
        }
        VideoZoomMenuItem.IsEnabled = !fit;
        VideoPanButton.IsEnabled = !fit;
        UpdateVideoFramingLabels();
    }

    private void UpdateVideoFramingLabels()
    {
        var fitExplanation = IsVideoFitToResolution
            ? LocalizationService.GetKey("Playback.Video.FitExplanation")
            : null;
        VideoZoomMenuItem.ToolTip = fitExplanation;
        VideoPanButton.ToolTip = fitExplanation ?? (_videoPanModeEnabled
            ? LocalizationService.GetKey("Playback.Pan.ActiveHelp")
            : LocalizationService.GetKey("Playback.Pan.Shortcut"));
        VideoPanStatusText.Text = LocalizationService.GetKey("Playback.Pan.Active");
    }

    private static string GetVideoAspectOptionLabel(string value, string label) => value switch
    {
        MpvPlayer.FitToResolutionAspect => LocalizationService.GetKey("Playback.Video.FitToResolution"),
        "185:100" => 1.85.ToString("0.00", LocalizationService.CurrentCulture) + ":1",
        "235:100" => 2.35.ToString("0.00", LocalizationService.CurrentCulture) + ":1",
        _ => label
    };

    private bool EnsureManualVideoFraming()
    {
        if (!IsVideoFitToResolution) return true;
        ShowToast(LocalizationService.GetKey("Playback.Video.FitExplanation"));
        return false;
    }
}
