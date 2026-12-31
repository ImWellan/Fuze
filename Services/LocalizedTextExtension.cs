using System.Windows.Markup;

namespace FusePlayer.Services;

/// <summary>Resolves application copy when a WPF template creates its controls.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocalizedTextExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => LocalizationService.Get(source);
}
