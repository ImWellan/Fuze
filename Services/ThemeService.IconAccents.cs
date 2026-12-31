using System.Windows.Media;
using FusePlayer.Models;

namespace FusePlayer.Services;

public static partial class ThemeService
{
    // Buffer is an opaque tint, not a fixed-alpha legacy orange. Preserve its
    // hue while separating it from both the watched fill and the actual track.
    private static Color BufferedAccentColor(ThemeAppearance appearance)
    {
        var accent = IconAccentColor("IconAccent", appearance);
        var tint = Mix(accent, Colors.White, .24);
        // Near-white accents cannot be lightened visibly; only those use a
        // darker sibling. Ordinary orange/blue/green retain a paler tint.
        if (Contrast(tint, accent) < 1.1) tint = Mix(accent, Colors.Black, .32);
        var track = Resolve("SurfacePrimary", Parse("#96343B4A"), appearance);
        track = Mix(Colors.Black, track, track.A / 255d);
        return ReadableTint(tint, [track], minimumContrast: 1.9);
    }

    // Shared content palette: accent text, icons and principal indicators use
    // the very same live brushes (IconAccent* names retained for compatibility).
    // Resolve contrast once, never separately per element/window or by opacity.
    private static Color IconAccentColor(string role, ThemeAppearance appearance)
    {
        var accent = Resolve("AccentPrimary", Parse("#FF7A45"), appearance);
        accent = Color.FromRgb(accent.R, accent.G, accent.B);
        if (role is "IconAccentMuted" or "IconAccentDisabled")
        {
            var surface = Resolve("SurfacePrimary", Parse("#242A33"), appearance);
            accent = Mix(Mix(accent, Colors.White, .38), surface,
                role == "IconAccentDisabled" ? .35 : .18);
        }
        // Hover/pressed keep the same principal hue; button chrome supplies
        // the interaction surface/outline. No additional per-text/icon opacity.
        return ReadableAccent(accent, appearance, minimumContrast: 4.5);
    }

    internal static bool IsAccentIconBrush(Brush brush) => BrushRole(brush) is
        "AccentPrimary" or "AccentForeground" or "FuseOrange" or
        "IconAccent" or "IconAccentMuted" or "IconAccentHover" or "IconAccentPressed" or "IconAccentDisabled";

    internal static string IconAccentKey(bool enabled, bool hovered = false, bool pressed = false, bool muted = false) =>
        !enabled ? "IconAccentDisabledBrush" : pressed ? "IconAccentPressedBrush" :
        hovered ? "IconAccentHoverBrush" : muted ? "IconAccentMutedBrush" : "IconAccentBrush";
}
