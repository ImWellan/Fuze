using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace FusePlayer.Services;

/// <summary>
/// Lightweight, resource-backed localization for the user interface.
/// Translation is resolved once when a window is created or settings are applied;
/// there is no network call and no per-frame work.
/// </summary>
public static class LocalizationService
{
    private sealed class OriginalTextState
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    }

    private static readonly ResourceManager Resources =
        new("FusePlayer.Resources.Strings", typeof(LocalizationService).Assembly);
    private static readonly ConditionalWeakTable<DependencyObject, OriginalTextState> OriginalValues = new();
    public static readonly DependencyProperty PreserveUserTextProperty = DependencyProperty.RegisterAttached(
        "PreserveUserText", typeof(bool), typeof(LocalizationService), new PropertyMetadata(false));

    public static bool GetPreserveUserText(DependencyObject element) =>
        (bool)element.GetValue(PreserveUserTextProperty);

    public static void SetPreserveUserText(DependencyObject element, bool value) =>
        element.SetValue(PreserveUserTextProperty, value);
    // Les éléments créés dynamiquement reçoivent souvent déjà le texte traduit
    // via Get(). Conserver le lien sortie → source permet de les retraduire
    // lorsque la langue change sans devoir recréer toute la fenêtre.
    private static readonly Dictionary<string, string> TranslatedSources =
        new(StringComparer.Ordinal);
    private static readonly object TranslationSourcesLock = new();

    public static string CurrentLanguage { get; private set; } = InterfaceLanguages.DefaultCode;
    public static event EventHandler? LanguageChanged;

    public static CultureInfo CurrentCulture =>
        CultureInfo.GetCultureInfo(CurrentLanguage);

    public static void SetLanguage(string? language)
    {
        var normalized = InterfaceLanguages.Normalize(language);
        if (string.Equals(CurrentLanguage, normalized, StringComparison.Ordinal))
            return;

        CurrentLanguage = normalized;
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Reads a semantic resource key. English is the fallback for keyed UI text.</summary>
    public static string GetKey(string key)
    {
        var value = Resources.GetString(key, CurrentCulture);
        if (!string.IsNullOrWhiteSpace(value))
            return value;

        var fallback = Resources.GetString(key, CultureInfo.GetCultureInfo(InterfaceLanguages.DefaultCode));
        return string.IsNullOrWhiteSpace(fallback) ? key : fallback;
    }

    public static string FormatKey(string key, params object?[] args) =>
        string.Format(CurrentCulture, GetKey(key), args);

    public static string Get(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return source;

        var value = TryGet(source, out var translated) ? translated : source;
        if (!string.Equals(value, source, StringComparison.Ordinal))
        {
            lock (TranslationSourcesLock)
                TranslatedSources[value] = source;
        }

        return value;
    }

    /// <summary>
    /// Resolves a localized format string and applies its arguments. Keeping
    /// formatting here means dynamically-created menu entries and toasts use
    /// the same resource path as their static XAML counterparts.
    /// </summary>
    public static string Format(string source, params object?[] args)
    {
        var template = Get(source);
        return string.Format(CurrentCulture, template, args);
    }

    private static bool TryGet(string source, out string value)
    {
        try
        {
            var key = GetResourceKey(source);
            // Do not let the neutral English resource leak into a French
            // window. Missing French entries intentionally keep their source
            // text, which also makes switching back from English reversible.
            value = CurrentLanguage == "fr"
                ? Resources.GetResourceSet(CurrentCulture, createIfNotExists: true,
                    tryParents: false)?.GetString(key, ignoreCase: false) ?? string.Empty
                : Resources.GetString(key, CurrentCulture) ?? string.Empty;
            return value.Length > 0;
        }
        catch (MissingManifestResourceException)
        {
            value = string.Empty;
            return false;
        }
    }

    private static void Translate(DependencyObject element, string property,
        string current, Action<string> setter)
    {
        var state = OriginalValues.GetOrCreateValue(element);
        if (!state.Values.TryGetValue(property, out var source))
        {
            source = ResolveSource(current) ?? current;
            if (!TryGet(source, out _))
                return;
            state.Values[property] = source;
        }

        if (TryGet(source, out var translated))
        {
            if (!string.Equals(current, translated, StringComparison.Ordinal))
                setter(translated);
        }
        else if (CurrentLanguage == "fr" && !string.Equals(current, source,
                     StringComparison.Ordinal))
        {
            // The French resource deliberately contains only entries that
            // need a distinction from the original French UI.
            setter(source);
        }
    }

    private static string? ResolveSource(string current)
    {
        lock (TranslationSourcesLock)
            return TranslatedSources.TryGetValue(current, out var source) ? source : null;
    }

    private static string GetResourceKey(string source) => source switch
    {
        ContextMenuCatalog.PlaylistResumeLabel => "Playlist.Resume",
        "PARAMÈTRES" => "section_settings",
        "MENUS ET ACTIONS" => "section_menus_actions",
        "SYNOPSIS ET BIOGRAPHIES" => "section_synopses_biographies",
        "LANGUE DE L’INTERFACE" => "section_interface_language",
        "GARDER FUZE AU PREMIER PLAN" => "section_keep_on_top",
        "CONFIGURATION" => "section_configuration",
        "ACCUEIL" => "section_home",
        "ACTEURS" => "section_cast",
        "ÉPISODES" => "section_episodes",
        "TÂCHES EN ARRIÈRE-PLAN" => "section_background_tasks",
        "CENTRE DE SANTÉ DE FUZE" => "section_health_center",
        "RÉCUPÉRATION DE FUZE" => "section_recovery",
        "DISPONIBILITÉ LOCALE" => "section_local_availability",
        "STATISTIQUES LOCALES" => "section_local_statistics",
        "AJOUTER UNE MÉDIATHÈQUE" => "section_add_library",
        "MODIFIER LA MÉDIATHÈQUE" => "section_edit_library",
        "NOM DE LA MÉDIATHÈQUE" => "section_library_name",
        "MÉDIATHÈQUES" => "section_media_libraries",
        "LECTURE" => "section_playback",
        "STOCKAGE ET CACHE" => "section_storage_cache",
        "ANALYSER AUTOMATIQUEMENT MES MÉDIATHÈQUES" => "section_auto_scan_libraries",
        "SOUS-TITRES FORCÉS" => "section_forced_subtitles",
        "Toutes les médiathèques" => "home_all_libraries",
        "GÉNÉRAL" => "section_general",
        "MÉDIA" => "section_media",
        "SYSTÈME" => "section_system",
        "INTERFACE" => "section_interface",
        "VIDÉO" => "section_video",
        "AUDIO" => "section_audio",
        "SOUS-TITRES" => "section_subtitles",
        "FILE DES MÉDIAS" => "section_media_queue",
        "MODE AUDIO ADAPTATIF" => "section_adaptive_audio",
        "MISE EN PAGE DE LA BARRE INFÉRIEURE" => "section_bottom_bar_layout",
        "PÉRIPHÉRIQUE DE SORTIE" => "section_output_device",
        "RACCOURCIS" => "section_shortcuts",
        "RACCOURCIS CLAVIER" => "section_keyboard_shortcuts",
        "CAPTURES D’ÉCRAN" => "section_screenshots",
        // The three-dot menu and its card shortcuts share these state actions.
        "Ajouter à À regarder" => "Library.MediaActions.AddToWatchlist",
        "Retirer de À regarder" => "Library.MediaActions.RemoveFromWatchlist",
        "Masquer" => "Library.MediaActions.Hide",
        "Afficher de nouveau" => "Library.MediaActions.Unhide",
        "Modifier l’état Vu" => "Library.MediaActions.ChangeWatchedStatus",
        _ => source
    };

    public static void ApplyToWindow(Window window)
    {
        ApplyToElement(window);
    }

    /// <summary>
    /// Applies localization to a Menu and every MenuItem in its item
    /// hierarchy.  MenuItem children are generated through the Items
    /// collection and are not always exposed by WPF's logical/visual tree
    /// traversal (especially while a popup submenu is closed), so they need
    /// an explicit pass when the language changes.
    /// </summary>
    public static void ApplyToMenuHierarchy(ItemsControl menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
            ApplyToMenuItem(item);
    }

    private static void ApplyToMenuItem(MenuItem item)
    {
        ApplyProperties(item);

        foreach (var child in item.Items.OfType<MenuItem>())
            ApplyToMenuItem(child);
    }

    public static void ApplyToElement(DependencyObject root)
    {
        if (GetPreserveUserText(root))
            return;
        ApplyProperties(root);

        // Translating a Run can invalidate a live text-range enumerator owned
        // by its parent (including a Hyperlink). Snapshot before recursing.
        var logicalChildren = (root is TextBlock textBlock
            ? textBlock.Inlines.OfType<DependencyObject>()
            : LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()).ToArray();
        foreach (var child in logicalChildren)
            ApplyToElement(child);

        // Some templated controls (notably menu and combo-box items) are only
        // present in the visual tree, so include those children as well.
        // FrameworkContentElement instances such as Run do not expose a
        // VisualTreeHelper child collection.
        if (root is not Visual && root is not Visual3D)
            return;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is not null && Array.IndexOf(logicalChildren, child) < 0)
                ApplyToElement(child);
        }
    }

    private static void ApplyProperties(DependencyObject element)
    {
        if (GetPreserveUserText(element))
            return;
        // Search placeholders now belong to the shared field, not a separate
        // screen TextBlock. Dynamic contextual placeholders remain binding-owned.
        if (element is TextBox searchBox &&
            !BindingOperations.IsDataBound(searchBox, FusePlayer.Controls.FuseSearchField.PlaceholderProperty) &&
            FusePlayer.Controls.FuseSearchField.GetPlaceholder(searchBox) is { Length: > 0 } placeholder)
            Translate(searchBox, "SearchPlaceholder", placeholder,
                value => FusePlayer.Controls.FuseSearchField.SetPlaceholder(searchBox, value));
        switch (element)
        {
            case FusePlayer.Controls.SettingGroup group:
                if (!BindingOperations.IsDataBound(group, FusePlayer.Controls.SettingGroup.TitleProperty))
                    Translate(group, "Title", group.Title, value => group.Title = value);
                if (!BindingOperations.IsDataBound(group, FusePlayer.Controls.SettingGroup.DescriptionProperty))
                    Translate(group, "Description", group.Description, value => group.Description = value);
                break;
            case FusePlayer.Controls.SettingItem setting:
                if (!BindingOperations.IsDataBound(setting, FusePlayer.Controls.SettingItem.TitleProperty))
                    Translate(setting, "Title", setting.Title, value => setting.Title = value);
                if (!BindingOperations.IsDataBound(setting, FusePlayer.Controls.SettingItem.DescriptionProperty))
                    Translate(setting, "Description", setting.Description, value => setting.Description = value);
                break;
            case Window window when !string.IsNullOrWhiteSpace(window.Title):
                Translate(window, "Title", window.Title, value => window.Title = value);
                break;
            case TextBlock textBlock:
                // Assigning aggregate Text to rich content would flatten its
                // inlines and remove hyperlinks. Those are localized in place.
                if (!BindingOperations.IsDataBound(textBlock, TextBlock.TextProperty) &&
                    textBlock.Inlines.Count <= 1 && textBlock.Inlines.FirstInline is null or Run)
                    Translate(textBlock, "Text", textBlock.Text, value => textBlock.Text = value);
                break;
            case Run run:
                if (!BindingOperations.IsDataBound(run, Run.TextProperty))
                    Translate(run, "Text", run.Text, value => run.Text = value);
                break;
            case Label label when label.Content is string content &&
                                  !BindingOperations.IsDataBound(label, ContentControl.ContentProperty):
                Translate(label, "Content", content, value => label.Content = value);
                break;
            case Button button when button.Content is string content &&
                                   !BindingOperations.IsDataBound(button, ContentControl.ContentProperty):
                Translate(button, "Content", content, value => button.Content = value);
                break;
            case CheckBox checkBox when checkBox.Content is string content &&
                                      !BindingOperations.IsDataBound(checkBox, ContentControl.ContentProperty):
                Translate(checkBox, "Content", content, value => checkBox.Content = value);
                break;
            case MenuItem menuItem when menuItem.Header is string header &&
                                        !BindingOperations.IsDataBound(menuItem, HeaderedItemsControl.HeaderProperty):
                Translate(menuItem, "Header", header, value => menuItem.Header = value);
                if (!string.IsNullOrWhiteSpace(menuItem.InputGestureText) &&
                    !BindingOperations.IsDataBound(menuItem, MenuItem.InputGestureTextProperty))
                    Translate(menuItem, "InputGestureText", menuItem.InputGestureText,
                        value => menuItem.InputGestureText = value);
                break;
            case TabItem tabItem when tabItem.Header is string header &&
                                      !BindingOperations.IsDataBound(tabItem, HeaderedContentControl.HeaderProperty):
                Translate(tabItem, "Header", header, value => tabItem.Header = value);
                break;
            case Expander expander when expander.Header is string header &&
                                        !BindingOperations.IsDataBound(expander, HeaderedContentControl.HeaderProperty):
                Translate(expander, "Header", header, value => expander.Header = value);
                break;
            case ComboBoxItem comboBoxItem when comboBoxItem.Content is string content &&
                                               !BindingOperations.IsDataBound(comboBoxItem, ContentControl.ContentProperty):
                Translate(comboBoxItem, "Content", content, value => comboBoxItem.Content = value);
                break;
            case ListBoxItem listBoxItem when listBoxItem.Content is string content &&
                                             !BindingOperations.IsDataBound(listBoxItem, ContentControl.ContentProperty):
                Translate(listBoxItem, "Content", content, value => listBoxItem.Content = value);
                break;
            case RadioButton radioButton when radioButton.Content is string content &&
                                             !BindingOperations.IsDataBound(radioButton, ContentControl.ContentProperty):
                Translate(radioButton, "Content", content, value => radioButton.Content = value);
                break;
            case ToggleButton toggleButton when toggleButton.Content is string content &&
                                                !BindingOperations.IsDataBound(toggleButton, ContentControl.ContentProperty):
                Translate(toggleButton, "Content", content, value => toggleButton.Content = value);
                break;
        }

        if (ToolTipService.GetToolTip(element) is string toolTip &&
            !BindingOperations.IsDataBound(element, ToolTipService.ToolTipProperty))
            Translate(element, "ToolTip", toolTip,
                value => ToolTipService.SetToolTip(element, value));

        var automationName = AutomationProperties.GetName(element);
        if (!string.IsNullOrWhiteSpace(automationName) &&
            !BindingOperations.IsDataBound(element, AutomationProperties.NameProperty))
            Translate(element, "AutomationName", automationName,
                value => AutomationProperties.SetName(element, value));

        var helpText = AutomationProperties.GetHelpText(element);
        if (!string.IsNullOrWhiteSpace(helpText) && !BindingOperations.IsDataBound(element, AutomationProperties.HelpTextProperty))
            Translate(element, "AutomationHelpText", helpText,
                value => AutomationProperties.SetHelpText(element, value));
    }
}
