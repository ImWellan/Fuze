using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

public partial class GuestWindowsDialog : Window
{
    private readonly ObservableCollection<FuzeGuestWindowsClient.Media> _media = [];
    private readonly CancellationTokenSource _lifetime = new();
    private FuzeGuestWindowsClient? _client;
    private FuzeGuestWindowsClient.Profile? _profile;
    private CancellationTokenSource? _operation;
    private int? _nextOffset;
    private bool _loaded, _suppressSelection, _closed, _catalogLoading, _offlinePlaying, _readingDownloads;
    private readonly DispatcherTimer _downloadStatusTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private long _lastIdleReport;
    private static string L(string key) => LocalizationService.GetKey("Settings.GuestWindows." + key);

    public GuestWindowsDialog()
    {
        InitializeComponent();
        MediaList.ItemsSource = _media;
        LocalizationService.ApplyToWindow(this);
        _downloadStatusTimer.Tick += async (_, _) =>
        {
            if (IsActive && _operation is null && !_offlinePlaying) ReportGuestIdle();
            if (OfflinePanel.IsExpanded && !_offlinePlaying) await RefreshOfflineAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _downloadStatusTimer.Stop();
            Invitation.Clear();
            _lifetime.Cancel();
            if (_operation is null) _client?.Dispose();
            _lifetime.Dispose();
        };
        UpdateActions();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        _client = FuzeGuestWindowsClient.Load();
        UpdateActions();
        _downloadStatusTimer.Start();
        await RefreshOfflineAsync(expandIfPresent: true);
        if (_client is not null) await RunAsync(LoadCatalogAsync, catalogOnly: true);
    }

    private async Task RunAsync(Func<CancellationToken, Task> work, bool catalogOnly = false)
    {
        if (_closed || _operation is not null || _offlinePlaying) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = operation;
        _catalogLoading = catalogOnly;
        UpdateActions();
        try { await work(operation.Token); }
        catch (OperationCanceledException)
        {
            if (!_closed) Status.Text = L(operation.IsCancellationRequested ? "Cancelled"
                : _client?.UsesRelay == true ? "RelayUnavailable" : "ConnectionFailed");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
                                  or FormatException or InvalidDataException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            if (_closed) return;
            var code = (e as HttpRequestException)?.StatusCode;
            Status.Text = L(code is HttpStatusCode.Forbidden ? "Forbidden"
                : code is HttpStatusCode.Unauthorized ? "InviteInvalid"
                : code is HttpStatusCode.UnsupportedMediaType ? "Unsupported"
                : e is JsonException or FormatException ? "InviteInvalid"
                : e is FuzeGuestRelayTransport.Unavailable || _client?.UsesRelay == true ? "RelayUnavailable" : "ConnectionFailed");
        }
        finally
        {
            _operation = null;
            _catalogLoading = false;
            if (_closed) _client?.Dispose();
            else
            {
                TransferProgress.Visibility = CancelTransfer.Visibility = Visibility.Collapsed;
                UpdateActions();
            }
        }
    }

    private void UpdateActions()
    {
        if (JoinButton is null || MoreButton is null || SyncLocalResumeButton is null) return;
        var busy = _operation is not null || _offlinePlaying;
        JoinPanel.Visibility = _client is null ? Visibility.Visible : Visibility.Collapsed;
        CatalogPanel.Visibility = _client is null ? Visibility.Collapsed : Visibility.Visible;
        JoinButton.IsEnabled = !busy;
        Invitation.IsEnabled = !busy;
        Libraries.IsEnabled = MediaList.IsEnabled = !busy;
        var selected = MediaList.SelectedItem is FuzeGuestWindowsClient.Media { MediaId: not null };
        PlayButton.IsEnabled = DownloadButton.IsEnabled = !busy && selected;
        MoreButton.IsEnabled = !busy && _nextOffset.HasValue;
        Quality.IsEnabled = !busy;
        Quality.Visibility = DownloadButton.Visibility = _profile?.CanDownload == true ? Visibility.Visible : Visibility.Collapsed;
        OfflinePanel.Visibility = _client?.OfflineScope is not null ? Visibility.Visible : Visibility.Collapsed;
        OfflineMedia.IsEnabled = !_offlinePlaying && (_operation is null || _catalogLoading);
        OfflinePlayButton.IsEnabled = OfflineMedia.IsEnabled && OfflineMedia.SelectedItem is FuzeGuestOfflineStore.Download;
        SyncLocalResumeButton.Visibility = OfflineMedia.SelectedItem is FuzeGuestOfflineStore.Download
            { State: FuzeGuestOfflineStore.SyncState.Conflict, Tracking: true } ? Visibility.Visible : Visibility.Collapsed;
        SyncLocalResumeButton.IsEnabled = OfflineMedia.IsEnabled;
    }

