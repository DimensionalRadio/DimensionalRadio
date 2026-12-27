using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 等宽多列的虚拟化面板：只为视口附近的条目生成容器，滚出范围的容器回收复用。
/// 每一行按该行最高的卡片定高，像素滚动，配合外层 ScrollViewer 使用。
/// </summary>
internal sealed class VirtualizingUniformGrid : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(VirtualizingUniformGrid),
        new FrameworkPropertyMetadata(3, FrameworkPropertyMetadataOptions.AffectsMeasure),
        value => (int)value >= 1);

    public static readonly DependencyProperty ContentPaddingProperty = DependencyProperty.Register(
        nameof(ContentPadding), typeof(Thickness), typeof(VirtualizingUniformGrid),
        new FrameworkPropertyMetadata(new Thickness(0),
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    private const double LineDelta = 48;
    private const double WheelDelta = 48 * 3;
    private const int OverscanRows = 2;
    private const double FallbackRowHeight = 280;

    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private double[] _rowHeights = [];
    private double _estimatedRowHeight;
    private int _realizedColumns;
    private int _realizedCount = -1;

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public Thickness ContentPadding
    {
        get => (Thickness)GetValue(ContentPaddingProperty);
        set => SetValue(ContentPaddingProperty, value);
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }

    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;

    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        var count = owner?.Items.Count ?? 0;
        var columns = Columns;

        // 条目增删或列数变化后旧行高不一定还成立，重新从当前条目量。
        if (count != _realizedCount || columns != _realizedColumns)
        {
            _rowHeights = [];
            _estimatedRowHeight = 0;
            _realizedCount = count;
            _realizedColumns = columns;
        }

        EnsureRowHeights(count, columns);

        var pad = ContentPadding;
        var viewportWidth = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        var viewportHeight = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;
        var usableWidth = Math.Max(0, viewportWidth - pad.Left - pad.Right);
        var cellWidth = usableWidth / columns;

        // 第一遍用上一轮的行高估可见区间；量完发现行高变了，就按新行高再来一遍。
        for (var pass = 0; pass < 2; pass++)
        {
            var (first, last) = VisibleRange(count, columns, viewportHeight);
            RealizeRange(first, last, cellWidth);
            if (!UpdateMeasuredRowHeights(columns)) break;
        }

        var rows = RowCount(count, columns);
        var extentHeight = rows > 0 ? RowTop(rows) + pad.Bottom : 0;
        UpdateScrollInfo(new Size(viewportWidth, extentHeight), new Size(viewportWidth, viewportHeight));

        return new Size(viewportWidth, Math.Min(viewportHeight, _extent.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // 先读取 InternalChildren 触发 WPF 绑定 ItemContainerGenerator，防止页面复用挂回时空引用。
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null) return finalSize;

        var columns = Columns;
        var pad = ContentPadding;
        var cellWidth = Math.Max(0, finalSize.Width - pad.Left - pad.Right) / columns;

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0) continue;

            var row = itemIndex / columns;
            var column = itemIndex % columns;
            child.Arrange(new Rect(pad.Left + column * cellWidth, RowTop(row) - _offset.Y, cellWidth, RowHeight(row)));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                _rowHeights = [];
                _estimatedRowHeight = 0;
                break;
        }

        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;

        var row = index / Columns;
        var top = RowTop(row);
        var height = RowHeight(row);
        if (top < _offset.Y) SetVerticalOffset(top);
        else if (top + height > _offset.Y + _viewport.Height) SetVerticalOffset(top + height - _viewport.Height);
    }

    private (int First, int Last) VisibleRange(int count, int columns, double viewportHeight)
    {
        if (count == 0) return (0, -1);
        // 行高还不知道时先实现第一屏附近的几行，量出来再收敛。
        if (_estimatedRowHeight <= 0) return (0, Math.Min(count - 1, columns * 6 - 1));

        var rows = RowCount(count, columns);
        var firstRow = 0;
        while (firstRow < rows - 1 && RowTop(firstRow + 1) <= _offset.Y) firstRow++;
        firstRow = Math.Max(0, firstRow - OverscanRows);

        var lastRow = firstRow;
        var viewBottom = _offset.Y + viewportHeight;
        while (lastRow < rows - 1 && RowTop(lastRow) < viewBottom) lastRow++;
        lastRow = Math.Min(rows - 1, lastRow + OverscanRows);

        var first = Math.Min(count - 1, firstRow * columns);
        var last = Math.Min(count - 1, (lastRow + 1) * columns - 1);
        return (first, Math.Max(first, last));
    }

    private void RealizeRange(int first, int last, double cellWidth)
    {
        // 先读取 InternalChildren 触发 WPF 绑定 ItemContainerGenerator，防止页面复用挂回时空引用。
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null) return;

        var recycling = GetVirtualizationMode(this) == VirtualizationMode.Recycling;

        // 先回收范围外的容器，再生成新进入范围的。
        for (var childIndex = children.Count - 1; childIndex >= 0; childIndex--)
        {
            var position = new GeneratorPosition(childIndex, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(position);
            if (itemIndex >= first && itemIndex <= last) continue;

            if (recycling && generator is IRecyclingItemContainerGenerator recycler) recycler.Recycle(position, 1);
            else generator.Remove(position, 1);
            RemoveInternalChildRange(childIndex, 1);
        }

        if (last < first) return;

        var start = generator.GeneratorPositionFromIndex(first);
        var insertAt = start.Offset == 0 ? start.Index : start.Index + 1;

        using (generator.StartAt(start, GeneratorDirection.Forward, true))
        {
            for (var itemIndex = first; itemIndex <= last; itemIndex++, insertAt++)
            {
                if (generator.GenerateNext(out var newlyRealized) is not UIElement child) continue;
                if (newlyRealized || !children.Contains(child))
                {
                    if (insertAt >= children.Count) AddInternalChild(child);
                    else InsertInternalChild(insertAt, child);
                    generator.PrepareItemContainer(child);
                }
                else if (recycling)
                {
                    // 回收回来的容器可能停在 Collapsed，拿出来要重新显示。
                    child.Visibility = Visibility.Visible;
                }

                child.Measure(new Size(cellWidth, double.PositiveInfinity));
            }
        }
    }

    private void UpdateScrollInfo(Size extent, Size viewport)
    {
        var changed = extent != _extent || viewport != _viewport;
        _extent = extent;
        _viewport = viewport;

        var maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxOffset)
        {
            _offset.Y = maxOffset;
            changed = true;
            InvalidateMeasure();
        }

        if (changed) ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        var maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
        offset = Math.Clamp(double.IsNaN(offset) ? 0 : offset, 0, maxOffset);
        if (Math.Abs(offset - _offset.Y) < 0.01) return;

        _offset.Y = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public void SetHorizontalOffset(double offset) { }
    public void LineUp() => SetVerticalOffset(_offset.Y - LineDelta);
    public void LineDown() => SetVerticalOffset(_offset.Y + LineDelta);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - WheelDelta);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + WheelDelta);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            if (!InternalChildren[i].IsAncestorOf(visual)) continue;
            BringIndexIntoView(ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0)));
            break;
        }

        return rectangle;
    }

    private void EnsureRowHeights(int count, int columns)
    {
        var rows = RowCount(count, columns);
        if (_rowHeights.Length == rows) return;

        var next = new double[rows];
        var copy = Math.Min(rows, _rowHeights.Length);
        if (copy > 0) Array.Copy(_rowHeights, next, copy);
        _rowHeights = next;
    }

    private bool UpdateMeasuredRowHeights(int columns)
    {
        if (_rowHeights.Length == 0) return false;

        var measured = new double[_rowHeights.Length];
        var generator = ItemContainerGenerator;
        foreach (UIElement child in InternalChildren)
        {
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(InternalChildren.IndexOf(child), 0));
            if (itemIndex < 0) continue;
            var row = itemIndex / columns;
            if ((uint)row >= (uint)measured.Length) continue;
            measured[row] = Math.Max(measured[row], child.DesiredSize.Height);
        }

        var changed = false;
        var maxMeasured = 0.0;
        for (var row = 0; row < _rowHeights.Length; row++)
        {
            if (measured[row] <= 0) continue;
            if (Math.Abs(measured[row] - _rowHeights[row]) > 0.5)
            {
                _rowHeights[row] = measured[row];
                changed = true;
            }
            maxMeasured = Math.Max(maxMeasured, measured[row]);
        }

        if (maxMeasured > 0 && Math.Abs(maxMeasured - _estimatedRowHeight) > 0.5)
        {
            _estimatedRowHeight = maxMeasured;
            changed = true;
        }

        return changed;
    }

    private double RowHeight(int row)
    {
        if ((uint)row < (uint)_rowHeights.Length && _rowHeights[row] > 0)
            return _rowHeights[row];
        return _estimatedRowHeight > 0 ? _estimatedRowHeight : FallbackRowHeight;
    }

    private double RowTop(int row)
    {
        var top = ContentPadding.Top;
        var limit = Math.Min(row, _rowHeights.Length);
        for (var i = 0; i < limit; i++)
            top += RowHeight(i);
        if (row > limit)
            top += (row - limit) * RowHeight(limit);
        return top;
    }

    private static int RowCount(int count, int columns) =>
        count <= 0 ? 0 : (count + columns - 1) / columns;
}
