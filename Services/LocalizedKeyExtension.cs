using System.Windows.Markup;

namespace FusePlayer.Services;

/// <summary>Resolves a stable resource key on creation, including deferred WPF templates.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocalizedKeyExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => LocalizationService.GetKey(key);
}
