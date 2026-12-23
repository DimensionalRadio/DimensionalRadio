using System.Windows.Controls;

namespace DimensionalRadio.App.Views;

/// <summary>按滚动位置和列表实际高度算出视口附近的条目区间，上下各留一段缓冲。</summary>
internal static class ViewportRange
{
    public static (int First, int Last) Compute(
        ScrollViewer scroll, double contentHeight, int count, int columns, int overscanRows) =>
        Compute(scroll.VerticalOffset, scroll.ViewportHeight, contentHeight, count, columns, overscanRows);

    /// <summary>不依赖控件的纯计算，方便单元测试直接给滚动位置和视口高度。</summary>
    internal static (int First, int Last) Compute(
        double verticalOffset, double viewportHeight, double contentHeight, int count, int columns, int overscanRows)
    {
        if (count <= 0) return (0, -1);

        columns = Math.Max(1, columns);
        var rows = (int)Math.Ceiling(count / (double)columns);
        if (rows <= 0 || contentHeight <= 0 || viewportHeight <= 0) return (0, -1);

        var rowHeight = contentHeight / rows;
        if (rowHeight <= 0) return (0, -1);

        var top = Math.Max(0, verticalOffset);
        var bottom = top + viewportHeight;
        var buffer = Math.Max(0, overscanRows);
        var firstRow = Math.Clamp((int)Math.Floor(top / rowHeight) - buffer, 0, rows - 1);
        var lastRow = Math.Clamp((int)Math.Floor(bottom / rowHeight) + buffer, 0, rows - 1);

        var first = firstRow * columns;
        var last = Math.Min(count - 1, (lastRow + 1) * columns - 1);
        return (first, last);
    }
}
