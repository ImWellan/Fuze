using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FusePlayer.Services;

/// <summary>Native window/taskbar icons follow the same two-part WPF mark.</summary>
internal static class FuseBrandingService
{
    private sealed class IconPresentation : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        public ImageSource Icon => _icon ??= CreateIcon();
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh()
        {
            if (_icon is null) return;
            _icon = null;
            PropertyChanged?.Invoke(this, new(nameof(Icon)));
        }
    }
    private static readonly IconPresentation Presentation = new();
    private static bool _initialized;

    internal static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        ThemeService.Changed += Presentation.Refresh;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) Apply(window);
                // A new bitmap is published on palette changes so WPF also
                // refreshes the native HICON, not just an in-memory Drawing.
            }));
    }

    internal static void Apply(Window window)
    {
        if (window.Dispatcher != Application.Current.Dispatcher) return; // isolated startup owns a frozen icon
        if (ReferenceEquals(window.GetBindingExpression(Window.IconProperty)?.ParentBinding.Source, Presentation)) return;
        window.SetBinding(Window.IconProperty, new Binding(nameof(IconPresentation.Icon)) { Source = Presentation });
    }

    private static ImageSource CreateIcon()
    {
        try
        {
            // The raster is a snapshot anyway. Its temporary drawing must not
            // subscribe to the shared live brush used by the window visuals.
            var accent = new SolidColorBrush(ThemeService.Brush("IconAccentBrush").Color);
            accent.Freeze();
            return FuseLogoArtwork.Rasterize(FuseLogoArtwork.Create(accent), 256);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or NotSupportedException or FormatException)
        {
            UiPerformanceTrace.Event("BRANDING_ICON_FALLBACK", error.ToString());
            // Embedded static icon is generated from the same masks in official
            // orange. No disk/session/network access or preference mutation.
            return BitmapFrame.Create(new Uri("pack://application:,,,/Fuze;component/Assets/Fuse.ico"),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
    }
}
