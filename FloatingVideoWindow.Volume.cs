using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FusePlayer.Services;
using ShapePath = System.Windows.Shapes.Path;

namespace FusePlayer;

internal sealed partial class FloatingVideoWindow
{
    internal sealed record PlayerVolume(Slider Value, Button Mute, ShapePath TriangleBase, ShapePath TriangleFill,
        TextBlock TriangleLabel, Slider InlineSlider, TextBlock InlineLabel, Border IndicatorPanel,
        Border IndicatorTrack, Border IndicatorFill, Border PopupPanel, Slider PopupSlider,
        Func<int> Mode, Func<int> IndicatorDelay, Func<int> PopupDelay, Func<int, bool> ChangeVolume);

    private sealed class FloatingVolumeControls
    {
        private const double NoticeHeight = 44;
        private readonly PlayerVolume _source;
        private readonly Button _mute;
        private readonly Viewbox _triangle;
        private readonly StackPanel _horizontal;
        private readonly Border _indicator;
        private readonly Border _popup;
        private long? _noticeUntil;
        private int _mode = -1;

        internal StackPanel Strip { get; } = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        internal Grid Notice { get; } = new()
        {
            Height = NoticeHeight, Margin = new Thickness(4, 0, 4, 0), Visibility = Visibility.Collapsed
        };
        internal int Mode => Math.Clamp(_source.Mode(), 0, 3);
        internal double MinimumInlineWidth => Mode is 0 or 3 ? 32 : 0;

        internal FloatingVolumeControls(PlayerVolume source, Button mute)
        {
            _source = source;
            _mute = mute;
            _triangle = CreateTriangle();
            _horizontal = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _horizontal.Children.Add(CreateSlider(source.InlineSlider, 64));
            _horizontal.Children.Add(MirrorText(source.InlineLabel));

            Strip.Children.Add(_mute);
            Strip.Children.Add(_triangle);
            Strip.Children.Add(_horizontal);
            Strip.PreviewMouseWheel += OnVolumeWheel;
            _mute.MouseRightButtonUp += (_, e) =>
            {
                if (_mode != 2) return;
                ShowNotice(fromWheel: false);
                e.Handled = true;
            };

            var meter = new ProgressBar { Height = 8, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            Bind(meter, RangeBase.MinimumProperty, source.Value, nameof(Slider.Minimum));
            Bind(meter, RangeBase.MaximumProperty, source.Value, nameof(Slider.Maximum));
            Bind(meter, RangeBase.ValueProperty, source.Value, nameof(Slider.Value));
            Bind(meter, Control.BackgroundProperty, source.IndicatorTrack, nameof(Border.Background));
            Bind(meter, Control.ForegroundProperty, source.IndicatorFill, nameof(Border.Background));
            _indicator = CreateNoticePanel(source.IndicatorPanel, meter);
            _indicator.IsHitTestVisible = false;
            _popup = CreateNoticePanel(source.PopupPanel, CreateSlider(source.PopupSlider, double.NaN));
            _popup.PreviewMouseWheel += OnVolumeWheel;
            _popup.MouseLeave += (_, _) => RestartPopupHideDelay();
            _mute.MouseLeave += (_, _) => RestartPopupHideDelay();
            Notice.Children.Add(_indicator);
            Notice.Children.Add(_popup);
        }

        internal void ApplyLayout(bool visible, double availableInline)
        {
            var mode = Mode;
            if (_mode != mode || !visible) HideNotice();
            _mode = mode;
            Strip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            _triangle.Visibility = visible && _mode == 0 ? Visibility.Visible : Visibility.Collapsed;
            _horizontal.Visibility = visible && _mode == 3 ? Visibility.Visible : Visibility.Collapsed;
            // The available width is measured next to the centered transport,
            // so an inline control never forces the center column to move.
            _triangle.Width = Math.Clamp(availableInline - 4, 28, 96);
            if (_triangle.Child is Canvas triangle &&
                triangle.Children.OfType<TextBlock>().FirstOrDefault() is { } triangleLabel)
                triangleLabel.Visibility = _triangle.Width >= 64 ? Visibility.Visible : Visibility.Collapsed;
            if (_horizontal.Children[0] is Slider slider)
            {
                // At the default window size the compact slider still fits.
                // Reserve room for its percentage only as the window grows.
                var showPercentage = availableInline >= 98;
                _horizontal.Children[1].Visibility = showPercentage ? Visibility.Visible : Visibility.Collapsed;
                slider.Width = Math.Clamp(availableInline - (showPercentage ? 42 : 0), 32, 102);
            }
        }

        internal void Refresh(long now)
        {
            if (_noticeUntil is not { } until || now < until) return;
            if (_mode == 2 && (_mute.IsMouseOver || _popup.IsMouseOver || _popup.IsMouseCaptureWithin))
                return;
            HideNotice();
        }

        internal void HideNotice()
        {
            _noticeUntil = null;
            if (Notice.Visibility == Visibility.Collapsed) return;
            Notice.Visibility = Visibility.Collapsed;
        }

        private void OnVolumeWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0) return;
            if (_source.ChangeVolume(e.Delta > 0 ? 5 : -5))
                ShowNotice(fromWheel: true);
            e.Handled = true;
        }

