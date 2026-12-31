using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FusePlayer.Controls;

// Mécanique commune aux médiathèques et aux listes des paramètres Interface.
// Le déplacement reste capturé par la liste, avec aperçu, repère d'insertion
// orange et défilement automatique près des bords.
internal sealed class ReorderListDragController<T> : IDisposable where T : class
{
    private readonly Window _owner;
    private readonly ListBox _list;
    private readonly ObservableCollection<T> _items;
    private readonly Action? _orderChanged;
    private readonly Func<DependencyObject?, bool>? _canStartDrag;
    private readonly DispatcherTimer _dragScrollTimer;
    private Point _dragStartPoint;
    private T? _draggedItem;
    private ListBoxItem? _draggedContainer;
    private AdornerLayer? _dragAdornerLayer;
    private ReorderDragAdorner? _dragAdorner;
    private int _pendingInsertionIndex;
    private Point _lastDragPosition;
    private int _dragScrollDirection;
    private bool _isDragging;

    private const double DragScrollStartEdge = 42d;
    private const double DragScrollStopEdge = 18d;

    public ReorderListDragController(Window owner, ListBox list,
        ObservableCollection<T> items, Action? orderChanged = null,
        Func<DependencyObject?, bool>? canStartDrag = null)
    {
        _owner = owner;
        _list = list;
        _items = items;
        _orderChanged = orderChanged;
        _canStartDrag = canStartDrag;
        _dragScrollTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(45)
        };
        _dragScrollTimer.Tick += DragScrollTimer_OnTick;
        _list.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        _list.PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        _list.PreviewMouseMove += OnPreviewMouseMove;
        _list.LostMouseCapture += OnLostMouseCapture;
        _owner.Deactivated += OnOwnerDeactivated;
    }

    public void Dispose()
    {
        CancelDrag();
        _dragScrollTimer.Stop();
        _dragScrollTimer.Tick -= DragScrollTimer_OnTick;
        _list.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
        _list.PreviewMouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;
        _list.PreviewMouseMove -= OnPreviewMouseMove;
        _list.LostMouseCapture -= OnLostMouseCapture;
        _owner.Deactivated -= OnOwnerDeactivated;
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging)
            CancelDrag();
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e)
    {
        if (_isDragging)
            CancelDrag();
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(_list);
        var source = e.OriginalSource as DependencyObject;
        _draggedItem = !FuseReorderList.IsHandleSource(source) || _canStartDrag?.Invoke(source) == false
            ? null : GetItemFromSource(source);
        if (_draggedItem is not null)
            _list.SelectedItem = _draggedItem;
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            var position = e.GetPosition(_list);
            var insideList = position.X >= 0 && position.X <= _list.ActualWidth &&
                             position.Y >= 0 && position.Y <= _list.ActualHeight;
            if (insideList)
                CommitDrag();
            else
                CancelDrag();
            e.Handled = true;
        }

        _draggedItem = null;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_isDragging)
                CancelDrag();
            else
                _draggedItem = null;
            return;
        }

        if (!_isDragging)
        {
            if (_draggedItem is null)
                return;
            var position = e.GetPosition(_list);
            if (Math.Abs(position.X - _dragStartPoint.X) <
                    SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _dragStartPoint.Y) <
                    SystemParameters.MinimumVerticalDragDistance)
                return;
            BeginDrag();
        }

        UpdateDragVisual(e.GetPosition(_list));
        e.Handled = true;
    }

    private void BeginDrag()
    {
        if (_draggedItem is null || _isDragging)
            return;
        var container = _list.ItemContainerGenerator.ContainerFromItem(_draggedItem)
            as ListBoxItem;
        if (container is null || container.ActualWidth <= 0 ||
            container.ActualHeight <= 0)
            return;

        _draggedContainer = container;
        _pendingInsertionIndex = _items.IndexOf(_draggedItem);
        _isDragging = true;
        Mouse.Capture(_list);
        container.Background = global::FusePlayer.Services.ThemeService.Brush("AccentPrimaryShade014");
        container.UpdateLayout();
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(container.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(container.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(container);
        container.Opacity = 0.22;

        _dragAdornerLayer = AdornerLayer.GetAdornerLayer(_list);
        if (_dragAdornerLayer is not null)
        {
            var topLeft = container.TranslatePoint(new Point(0, 0), _list);
            _dragAdorner = new ReorderDragAdorner(_list, bitmap,
                new Size(container.ActualWidth, container.ActualHeight),
                new Point(Math.Max(0, _dragStartPoint.X - topLeft.X),
                          Math.Max(0, _dragStartPoint.Y - topLeft.Y)));
            _dragAdornerLayer.Add(_dragAdorner);
        }
        _list.Cursor = Cursors.SizeAll;
    }

    private void UpdateDragVisual(Point position)
    {
        if (_draggedItem is null || !_isDragging)
            return;
        _lastDragPosition = position;
        UpdateDragScrollTimer(position);
        UpdateDragInsertion(position);
    }

    private void UpdateDragInsertion(Point position)
    {
        if (!_isDragging)
            return;
        var insertion = GetInsertionInfo(position);
        _pendingInsertionIndex = insertion.Index;
        _dragAdorner?.Update(position, insertion.IndicatorY);
    }

    private void DragScrollTimer_OnTick(object? sender, EventArgs e)
    {
        if (!_isDragging || !ScrollWhileDragging(_lastDragPosition))
        {
            _dragScrollTimer.Stop();
            return;
        }
        _list.UpdateLayout();
        UpdateDragInsertion(_lastDragPosition);
    }

    private void CommitDrag()
    {
        var source = _draggedItem;
        var destination = _pendingInsertionIndex;
        EndDragVisuals();
        if (source is null)
            return;
        var sourceIndex = _items.IndexOf(source);
        destination = Math.Clamp(destination, 0, Math.Max(0, _items.Count - 1));
        if (sourceIndex >= 0 && destination != sourceIndex)
        {
            _items.Move(sourceIndex, destination);
            _orderChanged?.Invoke();
        }
        _list.SelectedItem = source;
    }

    private void CancelDrag()
    {
        if (!_isDragging)
            return;
        EndDragVisuals();
        _list.SelectedItem = _draggedItem;
    }

    private void EndDragVisuals()
    {
        _isDragging = false;
        _dragScrollTimer.Stop();
        _dragScrollDirection = 0;
        if (ReferenceEquals(Mouse.Captured, _list))
            Mouse.Capture(null);
        if (_dragAdorner is not null && _dragAdornerLayer is not null)
            _dragAdornerLayer.Remove(_dragAdorner);
        _dragAdorner = null;
        _dragAdornerLayer = null;
        if (_draggedContainer is not null)
        {
            _draggedContainer.ClearValue(Control.BackgroundProperty);
            _draggedContainer.Opacity = 1;
        }
        _draggedContainer = null;
        _list.Cursor = Cursors.Arrow;
    }

    private (int Index, double IndicatorY) GetInsertionInfo(Point position)
    {
        var source = _draggedItem;
        if (source is null)
            return (0, 0);
        var sourceIndex = _items.IndexOf(source);
        var visibleItems = new List<(int Index, double Top, double Height)>();
        for (var index = 0; index < _items.Count; index++)
        {
            if (ReferenceEquals(_items[index], source) ||
                _list.ItemContainerGenerator.ContainerFromIndex(index)
                    is not ListBoxItem item)
                continue;
            var top = item.TranslatePoint(new Point(0, 0), _list).Y;
            visibleItems.Add((index, top, Math.Max(1, item.ActualHeight)));
        }
        foreach (var item in visibleItems)
        {
            if (position.Y < item.Top + item.Height / 2)
            {
                var destination = item.Index > sourceIndex ? item.Index - 1 : item.Index;
                return (Math.Clamp(destination, 0, Math.Max(0, _items.Count - 1)),
                    Math.Max(0, item.Top - 1));
            }
        }
        var last = visibleItems.LastOrDefault();
        var bottom = last == default ? _list.ActualHeight : last.Top + last.Height;
        return (Math.Max(0, _items.Count - 1), Math.Max(0, bottom - 1));
    }

    private void UpdateDragScrollTimer(Point position)
    {
        var scrollViewer = GetDragScrollViewer();
        if (scrollViewer is null || scrollViewer.ViewportHeight <= 0)
        {
            _dragScrollTimer.Stop();
            _dragScrollDirection = 0;
            return;
        }
        var viewportPoint = GetDragViewportPoint(scrollViewer, position);
        var canScrollUp = scrollViewer.VerticalOffset > 0.1;
        var canScrollDown = scrollViewer.VerticalOffset <
                            scrollViewer.ScrollableHeight - 0.1;
        if (_dragScrollDirection < 0)
        {
            if (viewportPoint.Y > DragScrollStopEdge || !canScrollUp)
                _dragScrollDirection = 0;
        }
        else if (_dragScrollDirection > 0)
        {
            if (viewportPoint.Y < scrollViewer.ViewportHeight - DragScrollStopEdge ||
                !canScrollDown)
                _dragScrollDirection = 0;
        }
        if (_dragScrollDirection == 0)
        {
            if (viewportPoint.Y < DragScrollStartEdge && canScrollUp)
                _dragScrollDirection = -1;
            else if (viewportPoint.Y > scrollViewer.ViewportHeight - DragScrollStartEdge &&
                     canScrollDown)
                _dragScrollDirection = 1;
        }
        if (_dragScrollDirection == 0)
            _dragScrollTimer.Stop();
        else
            _dragScrollTimer.Start();
    }

    private bool ScrollWhileDragging(Point position)
    {
        var scrollViewer = GetDragScrollViewer();
        if (scrollViewer is null || scrollViewer.ViewportHeight <= 0 ||
            _dragScrollDirection == 0)
            return false;
        var viewportPoint = GetDragViewportPoint(scrollViewer, position);
        var oldOffset = scrollViewer.VerticalOffset;
        var targetOffset = oldOffset;
        if (_dragScrollDirection < 0 && oldOffset > 0.1)
        {
            var intensity = Math.Clamp(
                (DragScrollStartEdge - viewportPoint.Y) / DragScrollStartEdge,
                0.15, 1);
            targetOffset = Math.Max(0, oldOffset - (2.5 + 6.5 * intensity));
        }
        else if (_dragScrollDirection > 0 &&
                 oldOffset < scrollViewer.ScrollableHeight - 0.1)
        {
            var intensity = Math.Clamp(
                (viewportPoint.Y -
                 (scrollViewer.ViewportHeight - DragScrollStartEdge)) /
                DragScrollStartEdge, 0.15, 1);
            targetOffset = Math.Min(scrollViewer.ScrollableHeight,
                oldOffset + 2.5 + 6.5 * intensity);
        }
        if (Math.Abs(targetOffset - oldOffset) <= 0.1)
        {
            _dragScrollDirection = 0;
            return false;
        }
        scrollViewer.ScrollToVerticalOffset(targetOffset);
        return true;
    }

    private Point GetDragViewportPoint(ScrollViewer viewer, Point listPosition) =>
        viewer.PointFromScreen(_list.PointToScreen(listPosition));

    private ScrollViewer? GetDragScrollViewer()
    {
        var inner = FindScrollViewer(_list);
        if (inner is { ScrollableHeight: > 0 }) return inner;
        DependencyObject? ancestor = _list;
        while (ancestor is not null)
        {
            if (ancestor is ScrollViewer viewer && viewer.ScrollableHeight > 0) return viewer;
            ancestor = VisualTreeHelper.GetParent(ancestor);
        }
        return inner;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ScrollViewer viewer)
                return viewer;
            var nested = FindScrollViewer(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private T? GetItemFromSource(DependencyObject? source) =>
        source is not null &&
        ItemsControl.ContainerFromElement(_list, source) is ListBoxItem item
            ? item.DataContext as T ?? item.Content as T : null;

    private sealed class ReorderDragAdorner : Adorner
    {
        private readonly ImageSource _snapshot;
        private readonly Size _itemSize;
        private readonly Point _grabOffset;
        private Point _pointerPosition;
        private double _indicatorY;

        public ReorderDragAdorner(UIElement adornedElement, ImageSource snapshot,
            Size itemSize, Point grabOffset) : base(adornedElement)
        {
            _snapshot = snapshot;
            _itemSize = itemSize;
            _grabOffset = grabOffset;
            IsHitTestVisible = false;
            _pointerPosition = new Point(itemSize.Width / 2, itemSize.Height / 2);
        }

        public void Update(Point pointerPosition, double indicatorY)
        {
            _pointerPosition = pointerPosition;
            _indicatorY = indicatorY;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var bounds = AdornedElement as FrameworkElement;
            var width = Math.Max(1, bounds?.ActualWidth ?? _itemSize.Width);
            var height = Math.Max(1, bounds?.ActualHeight ?? _itemSize.Height);
            var lineY = Math.Clamp(_indicatorY, 1, Math.Max(1, height - 1));
            var lineBrush = global::FusePlayer.Services.ThemeService.Brush("IconAccentBrush");
            var linePen = new Pen(lineBrush, 2);
            drawingContext.DrawLine(linePen, new Point(8, lineY),
                new Point(Math.Max(8, width - 8), lineY));
            drawingContext.DrawEllipse(lineBrush, null, new Point(8, lineY), 3, 3);
            drawingContext.DrawEllipse(lineBrush, null,
                new Point(Math.Max(8, width - 8), lineY), 3, 3);

            var left = Math.Clamp(_pointerPosition.X - _grabOffset.X,
                0, Math.Max(0, width - _itemSize.Width));
            var top = Math.Clamp(_pointerPosition.Y - _grabOffset.Y,
                0, Math.Max(0, height - _itemSize.Height));
            var ghostRect = new Rect(left, top, _itemSize.Width, _itemSize.Height);
            var shadowRect = ghostRect;
            shadowRect.Offset(0, 2);
            drawingContext.DrawRoundedRectangle(
                global::FusePlayer.Services.ThemeService.Brush("DragShadow"),
                null, shadowRect, 7, 7);
            drawingContext.DrawImage(_snapshot, ghostRect);
        }
    }
}
