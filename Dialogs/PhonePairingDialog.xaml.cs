using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

namespace FusePlayer.Dialogs;

public partial class PhonePairingDialog : Window
{
    private string? _scope;
    private bool _busy, _saving, _loaded, _closed;
    private HashSet<string> _savedLibraries = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _invitationTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _deviceStatusTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private Guid? _invitationId;
    private DateTime _invitationExpires;
    private Window? _fullScreenQr;
    private DeviceRow? _displayedDevice;
    private LocalAccounts.PairedDeviceAccess? _deviceAccess;
    private bool _syncingDevices, _fillingAccess;
    private int _accessReadVersion;
    private string[]? _ownerLibraryDraft;

    private sealed class DeviceRow(PairedPhone device) : INotifyPropertyChanged
    {
        public PairedPhone Device { get; private set; } = device;
        public string Name => Device.Name;
        public string Icon => Device.Windows ? "\uE7F4" : "\uE8EA";
        public string Description => (Device.Windows ? "Windows" : "Android") + " · " +
            LocalizationService.GetKey(Device.Guest ? "Settings.Devices.Guest" : "Settings.Devices.Owner");

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Rename(string name)
        {
            Device = Device with { Name = name };
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    private sealed record PairingHistoryRow(DeviceRow Device, string State, string PairedAt, string? EndedAt);

    public PhonePairingDialog()
    {
        InitializeComponent();
        InitializeTransferLimits();
        MobileVideoToggle.IsChecked = FuzeMobileApi.MobileVideoEnabled;
        LocalizationService.ApplyToWindow(this);
        _invitationTimer.Tick += Invitation_OnTick;
        _deviceStatusTimer.Tick += (_, _) => { if (DeviceDetails.IsVisible) RefreshDisplayedDeviceStatus(); };
        Loaded += (_, _) => _deviceStatusTimer.Start();
        InitializeRelayStatus();
        PreviewKeyDown += OnPreviewKeyDown;
        RefreshGuestControls();
        // An invitation can be delivered after the dialog closes, until its normal expiry.
        Closed += (_, _) => { _closed = true; _deviceStatusTimer.Stop(); ClearInvitation(cancelPending: false); };
    }

    private static string L(string text) => LocalizationService.Get(text);
    private static string ViewText(string key) => LocalizationService.GetKey("Settings.Devices.View." + key);

    private async void MobileVideo_OnClick(object sender, RoutedEventArgs e)
    {
        bool enabled = MobileVideoToggle.IsChecked == true;
        MobileVideoToggle.IsEnabled = false;
        try
        {
            await Task.Run(() => FuzeMobileApi.SetMobileVideoEnabled(enabled));
            StatusText.Text = enabled ? LocalizationService.GetKey("Settings.Phone.Video.Enabled")
                : LocalizationService.GetKey("Settings.Phone.Video.Disabled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MobileVideoToggle.IsChecked = FuzeMobileApi.MobileVideoEnabled;
            StatusText.Text = LocalizationService.GetKey("Settings.Phone.Video.SaveFailed");
        }
        finally { MobileVideoToggle.IsEnabled = true; RefreshGuestControls(); }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        await RunAsync(async () =>
        {
            var scope = await Task.Run(LocalAccounts.PreparePhonePairing);
            if (_closed) return;
            _scope = scope;
            await LoadLibrariesAsync(scope);
            await LoadDevicesAsync(scope);
        }, "Settings.Devices.Loading", saving: false);
    }

    private async Task LoadLibrariesAsync(string scope)
    {
        var previouslyChecked = SelectedGuestLibraries().ToHashSet(StringComparer.Ordinal);
        SharedLibraries.Children.Clear();
        GuestLibraries.Children.Clear();
        SaveLibrarySharing.IsEnabled = false;
        if (Application.Current.MainWindow is not MainWindow main) return;
        var libraries = main.GetMobileLibraries();
        var visibleKeys = libraries.Select(library => library.Id).ToArray();
        var saved = await Task.Run(() => LocalAccounts.ReadMobileGrants(scope, visibleKeys));
        if (_closed) return;
        _savedLibraries = saved;
        LibrarySharingStatus.Text = libraries.Length == 0 ? ViewText("NoLibraries") : "";
        foreach (var library in libraries)
        {
            var check = LibraryChoice(library, saved.Contains(library.Id));
            check.Checked += LibrarySharing_OnChanged;
            check.Unchecked += LibrarySharing_OnChanged;
            SharedLibraries.Children.Add(check);
            if (saved.Contains(library.Id))
            {
                var guest = LibraryChoice(library, previouslyChecked.Contains(library.Id));
                guest.Checked += (_, _) => RefreshGuestControls();
                guest.Unchecked += (_, _) => RefreshGuestControls();
                GuestLibraries.Children.Add(guest);
            }
        }
        RefreshGuestControls();
    }

    private static CheckBox LibraryChoice(MobileLibrary library, bool selected)
    {
        var toggle = new CheckBox
        {
            Content = library.Name, Tag = library.Id, IsChecked = selected, Margin = new Thickness(0, 0, 16, 4)
        };
        LocalizationService.SetPreserveUserText(toggle, true);
        toggle.SetResourceReference(StyleProperty, "FuseSettingsToggle");
        return toggle;
    }

    private static string[] SelectedLibraries(Panel panel) => panel.Children.OfType<CheckBox>()
        .Where(check => check.IsChecked == true).Select(check => (string)check.Tag).ToArray();

    private string[] SelectedGuestLibraries() => SelectedLibraries(GuestLibraries);

    private void RefreshGuestControls()
    {
        bool video = FuzeMobileApi.MobileVideoEnabled;
        GuestVideoDisabled.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
        GuestLibrariesEmpty.Visibility = GuestLibraries.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        GuestPairButton.IsEnabled =
            !_busy && _scope is not null && video && SelectedGuestLibraries().Length != 0;
        GuestLinkWindows.IsEnabled = !_busy && _scope is not null && video;
    }

    private string[] SelectedMobileLibraries() => SelectedLibraries(SharedLibraries);

    private void LibrarySharing_OnChanged(object sender, RoutedEventArgs e)
    {
        var visibleKeys = SharedLibraries.Children.OfType<CheckBox>().Select(check => (string)check.Tag);
        SaveLibrarySharing.IsEnabled = !_savedLibraries.Where(visibleKeys.Contains).ToHashSet().SetEquals(SelectedMobileLibraries());
    }

    private async void SaveLibrarySharing_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is not { } scope) return;
        var visibleKeys = SharedLibraries.Children.OfType<CheckBox>().Select(check => (string)check.Tag).ToArray();
        var keys = SelectedMobileLibraries();
        var confirm = new ConfirmCloseDialog(ViewText("SharingTitle"), ViewText("SharingQuestion"),
            LocalizationService.GetKey("Settings.Devices.SaveSharingHint"), ViewText("ShareAction"));
        if (SecondaryWindowService.ShowDialog(confirm, this) != true) return;
        if (!ConfirmDiscardDeviceAccess()) return;
        await RunAsync(async () =>
        {
            await Task.Run(() => LocalAccounts.SaveMobileGrants(scope, visibleKeys, keys));
            await LoadLibrariesAsync(scope);
            await LoadSelectedAccessAsync(scope);
            StatusText.Text = ViewText("SharingSaved");
        }, ViewText("SharingWorking"), saving: true);
    }

