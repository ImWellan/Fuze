using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

public partial class PairedDeviceNameDialog : Window
{
    internal string? DeviceLabel { get; private set; }

    internal PairedDeviceNameDialog(string currentName)
    {
        InitializeComponent();
        NameInput.MaxLength = LocalAccounts.PairedDeviceNameMaxLength;
        NameInput.Text = currentName;
        LocalizationService.ApplyToWindow(this);
        Loaded += (_, _) =>
        {
            NameInput.Focus();
            NameInput.SelectAll();
        };
    }

    private void Name_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (SaveButton is not null)
            SaveButton.IsEnabled = LocalAccounts.NormalizePairedDeviceName(NameInput.Text) is not null;
    }

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (LocalAccounts.NormalizePairedDeviceName(NameInput.Text) is not { } name) return;
        DeviceLabel = name;
        DialogResult = true;
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
