using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FusePlayer.Playback;
using FusePlayer.Services;
using Microsoft.Win32;

namespace FusePlayer;

public partial class MainWindow
{
    private bool _desktopCastOpening;

    private void BroadcastMenu_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        e.Handled = true;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void Chromecast_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isClosing || _desktopCastOpening) return;
        if (!CanFloatVideo || _currentMedia is not { } media || !IsPhoneVideoConversionCandidate(media.Location))
        {
            ShowDesktopCastNotice("PlayFirst");
            return;
        }
        _desktopCastOpening = true;
        FuzeMobileApi.DesktopCastLaunch? launch = null;
        try
        {
            var chrome = FindDesktopCastChrome();
            if (chrome is null) { ShowDesktopCastNotice("ChromeMissing"); return; }
            var title = NowPlayingTitle.Text;
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(media.Location);
            var position = _mediaPlayer.Time;
            var duration = _mediaPlayer.Length;
            if (!FuzeMobileApi.DesktopCastReady) { ShowDesktopCastNotice("EnableSharing"); return; }
            launch = await Task.Run(() => FuzeMobileApi.CreateDesktopCast(media.Location, title, position, duration,
                () => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isClosing && ReferenceEquals(_currentMedia, media) &&
                        _mediaPlayer.State is (PlaybackState.Playing or PlaybackState.Buffering) && !_mediaPlayer.IsPaused)
                        _mediaPlayer.SetPause(true);
                }))));
            if (launch is null) { ShowDesktopCastNotice("Unavailable"); return; }
            if (_isClosing || !ReferenceEquals(_currentMedia, media))
            {
                FuzeMobileApi.CloseDesktopCast(launch.Key);
                return;
            }
            var start = new ProcessStartInfo(chrome) { UseShellExecute = false };
            start.ArgumentList.Add(launch.Controller.AbsoluteUri);
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
                                      InvalidOperationException or System.Security.SecurityException)
        {
            if (launch is not null) FuzeMobileApi.CloseDesktopCast(launch.Key);
            if (!_isClosing) ShowDesktopCastNotice("Unavailable");
        }
        finally { _desktopCastOpening = false; }
    }

    private void ShowDesktopCastNotice(string key) => ShowToast(LocalizationService.GetKey("DesktopCast." + key));

    private static string? FindDesktopCastChrome()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var app = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe");
            if (app?.GetValue(null) is string path && Path.IsPathFullyQualified(path) &&
                string.Equals(Path.GetFileName(path), "chrome.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                return path;
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                                      Environment.SpecialFolder.LocalApplicationData })
        {
            var root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root)) continue;
            var path = Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }
}
