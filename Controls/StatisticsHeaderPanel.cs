using System.Windows;
using System.Windows.Controls;

namespace FusePlayer.Controls;

/// <summary>Measured tab strip + right search slot. Reflows below (never above)
/// only when both groups cannot fit, without moving/recreating either control.</summary>
public sealed class StatisticsHeaderPanel : Panel
{
    public static readonly DependencyProperty SearchContentProperty = DependencyProperty.RegisterAttached(
        "SearchContent", typeof(object), typeof(StatisticsHeaderPanel), new FrameworkPropertyMetadata(null));
    public static object? GetSearchContent(DependencyObject element) => element.GetValue(SearchContentProperty);
    public static void SetSearchContent(DependencyObject element, object value) => element.SetValue(SearchContentProperty, value);

    private const double Gap = 16, RowGap = 6, SearchRightInset = 12, SearchMinimum = 180, SearchPreferred = 300;
    private double _tabsSlotWidth, _searchSlotWidth;
    private bool _searchInline;

    private bool HasSearch => InternalChildren.Count > 1 &&
        InternalChildren[1] is ContentPresenter { Content: not null, Visibility: not Visibility.Collapsed };

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return new();
        var tabs = InternalChildren[0];
        tabs.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var naturalTabsWidth = tabs.DesiredSize.Width;
        var hasSearch = HasSearch;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width
            : naturalTabsWidth + (hasSearch ? Gap + SearchPreferred + SearchRightInset : 0);
        var searchArea = Math.Max(0, width - SearchRightInset);
        _searchInline = hasSearch && searchArea >= naturalTabsWidth + Gap + SearchMinimum;
        _searchSlotWidth = Math.Clamp(searchArea - (_searchInline ? naturalTabsWidth + Gap : 0),
            0, SearchPreferred);
        // Give the tabs the available space, including half the gap as room for
        // rounding. A strip arranged at its exact natural width can otherwise
        // wrap a tab onto a row that Grid's Auto row didn't measure.
        _tabsSlotWidth = _searchInline ? searchArea - _searchSlotWidth - Gap / 2 : width;
        tabs.Measure(new Size(_tabsSlotWidth, double.PositiveInfinity));
        if (!hasSearch) return new Size(Math.Min(width, tabs.DesiredSize.Width), tabs.DesiredSize.Height);
        var search = InternalChildren[1];
        search.Measure(new Size(_searchSlotWidth, double.PositiveInfinity));
        return new Size(width, _searchInline ? Math.Max(tabs.DesiredSize.Height, search.DesiredSize.Height)
            : tabs.DesiredSize.Height + RowGap + search.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count == 0) return finalSize;
        var tabs = InternalChildren[0];
        if (!HasSearch)
        {
            tabs.Arrange(new Rect(0, 0, _tabsSlotWidth, tabs.DesiredSize.Height));
            return finalSize;
        }
        var search = InternalChildren[1];
        // Keep the very same tab width and row mode as MeasureOverride, even
        // when WPF rounds the overall arranged width at fractional DPI.
        var minimumSearchLeft = _searchInline ? _tabsSlotWidth : 0;
        var searchWidth = Math.Min(_searchSlotWidth, Math.Max(0, finalSize.Width - SearchRightInset - minimumSearchLeft));
        var searchLeft = Math.Max(0, finalSize.Width - SearchRightInset - searchWidth);
        if (_searchInline)
        {
            tabs.Arrange(new Rect(0, Math.Max(0, (finalSize.Height - tabs.DesiredSize.Height) / 2),
                _tabsSlotWidth, tabs.DesiredSize.Height));
            search.Arrange(new Rect(searchLeft, Math.Max(0, (finalSize.Height - search.DesiredSize.Height) / 2),
                searchWidth, search.DesiredSize.Height));
        }
        else
        {
            tabs.Arrange(new Rect(0, 0, _tabsSlotWidth, tabs.DesiredSize.Height));
            search.Arrange(new Rect(searchLeft, tabs.DesiredSize.Height + RowGap,
                searchWidth, search.DesiredSize.Height));
        }
        return finalSize;
    }

}