    private void ClearInvitation(bool cancelPending = true)
    {
        _invitationTimer.Stop();
        if (cancelPending && _invitationId is { } id) LocalAccounts.CancelDeviceInvitation(id);
        _invitationId = null;
        _fullScreenQr?.Close();
        _fullScreenQr = null;
        InvitationLabel.Text = "";
        InvitationQr.Source = null;
        InvitationQr.Visibility = FullscreenQr.Visibility = Visibility.Collapsed;
        RemoteInvitation.Visibility = Visibility.Collapsed;
        RemoteCodeText.Clear();
        InvitationEditor.Visibility = Visibility.Visible;
        PairingTitle.Text = ViewText("Pair");
    }

    private async void Invitation_OnTick(object? sender, EventArgs e)
    {
        if (_busy || _closed || HasDeviceEdits() || _scope is not { } scope || _invitationId is not { } id ||
            LocalAccounts.IsDeviceInvitationPending(id)) return;
        var expired = DateTime.UtcNow >= _invitationExpires;
        ClearInvitation();
        await RunAsync(async () =>
        {
            await LoadDevicesAsync(scope);
            if (!_closed)
                StatusText.Text = LocalizationService.GetKey(expired
                    ? "Settings.Pairing.Unified.Expired" : "Settings.Pairing.Unified.Redeemed");
        }, "Settings.Devices.Loading", saving: true);
    }