        internal void ShowNotice(bool fromWheel)
        {
            if ((!fromWheel && Strip.Visibility != Visibility.Visible) || _mode is not (1 or 2)) return;
            _noticeUntil = Environment.TickCount64 + (_mode == 1 || fromWheel ? _source.IndicatorDelay() : _source.PopupDelay());
            _indicator.Visibility = _mode == 1 ? Visibility.Visible : Visibility.Collapsed;
            _popup.Visibility = _mode == 2 ? Visibility.Visible : Visibility.Collapsed;
            if (Notice.Visibility == Visibility.Visible) return;
            Notice.Visibility = Visibility.Visible;
        }

        private void RestartPopupHideDelay()
        {
            if (_mode == 2 && Notice.Visibility == Visibility.Visible)
                _noticeUntil = Environment.TickCount64 + _source.PopupDelay();
        }

        private Viewbox CreateTriangle()
        {
            // Copy the actual player's 96-DIP volume drawing, including its live
            // fill clip, then scale the whole surface to the available width.
            var triangle = new Canvas { Width = 96, Height = 26, Background = Brushes.Transparent };
            if (MirrorPlayerGlyph(_source.TriangleBase) is { } outline) triangle.Children.Add(outline);
            if (MirrorPlayerGlyph(_source.TriangleFill) is { } fill)
            {
                Bind(fill, UIElement.ClipProperty, _source.TriangleFill, nameof(UIElement.Clip));
                triangle.Children.Add(fill);
            }
            var label = MirrorText(_source.TriangleLabel);
            label.Width = _source.TriangleLabel.Width;
            label.Height = _source.TriangleLabel.Height;
            Canvas.SetLeft(label, Canvas.GetLeft(_source.TriangleLabel));
            Canvas.SetTop(label, Canvas.GetTop(_source.TriangleLabel));
            triangle.Children.Add(label);
            triangle.MouseLeftButtonDown += (_, e) =>
            {
                triangle.CaptureMouse();
                SetVolume(e.GetPosition(triangle).X);
                e.Handled = true;
            };
            triangle.MouseMove += (_, e) =>
            {
                if (triangle.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
                    SetVolume(e.GetPosition(triangle).X);
            };
            triangle.MouseLeftButtonUp += (_, e) =>
            {
                if (!triangle.IsMouseCaptured) return;
                SetVolume(e.GetPosition(triangle).X);
                triangle.ReleaseMouseCapture();
                e.Handled = true;
            };
            var view = new Viewbox { Child = triangle, Height = 26, Margin = new Thickness(0, 0, 4, 0), Stretch = Stretch.Uniform };
            SetVolumeLabel(view);
            return view;

            void SetVolume(double position)
            {
                var percent = Math.Clamp((position - 2d) / 92d, 0d, 1d);
                _source.Value.Value = Math.Round(_source.Value.Minimum + percent * (_source.Value.Maximum - _source.Value.Minimum));
            }
        }

        private Slider CreateSlider(Slider appearance, double width)
        {
            var slider = new Slider { Width = width, VerticalAlignment = VerticalAlignment.Center };
            Bind(slider, StyleProperty, appearance, nameof(Slider.Style));
            Bind(slider, RangeBase.MinimumProperty, _source.Value, nameof(Slider.Minimum));
            Bind(slider, RangeBase.MaximumProperty, _source.Value, nameof(Slider.Maximum));
            slider.SetBinding(RangeBase.ValueProperty, new Binding(nameof(Slider.Value))
            {
                Source = _source.Value, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            Bind(slider, Control.ForegroundProperty, appearance, nameof(Slider.Foreground));
            Bind(slider, Control.BackgroundProperty, appearance, nameof(Slider.Background));
            SetVolumeLabel(slider);
            return slider;
        }

        private Border CreateNoticePanel(Border appearance, FrameworkElement visual)
        {
            var panel = new Border
            {
                Width = 218, Height = 36, Margin = new Thickness(0, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0),
                Visibility = Visibility.Collapsed
            };
            Bind(panel, Border.BackgroundProperty, appearance, nameof(Border.Background));
            Bind(panel, Border.BorderBrushProperty, appearance, nameof(Border.BorderBrush));
            Bind(panel, Border.CornerRadiusProperty, appearance, nameof(Border.CornerRadius));
            var content = new DockPanel { LastChildFill = true };
            var percentage = MirrorText(_source.InlineLabel);
            percentage.Margin = new Thickness(7, 0, 0, 0);
            DockPanel.SetDock(percentage, Dock.Right);
            content.Children.Add(percentage);
            content.Children.Add(visual);
            panel.Child = content;
            // Let both styles fit at the edges of their layer.
            panel.SetBinding(MaxWidthProperty, new Binding(nameof(ActualWidth)) { Source = Notice });
            return panel;
        }

        private static TextBlock MirrorText(TextBlock source)
        {
            var text = new TextBlock
            {
                FontFamily = source.FontFamily, FontSize = source.FontSize, FontWeight = source.FontWeight,
                TextAlignment = source.TextAlignment, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            };
            Bind(text, TextBlock.TextProperty, source, nameof(TextBlock.Text));
            Bind(text, TextBlock.ForegroundProperty, source, nameof(TextBlock.Foreground));
            return text;
        }

        private static void SetVolumeLabel(FrameworkElement element)
        {
            var volume = LocalizationService.Get("Volume");
            element.ToolTip = volume;
            AutomationProperties.SetName(element, volume);
        }

        private static void Bind(FrameworkElement element, DependencyProperty property, object source, string name) =>
            element.SetBinding(property, new Binding(name) { Source = source });
    }
}
