using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>
/// Shared state renderer for text, icon and toggle buttons. Templates keep their
/// own geometry; the interaction outline is painted INSIDE it, never measured.
/// Original control brushes/bindings are inputs, not overwritten by interaction.
/// </summary>
public sealed class ButtonChrome : Border
{
    public static readonly DependencyProperty OwnerProperty = DependencyProperty.Register(
        nameof(Owner), typeof(ButtonBase), typeof(ButtonChrome), new PropertyMetadata(null, OwnerChanged));
    public ButtonBase? Owner { get => (ButtonBase?)GetValue(OwnerProperty); set => SetValue(OwnerProperty, value); }
    public static readonly DependencyProperty PublishForegroundProperty = DependencyProperty.Register(
        nameof(PublishForeground), typeof(bool), typeof(ButtonChrome), new PropertyMetadata(true, StateChanged));
    public bool PublishForeground { get => (bool)GetValue(PublishForegroundProperty); set => SetValue(PublishForegroundProperty, value); }

    private static readonly DependencyProperty InputBackgroundProperty = Input("InputBackground", typeof(Brush), null);
    private static readonly DependencyProperty InputForegroundProperty = Input("InputForeground", typeof(Brush), null);
    private static readonly DependencyProperty InputBorderProperty = Input("InputBorder", typeof(Brush), null);
    private static readonly DependencyProperty HoveredProperty = Input("Hovered", typeof(bool), false);
    private static readonly DependencyProperty PressedProperty = Input("Pressed", typeof(bool), false);
    private static readonly DependencyProperty FocusedProperty = Input("Focused", typeof(bool), false);
    private static readonly DependencyProperty EnabledProperty = Input("Enabled", typeof(bool), true);
    private static readonly DependencyProperty CheckedProperty = Input("Checked", typeof(bool?), false);
    private static readonly DependencyProperty CardProperty = Input("Card", typeof(bool), false);
    private static readonly DependencyProperty VariantProperty = Input("Variant", typeof(FuseButtonVariant), FuseButtonVariant.Auto);
    private static readonly DependencyPropertyKey VisualForegroundPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(VisualForeground), typeof(Brush), typeof(ButtonChrome), new PropertyMetadata(null));
    public static readonly DependencyProperty VisualForegroundProperty = VisualForegroundPropertyKey.DependencyProperty;
    public Brush? VisualForeground => (Brush?)GetValue(VisualForegroundProperty);

    private Brush? _outline;
    private double _outlineWidth;
    private bool _subscribed;
    private bool _updating;
    private bool _brushRefreshQueued;
    private readonly DrawingVisual _outlineVisual = new();
    private static DependencyProperty Input(string name, Type type, object? value) =>
        DependencyProperty.Register(name, type, typeof(ButtonChrome), new PropertyMetadata(value, StateChanged));
    private static void StateChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var chrome = (ButtonChrome)sender;
        // The palette's final Changed event refreshes every loaded button once.
        if (ThemeService.IsApplyingPalette) return;
        if (args.NewValue is Brush && ReferenceEquals(args.OldValue, args.NewValue))
        {
            chrome.QueueBrushRefresh();
            return;
        }
        chrome.Refresh();
    }

    private void QueueBrushRefresh()
    {
        // Outside a theme change, a custom live brush may still notify inside
        // Freezable's context walk. Recompute contrast after that walk returns.
        if (_brushRefreshQueued || !IsLoaded || Dispatcher.HasShutdownStarted) return;
        _brushRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _brushRefreshQueued = false;
            if (IsLoaded) Refresh();
        }));
    }

    public ButtonChrome()
    {
        // Last visual child: the outline stays above full-bleed artwork without
        // changing its measure, padding or input hitbox.
        AddVisualChild(_outlineVisual);
        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                ThemeService.Changed += Refresh;
                InputFocusService.Current.Changed += Refresh;
                _subscribed = true;
            }
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed)
            {
                ThemeService.Changed -= Refresh;
                InputFocusService.Current.Changed -= Refresh;
                _subscribed = false;
            }
        };
    }

    private static void OwnerChanged(DependencyObject sender, DependencyPropertyChangedEventArgs _)
    {
        var chrome = (ButtonChrome)sender;
        if (chrome.Owner is not { } owner) return;
        void Bind(DependencyProperty target, DependencyProperty source) => BindingOperations.SetBinding(chrome, target,
            new Binding { Source = owner, Path = new PropertyPath(source), Mode = BindingMode.OneWay });
        Bind(InputBackgroundProperty, Control.BackgroundProperty);
        Bind(InputForegroundProperty, Control.ForegroundProperty);
        Bind(InputBorderProperty, Control.BorderBrushProperty);
        Bind(HoveredProperty, UIElement.IsMouseOverProperty);
        Bind(PressedProperty, ButtonBase.IsPressedProperty);
        Bind(FocusedProperty, UIElement.IsKeyboardFocusWithinProperty);
        Bind(EnabledProperty, UIElement.IsEnabledProperty);
        Bind(VariantProperty, ButtonAppearance.VariantProperty);
        Bind(CardProperty, ThemeService.IsCardProperty);
        if (owner is ToggleButton) Bind(CheckedProperty, ToggleButton.IsCheckedProperty);
        chrome.Refresh();
    }

    private void Refresh()
    {
        if (_updating || ThemeService.IsApplyingPalette || Owner is not { } owner || Application.Current is null) return;
        _updating = true;
        try
        {
            Brush Resource(string key) => ThemeService.Brush(key);
            var normal = (Brush?)GetValue(InputBackgroundProperty) ?? Brushes.Transparent;
            var requested = (Brush?)GetValue(InputForegroundProperty) ?? Resource("TextPrimary");
            var variant = (FuseButtonVariant)GetValue(VariantProperty);
            if ((bool)GetValue(CardProperty)) variant = FuseButtonVariant.Card;
            if (variant == FuseButtonVariant.Auto)
            {
                var role = ThemeService.BrushRole(normal);
                variant = role == "AccentPrimary" ? FuseButtonVariant.Accent : role == "Error" ? FuseButtonVariant.Danger :
                    normal is SolidColorBrush { Color.A: 0 } ? FuseButtonVariant.Icon : FuseButtonVariant.Secondary;
            }
            var enabled = (bool)GetValue(EnabledProperty);
            var hovered = (bool)GetValue(HoveredProperty);
            var pressed = (bool)GetValue(PressedProperty);
            var focused = (bool)GetValue(FocusedProperty) && InputFocusService.Current.IsKeyboardNavigation;
            var selected = GetValue(CheckedProperty) is true && variant != FuseButtonVariant.Disclosure;
            Brush background = normal;
            if (variant == FuseButtonVariant.Disclosure)
            {
                background = Resource("ExpandButtonBackground");
                requested = Resource("ExpandButtonForeground");
            }
            else if (selected) background = Resource("ButtonAccentBackground");
            else if (variant == FuseButtonVariant.Accent && normal is SolidColorBrush { Color.A: 0 })
                background = Resource("ButtonAccentBackground");
            else if (variant == FuseButtonVariant.Danger && normal is SolidColorBrush { Color.A: 0 })
                background = Resource("ButtonDangerBackground");

            // Navigation arrows retain a transparent hit surface in EVERY state,
            // including disabled. Their lightweight interaction cue is only the
            // internal outline below, never a full secondary-button surface.
            if (variant == FuseButtonVariant.Navigation) background = Brushes.Transparent;
            // Accent and danger fills remain stable. Only secondary/icon surfaces
            // vary; cards retain their semantic translucent overlay above artwork.
            else if (!enabled) background = Resource("ButtonDisabledBackground");
            else if (variant == FuseButtonVariant.Close && (hovered || pressed)) background = Resource("ButtonDangerBackground");
            else if (variant == FuseButtonVariant.Card && (hovered || pressed || focused)) background = Resource("CardHover");
            else if (!selected && variant is FuseButtonVariant.Secondary or FuseButtonVariant.Icon or FuseButtonVariant.Disclosure)
            {
                if (pressed) background = Resource("ButtonSecondaryPressedBackground");
                else if (hovered) background = Resource("ButtonSecondaryHoverBackground");
            }

            if (variant == FuseButtonVariant.Navigation)
                requested = Resource(enabled ? ThemeService.IconAccentKey(true, hovered, pressed) : "IconAccentMutedBrush");
            var accentIcon = ThemeService.IsAccentIconBrush(requested);
            if (variant != FuseButtonVariant.Navigation && accentIcon)
                requested = Resource(ThemeService.IconAccentKey(enabled, hovered, pressed,
                    muted: ThemeService.BrushRole(requested) == "IconAccentMuted"));
            else if (!enabled && variant != FuseButtonVariant.Navigation) requested = Resource("ButtonDisabledForeground");
            else if (selected) requested = Resource("ButtonAccentForeground");
            // On an opaque accent/danger fill the icon is an on-accent glyph,
            // not a principal accent icon. Keep that semantic contrast exception.
            var onAccent = background is SolidColorBrush { Color.A: >= 230 } &&
                ThemeService.BrushRole(background) is "AccentPrimary" or "Error";
            var foreground = !onAccent && (accentIcon || variant == FuseButtonVariant.Card && enabled) ? requested :
                ThemeService.ButtonForeground(requested, background, owner,
                    minimumContrast: variant == FuseButtonVariant.Navigation ? 3 : 4.5,
                    preserveHue: variant == FuseButtonVariant.Navigation);
            Background = background;
            BorderBrush = variant is FuseButtonVariant.Navigation or FuseButtonVariant.Card ? Brushes.Transparent :
                !enabled ? Resource("ButtonDisabledBorder") : variant == FuseButtonVariant.Disclosure
                ? Resource("ExpandButtonBorder") : (Brush?)GetValue(InputBorderProperty);
            SetValue(VisualForegroundPropertyKey, foreground);
            TextElement.SetForeground(this, foreground);
            if (PublishForeground)
            {
                ButtonAppearance.SetForeground(owner, foreground);
                ButtonAppearance.SetAccentForeground(owner, accentIcon || onAccent ? foreground :
                    Resource(ThemeService.IconAccentKey(enabled, hovered, pressed)));
            }

            // Only keyboard input gets a focus cue, always a thin continuous
            // outline. Mouse focus alone must not paint an outline after clicking.
            // Media cards use a surface cue, never an orange frame (including
            // keyboard focus). Selection remains indicated by its own glyph.
            _outlineWidth = !enabled || variant == FuseButtonVariant.Card ? 0 : pressed ? (variant == FuseButtonVariant.Navigation ? 1.5 : 2) :
                focused || hovered || selected ? 1 : 0;
            var outline = pressed ? Resource("ButtonPressedBorder") : focused ? Resource("ButtonFocusBorder") :
                Resource(variant is FuseButtonVariant.Accent or FuseButtonVariant.Danger || selected
                    ? "ButtonAccentHoverBorder" : "ButtonSecondaryHoverBorder");
            _outline = variant == FuseButtonVariant.Navigation ? foreground :
                ThemeService.ButtonForeground(outline, background, owner, minimumContrast: 3);
            InvalidateVisual();
        }
        finally { _updating = false; }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        using var overlay = _outlineVisual.RenderOpen();
        if (_outlineWidth == 0 || _outline is null || ActualWidth <= _outlineWidth || ActualHeight <= _outlineWidth) return;
        var inset = _outlineWidth / 2;
        var rect = new Rect(inset, inset, ActualWidth - _outlineWidth, ActualHeight - _outlineWidth);
        double Radius(double value) => Math.Max(0, Math.Min(value - inset, Math.Min(rect.Width, rect.Height) / 2));
        var tl = Radius(CornerRadius.TopLeft); var tr = Radius(CornerRadius.TopRight);
        var br = Radius(CornerRadius.BottomRight); var bl = Radius(CornerRadius.BottomLeft);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(rect.Left + tl, rect.Top), false, true);
            context.LineTo(new Point(rect.Right - tr, rect.Top), true, false);
            Arc(new Point(rect.Right, rect.Top + tr), tr);
            context.LineTo(new Point(rect.Right, rect.Bottom - br), true, false);
            Arc(new Point(rect.Right - br, rect.Bottom), br);
            context.LineTo(new Point(rect.Left + bl, rect.Bottom), true, false);
            Arc(new Point(rect.Left, rect.Bottom - bl), bl);
            context.LineTo(new Point(rect.Left, rect.Top + tl), true, false);
            Arc(new Point(rect.Left + tl, rect.Top), tl);
            void Arc(Point end, double radius)
            {
                if (radius == 0) context.LineTo(end, true, false);
                else context.ArcTo(end, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }
        }
        geometry.Freeze();
        var pen = new Pen(_outline, _outlineWidth);
        overlay.DrawGeometry(null, pen, geometry);
    }

    protected override int VisualChildrenCount => base.VisualChildrenCount + 1;
    protected override Visual GetVisualChild(int index) => index == base.VisualChildrenCount
        ? _outlineVisual : base.GetVisualChild(index);
}
