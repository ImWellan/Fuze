using System.ComponentModel;
using System.Windows.Threading;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _videoOverlayOwnerCloseQueued;

    private void VideoOverlayWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isClosing || !ReferenceEquals(sender, _videoOverlayWindow))
            return;

        // Alt+F4 (also sent by some mouse drivers) can target the focused
        // playback overlay. Close its owner instead, through the normal
        // confirmation and shutdown path, without tearing down the overlay.
        e.Cancel = true;
        if (_videoOverlayOwnerCloseQueued || _modalDialogDepth > 0)
            return;

        _videoOverlayOwnerCloseQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _videoOverlayOwnerCloseQueued = false;
            if (!_isClosing && ReferenceEquals(sender, _videoOverlayWindow) && _modalDialogDepth == 0)
                Close();
        }), DispatcherPriority.Input);
    }
}