    private async void Join_OnClick(object sender, RoutedEventArgs e)
    {
        var invite = Invitation.Text.Trim();
        Invitation.Clear();
        var remote = FuzeRemotePairingCode.NormalizeWindowsCode(invite) is not null;
        await RunAsync(async token =>
        {
            Status.Text = L(remote ? "ConnectingRelay" : "Connecting");
            _client = await FuzeGuestWindowsClient.PairAsync(invite, token);
            token.ThrowIfCancellationRequested();
            await RefreshOfflineAsync(expandIfPresent: true);
            await LoadCatalogAsync(token);
        });
    }

    private void Invitation_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !JoinButton.IsEnabled) return;
        e.Handled = true;
        Join_OnClick(sender, e);
    }

    private async void Refresh_OnClick(object sender, RoutedEventArgs e)
    {
        FuzeGuestOfflineSync.Signal();
        await RefreshOfflineAsync();
        await RunAsync(LoadCatalogAsync, catalogOnly: true);
    }

    private async Task LoadCatalogAsync(CancellationToken cancellation)
    {
        if (_client is not { } client) return;
        _profile = null;
        HostText.Text = client.UsesRelay ? L("HostRelay") : string.Format(CultureInfo.CurrentCulture, L("HostFormat"), client.Host);
        Status.Text = L(client.UsesRelay ? "ConnectingRelay" : "Connecting");
        var profile = await client.ReadProfileAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        client.SaveProfile(profile);
        if (client.OfflineScope is { } scope)
        {
            try { await Task.Run(() => FuzeGuestOfflineStore.SetTracking(scope, profile.CanEditProgress, profile.TrackingRevision)); }
            catch (Exception error) when (OfflineStorageError(error)) { OfflineStatus.Text = L("OfflineSaveFailed"); }
            FuzeGuestOfflineSync.Signal();
        }
        var list = await client.ReadLibrariesAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        _profile = profile;
        ReportGuestIdle();
        var previous = (Libraries.SelectedItem as FuzeGuestWindowsClient.Library)?.Id;
        _suppressSelection = true;
        try
        {
            var choices = list.Libraries.ToList();
            if (list.ShowRecent && choices.Count > 0)
                choices.Insert(0, new("", LocalizationService.GetKey("Settings.Devices.View.Recent")));
            Libraries.ItemsSource = choices;
            Libraries.SelectedItem = choices.FirstOrDefault(x => x.Id == previous) ?? choices.FirstOrDefault();
        }
        finally { _suppressSelection = false; }
        await LoadPageAsync(false, cancellation);
    }

    private void ReportGuestIdle()
    {
        if (_profile is null || _client is not { } client) return;
        var now = Environment.TickCount64;
        if (_lastIdleReport != 0 && now - _lastIdleReport < 25_000) return;
        _lastIdleReport = now;
        _ = client.ReportDeviceStatusAsync("ready");
    }

    private async void Libraries_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressSelection && _loaded) await RunAsync(token => LoadPageAsync(false, token));
    }

    private async void More_OnClick(object sender, RoutedEventArgs e) => await RunAsync(token => LoadPageAsync(true, token));

    private async Task LoadPageAsync(bool append, CancellationToken cancellation)
    {
        var offset = append ? _nextOffset ?? 0 : 0;
        if (!append) { _media.Clear(); _nextOffset = null; }
        if (_client is not { } client || Libraries.SelectedItem is not FuzeGuestWindowsClient.Library library)
        {
            Status.Text = L("NoLibraries");
            return;
        }
        var page = library.Id.Length == 0
            ? await client.ReadRecentAsync(cancellation)
            : await client.ReadPageAsync(library.Id, offset, cancellation);
        cancellation.ThrowIfCancellationRequested();
        foreach (var media in page.Items) _media.Add(media);
        _nextOffset = page.NextOffset is int next && next > offset ? next : null;
        Status.Text = _media.Count == 0 ? L(library.Id.Length == 0 ? "NoRecent" : "NoMedia")
            : _profile?.CanEditProgress == true ? L("TrackingOn") : L("TrackingOff");
    }

    private FuzeGuestWindowsClient.Library? SelectedSourceLibrary()
    {
        if (Libraries.SelectedItem is not FuzeGuestWindowsClient.Library selected) return null;
        if (selected.Id.Length != 0) return selected;
        if (MediaList.SelectedItem is not FuzeGuestWindowsClient.Media { LibraryId: { Length: > 0 } id }) return null;
        return Libraries.Items.OfType<FuzeGuestWindowsClient.Library>().FirstOrDefault(x => x.Id == id);
    }

    private async void Play_OnClick(object sender, RoutedEventArgs e)
    {
        if (_client is not { } client || SelectedSourceLibrary() is not { } library ||
            MediaList.SelectedItem is not FuzeGuestWindowsClient.Media { MediaId: Guid id }) return;
        if (OfflineMedia.Items.OfType<FuzeGuestOfflineStore.Download>().FirstOrDefault(x =>
                x.Library == library.Id && x.Media == id) is { } downloaded && await PlayOfflineAsync(downloaded))
            return;
        await RunAsync(async token =>
        {
            Status.Text = L("Opening");
            var video = await client.OpenVideoAsync(library.Id, id, false, token);
            await using var stream = await FuzeGuestWindowsStream.StartAsync(client, video, token);
            token.ThrowIfCancellationRequested();
            var player = new GuestWindowsPlayer(client, video, stream.Location);
            SecondaryWindowService.ShowDialog(player, this);
            await player.FlushTask;
            if (!_closed) Status.Text = L(player.ProgressFailed ? "ProgressFailed" : "PlaybackClosed");
        });
    }

    private async void Download_OnClick(object sender, RoutedEventArgs e)
    {
        if (_profile?.CanDownload != true || _client is not { } client ||
            SelectedSourceLibrary() is not { } library ||
            MediaList.SelectedItem is not FuzeGuestWindowsClient.Media { MediaId: Guid id }) return;
        var quality = Quality.SelectedIndex == 1 ? 1080 : Quality.SelectedIndex == 2 ? 720 : 0;
        await RunAsync(async token =>
        {
            Status.Text = L("Opening");
            var video = await client.OpenVideoAsync(library.Id, id, true, token);
            token.ThrowIfCancellationRequested();
            var filename = string.Concat(video.Title.Take(120).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            var picker = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("SaveOriginal"), FileName = (filename.Length == 0 ? "Fuze" : filename) + video.Extension,
                Filter = L("Original") + $" (*{video.Extension})|*{video.Extension}", DefaultExt = video.Extension
            };
            if (picker.ShowDialog(this) != true) { Status.Text = L("Cancelled"); return; }
            var path = Path.ChangeExtension(picker.FileName, video.Extension);
            if (File.Exists(path)) { Status.Text = L("FileExists"); return; }
            TransferProgress.IsIndeterminate = false;
            TransferProgress.Value = 0;
            CancelTransfer.Visibility = TransferProgress.Visibility = Visibility.Visible;
            var progress = new Progress<int>(percent =>
            {
                if (_closed || token.IsCancellationRequested || TransferProgress.IsIndeterminate ||
                    TransferProgress.Visibility != Visibility.Visible) return;
                TransferProgress.Value = percent;
                Status.Text = string.Format(CultureInfo.CurrentCulture, L("DownloadProgress"), percent);
            });
            await client.DownloadAsync(video, path, progress, token);
            var scope = client.OfflineScope;
            FuzeGuestOfflineStore.Download? downloaded = null;
            if (scope is not null)
            {
                try
                {
                    downloaded = await Task.Run(() => FuzeGuestOfflineStore.Register(scope, library.Id, id, video, path));
                    await RefreshOfflineAsync(expandIfPresent: true);
                }
                catch (Exception error) when (OfflineStorageError(error))
                { if (!_closed) OfflineStatus.Text = L("OfflineDownloadNotRegistered"); }
            }
            else if (!_closed) OfflineStatus.Text = L("OfflineDownloadNotRegistered");
            if (_closed) return;
            if (quality == 0) { Status.Text = L("OriginalSaved"); return; }
            TransferProgress.IsIndeterminate = true;
            Status.Text = L("Converting");
            try
            {
                var converted = await FuzeGuestWindowsClient.ConvertLocallyAsync(path, quality, token);
                Status.Text = L("Converted");
                if (scope is not null && downloaded is { } item)
                {
                    try { await Task.Run(() => FuzeGuestOfflineStore.RegisterConverted(scope, item.Id, converted)); }
                    catch (Exception error) when (OfflineStorageError(error))
                    { if (!_closed) OfflineStatus.Text = L("OfflineSaveFailed"); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
            { if (!_closed) Status.Text = L(token.IsCancellationRequested ? "OriginalSaved" : "ConversionFailed"); }
        });
    }

    private async void Disconnect_OnClick(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (_client is not { } client) return;
        var revoked = await client.SignOutAsync(token);
        _client = null;
        client.Dispose();
        _profile = null;
        _media.Clear();
        _nextOffset = null;
        Libraries.ItemsSource = null;
        OfflineMedia.ItemsSource = null;
        OfflineStatus.Text = "";
        Status.Text = L(revoked ? "Disconnected" : "Forgotten");
    });

    private void Media_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();
    private void OfflineMedia_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private static bool OfflineStorageError(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException;

    private async Task RefreshOfflineAsync(bool expandIfPresent = false)
    {
        if (_closed || _readingDownloads || _client?.OfflineScope is not { } scope) return;
        _readingDownloads = true;
        try
        {
            var selected = (OfflineMedia.SelectedItem as FuzeGuestOfflineStore.Download)?.Id;
            var items = await Task.Run(() => FuzeGuestOfflineStore.List(scope));
            if (_closed || _client?.OfflineScope != scope) return;
            OfflineMedia.ItemsSource = items;
            OfflineMedia.SelectedItem = items.FirstOrDefault(item => item.Id == selected) ?? items.FirstOrDefault();
            if (items.Length == 0) OfflineStatus.Text = L("OfflineEmpty");
            else if (expandIfPresent) OfflinePanel.IsExpanded = true;
        }
        catch (Exception error) when (OfflineStorageError(error))
        { if (!_closed) OfflineStatus.Text = L("OfflineSaveFailed"); }
        finally { _readingDownloads = false; }
    }

    private async void OfflinePlay_OnClick(object sender, RoutedEventArgs e)
    {
        if (OfflineMedia.SelectedItem is FuzeGuestOfflineStore.Download item) await PlayOfflineAsync(item);
    }

    private async void SyncLocalResume_OnClick(object sender, RoutedEventArgs e)
    {
        if (_offlinePlaying || _client?.OfflineScope is not { } scope ||
            OfflineMedia.SelectedItem is not FuzeGuestOfflineStore.Download item) return;
        var confirm = new ConfirmCloseDialog(L("OfflineSyncMyResume"), item.Title, L("OfflineConfirmSync"),
            L("OfflineConfirmSyncButton"), requireExplicitConfirmation: true);
        if (SecondaryWindowService.ShowDialog(confirm, this) != true || _closed || _client?.OfflineScope != scope) return;
        try
        {
            if (await Task.Run(() => FuzeGuestOfflineStore.RequestConflictSync(scope, item.Id)))
            {
                FuzeGuestOfflineSync.Signal();
                if (!_closed) OfflineStatus.Text = L("OfflinePending");
                await RefreshOfflineAsync();
            }
        }
        catch (Exception error) when (OfflineStorageError(error))
        { if (!_closed) OfflineStatus.Text = L("OfflineSaveFailed"); }
    }

    private async Task<bool> PlayOfflineAsync(FuzeGuestOfflineStore.Download item)
    {
        if (_closed || _offlinePlaying || (_operation is not null && !_catalogLoading) ||
            _client?.OfflineScope is not { } scope) return false;
        _offlinePlaying = true;
        UpdateActions();
        try
        {
            var selection = await Task.Run(() =>
            {
                var current = FuzeGuestOfflineStore.List(scope).FirstOrDefault(x => x.Id == item.Id);
                return (Item: current, Path: current?.PlaybackFile());
            });
            if (_closed || _client?.OfflineScope != scope) return false;
            if (selection is not { Item: { } downloaded, Path: { } file })
            {
                OfflineStatus.Text = L("OfflineMissingFile");
                return false;
            }
            var player = new GuestWindowsPlayer(scope, downloaded, file);
            SecondaryWindowService.ShowDialog(player, this);
            await player.FlushTask;
            if (!_closed)
            {
                OfflineStatus.Text = L(player.ProgressFailed ? "OfflineSaveFailed" : "OfflinePlaybackClosed");
                await RefreshOfflineAsync();
            }
            return true;
        }
        catch (Exception error) when (OfflineStorageError(error))
        {
            if (!_closed) OfflineStatus.Text = L("OfflineSaveFailed");
            return false;
        }
        finally
        {
            _offlinePlaying = false;
            if (!_closed) UpdateActions();
        }
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
