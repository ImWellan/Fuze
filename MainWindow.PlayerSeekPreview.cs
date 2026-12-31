using System.Windows;
using System.Windows.Controls;

namespace FusePlayer;

public partial class MainWindow
{
    private double _seekPreviewPointerX;

    private double ShowSeekPreview(double x)
    {
        var length = Math.Max(0, _mediaPlayer.Length);
        var trackWidth = Math.Max(0, SeekSurface.ActualWidth - SeekTrackHorizontalInset * 2);
        var ratio = trackWidth > 0 ? (x - SeekTrackHorizontalInset) / trackWidth : 0;
        ratio = Math.Clamp(ratio, 0, 1);
        if (length <= 0 || trackWidth <= 0 || ControlsPanel.Visibility != Visibility.Visible ||
            !ControlsPanel.IsHitTestVisible)
        {
            SeekPreviewPopup.Visibility = Visibility.Collapsed;
            return ratio;
        }

        _seekPreviewPointerX = Math.Clamp(x, SeekTrackHorizontalInset,
            SeekSurface.ActualWidth - SeekTrackHorizontalInset);
        var previewTime = TimeSpan.FromMilliseconds(Math.Clamp((long)(length * ratio), 0, length));
        SeekPreviewText.Text = previewTime.TotalHours >= 1
            ? $"{(int)previewTime.TotalHours}:{previewTime.Minutes:00}:{previewTime.Seconds:00}"
            : $"{previewTime.Minutes:00}:{previewTime.Seconds:00}";
        var chapter = _showChapterNameInSeekPreview
            ? _chapterMarkers.LastOrDefault(candidate => candidate.TimeOffset <= previewTime.TotalMilliseconds)
            : null;
        SeekPreviewChapterText.Text = chapter?.Name ?? string.Empty;
        SeekPreviewChapterText.Visibility = string.IsNullOrWhiteSpace(chapter?.Name)
            ? Visibility.Collapsed : Visibility.Visible;
        SeekPreviewPopup.Visibility = Visibility.Visible;
        PositionSeekPreview();
        // Hover only computes an overview. The existing click/drag handlers
        // alone change the slider and commit a seek.
        return ratio;
    }

    private void SeekPreviewLayer_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        PositionSeekPreview();

    private void PositionSeekPreview()
    {
        if (SeekPreviewPopup is null || SeekPreviewLayer is null ||
            SeekPreviewPopup.Visibility != Visibility.Visible ||
            SeekPreviewLayer.ActualWidth <= 0 || SeekPreviewLayer.ActualHeight <= 0 ||
            PresentationSource.FromVisual(SeekSurface) is null)
            return;

        try
        {
            // All three points share the live compositor's WPF coordinate
            // system. TranslatePoint includes the bar's scale/auto-hide
            // transform and current DPI layout, with no screen-pixel offsets.
            var start = SeekSurface.TranslatePoint(new Point(SeekTrackHorizontalInset, 0), SeekPreviewLayer);
            var end = SeekSurface.TranslatePoint(
                new Point(SeekSurface.ActualWidth - SeekTrackHorizontalInset, 0), SeekPreviewLayer);
            var pointer = SeekSurface.TranslatePoint(new Point(_seekPreviewPointerX, 0), SeekPreviewLayer);
            var left = Math.Max(4, Math.Min(start.X, end.X));
            var right = Math.Min(SeekPreviewLayer.ActualWidth - 4, Math.Max(start.X, end.X));
            var availableWidth = right - left;
            if (availableWidth <= 0)
            {
                SeekPreviewPopup.Visibility = Visibility.Collapsed;
                return;
            }

            var maxWidth = Math.Min(320, availableWidth);
            SeekPreviewPopup.MinWidth = Math.Min(76, maxWidth);
            SeekPreviewPopup.MaxWidth = maxWidth;
            // A Canvas doesn't reserve the child's desired space. Explicitly
            // measure the auto-sized Border (text + padding + border) before
            // clamping, rather than relying on its previous ActualWidth.
            SeekPreviewPopup.Measure(new Size(maxWidth, double.PositiveInfinity));
            var size = SeekPreviewPopup.DesiredSize;
            Canvas.SetLeft(SeekPreviewPopup,
                Math.Clamp(pointer.X - size.Width / 2, left, Math.Max(left, right - size.Width)));
            Canvas.SetTop(SeekPreviewPopup,
                Math.Clamp(pointer.Y - size.Height - 6, 4,
                    Math.Max(4, SeekPreviewLayer.ActualHeight - size.Height - 4)));
        }
        catch (InvalidOperationException)
        {
            // The compositor can temporarily detach during a DPI/fullscreen
            // transition. Never reuse coordinates belonging to the old tree.
            SeekPreviewPopup.Visibility = Visibility.Collapsed;
        }
    }
}
