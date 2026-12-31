namespace FusePlayer;

public partial class MainWindow
{
    internal sealed record MobileDiagnosticState(bool Ready, bool Closing, bool Available, bool Paused, bool Stopped);
    internal MobileDiagnosticState CaptureMobileDiagnosticState() => new(_applicationStartupReady, _isClosing,
        CanOperateMobilePlayer() || CanResumeStoppedMobilePlayer(), _mediaPlayer.IsPaused, CanResumeStoppedMobilePlayer());
}
