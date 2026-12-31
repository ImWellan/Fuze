using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;

namespace FusePlayer.Services;

/// <summary>
/// Single visual authority. XAML uses dynamic semantic resources; generated controls
/// share live brushes. Changing a palette never reloads images, views or catalogue data.
/// Legacy shade variants preserve the default appearance without local color constants.
/// </summary>
public static partial class ThemeService
{
    private sealed class ColorSource : INotifyPropertyChanged
    {
        private Color _color;
        public Color Color
        {
            get => _color;
            set { if (_color == value) return; _color = value; PropertyChanged?.Invoke(this, new(nameof(Color))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record LiveBrush(string Role, Color Original, ColorSource Source, SolidColorBrush Brush);
    private static readonly Dictionary<string, LiveBrush> BrushesByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<Brush, string> BrushRoles = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<CornerRadius, string> CornerKeys = new();
    private static ResourceDictionary? _defaultResources;
    private static ThemeSettings _current = new();
    private static bool _cornerHandlerRegistered;
    internal static bool IsApplyingPalette { get; private set; }
    public static ThemeSettings Current => _current.ValidatedCopy();
    public static event Action? Changed;
    public static readonly DependencyProperty IsCardProperty = DependencyProperty.RegisterAttached(
        "IsCard", typeof(bool), typeof(ThemeService), new FrameworkPropertyMetadata(false));
    public static bool GetIsCard(DependencyObject element) => (bool)element.GetValue(IsCardProperty);
    public static void SetIsCard(DependencyObject element, bool value) => element.SetValue(IsCardProperty, value);

    public static string DisplayName(FuseTheme theme) => theme switch
    {
        FuseTheme.Oled => "Noir OLED", FuseTheme.Light => "Clair",
        FuseTheme.HighContrast => "Contraste élevé", FuseTheme.Custom => "Personnalisé", _ => "Sombre Fuze"
    };

    public static SolidColorBrush Brush(string key)
    {
        if (BrushesByKey.TryGetValue(key, out var found)) return found.Brush;
        var token = ThemeResourceCatalog.Colors.FirstOrDefault(token => token.Key == key);
        if (token.Key is null) throw new ArgumentException("Unknown semantic theme resource: " + key);
        return Register(token.Key, token.Role, (Color)DefaultResources[token.Key + "Color"]);
    }

    private static SolidColorBrush Register(string key, string role, Color original)
    {
        var source = new ColorSource { Color = Resolve(role, original, _current.Effective) };
        var brush = new SolidColorBrush();
        // A live color binding intentionally prevents WPF from freezing the brush
        // inside a sealed Style. Only images, not these resources, may be frozen.
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty,
            new Binding(nameof(ColorSource.Color)) { Source = source, Mode = BindingMode.OneWay });
        BrushesByKey.Add(key, new(role, original, source, brush));
        BrushRoles.Add(brush, role);
        if (Application.Current is { } app) app.Resources[key] = brush;
        return brush;
    }

    public static void Apply(ThemeSettings settings, bool diagnostics = true)
    {
        var app = Application.Current ?? throw new InvalidOperationException("Theme requires the application resources.");
        app.Dispatcher.VerifyAccess();
        _current = settings.ValidatedCopy();
        var appearance = _current.Effective;
        IsApplyingPalette = true;
        try { ApplyResources(app, appearance); }
        finally { IsApplyingPalette = false; }

        Changed?.Invoke();
        if (diagnostics)
            UiPerformanceTrace.Event("THEME_APPLIED", $"theme={_current.Selected} base={appearance.BaseTheme} accent={appearance.Accent} buffer={Brush("AccentBufferedBrush").Color}");
    }

    private static void ApplyResources(Application app, ThemeAppearance appearance)
    {
        foreach (var token in ThemeResourceCatalog.Colors)
            if (!BrushesByKey.ContainsKey(token.Key)) Register(token.Key, token.Role, (Color)DefaultResources[token.Key + "Color"]);
        foreach (var brush in BrushesByKey.Values)
            brush.Source.Color = Resolve(brush.Role, brush.Original, appearance);
        foreach (var token in ThemeResourceCatalog.Colors)
            app.Resources[token.Key + "Color"] = BrushesByKey[token.Key].Source.Color;
        foreach (var key in ThemeResourceCatalog.Corners)
        {
            var radius = (CornerRadius)DefaultResources[key];
            CornerKeys.TryAdd(radius, key);
            app.Resources[key] = Radius(radius, appearance);
        }
        if (!_cornerHandlerRegistered)
        {
            _cornerHandlerRegistered = true;
            EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Border), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(BindGeneratedCorners));
            EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Button), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) =>
                {
                    if (sender is FrameworkElement control && control.Uid is
                        "LibraryPosterCard" or "LibraryPosterCardShell" or "LibraryListMediaItem" or
                        "LibraryListMediaItemShell" or "LibraryEmbeddedPlaylistCard" or "LibraryListPlaylistItem") SetIsCard(control, true);
                }));
        }
        app.Resources["ThemeBackdropOpacity"] = appearance.Background switch
        { _ when appearance.BaseTheme == FuseTheme.HighContrast => 0d,
            ThemeBackground.Solid => 0d, ThemeBackground.MutedBackdrop => .3d, _ => 1d };
        app.Resources["ThemeCardBorderThickness"] = new Thickness(appearance.Cards == ThemeCardStyle.Emphasized ||
            appearance.BaseTheme == FuseTheme.HighContrast ? 2 : 0);
        app.Resources["ThemeFocusVisualStyle"] = app.TryFindResource(appearance.BaseTheme == FuseTheme.HighContrast
            ? "ThemeHighContrastFocusVisualStyle" : "ThemeKeyboardFocusVisualStyle");
        app.Resources["ThemeKeyboardFocusBorderThickness"] = new Thickness(appearance.BaseTheme == FuseTheme.HighContrast ? 2 : 1);
    }

    private static ResourceDictionary DefaultResources => _defaultResources ??= Application.Current.Resources.MergedDictionaries
        .Single(dictionary => dictionary.Source?.OriginalString.EndsWith("ThemeResources.xaml", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Bind generated Border radii, instead of capturing a stale struct at creation.</summary>
    public static void BindCorner(System.Windows.Controls.Border border, string key) =>
        border.SetResourceReference(System.Windows.Controls.Border.CornerRadiusProperty, key);

    private static void BindGeneratedCorners(object sender, RoutedEventArgs args)
    {
        if (sender is DispatcherObject element && element.Dispatcher != Application.Current.Dispatcher) return;
        if (sender is not System.Windows.Controls.Border border ||
            border.ReadLocalValue(System.Windows.Controls.Border.CornerRadiusProperty) is not CornerRadius radius) return;
        if (border is global::FusePlayer.Controls.ButtonChrome { Owner: { } owner } &&
            global::FusePlayer.Controls.ButtonAppearance.GetVariant(owner) == global::FusePlayer.Controls.FuseButtonVariant.Disclosure) return;
        // Preserve circular badges/avatars and explicit square layout boundaries.
        if (radius.TopLeft >= 24 || radius.TopRight >= 24 || radius.BottomLeft >= 24 || radius.BottomRight >= 24 ||
            radius == new CornerRadius(0)) return;
        if (CornerKeys.TryGetValue(radius, out var key)) BindCorner(border, key);
    }

    private static CornerRadius Radius(CornerRadius radius, ThemeAppearance appearance)
    {
        var factor = appearance.Corners switch
        { ThemeCorners.Square => 0, ThemeCorners.Slight => .5, ThemeCorners.Rounded => 1.6, _ => 1d };
        return new(radius.TopLeft * factor, radius.TopRight * factor, radius.BottomRight * factor, radius.BottomLeft * factor);
    }

    private static Color Resolve(string role, Color original, ThemeAppearance a)
    {
        if (role == "AccentBuffered") return BufferedAccentColor(a);
        if (role == "MenuSurface") return a.BaseTheme switch
        {
            FuseTheme.Light => Parse("#FFFFFF"), FuseTheme.HighContrast => Colors.Black,
            FuseTheme.Oled => Parse("#121212"), _ => Parse("#242A33")
        };
        if (role == "MenuHover") return Mix(Resolve("MenuSurface", original, a), IconAccentColor("IconAccent", a), .10);
        if (role.StartsWith("IconAccent", StringComparison.Ordinal)) return IconAccentColor(role, a);
        if (role.StartsWith("Button", StringComparison.Ordinal)) return ButtonColor(role, a);
        var alpha = original.A;
        var light = a.BaseTheme == FuseTheme.Light;
        var high = a.BaseTheme == FuseTheme.HighContrast;
        var oled = a.BaseTheme == FuseTheme.Oled;
        var color = original;
        // Almost-transparent hit-test layers over native video are not visual
        // surfaces. Never turn them into an opaque accessibility scrim.
        if (role == "OverlayBackground" && original.A <= 1) return original;
        Color Pick(string dark, string bright) => Parse(light ? bright : dark);
        switch (role)
        {
            case "AccentPrimary": color = Parse(a.Accent); break;
            // Legacy foreground/focus consumers share the content palette too.
            // AccentPrimary remains the fill palette, including translucent surfaces.
            case "AccentForeground": return IconAccentColor("IconAccent", a);
            case "FuseOrange": return IconAccentColor("IconAccent", a);
            case "TextOnAccent":
                color = light ? Parse("#FFFFFF") : original;
                var accent = Resolve("AccentPrimary", Parse("#FF7A45"), a);
                if (a.Accent != ThemeAppearance.Preset(a.BaseTheme).Accent || a.OrangeIntensity != 1)
                    color = Contrast(Colors.White, accent) >= Contrast(Colors.Black, accent) ? Colors.White : Colors.Black;
                else if (Contrast(color, accent) < 1.3) color = Contrast(Parse("#FFFFFF"), accent) >
                    Contrast(Parse("#171C24"), accent) ? Parse("#FFFFFF") : Parse("#171C24");
                break;
            case "TextOnImage": case "VideoSurface": case "ImageOverlay": case "IdentityColor": case "Shadow": return original;
            case "BackdropScrim":
                if (a.Background == ThemeBackground.Solid || high) return Parse(light ? "#F3F5F8" : oled || high ? "#000000" : "#11151C");
                color = light ? Parse("#F3F5F8") : oled ? Parse("#000000") : original;
                alpha = light ? (byte)225 : original.A;
                break;
            case "CardSurface":
                if (a.Cards != ThemeCardStyle.Emphasized && !high) return original;
                color = high ? Parse("#000000") : Pick(oled ? "#151515" : "#202630", "#E4E9F0"); alpha = 255; break;
            case "CardBorder":
                if (a.Cards != ThemeCardStyle.Emphasized && !high) return original;
                color = high ? Parse("#FFFFFF") : Resolve("AccentPrimary", Parse("#FF7A45"), a); alpha = 255; break;
            case "CardHover":
                color = Resolve("AccentPrimary", Parse("#FF7A45"), a);
                alpha = high ? (byte)90 : a.Cards == ThemeCardStyle.Minimal ? (byte)22 :
                    a.Cards == ThemeCardStyle.Emphasized ? (byte)105 : original.A;
                break;
            case "Error": color = Pick("#FF6B73", "#B51828"); break;
            case "Warning": color = Pick("#FFC267", "#8D5000"); break;
            case "Success": color = Pick("#8CD89B", "#166C32"); break;
            case "TextPrimary": color = high ? Parse("#FFFFFF") : light ? Parse("#19222C") : original; break;
            case "TextSecondary": color = high ? Parse("#F1F1F1") : light ? Parse("#435061") : original; break;
            case "TextDisabled": color = Pick("#9BA3AE", "#596675"); break;
            case "BorderDefault": color = high ? Parse("#FFFFFF") : light ? Parse("#8996A6") : oled ? Parse("#50545A") : original; break;
            case "SurfaceHover": color = high ? Parse("#363636") : light ? Parse("#C8D4E3") : oled ? Parse("#242424") : original; break;
            case "Scrollbar": color = high ? Parse("#FFFFFF") : light ? Parse("#617084") : original; break;
            case "BackgroundPrimary": color = high || oled ? Parse("#000000") : light ? Parse("#F3F5F8") : original; break;
            case "BackgroundSecondary": color = high || oled ? Parse("#080808") : light ? Parse("#E4E9F0") : original; break;
            case "DialogSurface":
                // The shared secondary-window surface follows the same global
                // transparency setting as the caption. Zero means opaque, and
                // high contrast never exposes the desktop through readable text.
                color = Resolve("BackgroundSecondary", original, a);
                alpha = high ? (byte)255 : (byte)Math.Round(255 * (1 - a.Transparency));
                break;
            case "CardBackground":
                color = a.Cards == ThemeCardStyle.Minimal ? Pick(oled || high ? "#000000" : "#11151C", "#F3F5F8") :
                    a.Cards == ThemeCardStyle.Emphasized ? Pick("#303743", "#DEE7F2") :
                    high ? Parse("#000000") : oled ? Parse("#111111") : light ? Parse("#FFFFFF") : original;
                break;
            case "OverlayBackground": color = high ? Parse("#000000") : light ? Parse("#F3F5F8") : oled ? Parse("#000000") : original; break;
            case "SurfacePrimary": color = high ? Parse("#000000") : oled ? Parse("#121212") : light ? Parse("#FFFFFF") : original; break;
        }
        // Sombre Fuse with official defaults remains pixel-equivalent, including
        // existing error/success shades and text on the orange selection.
        if (a.BaseTheme == FuseTheme.Dark && a.TextContrast == ThemeTextContrast.Normal &&
            role is "Error" or "Warning" or "Success" or "TextDisabled" or "FuseOrange") color = original;
        if (a.BaseTheme == FuseTheme.Dark && a.Accent == "#FF7A45" && role == "AccentPrimary") color = original;
        if (role is "FuseOrange" or "AccentPrimary")
        {
            if (a.OrangeIntensity != 1)
                // A black/white tint preserves the active hue, including custom
                // blue/green/grey accents. Normal is exactly the existing palette.
                // Lower intensity recedes toward the theme's neutral extreme;
                // higher intensity increases its presence in the opposite direction.
                color = Mix(color, (a.OrangeIntensity < 1) == light ? Colors.White : Colors.Black,
                    Math.Abs(a.OrangeIntensity - 1));
        }
        if (role.StartsWith("Text", StringComparison.Ordinal) && role is not "TextOnAccent")
        {
            if (a.TextContrast == ThemeTextContrast.High) color = Pick("#FFFFFF", role == "TextPrimary" ? "#000000" : "#293441");
            else if (a.TextContrast == ThemeTextContrast.Soft) color = Mix(color, Pick("#8C929F", "#667180"), .18);
        }
        // Bright translucent hover overlays on light backgrounds need a dark tint,
        // not white-on-white. High contrast removes opacity from useful borders/text.
        // Selection surfaces used to be translucent orange with light text. Making
        // them bright opaque yellow would hide that text. Keep official Normal
        // gold; derive a readable surface from other active accent/intensity choices.
        if (high && role == "AccentPrimary" && original.A < 255)
            color = a.Accent == ThemeAppearance.Preset(FuseTheme.HighContrast).Accent && a.OrangeIntensity == 1
                ? Parse("#6C5600") : ReadableSelectionSurface(color);
        if (light && role == "SurfaceHover" && original.A < 255)
        {
            color = Parse("#526379");
            alpha = (byte)Math.Clamp(Math.Round(original.A * 1.8), 28, 190);
        }
        if (high && role is not ("Shadow" or "CardHover")) alpha = 255;
        if (role is "SurfacePrimary" or "OverlayBackground" && !high)
            alpha = (byte)Math.Round(alpha * (1 - a.Transparency));
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    // Only theme colors vary; state priority and geometry live in ButtonChrome.
    private static Color ButtonColor(string role, ThemeAppearance appearance)
    {
        Color Semantic(string name, string fallback) => Resolve(name, Parse(fallback), appearance);
        Color Opaque(Color color) => Color.FromRgb(color.R, color.G, color.B);
        Color On(Color background) => Contrast(Colors.White, background) >= Contrast(Colors.Black, background) ? Colors.White : Colors.Black;
        var accent = Opaque(Semantic("AccentPrimary", "#FF7A45"));
        var surface = Opaque(Semantic("SurfacePrimary", "#242A33"));
        var hover = Opaque(Semantic("SurfaceHover", "#303743"));
        return role switch
        {
            "ButtonAccentBackground" or "ButtonAccentBorder" => accent,
            "ButtonAccentForeground" or "ButtonAccentHoverBorder" => On(accent),
            "ButtonSecondaryBackground" => surface,
            "ButtonSecondaryHoverBackground" => hover,
            "ButtonSecondaryPressedBackground" => Mix(hover, Semantic("TextPrimary", "#E8ECF2"), .12),
            "ButtonSecondaryForeground" => Semantic("TextPrimary", "#E8ECF2"),
            "ButtonSecondaryBorder" or "ButtonDisabledBorder" => Semantic("BorderDefault", "#3A414B"),
            "ButtonSecondaryHoverBorder" or "ButtonFocusBorder" or "ButtonPressedBorder" => Semantic("AccentForeground", "#FF7A45"),
            "ButtonDisabledBackground" => Mix(surface, Semantic("BackgroundPrimary", "#11151C"), .28),
            "ButtonDisabledForeground" => Semantic("TextDisabled", "#9BA3AE"),
            "ButtonDangerBackground" => Opaque(Semantic("Error", "#FF6B73")),
            "ButtonDangerForeground" => On(Opaque(Semantic("Error", "#FF6B73"))),
            _ => throw new ArgumentException("Unknown button color role: " + role)
        };
    }

    internal static string? BrushRole(Brush brush)
    {
        if (BrushRoles.TryGetValue(brush, out var role)) return role == "ButtonAccentBackground" ? "AccentPrimary" :
            role == "ButtonDangerBackground" ? "Error" : role;
        // Compare resource identity, not RGB: a grey custom accent is not a
        // reason to classify all neutral grey controls as accent buttons.
        return ReferenceEquals(Application.Current?.TryFindResource("AccentBrush"), brush) ? "AccentPrimary" : null;
    }

    internal static Brush ButtonForeground(Brush requested, Brush background, FrameworkElement owner,
        double minimumContrast = 4.5, bool preserveHue = false)
    {
        static Color? ColorOf(Brush? brush) => brush switch
        {
            SolidColorBrush solid => solid.Color,
            GradientBrush gradient when gradient.GradientStops.Count > 0 => gradient.GradientStops.OrderByDescending(stop => stop.Color.A).First().Color,
            _ => null
        };
        static Color Composite(Color front, Color back)
        {
            var alpha = front.A / 255d;
            return Color.FromRgb((byte)Math.Round(front.R * alpha + back.R * (1 - alpha)),
                (byte)Math.Round(front.G * alpha + back.G * (1 - alpha)),
                (byte)Math.Round(front.B * alpha + back.B * (1 - alpha)));
        }
        var appearance = _current.Effective;
        if (preserveHue && appearance.BaseTheme == FuseTheme.HighContrast) minimumContrast = Math.Max(minimumContrast, 4.5);
        var surrounding = Resolve("BackgroundPrimary", Parse("#11151C"), appearance);
        // Transparent player/icon buttons use their current visual surface,
        // not an assumed light/dark window background. No layout is changed.
        var surfaces = new List<Color>();
        for (DependencyObject? node = VisualTreeHelper.GetParent(owner); node is not null; node = VisualTreeHelper.GetParent(node))
        {
            var paint = node switch
            {
                System.Windows.Controls.Border border => border.Background,
                System.Windows.Controls.Panel panel => panel.Background,
                System.Windows.Controls.Control control => control.Background,
                _ => null
            };
            if (ColorOf(paint) is not { A: > 0 } color) continue;
            surfaces.Add(color);
            if (color.A == 255) break;
        }
        for (var index = surfaces.Count - 1; index >= 0; index--) surrounding = Composite(surfaces[index], surrounding);
        var fill = Composite(ColorOf(background) ?? Colors.Transparent, surrounding);
        var text = Composite(ColorOf(requested) ?? Colors.White, fill);
        if (Contrast(text, fill) >= minimumContrast) return requested;
        // Navigation stays in the active accent family, including at hover or
        // disabled state. Never replace its pale accent with generic white/black.
        if (preserveHue) return new SolidColorBrush(ReadableTint(text, [fill], minimumContrast));
        return Contrast(Colors.White, fill) >= Contrast(Colors.Black, fill) ? Brushes.White : Brushes.Black;
    }

    private static Color Mix(Color x, Color y, double fraction) => Color.FromRgb(
        (byte)Math.Round(x.R + (y.R - x.R) * fraction), (byte)Math.Round(x.G + (y.G - x.G) * fraction),
        (byte)Math.Round(x.B + (y.B - x.B) * fraction));
    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color ReadableSelectionSurface(Color accent)
    {
        if (Contrast(Colors.White, accent) >= 4.5) return accent;
        var low = 0d;
        var high = 1d;
        for (var step = 0; step < 16; step++)
        {
            var middle = (low + high) / 2;
            if (Contrast(Colors.White, Mix(accent, Colors.Black, middle)) >= 4.5) high = middle;
            else low = middle;
        }
        return Mix(accent, Colors.Black, high);
    }

    // Only accent foregrounds are derived; the chosen accent, neutral surfaces,
    // primary text and status colors are not changed to compensate for contrast.
    private static Color ReadableAccent(Color accent, ThemeAppearance appearance, double minimumContrast = 4.5)
    {
        var surfaces = new[]
        {
            Resolve("BackgroundPrimary", Parse("#11151C"), appearance),
            Resolve("BackgroundSecondary", Parse("#080A0E"), appearance),
            Resolve("SurfacePrimary", Parse("#242A33"), appearance)
        };
        return ReadableTint(accent, surfaces, minimumContrast);
    }

    private static Color ReadableTint(Color accent, Color[] surfaces, double minimumContrast)
    {
        double MinimumContrast(Color color) => surfaces.Min(surface => Contrast(color, surface));
        if (MinimumContrast(accent) >= minimumContrast) return accent;
        var target = MinimumContrast(Colors.White) >= MinimumContrast(Colors.Black) ? Colors.White : Colors.Black;
        var low = 0d;
        var high = 1d;
        for (var step = 0; step < 16; step++)
        {
            var middle = (low + high) / 2;
            if (MinimumContrast(Mix(accent, target, middle)) >= minimumContrast) high = middle;
            else low = middle;
        }
        return Mix(accent, target, high);
    }

    internal static Color StartupArrowColor() => ReadableTint(
        IconAccentColor("IconAccent", _current.Effective), [Colors.Black], 4.5);

    public static double AccentContrast(ThemeAppearance appearance)
    {
        var accent = Resolve("AccentPrimary", Parse("#FF7A45"), appearance);
        return Math.Min(Contrast(accent, Resolve("BackgroundPrimary", Parse("#11151C"), appearance)),
            Contrast(accent, Resolve("TextOnAccent", Parse("#171C24"), appearance)));
    }

    private static double Contrast(Color x, Color y)
    {
        static double Luminance(Color c)
        {
            static double Channel(byte value) { var d = value / 255d; return d <= .04045 ? d / 12.92 : Math.Pow((d + .055) / 1.055, 2.4); }
            return .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        }
        var a = Luminance(x); var b = Luminance(y);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }
}
