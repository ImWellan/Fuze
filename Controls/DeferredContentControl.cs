using System.Windows;
using System.Windows.Controls;

namespace FusePlayer.Controls;

public interface IDeferredContentSource
{
    FrameworkElement CreateContent();
}

/// <summary>
/// Ne construit la carte coûteuse que lorsque sa rangée est réellement visible.
/// Le contenu reste toutefois matérialisé tant que WPF conserve cette rangée :
/// le simple fait de sortir de l'écran ne doit pas faire disparaître l'affiche.
/// </summary>
public sealed class DeferredContentControl : ContentControl
{
    public DeferredContentControl()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Top;
        Loaded += (_, _) => Realize();
        DataContextChanged += (_, _) =>
        {
            Content = null;
            if (IsLoaded)
                Realize();
        };
    }

    private void Realize()
    {
        if (Content is null && DataContext is IDeferredContentSource source)
            Content = source.CreateContent();
    }
}
