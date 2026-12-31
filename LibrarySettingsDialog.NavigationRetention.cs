using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Services;
using FusePlayer.Controls;

namespace FusePlayer;

public partial class LibrarySettingsDialog
{
    private BigInteger _navigationHistoryRetentionDraft = BigInteger.One;

    private void InitializeNavigationRetentionEditor()
    {
        var input = NavigationHistoryRetentionDaysTextBox;
        _ = new FuzeNumericStepButtons(input,
            direction => direction > 0 || _navigationHistoryRetentionDraft > BigInteger.Zero,
            direction => input.SetCurrentValue(TextBox.TextProperty,
                (_navigationHistoryRetentionDraft + direction).ToString(CultureInfo.InvariantCulture)));
    }

    private static bool IsNavigationRetentionInput(TextBox box, string replacement)
    {
        var text = box.Text.Remove(box.SelectionStart, box.SelectionLength).Insert(box.SelectionStart, replacement);
        return text.All(char.IsAsciiDigit);
    }

    private void NavigationHistoryRetention_OnPreviewTextInput(object sender, TextCompositionEventArgs args) =>
        args.Handled = sender is TextBox box && !IsNavigationRetentionInput(box, args.Text);

    private void NavigationHistoryRetention_OnPasting(object sender, DataObjectPastingEventArgs args)
    {
        if (sender is not TextBox box || !args.DataObject.GetDataPresent(DataFormats.UnicodeText) ||
            args.DataObject.GetData(DataFormats.UnicodeText) is not string text || !IsNavigationRetentionInput(box, text))
            args.CancelCommand();
    }

    private void NavigationHistoryRetention_OnTextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox box && BigInteger.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var days))
            _navigationHistoryRetentionDraft = days;
        if (NavigationHistoryRetentionUnit is not null)
            NavigationHistoryRetentionUnit.Text = NavigationHistoryRetentionDays == 1
                ? LocalizationService.GetKey("Settings.Units.Day")
                : LocalizationService.GetKey("Settings.Units.Days");
    }

    private void NavigationHistoryRetention_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args) =>
        NavigationHistoryRetentionDaysTextBox.Text = NavigationHistoryRetentionDays.ToString(CultureInfo.InvariantCulture);
}
