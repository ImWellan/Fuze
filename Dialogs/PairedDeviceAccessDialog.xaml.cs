using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

public partial class PairedDeviceAccessDialog : Window
{
    private readonly bool _wasGuest;
    private bool _ready, _clearedForGuest;
    internal bool IsGuest => Profile.SelectedIndex == 1;
    internal bool Tracking => Track.IsChecked == true;
    internal bool Downloads => AllowDownload.IsChecked == true;
    internal string[] SelectedLibraries => LibraryChoices.Children.OfType<CheckBox>()
        .Where(box => box.IsChecked == true).Select(box => (string)box.Tag).ToArray();

    internal PairedDeviceAccessDialog(string name, LocalAccounts.PairedDeviceAccess access,
        IEnumerable<MobileLibrary> libraries)
    {
        _wasGuest = access.Guest;
        InitializeComponent();
        DeviceName.Text = name;
        LocalizationService.SetPreserveUserText(DeviceName, true);
        OwnerOption.Visibility = access.CanRestoreOwner ? Visibility.Visible : Visibility.Collapsed;
        Profile.IsEnabled = access.CanRestoreOwner;
        Profile.SelectedIndex = access.Guest ? 1 : 0;
        Track.IsChecked = !access.Guest || access.Tracking;
        AllowDownload.IsChecked = access.Guest && access.Downloads;
        var available = access.HostLibraries.ToHashSet(StringComparer.Ordinal);
        var selected = access.Libraries.ToHashSet(StringComparer.Ordinal);
        foreach (var library in libraries.Where(library => available.Contains(library.Id)))
        {
            var box = new CheckBox
            {
                Content = library.Name, Tag = library.Id, IsChecked = selected.Contains(library.Id),
                Margin = new Thickness(0, 3, 0, 3)
            };
            LocalizationService.SetPreserveUserText(box, true);
            box.SetResourceReference(StyleProperty, "FuseSettingsToggle");
            LibraryChoices.Children.Add(box);
        }
        NoLibraries.Visibility = LibraryChoices.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _ready = true;
        UpdateRole();
        LocalizationService.ApplyToWindow(this);
    }

    private static string L(string key) => LocalizationService.GetKey("Settings.Devices." + key);

    private void UpdateRole()
    {
        ProfileHint.Text = L(IsGuest ? "GuestHint" : "OwnerHint");
        GuestOptions.Visibility = IsGuest ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Profile_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (!_wasGuest && IsGuest && !_clearedForGuest)
        {
            // An existing owner may see everything. Start a demotion with no implicit guest grant.
            foreach (var box in LibraryChoices.Children.OfType<CheckBox>()) box.IsChecked = false;
            _clearedForGuest = true;
        }
        UpdateRole();
    }

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (_wasGuest && !IsGuest)
        {
            var confirmation = new ConfirmCloseDialog(L("RestoreOwnerTitle"), L("RestoreOwnerQuestion"),
                L("RestoreOwnerDescription"), L("RestoreOwnerButton"), requireExplicitConfirmation: true);
            if (SecondaryWindowService.ShowDialog(confirmation, this) != true) return;
        }
        DialogResult = true;
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => Close();

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
