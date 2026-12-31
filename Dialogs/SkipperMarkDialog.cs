using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FusePlayer.Controls;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed class SkipperMarkDialog : Window
{
    internal SkipperRange Range { get; private set; }

    internal SkipperMarkDialog(SkipperRange range, long length)
    {
        Title = LocalizationService.GetKey("Playback.Skipper.Edit");
        Width = 425; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        Range = range;
        var shell = new StackPanel { Margin = new Thickness(16) };
        SecondaryWindowFrame.Attach(this, shell);
        shell.Children.Add(new TextBlock
        {
            Text = LocalizationService.GetKey("Playback.Skipper.TimeHelp"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var start = AddTime(LocalizationService.GetKey("Playback.Skipper.StartLabel"), range.Start);
        var end = AddTime(LocalizationService.GetKey("Playback.Skipper.EndLabel"), range.End);
        var warning = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        shell.Children.Add(warning);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        shell.Children.Add(footer);
        var cancel = AddButton(LocalizationService.GetKey("Common.Cancel"), "FuseButton");
        cancel.IsCancel = true;
        var save = AddButton(LocalizationService.GetKey("Common.Save"), "FuseAccentButton");
        save.IsDefault = true;
        save.Click += (_, _) =>
        {
            if (!TryParseTime(start.Text, out var first) || !TryParseTime(end.Text, out var last))
            {
                warning.Text = LocalizationService.GetKey("Playback.Skipper.TimeHelp");
                warning.Visibility = Visibility.Visible;
                return;
            }
            var next = new SkipperRange(first, last);
            if (!next.IsValid(length))
            {
                warning.Text = LocalizationService.GetKey("Playback.Skipper.InvalidRange");
                warning.Visibility = Visibility.Visible;
                return;
            }
            Range = next;
            DialogResult = true;
        };
        Loaded += (_, _) => { start.Focus(); start.SelectAll(); };

        TextBox AddTime(string label, long value)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var field = new TextBox { Text = Format(value), MaxLength = 16 };
            field.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
            AutomationProperties.SetName(field, label);
            Grid.SetColumn(field, 1); row.Children.Add(field);
            shell.Children.Add(row);
            return field;
        }
        Button AddButton(string label, string style)
        {
            var button = new Button { Content = label, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
            button.SetResourceReference(StyleProperty, style); footer.Children.Add(button); return button;
        }
    }

    internal static string Format(long milliseconds)
    {
        var value = TimeSpan.FromMilliseconds(milliseconds);
        return FormattableString.Invariant($"{(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}");
    }

    private static bool TryParseTime(string input, out long time)
    {
        time = 0;
        if (!TimeSpan.TryParseExact(input.Trim().Replace(',', '.'), new[] { @"hh\:mm\:ss\.fff", @"hh\:mm\:ss", @"mm\:ss\.fff", @"mm\:ss" },
            CultureInfo.InvariantCulture, out var value) || value < TimeSpan.Zero)
            return false;
        time = (long)value.TotalMilliseconds;
        return true;
    }
}
