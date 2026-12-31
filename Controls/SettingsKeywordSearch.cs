using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace FusePlayer.Controls;

/// <summary>Filters the current settings controls without replacing them, their values or their visibility rules.</summary>
internal sealed class SettingsKeywordSearch
{
    private const string SearchTag = "Search";
    private const Visibility Shown = Visibility.Visible, Hidden = Visibility.Collapsed;
    private sealed class GroupSlot : Decorator { }
    private sealed record Section(ListBoxItem Entry, StackPanel? Content, Visibility InitialVisibility);

    private readonly ListBox _navigation;
    private readonly ListBoxItem _search;
    private readonly TextBox _query;
    private readonly TextBlock _note;
    private readonly Button _submit;
    private readonly Func<string, string> _text;
    private readonly Section[] _sections;
    private readonly HashSet<GroupSlot> _slots = [];
    private readonly List<ListBoxItem> _matching = [];
    private bool _hasAppliedFilter;
    private ListBoxItem? _beforeSearch;

    internal SettingsKeywordSearch(ListBox navigation, SettingsSearchStrip bar, TextBlock note,
        IReadOnlyDictionary<string, FrameworkElement> panels, Func<string, string> text)
    {
        (_navigation, _query, _note, _submit, _text) = (navigation, bar.Query, note, bar.Submit, text);
        var entries = navigation.Items.OfType<ListBoxItem>().ToArray();
        _search = entries.Single(item => Equals(item.Tag, SearchTag));
        _sections = entries.Where(item => !ReferenceEquals(item, _search)).Select(item =>
        {
            var root = item.Tag is string key ? panels.GetValueOrDefault(key) : null;
            return new Section(item, root as StackPanel ?? (root as ScrollViewer)?.Content as StackPanel, item.Visibility);
        }).ToArray();

        // Text edits only update the toolbar; the settings tree is searched on submission.
        _query.TextChanged += (_, _) => RefreshSubmit();
        _query.PreviewKeyDown += Query_OnPreviewKeyDown;
        _submit.Click += (_, _) => { Apply(); _query.Focus(); };
        _note.Text = _text("Hint");
        RefreshSubmit();
    }

