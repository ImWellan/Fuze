using System.Windows.Controls;

namespace FusePlayer.Services;

/// <summary>Released Windows interface languages, separate from media track and metadata languages.</summary>
internal static class InterfaceLanguages
{
    internal const string DefaultCode = "en";
    private static readonly (string Code, string NativeLabel)[] Released =
    [
        ("en", "English"),
        ("fr", "Français")
    ];

    internal static string Normalize(string? code)
    {
        var candidate = code?.Trim();
        while (!string.IsNullOrEmpty(candidate))
        {
            foreach (var language in Released)
                if (string.Equals(language.Code, candidate, StringComparison.OrdinalIgnoreCase))
                    return language.Code;
            var separator = candidate.LastIndexOf('-');
            if (separator < 0) break;
            candidate = candidate[..separator];
        }

        return DefaultCode;
    }

    internal static void Populate(ComboBox picker, string? savedCode)
    {
        var selectedCode = Normalize(savedCode);
        foreach (var language in Released)
        {
            var item = new ComboBoxItem { Tag = language.Code, Content = language.NativeLabel };
            LocalizationService.SetPreserveUserText(item, true);
            picker.Items.Add(item);
            if (language.Code == selectedCode)
                picker.SelectedItem = item;
        }
    }
}
