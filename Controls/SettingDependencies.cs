using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FusePlayer.Controls;

/// <summary>Dialog-local dependencies on the live configuration draft, not on visual state.
/// Rules only affect applicability; values and persistence are deliberately untouched.</summary>
internal sealed class SettingDependencies : IDisposable
{
    private sealed record Rule(FrameworkElement Target, Func<bool> Applies);
    private readonly Dictionary<FrameworkElement, List<Rule>> _bySource = [];
    private readonly List<Rule> _rules = [];

    public void Add(FrameworkElement target, Func<bool> applies, params FrameworkElement[] sources)
    {
        var rule = new Rule(target, applies);
        _rules.Add(rule);
        foreach (var source in sources.Distinct())
        {
            if (!_bySource.TryGetValue(source, out var rules))
            {
                _bySource[source] = rules = [];
                if (source is ToggleButton toggle)
                {
                    toggle.Checked += SourceChanged;
                    toggle.Unchecked += SourceChanged;
                    toggle.Indeterminate += SourceChanged;
                }
                else if (source is Selector selector) selector.SelectionChanged += SelectionChanged;
            }
            rules.Add(rule);
        }
        Apply(rule); // Before Show/first render, including dynamically built rows.
    }

    public void RefreshFor(params FrameworkElement[] sources)
    {
        foreach (var rule in sources.Where(_bySource.ContainsKey)
                     .SelectMany(source => _bySource[source]).Distinct()) Apply(rule);
    }

    public void Refresh() { foreach (var rule in _rules) Apply(rule); }

    private static void Apply(Rule rule)
    {
        var enabled = rule.Applies();
        // Always retain the local result even when an ancestor already disables
        // this target. Otherwise re-enabling the ancestor could revive a child
        // whose own condition is still false.
        rule.Target.SetCurrentValue(UIElement.IsEnabledProperty, enabled);
    }

    private void SourceChanged(object sender, RoutedEventArgs args) => RefreshFor((FrameworkElement)sender);
    private void SelectionChanged(object sender, SelectionChangedEventArgs args) => RefreshFor((FrameworkElement)sender);

    // Canonical SettingItem owns title, description, unit and control as one row.
    public static SettingItem Item(FrameworkElement control)
    {
        for (DependencyObject? node = control; node is not null; node = LogicalTreeHelper.GetParent(node))
            if (node is SettingItem item) return item;
        throw new InvalidOperationException($"No SettingItem for {control.Name}.");
    }

    public void Dispose()
    {
        foreach (var source in _bySource.Keys)
        {
            if (source is ToggleButton toggle)
            {
                toggle.Checked -= SourceChanged;
                toggle.Unchecked -= SourceChanged;
                toggle.Indeterminate -= SourceChanged;
            }
            else if (source is Selector selector) selector.SelectionChanged -= SelectionChanged;
        }
        _bySource.Clear();
        _rules.Clear();
    }
}
