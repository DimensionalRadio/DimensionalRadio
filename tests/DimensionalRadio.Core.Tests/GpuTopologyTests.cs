using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Tests;

/// <summary>
/// 跨卡提示门槛：台式机跨卡直接提示；笔记本只提示「独显输出、核显渲染」这种
/// 能在图形设置里改用输出显卡消掉的方向，标准 Optimus 的核显扫描通路不打扰。
/// </summary>
public class GpuTopologyTests
{
    private static readonly GpuAdapterInfo Igpu = new(
        "Intel(R) UHD Graphics", GpuVendors.Intel, 0x4680, 0x11111111, 0x10,
        [], GpuAdapterType.HybridIntegrated);

    private static readonly GpuAdapterInfo Dgpu = new(
        "NVIDIA GeForce RTX 4060", GpuVendors.Nvidia, 0x28E0, 0x22222222, 0x20,
        [], GpuAdapterType.HybridDiscrete);

    private static readonly MonitorBounds Monitor = new(0, 0, 0, 2560, 1440, @"\\.\DISPLAY1");

    private static GpuTopology Build(
        GpuTopologyKind kind,
        GpuAdapterInfo render,
        GpuAdapterInfo display,
        GpuPlatformKind platform,
        GpuHybridMode hybrid = GpuHybridMode.None,
        params GpuRenderTarget[] extraTargets) => new(kind, render, display, Monitor)
    {
        Platform = platform,
        HybridMode = hybrid,
        Targets = [new GpuRenderTarget(Monitor, display, true), .. extraTargets]
    };

    [Fact]
    public void 台式机跨卡输出会提示()
    {
        var topology = Build(GpuTopologyKind.CrossAdapter, Dgpu, Igpu, GpuPlatformKind.Desktop);

        Assert.True(topology.ShouldWarn);
    }

    [Fact]
    public void 笔记本标准Optimus核显扫描会提示()
    {
        var topology = Build(GpuTopologyKind.HybridGraphics, Dgpu, Igpu,
            GpuPlatformKind.Laptop, GpuHybridMode.NvidiaOptimus);

        Assert.True(topology.IsStandardOptimusPath);
        Assert.False(topology.HasAvoidableLaptopCopy);
        Assert.True(topology.ShouldWarn);
    }

    [Fact]
    public void 笔记本独显输出核显渲染会提示()
    {
        var topology = Build(GpuTopologyKind.CrossAdapter, Igpu, Dgpu,
            GpuPlatformKind.Laptop, GpuHybridMode.NvidiaOptimus);

        Assert.False(topology.IsStandardOptimusPath);
        Assert.True(topology.HasAvoidableLaptopCopy);
        Assert.True(topology.ShouldWarn);
    }

    [Fact]
    public void 笔记本核显输出独显渲染也会提示()
    {
        // 分类没走到 HybridGraphics 时方向仍然是标准 Optimus，提示不能漏。
        var topology = Build(GpuTopologyKind.CrossAdapter, Dgpu, Igpu,
            GpuPlatformKind.Laptop, GpuHybridMode.NvidiaOptimus);

        Assert.True(topology.IsStandardOptimusPath);
        Assert.False(topology.HasAvoidableLaptopCopy);
        Assert.True(topology.ShouldWarn);
    }

    [Fact]
    public void 平台未知时保守不提示()
    {
        var topology = Build(GpuTopologyKind.CrossAdapter, Dgpu, Igpu, GpuPlatformKind.Unknown);

        Assert.False(topology.ShouldWarn);
    }

    [Fact]
    public void 笔记本两块屏分属两卡且核显渲染会提示()
    {
        var external = new MonitorBounds(1, 2560, 0, 1920, 1080, @"\\.\DISPLAY2");
        var topology = Build(GpuTopologyKind.CrossAdapter, Igpu, Igpu,
            GpuPlatformKind.Laptop, GpuHybridMode.NvidiaOptimus,
            new GpuRenderTarget(external, Dgpu, false));

        Assert.True(topology.HasDivergentDisplayGpus);
        Assert.True(topology.HasAvoidableLaptopCopy);
        Assert.True(topology.ShouldWarn);
    }
}
