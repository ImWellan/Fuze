using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>A compact themed calendar; no native DatePicker/Calendar templates.</summary>
public partial class FuseDatePicker : UserControl
{
    public static readonly DependencyProperty SelectedDateProperty = DependencyProperty.Register(
        nameof(SelectedDate), typeof(DateTime?), typeof(FuseDatePicker),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, DateChanged));
    public static readonly RoutedEvent SelectedDateChangedEvent = EventManager.RegisterRoutedEvent(
        nameof(SelectedDateChanged), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(FuseDatePicker));
    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    public DateTime? SelectedDate { get => (DateTime?)GetValue(SelectedDateProperty); set => SetValue(SelectedDateProperty, value?.Date); }
    public bool HasValidationError { get; private set; }
    public event RoutedEventHandler SelectedDateChanged
    { add => AddHandler(SelectedDateChangedEvent, value); remove => RemoveHandler(SelectedDateChangedEvent, value); }

    public FuseDatePicker()
    {
        InitializeComponent();
        LocalizationService.ApplyToElement(this);
    }

    private static void DateChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var picker = (FuseDatePicker)sender;
        if (picker.DateText is null) return;
        picker.ShowDate();
        if (picker.CalendarPopup.IsOpen) picker.RenderCalendar();
        picker.RaiseEvent(new RoutedEventArgs(SelectedDateChangedEvent, picker));
    }

    private void ShowDate()
    {
        HasValidationError = false;
        DateText.SetResourceReference(ForegroundProperty, "TextPrimary");
        DateText.ToolTip = null;
        DateText.Text = SelectedDate?.ToString("d", LocalizationService.CurrentCulture) ?? "";
    }

    public bool CommitText()
    {
        if (DateTime.TryParse(DateText.Text, LocalizationService.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var date) ||
            DateTime.TryParseExact(DateText.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            SelectedDate = date.Date;
            ShowDate();
            return true;
        }
        HasValidationError = true;
        DateText.SetResourceReference(ForegroundProperty, "Error");
        DateText.ToolTip = LocalizationService.Get("Saisissez une date valide ou utilisez le calendrier.");
        return false; // Keep the previous valid date; never replace it with an arbitrary default.
    }

    private void DateText_OnLostFocus(object sender, KeyboardFocusChangedEventArgs args) => CommitText();
    private void DateText_OnKeyDown(object sender, KeyEventArgs args)
    { if (args.Key == Key.Enter) { args.Handled = true; CommitText(); } }

    private void CalendarPopup_OnOpened(object? sender, EventArgs args)
    {
        var date = SelectedDate ?? DateTime.Today;
        _month = new DateTime(date.Year, date.Month, 1);
        RenderCalendar();
    }

    private void RenderCalendar()
    {
        var culture = LocalizationService.CurrentCulture;
        MonthText.Text = _month.ToString("MMMM yyyy", culture);
        Weekdays.Children.Clear(); Days.Children.Clear();
        var firstWeekday = (int)culture.DateTimeFormat.FirstDayOfWeek;
        for (var i = 0; i < 7; i++)
        {
            var label = new TextBlock { Text = culture.DateTimeFormat.AbbreviatedDayNames[(firstWeekday + i) % 7],
                HorizontalAlignment = HorizontalAlignment.Center, FontSize = 11 };
            label.SetResourceReference(ForegroundProperty, "TextSecondary");
            Weekdays.Children.Add(label);
        }
        var offset = ((int)_month.DayOfWeek - firstWeekday + 7) % 7;
        for (var i = 0; i < 42; i++)
        {
            var ticks = _month.Ticks + (long)(i - offset) * TimeSpan.TicksPerDay;
            if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            { Days.Children.Add(new Border()); continue; }
            var date = new DateTime(ticks);
            var button = new ToggleButton { Content = date.Day.ToString(culture), Height = 32, Margin = new Thickness(1),
                IsChecked = SelectedDate?.Date == date, ToolTip = date.ToString("D", culture),
                Style = (Style)FindResource("FuseCalendarButton") };
            // Use style triggers for selected foreground (not a local value that overrides them).
            if (date.Month != _month.Month && button.IsChecked != true)
            {
                var outsideStyle = new Style(typeof(ToggleButton), button.Style);
                outsideStyle.Setters.Add(new Setter(ForegroundProperty,
                    new DynamicResourceExtension("TextSecondary")));
                var selected = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
                selected.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("TextOnAccent")));
                outsideStyle.Triggers.Add(selected); button.Style = outsideStyle;
            }
            if (date == DateTime.Today) button.SetResourceReference(BorderBrushProperty, "BorderActive");
            button.Click += (_, _) => { SelectedDate = date; ShowDate(); CalendarPopup.IsOpen = false; };
            Days.Children.Add(button);
        }
    }

    private void Previous_OnClick(object sender, RoutedEventArgs args)
    { if (_month.Year == 1 && _month.Month == 1) return; _month = _month.AddMonths(-1); RenderCalendar(); }
    private void Next_OnClick(object sender, RoutedEventArgs args)
    { if (_month.Year == 9999 && _month.Month == 12) return; _month = _month.AddMonths(1); RenderCalendar(); }
    private void Today_OnClick(object sender, RoutedEventArgs args)
    { SelectedDate = DateTime.Today; ShowDate(); CalendarPopup.IsOpen = false; }
}
