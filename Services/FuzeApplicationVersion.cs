namespace FusePlayer.Services;

// The assembly version is stamped by the installer compiler. Never put a
// release number in a view or localized resource.
internal static class FuzeApplicationVersion
{
    internal static Version Current { get; } =
        typeof(FuzeApplicationVersion).Assembly.GetName().Version ?? new Version(0, 0, 0);

    internal static string Label => $"V{Current.Major}.{Current.Minor}.{Math.Max(0, Current.Build)}";
}
