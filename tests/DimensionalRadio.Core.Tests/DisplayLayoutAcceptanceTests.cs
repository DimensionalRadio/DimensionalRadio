using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Tests;

[Trait("Category", "Acceptance")]
public class DisplayLayoutAcceptanceTests
{
    private static DisplayModeSnapshot Screen(int index, int width, int height, int hz) =>
        new(index, $@"\\.\DISPLAY{index + 1}", index * 1920, 0, width, height, hz);

    [Fact]
    public void 拔掉副屏后越界编号会被剔除且不重复渲染同一块屏()
    {
        Assert.Equal([0], DisplayLayout.ResolveMonitorIndexes([0, 1, 2], 1));
        Assert.Equal([0], DisplayLayout.ResolveMonitorIndexes([1, 2], 1));
        Assert.Equal([0, 1, 2], DisplayLayout.ResolveMonitorIndexes([0, 0, 1, 2, 9], 3));
        Assert.Equal([0], DisplayLayout.ResolveMonitorIndexes([], 3));
    }

    [Fact]
    public void 分辨率或刷新率变化都会改变布局签名()
    {
        var baseline = DisplayLayout.Signature([Screen(0, 2560, 1440, 155), Screen(1, 3840, 2160, 60)]);
        var resolutionChanged = DisplayLayout.Signature([Screen(0, 1920, 1080, 155), Screen(1, 3840, 2160, 60)]);
        var refreshChanged = DisplayLayout.Signature([Screen(0, 2560, 1440, 300), Screen(1, 3840, 2160, 60)]);
        var monitorRemoved = DisplayLayout.Signature([Screen(0, 2560, 1440, 155)]);

        Assert.NotEqual(baseline, resolutionChanged);
        Assert.NotEqual(baseline, refreshChanged);
        Assert.NotEqual(baseline, monitorRemoved);
        Assert.Equal(baseline, DisplayLayout.Signature([Screen(1, 3840, 2160, 60), Screen(0, 2560, 1440, 155)]));
    }

    [Fact]
    public void 混合刷新率会被标记出来()
    {
        Assert.True(DisplayLayout.HasMixedRefreshRates([Screen(0, 2560, 1440, 155), Screen(1, 1920, 1080, 300), Screen(2, 1920, 1080, 60)]));
        Assert.False(DisplayLayout.HasMixedRefreshRates([Screen(0, 2560, 1440, 60), Screen(1, 1920, 1080, 60)]));
        Assert.False(DisplayLayout.HasMixedRefreshRates([Screen(0, 2560, 1440, 0)]));
    }

    [Fact]
    public void 当前机器快照至少有一块屏且签名可重复计算()
    {
        var first = DisplayLayout.Snapshot();
        var second = DisplayLayout.Snapshot();
        Assert.NotEmpty(first);
        Assert.Equal(DisplayLayout.Signature(first), DisplayLayout.Signature(second));
    }
}