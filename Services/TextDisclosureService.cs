using FusePlayer.Models;

namespace FusePlayer.Services;

internal enum TextDisclosureKind { MediaSynopsis, ActorBiography }

/// <summary>Shared runtime preferences, including the settings dialog's reversible preview.</summary>
internal static class TextDisclosureService
{
    public static TextDisclosureSettings Current { get; private set; } = new();
    public static event Action? Changed;

    public static bool IsEnabled(TextDisclosureKind kind) => kind switch
    {
        TextDisclosureKind.MediaSynopsis => Current.MediaSynopsisEnabled,
        _ => Current.ActorBiographyEnabled
    };

    public static void Apply(TextDisclosureSettings? settings)
    {
        var next = settings ?? new TextDisclosureSettings();
        if (Current == next) return;
        Current = next;
        Changed?.Invoke();
    }
}
