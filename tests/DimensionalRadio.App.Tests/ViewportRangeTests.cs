using DimensionalRadio.App.Views;

namespace DimensionalRadio.App.Tests;

/// <summary>壁纸中心按滚动位置算可见区间，算错会让缩略图该加载的不加载、该放的不放。</summary>
public class ViewportRangeTests
{
    // 30 条、3 列 = 10 行，内容高 1000，每行 100。
    private const double ContentHeight = 1000;
    private const int Count = 30;

    [Fact]
    public void 没有条目时返回空区间()
    {
        Assert.Equal((0, -1), ViewportRange.Compute(0, 300, ContentHeight, count: 0, columns: 3, overscanRows: 2));
    }

    [Fact]
    public void 视口还没量出高度时返回空区间()
    {
        Assert.Equal((0, -1), ViewportRange.Compute(0, 0, ContentHeight, Count, columns: 3, overscanRows: 2));
    }

    [Fact]
    public void 顶部时从第一条开始并多带下方缓冲行()
    {
        // 视口 0~250 覆盖第 0~2 行，再加 2 行缓冲到第 4 行，即第 0~14 条。
        Assert.Equal((0, 14), ViewportRange.Compute(0, 250, ContentHeight, Count, columns: 3, overscanRows: 2));
    }

    [Fact]
    public void 滚到中间时上下都留缓冲行()
    {
        // 视口 400~650 覆盖第 4~6 行，上下各 2 行缓冲，即第 2~8 行、第 6~26 条。
        Assert.Equal((6, 26), ViewportRange.Compute(400, 250, ContentHeight, Count, columns: 3, overscanRows: 2));
    }

    [Fact]
    public void 滚到底时不超过最后一条()
    {
        Assert.Equal((15, 29), ViewportRange.Compute(700, 300, ContentHeight, Count, columns: 3, overscanRows: 2));
    }

    [Fact]
    public void 列数小于一时按一列算()
    {
        var zeroColumns = ViewportRange.Compute(0, 250, ContentHeight, count: 10, columns: 0, overscanRows: 0);
        var oneColumn = ViewportRange.Compute(0, 250, ContentHeight, count: 10, columns: 1, overscanRows: 0);
        Assert.Equal(oneColumn, zeroColumns);
    }
}
