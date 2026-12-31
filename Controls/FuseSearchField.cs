using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace FusePlayer.Controls;

/// <summary>Shared search-field presentation and clear action only. No results,
/// navigation, repository, popup or global-search dependency.</summary>
public static class FuseSearchField
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(FuseSearchField), new FrameworkPropertyMetadata(string.Empty));
    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);

    public static readonly DependencyProperty ShowClearButtonProperty = DependencyProperty.RegisterAttached(
        "ShowClearButton", typeof(bool), typeof(FuseSearchField), new FrameworkPropertyMetadata(true));
    public static bool GetShowClearButton(DependencyObject element) => (bool)element.GetValue(ShowClearButtonProperty);
    public static void SetShowClearButton(DependencyObject element, bool value) => element.SetValue(ShowClearButtonProperty, value);

    public static readonly DependencyProperty TrailingWidthProperty = DependencyProperty.RegisterAttached(
        "TrailingWidth", typeof(double), typeof(FuseSearchField), new FrameworkPropertyMetadata(38d),
        value => value is double width && double.IsFinite(width) && width >= 0);
    public static double GetTrailingWidth(DependencyObject element) => (double)element.GetValue(TrailingWidthProperty);
    public static void SetTrailingWidth(DependencyObject element, double value) => element.SetValue(TrailingWidthProperty, value);

    public static RoutedUICommand ClearCommand { get; } = new("Clear search", nameof(ClearCommand), typeof(FuseSearchField));

    static FuseSearchField() => CommandManager.RegisterClassCommandBinding(typeof(TextBox), new CommandBinding(
        ClearCommand,
        (sender, args) =>
        {
            if (sender is not TextBox box || box.IsReadOnly || !box.IsEnabled) return;
            box.Clear();
            box.Focus();
            args.Handled = true;
        },
        (sender, args) =>
        {
            args.CanExecute = sender is TextBox { IsReadOnly: false, IsEnabled: true, Text.Length: > 0 };
            args.Handled = true;
        }));
}

public sealed class SearchHasTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && !string.IsNullOrWhiteSpace(text);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
