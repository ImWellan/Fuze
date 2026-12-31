using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Controls;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer;

public partial class MenuOptionsDialog : Window
{
    private sealed class MenuChoice(string key, bool isShown)
    {
        public string Key { get; } = key;
        public string Label { get; } = LocalizationService.Get(key);
        public bool IsShown { get; set; } = isShown;
    }

    private readonly ObservableCollection<MenuChoice> _items;
    private readonly Action<MenuOptionPreferences> _onChange;
    private readonly ReorderListDragController<MenuChoice> _dragController;
    private bool _ready;

    public MenuOptionsDialog(string title, IReadOnlyList<string> sourceKeys,
        MenuOptionPreferences preferences, Action<MenuOptionPreferences> onChange)
    {
        _onChange = onChange;
        InitializeComponent();
        TitleText.Text = title.ToUpperInvariant();
        var ordered = preferences.Order.Concat(sourceKeys)
            .Where(sourceKeys.Contains).Distinct(StringComparer.Ordinal);
        var hidden = preferences.Hidden.ToHashSet(StringComparer.Ordinal);
        _items = new ObservableCollection<MenuChoice>(ordered.Select(key =>
            new MenuChoice(key, !hidden.Contains(key))));
        OptionsListBox.ItemsSource = _items;
        _dragController = new ReorderListDragController<MenuChoice>(
            this, OptionsListBox, _items, NotifyChange);
        Closed += (_, _) => _dragController.Dispose();
        Height = 165 + _items.Count * 40;
        LocalizationService.ApplyToWindow(this);
        Loaded += (_, _) => _ready = true;
    }

    private void NotifyChange()
    {
        if (!_ready)
            return;
        _onChange(new MenuOptionPreferences
        {
            Order = _items.Select(item => item.Key).ToList(),
            Hidden = _items.Where(item => !item.IsShown)
                .Select(item => item.Key).ToList()
        });
    }

    private void OptionToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: MenuChoice item } checkbox)
        {
            item.IsShown = checkbox.IsChecked == true;
            NotifyChange();
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source)
        where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
                return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        Close();
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }
}
