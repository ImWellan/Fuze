using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>Shared Fuze secondary chrome: existing title bar, surfaces, captions and DPI owner.</summary>
internal sealed class SecondaryWindowFrame : Border
{
    internal static void Attach(Window window, UIElement content)
    {
        window.WindowStyle = WindowStyle.None;
        window.AllowsTransparency = true;
        window.Background = Brushes.Transparent; // Alpha belongs to the shared theme surfaces, never Window.Opacity.
        window.UseLayoutRounding = window.SnapsToDevicePixels = true;
        window.FontFamily = new FontFamily("Segoe UI Variable Text");
        window.SetResourceReference(Window.ForegroundProperty, "TextPrimary");
        SecondaryWindowService.SetManaged(window, true);
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip
                ? SystemParameters.WindowResizeBorderThickness : new Thickness(0),
            GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
            NonClientFrameEdges = NonClientFrameEdges.None, UseAeroCaptionButtons = false
        });
        var frame = new SecondaryWindowFrame(); frame.SetResourceReference(StyleProperty, "SecondaryDialogSurface");
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(SecondaryWindowService.GetStableContentHeight(window)
            ? new RowDefinition { Height = GridLength.Auto }
            : new RowDefinition());
        var title = new WindowTopBar();
        title.SetResourceReference(StyleProperty, "SecondaryDialogHeader");
        title.WindowTitleText.SetBinding(TextBlock.TextProperty, new Binding(nameof(Window.Title)) { Source = window });
        title.WindowTitleText.SetBinding(ToolTipProperty, new Binding(nameof(Window.Title)) { Source = window });
        void Capabilities()
        {
            var resizable = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
            title.WindowMinimizeCaption.Visibility = window.ResizeMode == ResizeMode.NoResize ? Visibility.Collapsed : Visibility.Visible;
            title.MaximizeButton.Visibility = resizable ? Visibility.Visible : Visibility.Collapsed;
            title.UpdateMaximizeButton(window.WindowState == WindowState.Maximized);
        }
        void Maximize()
        {
            if (window.ResizeMode is not (ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)) return;
            if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window); else SystemCommands.MaximizeWindow(window);
        }
        title.WindowMinimizeCaption.Click += (_, _) => SystemCommands.MinimizeWindow(window);
        title.MaximizeButton.Click += (_, _) => Maximize();
        title.WindowCloseCaption.Click += (_, _) => SystemCommands.CloseWindow(window);
        foreach (var button in new[] { title.WindowMinimizeCaption, title.MaximizeButton, title.WindowCloseCaption })
            AutomationProperties.SetName(button, LocalizationService.Get(button == title.WindowMinimizeCaption ? "Réduire" : button == title.WindowCloseCaption ? "Fermer" : "Agrandir ou restaurer"));
        title.MouseLeftButtonDown += (_, args) =>
        {
            if (args.Handled || args.LeftButton != MouseButtonState.Pressed) return;
            args.Handled = true;
            if (args.ClickCount == 2) Maximize(); else window.DragMove();
        };
        window.StateChanged += (_, _) => Capabilities(); Capabilities();
        layout.Children.Add(title); Grid.SetRow(content, 1); layout.Children.Add(content);
        frame.Child = layout;
        window.Content = new WindowClientArea { Child = frame };
    }
}
