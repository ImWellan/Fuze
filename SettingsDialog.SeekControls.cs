using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FusePlayer.Playback;
using FusePlayer.Services;

namespace FusePlayer;

public partial class SettingsDialog
{
    private int _lastValidSeekControlsDelay = PlaybackControlsTiming.DefaultSeekDelayMilliseconds;

    private string FormatSeekControlsDelay(int milliseconds)
    {
        _lastValidSeekControlsDelay = PlaybackControlsTiming.NormalizeSeekDelay(milliseconds);
        return (_lastValidSeekControlsDelay / 1000d).ToString("0.0", LocalizationService.CurrentCulture);
    }

    private static bool IsSeekControlsDelayInput(TextBox box, string replacement)
    {
        var text = box.Text.Remove(box.SelectionStart, box.SelectionLength)
            .Insert(box.SelectionStart, replacement).Replace(',', '.');
        // Permit intermediate empty/zero input while editing, never arbitrary text,
        // multiple separators, exponents or precision finer than one tenth.
        if (text.Length == 0) return true;
        if (text.Length > 4 || text.Any(c => c != '.' && (c < '0' || c > '9'))) return false;
        var separator = text.IndexOf('.');
        if (separator >= 0 && (text.LastIndexOf('.') != separator || text.Length - separator - 1 > 1))
            return false;
        return text == "." || decimal.TryParse(text, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var seconds) && seconds is >= 0 and <= 10;
    }

    private void SeekControlsDelay_OnPreviewTextInput(object sender, TextCompositionEventArgs args) =>
        args.Handled = sender is TextBox box && !IsSeekControlsDelayInput(box, args.Text);

    private void SeekControlsDelay_OnPasting(object sender, DataObjectPastingEventArgs args)
    {
        if (sender is not TextBox box || !args.DataObject.GetDataPresent(DataFormats.UnicodeText) ||
            args.DataObject.GetData(DataFormats.UnicodeText) is not string text ||
            !IsSeekControlsDelayInput(box, text))
            args.CancelCommand();
    }

    private int ReadSeekControlsDelay(TextBox box) =>
        decimal.TryParse(box.Text.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var seconds)
            ? PlaybackControlsTiming.NormalizeSeekDelay((int)(seconds * 1000))
            : _lastValidSeekControlsDelay;

    private void SeekControlsDelay_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (sender is TextBox box)
            box.Text = FormatSeekControlsDelay(ReadSeekControlsDelay(box));
    }

    private void SeekControlsDelay_OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (sender is not TextBox { IsEnabled: true } box ||
            Keyboard.Modifiers != ModifierKeys.None || args.Key is not (Key.Up or Key.Down))
            return;
        var direction = args.Key == Key.Up ? 1 : -1;
        box.Text = FormatSeekControlsDelay(ReadSeekControlsDelay(box) +
            direction * PlaybackControlsTiming.SeekDelayStepMilliseconds);
        box.SelectAll();
        args.Handled = true;
    }
}
