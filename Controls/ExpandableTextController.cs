using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>
/// The actor biography's existing disclosure, shared with media synopses.
/// Keeps the original text control and layout; never loads or changes stored content.
/// </summary>
internal sealed class ExpandableTextController : IDisposable
{
    private const double DefaultCollapsedHeight = 110;
    private double _collapsedHeight = DefaultCollapsedHeight;
    private readonly TextBlock _text;
    private readonly Panel _togglePanel;
    private readonly TextDisclosureKind _kind;
    private readonly Button _button;
    private DispatcherOperation? _overflowCheck;
    private object? _contentKey;
    private bool _enabled, _expanded, _needsToggle, _measuring, _disposed;

    public bool Expanded => _enabled && _expanded;

    public ExpandableTextController(TextBlock text, Panel togglePanel, TextDisclosureKind kind)
    {
        _text = text;
        _togglePanel = togglePanel;
        _kind = kind;
        _enabled = TextDisclosureService.IsEnabled(kind);
        _togglePanel.Margin = new Thickness(text.Margin.Left,
            kind == TextDisclosureKind.MediaSynopsis ? 4 : 6, text.Margin.Right, 0);
        _togglePanel.HorizontalAlignment = HorizontalAlignment.Center;
        _button = new Button
        {
            Style = (Style)text.FindResource("LibraryOverlayCircleButton"),
            Width = 34, Height = 34, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _button.SetResourceReference(Control.ForegroundProperty, "IconAccentBrush");
        _button.Click += Toggle_OnClick;
        _togglePanel.Children.Add(_button);
        _text.Loaded += Text_OnLoaded;
        _text.IsVisibleChanged += Text_OnIsVisibleChanged;
        _text.SizeChanged += Text_OnSizeChanged;
        TextDisclosureService.Changed += Settings_OnChanged;
        LocalizationService.LanguageChanged += Language_OnChanged;
        ApplyPresentation();
        QueueOverflowCheck();
    }

    public void FitSynopsisToPoster(double? availableHeight)
    {
        if (_disposed || _kind != TextDisclosureKind.MediaSynopsis) return;
        var height = DefaultCollapsedHeight;
        if (availableHeight is double available && _text.LineHeight is > 0 and < double.PositiveInfinity)
        {
            var space = Math.Max(0, available - _text.Margin.Top - _text.Margin.Bottom);
            // Show one more complete line at the poster's lower edge. The grid
            // moves the season title and toggle together by just the overhang.
            height = (Math.Floor(space / _text.LineHeight) + 1) * _text.LineHeight;
        }
        if (height == _collapsedHeight) return;
        _collapsedHeight = height;
        ApplyPresentation();
        QueueOverflowCheck();
    }

    public void SetText(string text, object contentKey)
    {
        if (_disposed) return;
        var changedIdentity = !Equals(_contentKey, contentKey);
        var changedText = !string.Equals(_text.Text, text, StringComparison.Ordinal);
        _contentKey = contentKey;
        if (changedIdentity)
        {
            _expanded = false;
            _needsToggle = false;
        }
        if (changedText) _needsToggle = false;
        _text.Text = text;
        ApplyPresentation();
        QueueOverflowCheck();
    }

    public void Reset()
    {
        _expanded = false;
        _needsToggle = false;
        ApplyPresentation();
        QueueOverflowCheck();
    }

    public void RestoreExpanded(bool expanded)
    {
        if (_disposed) return;
        _expanded = _enabled && expanded;
        ApplyPresentation();
        QueueOverflowCheck();
    }

    private void Settings_OnChanged() => OnDispatcher(() =>
    {
        var enabled = TextDisclosureService.IsEnabled(_kind);
        if (_enabled == enabled) return; // The other preference never resets this content.
        _enabled = enabled;
        _expanded = false; // Re-enabling always starts reduced, not in an old expanded state.
        _needsToggle = false; // Never reuse an old overflow result after a disabled-period update.
        ApplyPresentation();
        QueueOverflowCheck();
    });

    private void Language_OnChanged(object? sender, EventArgs e) => OnDispatcher(ApplyPresentation);

    private void OnDispatcher(Action action)
    {
        if (_disposed || _text.Dispatcher.HasShutdownStarted) return;
        if (_text.Dispatcher.CheckAccess()) action();
        else _text.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => { if (!_disposed) action(); }));
    }

    private void Text_OnLoaded(object sender, RoutedEventArgs e) => QueueOverflowCheck();

    private void Text_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_text.IsVisible) QueueOverflowCheck();
    }

    private void Text_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Expanding changes height, not wrapping. Do not start a measure/layout loop.
        if (e.WidthChanged && !_measuring) QueueOverflowCheck();
    }

    private void QueueOverflowCheck()
    {
        if (_disposed || !_enabled || !_text.IsVisible || _text.Dispatcher.HasShutdownStarted ||
            _overflowCheck?.Status == DispatcherOperationStatus.Pending) return;
        _overflowCheck = _text.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _overflowCheck = null;
            if (_disposed || !_enabled || !_text.IsVisible || _text.ActualWidth <= 0) return;
            if (string.IsNullOrWhiteSpace(_text.Text))
            {
                _needsToggle = false;
                _expanded = false;
                ApplyPresentation();
                return;
            }

            // Measure the actual WPF text at its current font, width and monitor DPI,
            // exactly as the biography did. Restore constraints before any UI render.
            var maxHeight = _text.MaxHeight;
            var trimming = _text.TextTrimming;
            var fullHeight = 0d;
            _measuring = true;
            try
            {
                _text.MaxHeight = double.PositiveInfinity;
                _text.TextTrimming = TextTrimming.None;
                _text.Measure(new Size(_text.ActualWidth + _text.Margin.Left + _text.Margin.Right,
                    double.PositiveInfinity));
                fullHeight = _text.DesiredSize.Height - _text.Margin.Top - _text.Margin.Bottom;
            }
            finally
            {
                _text.MaxHeight = maxHeight;
                _text.TextTrimming = trimming;
                _text.InvalidateMeasure();
                _measuring = false;
            }
            _needsToggle = fullHeight > _collapsedHeight + 1;
            if (!_needsToggle) _expanded = false;
            ApplyPresentation();
        }));
    }

    private void ApplyPresentation()
    {
        var reduced = _enabled && !_expanded;
        _text.MaxHeight = reduced ? _collapsedHeight : double.PositiveInfinity;
        _text.TextTrimming = reduced ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        _togglePanel.Visibility = _enabled && _needsToggle ? Visibility.Visible : Visibility.Collapsed;
        _button.Content = CreateToggleIcon(_expanded);
        var label = LocalizationService.Get(_kind == TextDisclosureKind.MediaSynopsis
            ? (_expanded ? "Rétracter le synopsis" : "Développer le synopsis")
            : (_expanded ? "Rétracter la biographie" : "Développer la biographie"));
        _button.ToolTip = label;
        AutomationProperties.SetName(_button, label);
    }

    private void Toggle_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_disposed || !_enabled || !_needsToggle) return;
        _expanded = !_expanded;
        ApplyPresentation();
    }

    private static Grid CreateToggleIcon(bool expanded)
    {
        var icon = new Grid
        {
            Width = 16, Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        void AddStroke(double width, double height)
        {
            var stroke = new Border
            {
                Width = width, Height = height, CornerRadius = new CornerRadius(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stroke.SetBinding(Border.BackgroundProperty, new Binding
            {
                Path = new PropertyPath(ButtonAppearance.AccentForegroundProperty),
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
            icon.Children.Add(stroke);
        }
        AddStroke(14, 2);
        if (!expanded) AddStroke(2, 14);
        return icon;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _overflowCheck?.Abort();
        TextDisclosureService.Changed -= Settings_OnChanged;
        LocalizationService.LanguageChanged -= Language_OnChanged;
        _text.Loaded -= Text_OnLoaded;
        _text.IsVisibleChanged -= Text_OnIsVisibleChanged;
        _text.SizeChanged -= Text_OnSizeChanged;
        _button.Click -= Toggle_OnClick;
    }
}
