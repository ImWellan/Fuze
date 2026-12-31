namespace FusePlayer.Models;

public enum FuseTheme { Dark, Oled, Light, HighContrast, Custom }
public enum ThemeBackground { Solid, Backdrop, MutedBackdrop }
public enum ThemeTextContrast { Soft, Normal, High }
public enum ThemeCardStyle { Minimal, Fuse, Emphasized }
public enum ThemeCorners { Square, Slight, Normal, Rounded }

/// <summary>Visual preferences only. Presets and the last custom configuration are independent.</summary>
public sealed class ThemeSettings
{
    public int Version { get; set; } = 1;
    public FuseTheme Selected { get; set; } = FuseTheme.Dark;
    public ThemeAppearance Custom { get; set; } = new();
    // Accent-only overrides never replace a preset or the last custom appearance.
    // Missing in older sessions means all official preset colors remain unchanged.
    public Dictionary<FuseTheme, string> PresetAccentOverrides { get; set; } = [];

    public ThemeSettings ValidatedCopy() => new()
    {
        Selected = Enum.IsDefined(Selected) ? Selected : FuseTheme.Dark,
        Custom = (Custom ?? new ThemeAppearance()).ValidatedCopy(),
        PresetAccentOverrides = (PresetAccentOverrides ?? [])
            .Where(item => Enum.IsDefined(item.Key) && item.Key != FuseTheme.Custom && ThemeAppearance.IsColor(item.Value))
            .ToDictionary(item => item.Key, item => item.Value.ToUpperInvariant())
    };

    public ThemeAppearance Effective
    {
        get
        {
            var appearance = Selected == FuseTheme.Custom
                ? (Custom ?? new ThemeAppearance()).ValidatedCopy() : ThemeAppearance.Preset(Selected);
            if (Selected != FuseTheme.Custom && PresetAccentOverrides is not null &&
                PresetAccentOverrides.TryGetValue(Selected, out var accent) && ThemeAppearance.IsColor(accent))
                appearance.Accent = accent.ToUpperInvariant();
            return appearance;
        }
    }

    public ThemeSettings WithAccent(string accent)
    {
        if (!ThemeAppearance.IsColor(accent)) throw new ArgumentException("Accent must be #RRGGBB.", nameof(accent));
        var copy = ValidatedCopy();
        var normalized = accent.ToUpperInvariant();
        if (copy.Selected == FuseTheme.Custom) copy.Custom.Accent = normalized;
        else if (normalized == ThemeAppearance.Preset(copy.Selected).Accent)
            copy.PresetAccentOverrides.Remove(copy.Selected);
        else copy.PresetAccentOverrides[copy.Selected] = normalized;
        return copy;
    }
}

public sealed class ThemeAppearance
{
    public const double MinimumAccentIntensity = .5;
    public const double MaximumAccentIntensity = 1.5;
    public const double AccentIntensityStep = .25;
    public const double MaximumTransparency = .25;
    public static IReadOnlyList<double> AccentIntensityLevels { get; } = Array.AsReadOnly(new[] { .5, .75, 1d, 1.25, 1.5 });

    public FuseTheme BaseTheme { get; set; } = FuseTheme.Dark;
    public string Accent { get; set; } = "#FF7A45";
    public double OrangeIntensity { get; set; } = 1;
    public ThemeBackground Background { get; set; } = ThemeBackground.Backdrop;
    // Additional transparency on compatible surfaces only (0–25%).
    public double Transparency { get; set; }
    public ThemeTextContrast TextContrast { get; set; } = ThemeTextContrast.Normal;
    public ThemeCardStyle Cards { get; set; } = ThemeCardStyle.Fuse;
    public ThemeCorners Corners { get; set; } = ThemeCorners.Normal;

    public static ThemeAppearance Preset(FuseTheme theme) => new()
    {
        BaseTheme = theme == FuseTheme.Custom ? FuseTheme.Dark : theme,
        Accent = theme == FuseTheme.Light ? "#B93D0B" : theme == FuseTheme.HighContrast ? "#FFD34E" : "#FF7A45",
        Background = theme == FuseTheme.HighContrast ? ThemeBackground.Solid : ThemeBackground.Backdrop,
        TextContrast = theme == FuseTheme.HighContrast ? ThemeTextContrast.High : ThemeTextContrast.Normal
    };

    public ThemeAppearance ValidatedCopy() => new()
    {
        BaseTheme = Enum.IsDefined(BaseTheme) && BaseTheme != FuseTheme.Custom ? BaseTheme : FuseTheme.Dark,
        Accent = IsColor(Accent) ? Accent.ToUpperInvariant() : "#FF7A45",
        // Keep the existing persisted numeric field; old continuous preferences
        // migrate to their nearest level on load/import, not to Normal for everyone.
        OrangeIntensity = NormalizeAccentIntensity(OrangeIntensity),
        Background = Enum.IsDefined(Background) ? Background : ThemeBackground.Backdrop,
        Transparency = Math.Clamp(double.IsFinite(Transparency) ? Transparency : 0, 0, MaximumTransparency),
        TextContrast = Enum.IsDefined(TextContrast) ? TextContrast : ThemeTextContrast.Normal,
        Cards = Enum.IsDefined(Cards) ? Cards : ThemeCardStyle.Fuse,
        Corners = Enum.IsDefined(Corners) ? Corners : ThemeCorners.Normal
    };

    public static double NormalizeAccentIntensity(double value)
    {
        var bounded = Math.Clamp(double.IsFinite(value) ? value : 1, MinimumAccentIntensity, MaximumAccentIntensity);
        // Midpoints consistently select the stronger adjacent level.
        return MinimumAccentIntensity + AccentIntensityStep * Math.Round(
            (bounded - MinimumAccentIntensity) / AccentIntensityStep, MidpointRounding.AwayFromZero);
    }

    public static bool IsColor(string? value) => value is { Length: 7 } && value[0] == '#' &&
        value.AsSpan(1).ToArray().All(char.IsAsciiHexDigit);
}
