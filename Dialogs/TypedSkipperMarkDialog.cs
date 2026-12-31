using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using FusePlayer.Services;
#if !FUZE_LITE_PLAYER
using FusePlayer.Controls;
#endif

namespace FusePlayer.Dialogs;

internal sealed class TypedSkipperMarkDialog : Window
{
    internal SkipperRange Range { get; private set; }

    internal TypedSkipperMarkDialog(string kindName, SkipperMarkKind kind, SkipperRange range, long length)
    {
        string T(string fr, string en) => LocalizationService.CurrentLanguage == "fr" ? fr : en;
        Title = T("Modifier le repère : ", "Edit marker: ") + kindName;
        Width = 430;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Range = range;
        var body = new StackPanel { Margin = new Thickness(16) };
#if FUZE_LITE_PLAYER
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SetResourceReference(ForegroundProperty, "InkBrush");
        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = body };
        frame.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = frame;
        body.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 18,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
#else
        SecondaryWindowFrame.Attach(this, body);
#endif
        var help = T("Format : heures:minutes:secondes.millisecondes", "Format: hours:minutes:seconds.milliseconds");
        body.Children.Add(new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var first = AddTime(T("Début", "Start"), range.Start);
        var last = AddTime(T("Fin", "End"), range.End);
        var error = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        body.Children.Add(error);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        body.Children.Add(footer);
        AddButton(T("Annuler", "Cancel"), "FuseButton").IsCancel = true;
        var save = AddButton(T("Enregistrer", "Save"), "FuseAccentButton");
        save.IsDefault = true;
        save.Click += (_, _) =>
        {
            if (TryParse(first.Text, out var a) && TryParse(last.Text, out var b) &&
                SkipperTypedMarks.IsValid(kind, new(a, b), length))
            {
                Range = new(a, b);
                DialogResult = true;
                return;
            }
            error.Text = T("Vérifiez le format, l’ordre et la durée du repère.",
                "Check the marker’s format, order and duration.");
            error.Visibility = Visibility.Visible;
        };
        Loaded += (_, _) => { first.Focus(); first.SelectAll(); };

        TextBox AddTime(string label, long value)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var field = new TextBox { Text = Format(value), MaxLength = 18 };
#if FUZE_LITE_PLAYER
            field.Padding = new Thickness(7, 4, 7, 4);
            field.SetResourceReference(BackgroundProperty, "SurfaceBrush");
            field.SetResourceReference(ForegroundProperty, "InkBrush");
            field.SetResourceReference(BorderBrushProperty, "BorderBrush");
            field.SetResourceReference(TextBox.CaretBrushProperty, "InkBrush");
#else
            field.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
#endif
            AutomationProperties.SetName(field, label);
            Grid.SetColumn(field, 1);
            row.Children.Add(field);
            body.Children.Add(row);
            return field;
        }

        Button AddButton(string label, string style)
        {
            var button = new Button { Content = label, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
#if FUZE_LITE_PLAYER
            button.SetResourceReference(StyleProperty, "TextButton");
#else
            button.SetResourceReference(StyleProperty, style);
#endif
            footer.Children.Add(button);
            return button;
        }
    }

    internal static string Format(long milliseconds)
    {
        var value = TimeSpan.FromMilliseconds(milliseconds);
        return FormattableString.Invariant($"{(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}");
    }

    private static bool TryParse(string input, out long milliseconds)
    {
        milliseconds = 0;
        var parts = input.Trim().Replace(',', '.').Split(':');
        int hours = 0;
        if (parts.Length is < 2 or > 3 ||
            parts.Length == 3 && (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours) || hours > 999) ||
            !int.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 59 ||
            !decimal.TryParse(parts[^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is < 0 or >= 60)
            return false;
        milliseconds = (long)((hours * 3600L + minutes * 60L + seconds) * 1000);
        return true;
    }
}