    internal bool ClearFromKeyboard(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_query.IsKeyboardFocusWithin || (_query.Text.Length == 0 && !_hasAppliedFilter)) return false;
        Clear();
        e.Handled = true;
        return true;
    }

    private void RefreshSubmit() => _submit.IsEnabled = !string.IsNullOrWhiteSpace(_query.Text) || _hasAppliedFilter;

    private void Clear()
    {
        _query.Clear();
        Apply();
        if (_query.IsVisible) _query.Focus();
    }

    private void Query_OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        args.Handled = true;
        Apply();
    }

    private void Apply()
    {
        string query = Normalize(_query.Text);
        if (!_hasAppliedFilter && query.Length > 0)
            _beforeSearch = _navigation.SelectedItem as ListBoxItem;
        _hasAppliedFilter = query.Length > 0;
        _matching.Clear();
        if (!_hasAppliedFilter)
        {
            foreach (var slot in _slots) slot.Visibility = Shown;
            foreach (var section in _sections) section.Entry.SetCurrentValue(UIElement.VisibilityProperty, section.InitialVisibility);
            if (ReferenceEquals(_navigation.SelectedItem, _search) || _navigation.SelectedItem is null)
                _navigation.SelectedItem = _beforeSearch ?? _sections.FirstOrDefault(section => section.InitialVisibility == Shown)?.Entry;
            _beforeSearch = null;
            _note.Text = _text("Hint");
            RefreshSubmit();
            return;
        }

        foreach (var section in _sections)
        {
            if (section.InitialVisibility != Shown) continue;
            bool titleMatch = Matches(section.Entry.Content?.ToString(), query) ||
                (section.Content is { } page && OwnHeadingsMatch(page, query));
            bool groupsMatch = section.Content is { } content && FilterGroups(content, query);
            if (titleMatch && !groupsMatch && section.Content is { } fallback) RestoreGroups(fallback);
            bool match = titleMatch || groupsMatch;
            section.Entry.SetCurrentValue(UIElement.VisibilityProperty, match ? Shown : Hidden);
            if (match) _matching.Add(section.Entry);
        }
        if (_navigation.SelectedItem is not ListBoxItem selected || !_matching.Contains(selected))
            _navigation.SelectedItem = _matching.FirstOrDefault() ?? _search;
        _note.Text = _text(_matching.Count == 0 ? "NoMatches" : "Matches");
        RefreshSubmit();
    }

    private bool FilterGroups(StackPanel panel, string query)
    {
        bool any = false;
        for (int i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is not FrameworkElement element || element is TextBlock or Separator) continue;
            var group = element is GroupSlot existing ? existing.Child as FrameworkElement : element;
            if (group is null) continue;
            // Keep native layout/binding decisions (e.g. options hidden by a toggle).
            if (group.Visibility != Shown) continue;
            GroupSlot slot;
            if (element is GroupSlot known) slot = known;
            else
            {
                // The shell alone owns the temporary visibility; the real group
                // keeps every binding, resource, command and current setting value.
                panel.Children.RemoveAt(i);
                slot = new GroupSlot { Child = group };
                panel.Children.Insert(i, slot);
                _slots.Add(slot);
            }

            bool match;
            if (group is StackPanel nested && OwnsCards(nested))
            {
                match = FilterGroups(nested, query);
                if (!match && OwnHeadingsMatch(nested, query))
                {
                    RestoreGroups(nested);
                    match = true;
                }
            }
            else match = GroupMatches(group, query);

            slot.Visibility = match ? Shown : Hidden;
            any |= match;
        }
        return any;
    }

    private static bool OwnsCards(StackPanel panel) => panel.Children.Cast<UIElement>()
        .Select(child => child is GroupSlot slot ? slot.Child : child)
        .Any(child => child is Border or StackPanel or HeaderedContentControl || child?.GetType().Name == "SettingGroup");

    private static bool OwnHeadingsMatch(StackPanel panel, string query) => panel.Children.OfType<TextBlock>()
        .Any(text => text.Visibility == Shown && Matches(text.Text, query));

    private static void RestoreGroups(StackPanel panel)
    {
        foreach (UIElement child in panel.Children)
        {
            if (child is GroupSlot slot)
            {
                slot.Visibility = Shown;
                if (slot.Child is StackPanel nested) RestoreGroups(nested);
            }
            else if (child is StackPanel nested) RestoreGroups(nested);
        }
    }

    private static bool GroupMatches(DependencyObject root, string query)
    {
        bool Walk(DependencyObject element)
        {
            // Category panels are themselves collapsed when not selected. Within
            // a group, check local presentation, not the inherited IsVisible.
            if (element is UIElement visual && visual.Visibility != Shown) return false;
            if (element is TextBlock text && Matches(text.Text, query) ||
                element is ContentControl { Content: string caption } && Matches(caption, query) ||
                element is HeaderedContentControl { Header: string header } && Matches(header, query) ||
                element is Run run && Matches(run.Text, query))
                return true;
            if (element.GetType().Name is "SettingGroup" or "SettingItem")
            {
                var properties = System.ComponentModel.TypeDescriptor.GetProperties(element);
                if (Matches(properties["Title"]?.GetValue(element) as string, query) ||
                    Matches(properties["Description"]?.GetValue(element) as string, query)) return true;
            }
            if (Matches(AutomationProperties.GetName(element), query) ||
                Matches(AutomationProperties.GetHelpText(element), query) ||
                (element is FrameworkElement { ToolTip: string tooltip } && Matches(tooltip, query))) return true;
            // Current user-entered values and lists are not names of settings.
            if (element is TextBoxBase or ItemsControl or PasswordBox) return false;
            return LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>().Any(Walk);
        }
        return Walk(root);
    }

    private static bool Matches(string? text, string query) =>
        !string.IsNullOrWhiteSpace(text) && Normalize(text).Contains(query, StringComparison.Ordinal);

    private static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        string decomposed;
        try { decomposed = text.Normalize(NormalizationForm.FormD); }
        catch (ArgumentException)
        {
            // Replace stray UTF-16 surrogates in pasted text without breaking the search.
            var repaired = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes()) repaired.Append(rune.ToString());
            decomposed = repaired.ToString().Normalize(NormalizationForm.FormD);
        }
        bool pendingSpace = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) is UnicodeCategory.NonSpacingMark or
                UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (pendingSpace) { result.Append(' '); pendingSpace = false; }
            if (ch is 'œ' or 'Œ') result.Append("oe");
            else if (ch is 'æ' or 'Æ') result.Append("ae");
            else result.Append(char.ToLowerInvariant(ch));
        }
        return result.ToString();
    }
}