    private void RefreshPairingControls()
    {
        ApiButton.Content = LocalizationService.GetKey(FuzeMobileApi.AccessEnabled ? "Settings.Devices.StopAccess" : "Settings.Devices.StartAccess");
        PairButton.IsEnabled = ApiButton.IsEnabled = MobileVideoToggle.IsEnabled = _scope is not null;
        RefreshGuestControls();
    }

    private async void Api_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is null) return;
        var stopping = FuzeMobileApi.AccessEnabled;
        await RunAsync(async () =>
        {
            if (stopping) ClearInvitation();
            await Task.Run(() => FuzeMobileApi.SetAccessEnabledAsync(!stopping));
            StatusText.Text = ViewText(stopping ? "AccessStopped" : "AccessStarted");
        }, ViewText("AccessWorking"), saving: true);
    }

    private void Pair_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is null) return;
        if (!ConfirmDiscardDeviceAccess()) return;
        if (HasDeviceEdits()) ResetDeviceEditor();
        if (_invitationId is { } id && !LocalAccounts.IsDeviceInvitationPending(id)) ClearInvitation();
        if (_invitationId is null)
        {
            InviteGuest.IsChecked = true;
            GuestPlatform.SelectedIndex = 0;
            GuestInviteTracking.IsChecked = true;
            GuestInviteDownloads.IsChecked = false;
            foreach (var box in GuestLibraries.Children.OfType<CheckBox>()) box.IsChecked = false;
            InviteRole_OnChanged(this, e);
            StatusText.Text = "";
        }
        Workspace.Visibility = Visibility.Collapsed;
        PairingScreen.Visibility = Visibility.Visible;
        if (_invitationId is null) InviteGuest.Focus();
        else RemoteCodeText.Focus();
    }

    private void InviteRole_OnChanged(object sender, RoutedEventArgs e)
    {
        if (GuestInvitationOptions is null || OwnerInvitationOptions is null) return;
        bool guest = InviteGuest.IsChecked == true;
        GuestInvitationOptions.Visibility = guest ? Visibility.Visible : Visibility.Collapsed;
        OwnerInvitationOptions.Visibility = guest ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ReturnFromPairing_OnClick(object sender, RoutedEventArgs e) => ShowWorkspace();

    private void ShowWorkspace()
    {
        PairingScreen.Visibility = HistoryScreen.Visibility = Visibility.Collapsed;
        Workspace.Visibility = Visibility.Visible;
        PairButton.Focus();
    }

    private async void OwnerPair_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is not { } scope) return;
        var approval = new ConfirmCloseDialog(
            ViewText("Pair"),
            LocalizationService.GetKey("Settings.Pairing.Unified.ConfirmOwner"),
            LocalizationService.GetKey("Settings.Pairing.Unified.OwnerWarning"),
            LocalizationService.GetKey("Settings.Pairing.Unified.Show"),
            expandForLongDescription: true, requireExplicitConfirmation: true);
        if (SecondaryWindowService.ShowDialog(approval, this) != true) return;
        await CreateUnifiedInvitationAsync(scope, null);
    }

    private async void GuestPair_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_busy && _scope is { } scope && SelectedGuestLibraries() is { Length: > 0 } selected)
            await CreateUnifiedInvitationAsync(scope, selected, GuestInviteTracking.IsChecked == true,
                GuestInviteDownloads.IsChecked == true, windowsGuest: GuestPlatform.SelectedIndex == 1);
    }

    private async void GuestLinkWindows_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_busy && _scope is { } scope && FuzeMobileApi.MobileVideoEnabled &&
            Devices.SelectedItem is DeviceRow { Device: { Guest: true } device } &&
            HasActiveAccess(device, DateTime.UtcNow))
        {
            var confirm = new ConfirmCloseDialog(ViewText("Pair"), LocalizationService.GetKey("Settings.Pairing.Unified.LinkWindows"),
                ViewText("LinkHint"), ViewText("ShowCode"), requireExplicitConfirmation: true);
            if (SecondaryWindowService.ShowDialog(confirm, this) != true) return;
            await CreateUnifiedInvitationAsync(scope, null, windowsGuest: true, linkedDeviceId: device.Id);
        }
    }

    private Task CreateUnifiedInvitationAsync(string scope, string[]? guestLibraries, bool guestTracking = true,
        bool guestDownloads = false, bool windowsGuest = false, string? linkedDeviceId = null) =>
        RunAsync(async () =>
        {
            ClearInvitation();
            await FuzeMobileApi.SetAccessEnabledAsync(true);
            var (invitation, code) = await FuzeMobileApi.ApproveRemotePairingAsync(scope, guestLibraries, guestTracking,
                guestDownloads, windowsGuest, linkedDeviceId);
            _invitationId = invitation.Id;
            _invitationExpires = invitation.ExpiresUtc;
            try
            {
                RemoteCodeHelp.Text = LocalizationService.GetKey(windowsGuest
                    ? "Settings.Pairing.Unified.WindowsHelp" : "Settings.Pairing.Unified.AndroidHelp");
                RemoteCodeText.Text = code;
                if (!windowsGuest)
                {
                    // A QR is another way to carry the exact same invitation, not a separate LAN credential.
                    var payload = JsonSerializer.Serialize(new { type = "fuze-remote-1", code = code.Replace(" ", "") });
                    using var data = QRCoder.QRCodeGenerator.GenerateQrCode(payload, QRCoder.QRCodeGenerator.ECCLevel.M);
                    using var qr = new QRCoder.PngByteQRCode(data);
                    using var stream = new MemoryStream(qr.GetGraphic(6));
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    InvitationQr.Source = image;
                    InvitationQr.Visibility = FullscreenQr.Visibility = Visibility.Visible;
                }
                InvitationEditor.Visibility = Visibility.Collapsed;
                RemoteInvitation.Visibility = Visibility.Visible;
                PairingTitle.Text = LocalizationService.GetKey("Settings.Pairing.Unified.Code");
                Workspace.Visibility = Visibility.Collapsed;
                PairingScreen.Visibility = Visibility.Visible;
                ShowInvitationExpiry(invitation, windowsGuest || guestLibraries is not null);
                StatusText.Text = "";
                _invitationTimer.Start();
                if (guestLibraries is not null) GuestInviteDownloads.IsChecked = false;
                RemoteCodeText.BringIntoView();
            }
            catch { ClearInvitation(); throw; }
        }, "Settings.Phone.RemotePairing.Creating", saving: true);

    private void ShowInvitationExpiry(LocalAccounts.PairingInvitation invitation, bool guest)
    {
        var expiry = LocalizationService.FormatKey("Settings.Devices.View.Expires", invitation.ExpiresUtc.ToLocalTime());
        InvitationLabel.Text = guest ? LocalizationService.FormatKey("Settings.Phone.Guest.Expiry", expiry) : expiry;
    }

    private void CopyRemoteCode_OnClick(object sender, RoutedEventArgs e)
    {
        if (_invitationId is not { } id || !LocalAccounts.IsDeviceInvitationPending(id) ||
            RemoteCodeText.Text.Length == 0) return;
        try
        {
            Clipboard.SetText(RemoteCodeText.Text.Replace(" ", ""));
            StatusText.Text = LocalizationService.GetKey("Settings.Pairing.Unified.Copied");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            RemoteCodeText.Focus();
            RemoteCodeText.SelectAll();
        }
    }

    private void CancelInvitation_OnClick(object sender, RoutedEventArgs e)
    {
        ClearInvitation();
        StatusText.Text = LocalizationService.GetKey("Settings.Pairing.Unified.Cancelled");
        InviteGuest.Focus();
    }

    private void Fullscreen_OnClick(object sender, RoutedEventArgs e)
    {
        if (_fullScreenQr is not null || _invitationId is not { } id ||
            !LocalAccounts.IsDeviceInvitationPending(id) || InvitationQr.Source is not { } image) return;

        var grid = new Grid { Margin = new Thickness(24), UseLayoutRounding = true };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var close = new Button { Content = ViewText("LeaveFullscreen"), IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right };
        close.SetResourceReference(FrameworkElement.StyleProperty, "FuseSettingsButton");
        grid.Children.Add(close);

        var qr = new Image { Source = image, Stretch = Stretch.Uniform, Margin = new Thickness(0, 12, 0, 12) };
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        System.Windows.Automation.AutomationProperties.SetName(qr, ViewText("Qr"));
        Grid.SetRow(qr, 1);
        grid.Children.Add(qr);
        var expiry = new TextBlock { Text = InvitationLabel.Text, HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap };
        expiry.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Grid.SetRow(expiry, 2);
        grid.Children.Add(expiry);

        var window = new Window { Owner = this, Title = ViewText("Qr"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, Content = grid };
        // The maximized QR owns its monitor placement. Keep the explicit owner set
        // above and bypass the ordinary dialog placement/ownership initialization.
        SecondaryWindowService.SetExempt(window, true);
        window.SetResourceReference(BackgroundProperty, "BackgroundSecondary");
        window.Loaded += (_, _) => { window.WindowState = WindowState.Maximized; close.Focus(); };
        close.Click += (_, _) => window.Close();
        _fullScreenQr = window;
        try { SecondaryWindowService.ShowDialog(window, this); }
        finally { _fullScreenQr = null; }
    }

    private async Task LoadDevicesAsync(string scope)
    {
        string? selectedId = (Devices.SelectedItem as DeviceRow)?.Device.Id;
        var devices = await Task.Run(() => LocalAccounts.LoadPairedPhones(scope));
        if (_closed) return;
        var now = DateTime.UtcNow;
        // Names are editable and can be identical on two phones. Never
        // merge or hide an active authorization based on its display name.
        var items = devices.Where(device => HasActiveAccess(device, now)).Select(device => new DeviceRow(device)).ToArray();
        _syncingDevices = true;
        try
        {
            Devices.ItemsSource = items;
            Devices.SelectedItem = items.FirstOrDefault(item => item.Device.Id == selectedId) ?? items.FirstOrDefault();
        }
        finally { _syncingDevices = false; }
        await LoadSelectedAccessAsync(scope);
    }

    private static bool HasActiveAccess(PairedPhone device, DateTime utcNow) =>
        device.RevokedUtc is null && (device.ExpiresUtc is null || device.ExpiresUtc > utcNow);

    private async void Devices_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDevices || _busy || _closed || _scope is not { } scope ||
            !ReferenceEquals(e.OriginalSource, Devices)) return;
        if (!ConfirmDiscardDeviceAccess())
        {
            _syncingDevices = true;
            try { Devices.SelectedItem = _displayedDevice; }
            finally { _syncingDevices = false; }
            return;
        }
        // Keep the device list and its focus/selection visuals enabled while
        // only the selected device's right-hand editor is being loaded.
        await LoadSelectedAccessAsync(scope);
    }

    private async Task LoadSelectedAccessAsync(string scope)
    {
        int readVersion = ++_accessReadVersion;
        _displayedDevice = Devices.SelectedItem as DeviceRow;
        _deviceAccess = null;
        UpdateDeviceActions();
        if (_displayedDevice is not { Device: var device } row || !HasActiveAccess(device, DateTime.UtcNow) ||
            Application.Current.MainWindow is not MainWindow main)
        {
            DeviceDetails.Visibility = Visibility.Collapsed;
            DeviceStatus.Text = LocalizationService.GetKey("Settings.Devices.NonePaired");
            DeviceStatus.Visibility = Visibility.Visible;
            return;
        }
        DeviceStatus.Text = LocalizationService.GetKey("Settings.Devices.LoadingAccess");
        DeviceStatus.Visibility = Visibility.Visible;
        DeviceName.Text = row.Name;
        DeviceDescription.Text = row.Description;
        DevicePairedAt.Text = LocalizationService.FormatKey("Settings.Devices.View.PairedAt", device.CreatedUtc.ToLocalTime());
        DeviceExpiresAt.Text = device.ExpiresUtc is { } expires
            ? LocalizationService.FormatKey("Settings.Devices.View.DeviceExpiresAt", expires.ToLocalTime())
            : "";
        DeviceExpiresAt.Visibility = device.ExpiresUtc.HasValue ? Visibility.Visible : Visibility.Collapsed;
        RefreshDisplayedDeviceStatus();
        DeviceDetails.Visibility = Visibility.Visible;
        DeviceEditor.Visibility = Visibility.Hidden;
        var libraries = main.GetMobileLibraries();
        var keys = libraries.Select(library => library.Id).ToArray();
        LocalAccounts.PairedDeviceAccess? access;
        try { access = await Task.Run(() => LocalAccounts.ReadPairedDeviceAccess(scope, device.Id, keys)); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or SqliteException)
        {
            access = null;
        }
        if (_closed || readVersion != _accessReadVersion) return;
        if (access is null)
        {
            // Leave the revocation action available even if the policy can't be read.
            DeviceStatus.Text = LocalizationService.GetKey("Settings.Devices.AccessUnavailable");
            return;
        }
        _deviceAccess = access;
        _fillingAccess = true;
        try
        {
            var available = access.HostLibraries.ToHashSet(StringComparer.Ordinal);
            DeviceLibraries.Children.Clear();
            foreach (var library in libraries.Where(library => available.Contains(library.Id)))
            {
                var check = LibraryChoice(library, false);
                check.Checked += DeviceEdit_OnChanged;
                check.Unchecked += DeviceEdit_OnChanged;
                DeviceLibraries.Children.Add(check);
            }
            DeviceLibrariesEmpty.Visibility = DeviceLibraries.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DeviceOwner.IsEnabled = access.CanRestoreOwner;
            ApplyAccessToEditor(access);
        }
        finally { _fillingAccess = false; }
        UpdateDeviceActions();
        DeviceEditor.Visibility = Visibility.Visible;
        DeviceStatus.Visibility = Visibility.Collapsed;
    }

    private void RefreshDisplayedDeviceStatus()
    {
        if (_displayedDevice is not { Device: var device }) return;
        var live = FuzeMobileApi.ReadLiveDeviceStatus(device.Id);
        DeviceVersion.Text = LocalizationService.FormatKey("Settings.Devices.View.DeviceVersion",
            live?.Version ?? device.ClientVersion ?? ViewText("UnknownDeviceVersion"));
        DevicePlayback.Text = live is null || DateTime.UtcNow - live.SeenUtc > TimeSpan.FromSeconds(55) ? ViewText("UnknownDevicePlayback") :
            live.State switch
            {
                "idle" => ViewText("DeviceNotPlaying"),
                "playing" => LocalizationService.FormatKey("Settings.Devices.View.DevicePlaying", live.Title),
                "paused" => LocalizationService.FormatKey("Settings.Devices.View.DevicePaused", live.Title),
                _ => ViewText("UnknownDevicePlayback")
            };
    }

    private void ApplyAccessToEditor(LocalAccounts.PairedDeviceAccess access)
    {
        if (access.Guest) DeviceGuest.IsChecked = true;
        else DeviceOwner.IsChecked = true;
        DeviceTracking.IsChecked = !access.Guest || access.Tracking;
        DeviceRecent.IsChecked = access.ShowRecent;
        DeviceDownload.IsChecked = access.Guest && access.Downloads;
        DeviceCustomTransfer.IsChecked = access.TransferMbps is not null;
        DeviceTransferRate.Text = FormatRate(access.TransferMbps ?? DeviceTransferLimits.Current.PerDevice);
        var checkedLibraries = access.Libraries.ToHashSet(StringComparer.Ordinal);
        foreach (var check in DeviceLibraries.Children.OfType<CheckBox>())
            check.IsChecked = checkedLibraries.Contains((string)check.Tag);
        _ownerLibraryDraft = null;
    }

    private bool HasDeviceEdits()
    {
        return _deviceAccess is { } access &&
            ((DeviceRecent.IsChecked == true) != access.ShowRecent || HasPermissionEdits(access) ||
             !TryReadDeviceTransferRate(out var rate) || rate != access.TransferMbps);
    }

    private bool HasPermissionEdits(LocalAccounts.PairedDeviceAccess access)
    {
        bool guest = DeviceGuest.IsChecked == true;
        return guest != access.Guest ||
            (guest && ((DeviceTracking.IsChecked == true) != access.Tracking ||
                       (DeviceDownload.IsChecked == true) != access.Downloads)) ||
            !access.Libraries.ToHashSet(StringComparer.Ordinal).SetEquals(SelectedLibraries(DeviceLibraries));
    }

    private void UpdateDeviceActions()
    {
        bool changed = HasDeviceEdits();
        bool validRate = TryReadDeviceTransferRate(out var customRate);
        SaveDeviceAccess.IsEnabled = changed && validRate;
        DiscardDeviceAccess.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        if (_deviceAccess is not { } access) return;
        UpdateDeviceTransferHint(validRate, customRate);
        bool guest = DeviceGuest.IsChecked == true;
        DeviceProfileHint.Text = guest && !access.CanRestoreOwner
            ? ViewText("FixedGuest") : LocalizationService.GetKey(guest ? "Settings.Devices.GuestHint" : "Settings.Devices.OwnerHint");
        DeviceGuestOptions.Visibility = guest ? Visibility.Visible : Visibility.Collapsed;
        GuestLinkWindows.Visibility = access.Guest && guest && !changed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DeviceRole_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_fillingAccess || _deviceAccess is not { } access) return;
        if (!access.Guest && ReferenceEquals(sender, DeviceGuest) && _ownerLibraryDraft is null)
        {
            // Never turn an owner's current entitlement into an implicit guest grant.
            _ownerLibraryDraft = SelectedLibraries(DeviceLibraries);
            SetDeviceLibraryDraft([]);
        }
        else if (!access.Guest && ReferenceEquals(sender, DeviceOwner) && _ownerLibraryDraft is { } ownerLibraries)
        {
            SetDeviceLibraryDraft(ownerLibraries);
            _ownerLibraryDraft = null;
        }
        UpdateDeviceActions();
    }

    private void SetDeviceLibraryDraft(string[] libraries)
    {
        var selected = libraries.ToHashSet(StringComparer.Ordinal);
        _fillingAccess = true;
        try
        {
            foreach (var box in DeviceLibraries.Children.OfType<CheckBox>())
                box.IsChecked = selected.Contains((string)box.Tag);
        }
        finally { _fillingAccess = false; }
    }

    private void DeviceEdit_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_fillingAccess && _deviceAccess is not null) UpdateDeviceActions();
    }

    private void DiscardDeviceAccess_OnClick(object sender, RoutedEventArgs e)
    {
        ResetDeviceEditor();
        Devices.Focus();
    }

    private void ResetDeviceEditor()
    {
        if (_deviceAccess is not { } access) return;
        _fillingAccess = true;
        try { ApplyAccessToEditor(access); }
        finally { _fillingAccess = false; }
        UpdateDeviceActions();
    }

    private bool ConfirmDiscardDeviceAccess()
    {
        if (!HasDeviceEdits()) return true;
        var confirm = new ConfirmCloseDialog(ViewText("UnsavedTitle"), ViewText("UnsavedQuestion"),
            ViewText("UnsavedHint"), ViewText("Discard"), requireExplicitConfirmation: true);
        return SecondaryWindowService.ShowDialog(confirm, this) == true;
    }

    private async void RenameDevice_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is not { } scope || _displayedDevice is not { } row) return;
        var dialog = new PairedDeviceNameDialog(row.Name);
        if (SecondaryWindowService.ShowDialog(dialog, this) != true ||
            dialog.DeviceLabel is not { } name || name == row.Name) return;

        var deviceId = row.Device.Id;
        await RunAsync(async () =>
        {
            if (!await Task.Run(() => LocalAccounts.RenamePairedDevice(scope, deviceId, name)))
                throw new InvalidOperationException(ViewText("RenameDeviceFailed"));
            if (_closed) return;
            row.Rename(name);
            if (ReferenceEquals(_displayedDevice, row)) DeviceName.Text = row.Name;
            StatusText.Text = ViewText("DeviceRenamed");
        }, ViewText("RenamingDevice"), saving: true);
    }

    private async void SaveDeviceAccess_OnClick(object sender, RoutedEventArgs e)
    {
        if (_scope is not { } scope || _busy || _deviceAccess is not { } access ||
            _displayedDevice is not { Device: var device } || !HasDeviceEdits() ||
            !TryReadDeviceTransferRate(out var transferMbps)) return;
        bool guest = DeviceGuest.IsChecked == true;
        bool savePermissions = HasPermissionEdits(access);
        if (savePermissions && access.Guest && !guest)
        {
            var confirm = new ConfirmCloseDialog(LocalizationService.GetKey("Settings.Devices.RestoreOwnerTitle"),
                LocalizationService.GetKey("Settings.Devices.RestoreOwnerQuestion"),
                LocalizationService.GetKey("Settings.Devices.RestoreOwnerDescription"),
                LocalizationService.GetKey("Settings.Devices.RestoreOwnerButton"), requireExplicitConfirmation: true);
            if (SecondaryWindowService.ShowDialog(confirm, this) != true) return;
        }
        bool? recentChange = DeviceRecent.IsChecked == access.ShowRecent ? null : DeviceRecent.IsChecked;
        var (tracking, downloads, selected) = (DeviceTracking.IsChecked == true,
            DeviceDownload.IsChecked == true, SelectedLibraries(DeviceLibraries));
        await RunAsync(async () =>
        {
            if (!await Task.Run(() => LocalAccounts.SavePairedDeviceAccess(scope, device.Id, guest, tracking, downloads,
                    selected, transferMbps, savePermissions, recentChange)))
                throw new InvalidOperationException(LocalizationService.GetKey("Settings.Devices.AccessUnavailable"));
            await LoadDevicesAsync(scope);
            if (!_closed) StatusText.Text = LocalizationService.GetKey("Settings.Devices.AccessSaved");
        }, ViewText("SavingAccess"), saving: true);
    }

    private async void Revoke_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is not { } scope || _displayedDevice is not { Device: var device }) return;
        var confirm = new ConfirmCloseDialog(LocalizationService.GetKey("Settings.Devices.RevokeTitle"), device.Name,
            LocalizationService.GetKey("Settings.Devices.RevokeDescription"),
            ViewText("RevokeAction"), destructive: true, requireExplicitConfirmation: true);
        if (SecondaryWindowService.ShowDialog(confirm, this) != true) return;
        await RunAsync(async () =>
        {
            await Task.Run(() => LocalAccounts.RevokePairedPhone(scope, device.Id));
            await LoadDevicesAsync(scope);
            if (!_closed) StatusText.Text = ViewText("Revoked");
        }, ViewText("RevokeWorking"), saving: true);
    }

    private void JoinWindows_OnClick(object sender, RoutedEventArgs e) =>
        SecondaryWindowService.ShowDialog(new GuestWindowsDialog(), this);

    private async void History_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _scope is not { } scope) return;
        await RunAsync(async () =>
        {
            var devices = await Task.Run(() => LocalAccounts.LoadPairedPhones(scope));
            if (_closed) return;
            var now = DateTime.UtcNow;
            var history = devices.OrderByDescending(device => device.RevokedUtc ??
                    (device.ExpiresUtc is { } expires && expires <= now ? expires : device.CreatedUtc))
                .Select(device =>
                {
                    var active = HasActiveAccess(device, now);
                    var state = device.RevokedUtc is not null ? "HistoryRemovedStatus" :
                        active ? "HistoryActiveStatus" : "HistoryExpiredStatus";
                    var endedAt = device.RevokedUtc is { } revoked
                        ? LocalizationService.FormatKey("Settings.Devices.View.HistoryRemovedAt", revoked.ToLocalTime())
                        : !active && device.ExpiresUtc is { } expires
                            ? LocalizationService.FormatKey("Settings.Devices.View.HistoryExpiredAt", expires.ToLocalTime()) : null;
                    return new PairingHistoryRow(new DeviceRow(device), ViewText(state),
                        LocalizationService.FormatKey("Settings.Devices.View.HistoryPairedAt", device.CreatedUtc.ToLocalTime()), endedAt);
                }).ToArray();
            PairingHistory.ItemsSource = history;
            EmptyHistory.Visibility = history.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Workspace.Visibility = Visibility.Collapsed;
            HistoryScreen.Visibility = Visibility.Visible;
        }, ViewText("HistoryLoading"), saving: false);
        if (!_closed && HistoryScreen.IsVisible) HistoryBackButton.Focus();
    }

    private void ReturnFromHistory_OnClick(object sender, RoutedEventArgs e)
    {
        ShowWorkspace();
        HistoryButton.Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _saving) return;
        e.Handled = true;
        if (HistoryScreen.IsVisible) ReturnFromHistory_OnClick(sender, e);
        else if (PairingScreen.IsVisible) ShowWorkspace();
        else Close();
    }

    private async Task RunAsync(Func<Task> action, string busyMessage, bool saving)
    {
        _busy = true;
        _saving = saving;
        Body.IsEnabled = false;
        StatusText.Text = L(busyMessage);
        try
        {
            await action();
            if (!_closed && !saving && StatusText.Text == L(busyMessage)) StatusText.Text = "";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or SqliteException or System.Security.Cryptography.CryptographicException or
            System.Net.Sockets.SocketException)
        {
            if (!_closed)
            {
                StatusText.Text = error is ArgumentException or InvalidOperationException ? L(error.Message) :
                    LocalizationService.GetKey("Settings.Devices.ConnectionUnavailable");
            }
        }
        finally
        {
            _busy = _saving = false;
            if (!_closed)
            {
                Body.IsEnabled = true;
                RefreshPairingControls();
            }
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e) => e.Cancel = _saving || !ConfirmDiscardDeviceAccess();
    private void Close_OnClick(object sender, RoutedEventArgs e) { if (!_saving) Close(); }
    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
