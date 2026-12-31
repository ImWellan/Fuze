using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FusePlayer.Services;

namespace FusePlayer.Dialogs;

internal sealed partial class RenameManagerDialog
{
    private sealed record TemplateValueField(Grid Group, TextBox Value, TextBox? Digits, Button Reset);
    private readonly UniformGrid _templateValues = new() { Columns = 2 };
    private readonly Dictionary<string, TemplateValueField> _templateFields = [];
    private readonly Dictionary<string, int> _templateNumberDigits = new(StringComparer.OrdinalIgnoreCase)
    { ["saison"] = 2, ["episode"] = 2, ["numeroabsolu"] = 3 };
    private readonly Dictionary<string, string> _templateNumberPrefixes = new(StringComparer.OrdinalIgnoreCase)
    { ["saison"] = "S", ["episode"] = "E", ["numeroabsolu"] = "" };
    private bool _updatingTemplateValues;

    private string PrepareTemplateForEditor(string template, bool importLegacyLabels = false)
    {
        var display = MediaRenameService.NameOnlyTemplate(template);
        // Only built-in historical layouts are simplified. Saved custom paths remain explicit.
        foreach (var preset in new[] { MediaRenamePreset.Series, MediaRenamePreset.AnimeSeasons, MediaRenamePreset.AnimeAbsolute })
        {
            if (!string.Equals(display, MediaRenameService.NameOnlyTemplate(MediaRenameService.TemplateFor(preset)), StringComparison.OrdinalIgnoreCase)) continue;
            display = preset == MediaRenamePreset.AnimeAbsolute
                ? "%série% - %numeroabsolu% - %titreepisode%"
                : "%série% - %saison%%épisode% - %titreepisode%";
            _templateNumberPrefixes["saison"] = "S"; _templateNumberPrefixes["episode"] = "E";
            _templateNumberPrefixes["numeroabsolu"] = "";
            importLegacyLabels = false;
            break;
        }
        if (importLegacyLabels)
            foreach (var key in MediaRenameService.TemplateTokens(display).Where(token => MediaRenameService.CanFormatNumber(token.Key)).Select(token => token.Key).Distinct())
            {
                // Old patterns own their literal labels. Only move an unambiguous S/E
                // adjacent to every occurrence; arbitrary literals remain untouched.
                _templateNumberPrefixes[key] = "";
                var marker = key == "saison" ? "S" : key == "episode" ? "E" : "";
                if (marker.Length == 0) continue;
                var tokenName = key == "episode" ? "[eé]pisode" : "saison";
                var expression = @"(?<![\p{L}\p{N}])" + marker + @"(?=%" + tokenName + @"(?::0+)?%)";
                var matches = Regex.Matches(display, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (matches.Count != MediaRenameService.TemplateTokens(display).Count(token => token.Key == key) ||
                    matches.Select(match => match.Value).Distinct(StringComparer.Ordinal).Count() != 1) continue;
                _templateNumberPrefixes[key] = matches[0].Value;
                display = Regex.Replace(display, expression, "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
        foreach (var group in MediaRenameService.TemplateTokens(display).Where(token => MediaRenameService.CanFormatNumber(token.Key)).GroupBy(token => token.Key))
        {
            var explicitFormats = group.Select(token => token.Digits).Distinct().ToArray();
            if (explicitFormats is not [int digits] || digits is < 1 or > 12) continue;
            _templateNumberDigits[group.Key] = digits;
            display = MediaRenameService.WithoutNumericFormat(display, group.Key);
        }
        return display;
    }

    private void RefreshTemplateValues()
    {
        if (_updatingTemplateValues || !_text.TryGetValue("pattern", out var pattern)) return;
        _updatingTemplateValues = true;
        try
        {
            var tokens = MediaRenameService.TemplateTokens(pattern.Text).Where(token => token.Key != "extension")
                .DistinctBy(token => token.Key).Where(token => FormatVariables.Any(variable => variable.Key == token.Key)).ToArray();
            if (!_templateFields.Keys.SequenceEqual(tokens.Select(token => token.Key)))
            {
                _templateFields.Clear(); _templateValues.Children.Clear();
                foreach (var token in tokens)
                {
                    var variable = FormatVariables.First(item => item.Key == token.Key);
                    var key = variable.Key; var numeric = MediaRenameService.CanFormatNumber(key);
                    var group = new Grid { Margin = new Thickness(0, 0, 12, 10) };
                    group.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); group.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    group.ColumnDefinitions.Add(new ColumnDefinition());
                    group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    group.Children.Add(Label(variable.Label + " · " + variable.Syntax));
                    var value = new TextBox { IsReadOnly = !numeric && !MediaRenameService.CanCustomizeTokenText(key), MaxLength = numeric ? 64 : 220 };
                    value.SetResourceReference(StyleProperty, "SecondaryDialogTextBox");
                    value.ToolTip = L(numeric ? "Texte devant le numéro automatique : S, E, É ou un texte de votre choix. Laissez vide pour afficher le numéro seul."
                        : value.IsReadOnly ? "Valeur automatique du fichier." : "Sans modification : valeur propre à chaque fichier. Une saisie remplace ce texte pour tout le lot.");
                    AutomationProperties.SetName(value, L(variable.Label) + (numeric ? " · " + L("Texte devant le numéro") : "")); Grid.SetRow(value, 1); group.Children.Add(value);
                    TextBox? digits = null;
                    if (numeric)
                    {
                        var caption = Label("Chiffres"); caption.Margin = new Thickness(8, 4, 0, 6); Grid.SetColumn(caption, 1); group.Children.Add(caption);
                        digits = new TextBox { Width = 64, Margin = new Thickness(8, 0, 0, 0), MaxLength = 2 };
                        digits.SetResourceReference(StyleProperty, "FuseSettingsNumberBox");
                        AutomationProperties.SetName(digits, L(variable.Label) + " · " + L("Nombre de chiffres"));
                        Grid.SetRow(digits, 1); Grid.SetColumn(digits, 1); group.Children.Add(digits);
                        var input = digits;
                        input.TextChanged += (_, _) =>
                        {
                            if (_updatingTemplateValues) return;
                            if (int.TryParse(input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 12)
                            {
                                _templateNumberDigits[key] = count; input.Tag = count;
                                var updated = MediaRenameService.WithoutNumericFormat(pattern.Text, key);
                                if (updated != pattern.Text) pattern.Text = updated;
                            }
                            InvalidatePreview();
                        };
                    }
                    var reset = CompactButton(""); reset.Content = new TextBlock { Text = "\uE72C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15 };
                    reset.Margin = new Thickness(7, 0, 0, 0); reset.MinHeight = 38;
                    reset.ToolTip = L(numeric ? "Rétablir le libellé par défaut" : "Revenir à la valeur automatique de chaque fichier");
                    AutomationProperties.SetName(reset, L("Revenir à la valeur automatique") + " · " + L(variable.Label));
                    Grid.SetRow(reset, 1); Grid.SetColumn(reset, 2); group.Children.Add(reset);
                    reset.Click += (_, _) =>
                    {
                        if (numeric) _templateNumberPrefixes[key] = DefaultNumberPrefix(key);
                        else _tokenTextOverrides.Remove(key);
                        RefreshTemplateValues(); InvalidatePreview();
                    };
                    value.TextChanged += (_, _) =>
                    {
                        if (_updatingTemplateValues || value.IsReadOnly) return;
                        if (numeric) _templateNumberPrefixes[key] = value.Text;
                        else _tokenTextOverrides[key] = value.Text;
                        InvalidatePreview();
                    };
                    _templateFields.Add(key, new(group, value, digits, reset)); _templateValues.Children.Add(group);
                }
            }
            var candidate = SelectedCandidate;
            foreach (var token in tokens)
            {
                var field = _templateFields[token.Key];
                var custom = _tokenTextOverrides.GetValueOrDefault(token.Key);
                var value = custom ?? (candidate is null ? "" : MediaRenameService.TemplateValue(candidate, token.Key));
                if (field.Digits is { } digits)
                {
                    var count = token.Digits ?? _templateNumberDigits.GetValueOrDefault(token.Key, 2);
                    if (digits.Tag is not int previous || previous != count)
                    {
                        digits.Tag = count;
                        digits.Text = _restoredDigitText.Remove(token.Key, out var draft) ? draft : count.ToString(CultureInfo.InvariantCulture);
                    }
                    value = _templateNumberPrefixes.GetValueOrDefault(token.Key, "");
                }
                if (field.Value.Text != value) field.Value.Text = value;
                field.Reset.Visibility = (field.Digits is not null ? value != DefaultNumberPrefix(token.Key) : custom is not null && !field.Value.IsReadOnly)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            _templateValues.Visibility = tokens.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _updatingTemplateValues = false; }
    }

    private static string DefaultNumberPrefix(string key) => key == "saison" ? "S" : key == "episode" ? "E" : "";

    private Dictionary<string, string> TemplateNumberPrefixes(bool validateInactive = false)
    {
        var used = MediaRenameService.TemplateTokens(Value("pattern")).Where(token => MediaRenameService.CanFormatNumber(token.Key)).Select(token => token.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = _templateNumberPrefixes.Where(pair => used.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (On("template") || validateInactive)
            foreach (var key in used)
                if (!MediaRenameService.ValidNumberPrefix(key, result.GetValueOrDefault(key)))
                    throw new ArgumentException(L(FormatVariables.First(item => item.Key == key).Label) + " : " + L("Le libellé doit contenir au maximum 64 caractères, sans caractère réservé ni variable."));
        return result;
    }

    private Dictionary<string, int> TemplateNumberPresentation(bool validateInactive = false)
    {
        var result = new Dictionary<string, int>(_templateNumberDigits, StringComparer.OrdinalIgnoreCase);
        if (!On("template") && !validateInactive) return result;
        foreach (var (key, field) in _templateFields)
        {
            if (field.Digits is not { } digits) continue;
            if (!int.TryParse(digits.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 12)
                throw new ArgumentException(L(FormatVariables.First(item => item.Key == key).Label) + " : " + L("Chiffres doit être compris entre 1 et 12."));
            result[key] = count;
        }
        return result;
    }

    private Dictionary<string, string> TemplateValueOverrides()
    {
        if (On("template"))
            foreach (var (key, field) in _templateFields)
            {
                if (!_tokenTextOverrides.TryGetValue(key, out var value)) continue;
                if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    value.IndexOfAny(['{', '}']) >= 0 || value.EndsWith(' ') || value.EndsWith('.'))
                    throw new ArgumentException(L(FormatVariables.First(item => item.Key == key).Label) + " : " + L("Saisissez un nom valide, sans extension ni caractère réservé."));
            }
        return new(_tokenTextOverrides, StringComparer.OrdinalIgnoreCase);
    }
}
