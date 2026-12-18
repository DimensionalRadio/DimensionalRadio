using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

public enum GpuTopologyKind
{
    /// <summary>枚举或默认设备查询失败，不做判断也不提示。</summary>
    Unknown,

    /// <summary>渲染卡就是给目标显示器做输出的那张卡，画面不用跨卡。</summary>
    SameAdapter,

    /// <summary>WDDM 混合显卡（NVIDIA Optimus / AMD Switchable Graphics）的标准核显扫描通路，每帧复制到核显。</summary>
    HybridGraphics,

    /// <summary>渲染卡和输出卡不是同一块，DWM 合成时可能要跨卡复制画面。</summary>
    CrossAdapter
}

public enum GpuHybridMode
{
    None,
    NvidiaOptimus,
    AmdSwitchableGraphics
}

public enum GpuLinkMode
{
    None,
    NvidiaSli,
    AmdCrossFire
}

public enum GpuPlatformKind
{
    Unknown,
    Desktop,
    Laptop
}

/// <summary>一块渲染目标：壁纸或演出所在的显示器，以及真正扫描输出它的显卡。</summary>
public sealed record GpuRenderTarget(MonitorBounds Monitor, GpuAdapterInfo? DisplayAdapter, bool IsInternalPanel);

/// <summary>
/// 当前进程实际使用的渲染卡，和壁纸 / 演出所在显示器由哪张卡扫描输出，是不是同一块，
/// 以及机器是否处于 Optimus / Switchable Graphics、SLI / CrossFire 等多卡状态。
///
/// Windows 的图形性能偏好按 exe 进程生效：主界面、进程内 libmpv 壁纸、演出的 D3D11/DirectComposition
/// 都在一个进程里共用同一张默认卡。目标显示器由别的卡输出时，DWM 合成每一帧都要跨卡复制。
/// 壁纸和演出可以放在不同的显示器上；两块屏若分属两张输出卡，进程级偏好无法同时命中，
/// 至少有一路要复制。台式机上的跨卡复制通常能靠改接线或图形设置消掉；
/// 笔记本的「核显扫描输出、独显渲染」是标准 Optimus 通路，没有 MUX 时复制消不掉，
/// 但手动 MUX 机器可以冷启动切到独显直连；反方向（独显输出、核显渲染）则直接在
/// 图形设置里改用输出显卡即可。
/// </summary>
public sealed record GpuTopology(
    GpuTopologyKind Kind,
    GpuAdapterInfo? RenderAdapter,
    GpuAdapterInfo? DisplayAdapter,
    MonitorBounds Monitor)
{
    public GpuHybridMode HybridMode { get; init; }

    public GpuLinkMode LinkMode { get; init; }

    public GpuPlatformKind Platform { get; init; }

    public bool IsInternalPanel { get; init; }

    /// <summary>Windows 暴露的 ADS / 动态 MUX 设备接口；BIOS 或厂商工具里的手动 MUX 开关不会出现在这里。</summary>
    public bool HasDisplayMux { get; init; }

    /// <summary>壁纸和演出所在的所有显示器，按显示器编号去重。Detect 会填好；手工构造的拓扑为空。</summary>
    public IReadOnlyList<GpuRenderTarget> Targets { get; init; } = [];

    /// <summary>检测用的目标集合；没有 Targets 时退回构造时给的主目标。</summary>
    public IReadOnlyList<GpuRenderTarget> ActiveTargets => Targets.Count > 0
        ? Targets
        : [new GpuRenderTarget(Monitor, DisplayAdapter, IsInternalPanel)];

    /// <summary>
    /// 笔记本上「独显渲染、核显扫描输出」的标准 Optimus / Switchable Graphics 通路。
    /// 没有 MUX 的机器只能这样复制；有手动 MUX 的机器可以冷启动切到独显直连来去掉复制。
    /// </summary>
    public bool IsStandardOptimusPath =>
        Platform == GpuPlatformKind.Laptop &&
        RenderAdapter is { IsHybridDiscrete: true } &&
        ActiveTargets.All(target => target.DisplayAdapter is { IsHybridIntegrated: true });

    /// <summary>
    /// 目标显示器是否分属两张以上物理显卡。分属多卡时，没有哪个进程级显卡偏好能同时命中，
    /// 换卡设置只能把复制从一路挪到另一路。
    /// </summary>
    public bool HasDivergentDisplayGpus
    {
        get
        {
            string? firstKey = null;
            foreach (var target in ActiveTargets)
            {
                if (target.DisplayAdapter is null) continue;

                var key = target.DisplayAdapter.PhysicalKey;
                if (firstKey is null)
                {
                    firstKey = key;
                    continue;
                }

                if (!string.Equals(firstKey, key, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 笔记本上「显示器由独显扫描输出、进程却用核显渲染」的跨卡。
    /// 标准 Optimus 是反方向：核显扫描输出、独显渲染；没有 MUX 时这份复制消不掉，
    /// 有手动 MUX 的机器要冷启动切独显直连。这里只要在图形设置里把应用指定成输出显卡，
    /// 复制就能避免。
    /// </summary>
    public bool HasAvoidableLaptopCopy
    {
        get
        {
            if (Platform != GpuPlatformKind.Laptop || RenderAdapter is not { IsHybridIntegrated: true })
                return false;

            return ActiveTargets.Any(target =>
                target.DisplayAdapter is { IsHybridDiscrete: true } display &&
                !display.SamePhysicalGpu(RenderAdapter));
        }
    }

    /// <summary>
    /// 台式机和笔记本的跨卡输出都提示：标准 Optimus 在没 MUX 的机器上确实消不掉复制，
    /// 但手动 MUX 机器可以冷启动切到独显直连；提示里会把 MUX 和图形设置两条路都说明。
    /// </summary>
    public bool ShouldWarn =>
        (Kind is GpuTopologyKind.CrossAdapter or GpuTopologyKind.HybridGraphics) &&
        (Platform is GpuPlatformKind.Desktop or GpuPlatformKind.Laptop);

    /// <summary>
    /// 同一套目标拓扑只提示一次。签名由渲染卡和目标输出卡的物理标识组成，
    /// 换显卡偏好或把壁纸 / 演出挪到别的输出卡上，签名跟着变。
    /// </summary>
    public string Signature
    {
        get
        {
            var targets = ActiveTargets;
            if (RenderAdapter is null || targets.Count == 0 ||
                targets.Any(target => target.DisplayAdapter is null))
            {
                return string.Empty;
            }

            var displayKeys = targets
                .Select(target => target.DisplayAdapter!.PhysicalKey)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(key => key, StringComparer.Ordinal);

            return string.Join(":", displayKeys.Prepend(RenderAdapter.PhysicalKey));
        }
    }

    public static GpuTopology Detect(int monitorIndex = 0) => Detect([monitorIndex]);

    public static GpuTopology Detect(IReadOnlyList<int> monitorIndices)
    {
        if (monitorIndices.Count == 0)
            monitorIndices = [0];

        var adapters = DxgiInterop.EnumerateAdapters();
        var renderLuid = DxgiInterop.QueryDefaultAdapterLuid();
        var render = adapters.FirstOrDefault(adapter => adapter.Luid == renderLuid);

        var targets = new List<GpuRenderTarget>();
        var seenMonitors = new HashSet<int>();

        foreach (var index in monitorIndices)
        {
            var monitor = Monitors.Of(index);
            if (!seenMonitors.Add(monitor.Index)) continue;

            targets.Add(ResolveTarget(adapters, monitor));
        }

        var primary = targets[0];
        var hybridMode = DetectHybridMode(adapters);
        var linkMode = DetectLinkMode(adapters);
        var platform = DetectPlatform();

        // 笔记本上「核显扫描输出、独显渲染」是 Optimus / Switchable Graphics 的正常通路，
        // 复制无法靠改设置消掉；只有这个方向归为 HybridGraphics，其余跨卡都按 CrossAdapter 处理。
        var standardHybridScanout = platform == GpuPlatformKind.Laptop &&
            hybridMode != GpuHybridMode.None &&
            render is { IsHybridDiscrete: true } &&
            targets.All(target => target.DisplayAdapter is { IsHybridIntegrated: true });

        var kind = render is null || targets.Any(target => target.DisplayAdapter is null)
            ? GpuTopologyKind.Unknown
            : targets.All(target => render.SamePhysicalGpu(target.DisplayAdapter!))
                ? GpuTopologyKind.SameAdapter
                : standardHybridScanout
                    ? GpuTopologyKind.HybridGraphics
                    : GpuTopologyKind.CrossAdapter;

        return new GpuTopology(kind, render, primary.DisplayAdapter, primary.Monitor)
        {
            HybridMode = hybridMode,
            LinkMode = linkMode,
            Platform = platform,
            IsInternalPanel = primary.IsInternalPanel,
            HasDisplayMux = hybridMode != GpuHybridMode.None && DisplayConfigInterop.HasDisplayMuxDevice(),
            Targets = targets
        };
    }

    /// <summary>把一块显示器解析成渲染目标：谁扫描输出它、是不是内屏。</summary>
    private static GpuRenderTarget ResolveTarget(IReadOnlyList<GpuAdapterInfo> adapters, MonitorBounds monitor)
    {
        var path = DisplayConfigInterop.TryGetActivePath(monitor.DeviceName);

        // 优先问 WDDM 这块屏由谁扫描输出；拿不到时用 CCD 的活动路径补，最后才退回 DXGI 输出矩形。
        var displayLuid = WddmInterop.QueryDisplayAdapterLuid(monitor.DeviceName) ?? path?.SourceLuid;
        var display = displayLuid is long luid
            ? adapters.FirstOrDefault(adapter => adapter.Luid == luid)
            : null;
        display ??= FindDisplayAdapter(adapters, monitor);

        return new GpuRenderTarget(monitor, display, path?.IsInternalPanel ?? false);
    }

    private static GpuAdapterInfo? FindDisplayAdapter(IReadOnlyList<GpuAdapterInfo> adapters, MonitorBounds monitor)
    {
        // 用显示器中心点认卡：多屏时左上角可能正好压在另一块屏的边界上。
        var centerX = monitor.Left + monitor.Width / 2;
        var centerY = monitor.Top + monitor.Height / 2;

        return adapters.FirstOrDefault(adapter =>
            adapter.Outputs.Any(output => output.Contains(centerX, centerY)));
    }

    /// <summary>
    /// WDDM 同时标记 HybridIntegrated 和 HybridDiscrete 才算混合显卡。
    /// 单看 HybridIntegrated 不够：部分单核显机器也会置位。
    /// </summary>
    private static GpuHybridMode DetectHybridMode(IReadOnlyList<GpuAdapterInfo> adapters)
    {
        var integrated = adapters.FirstOrDefault(adapter => adapter.IsPhysicalGpu && adapter.IsHybridIntegrated);
        var discrete = adapters.FirstOrDefault(adapter => adapter.IsPhysicalGpu && adapter.IsHybridDiscrete);
        if (integrated is null || discrete is null)
            return GpuHybridMode.None;

        return discrete.VendorId switch
        {
            GpuVendors.Nvidia => GpuHybridMode.NvidiaOptimus,
            GpuVendors.Amd => GpuHybridMode.AmdSwitchableGraphics,
            _ => GpuHybridMode.None
        };
    }

    /// <summary>
    /// WDDM LDA 会把 SLI / CrossFire 的多张物理卡合并成一个逻辑适配器。
    /// 只有同一个适配器的物理节点数大于 1 才算联卡；两张各自独立的同品牌显卡不是 SLI / CrossFire。
    /// </summary>
    private static GpuLinkMode DetectLinkMode(IReadOnlyList<GpuAdapterInfo> adapters)
    {
        foreach (var adapter in adapters)
        {
            if (!adapter.IsPhysicalGpu || !adapter.IsLinkedMultiGpu)
                continue;

            if (adapter.IsNvidia)
                return GpuLinkMode.NvidiaSli;
            if (adapter.IsAmd)
                return GpuLinkMode.AmdCrossFire;
        }

        return GpuLinkMode.None;
    }

    /// <summary>
    /// 有系统电池就是笔记本；没有电池是台式机；查询失败或状态未知时不做台式机判断，
    /// 宁可少弹一次提示，也不要在混合显卡本上误报。
    /// </summary>
    private static GpuPlatformKind DetectPlatform()
    {
        var status = new SystemPowerStatus { BatteryFlag = 255 };
        if (!GetSystemPowerStatus(ref status))
            return GpuPlatformKind.Unknown;

        // BatteryFlag: 128 = 没有系统电池，255 = 未知；其余（含 0 = 电池存在但未充电/未告警）按笔记本处理。
        return status.BatteryFlag switch
        {
            128 => GpuPlatformKind.Desktop,
            255 => GpuPlatformKind.Unknown,
            _ => GpuPlatformKind.Laptop
        };
    }

    public string Describe()
    {
        var targets = ActiveTargets;
        var targetText = string.Join("；", targets.Select(DescribeTarget));
        var render = RenderAdapter is null
            ? "未知"
            : $"{RenderAdapter.Name} (LUID 0x{RenderAdapter.Luid:X})";

        var state = Kind switch
        {
            GpuTopologyKind.SameAdapter => "同一块卡",
            GpuTopologyKind.HybridGraphics => $"混合显卡（{HybridModeText}），核显扫描通路，每帧复制到核显",
            GpuTopologyKind.CrossAdapter when Platform == GpuPlatformKind.Desktop && HasDivergentDisplayGpus =>
                "台式机跨卡输出，目标显示器分属不同显卡，无法只靠显卡偏好兼顾",
            GpuTopologyKind.CrossAdapter when Platform == GpuPlatformKind.Desktop => "台式机跨卡输出，每帧需要复制画面",
            GpuTopologyKind.CrossAdapter when Platform == GpuPlatformKind.Laptop && IsStandardOptimusPath =>
                "笔记本 Optimus 核显扫描通路，每帧复制到核显",
            GpuTopologyKind.CrossAdapter when Platform == GpuPlatformKind.Laptop && HasAvoidableLaptopCopy =>
                "笔记本跨卡输出，可在图形设置里改用输出显卡",
            GpuTopologyKind.CrossAdapter when Platform == GpuPlatformKind.Laptop => "笔记本跨卡输出，每帧需要复制画面",
            GpuTopologyKind.CrossAdapter => "平台未知，保守跳过提示",
            _ => "检测不完整，跳过"
        };

        if (Kind == GpuTopologyKind.SameAdapter && RenderAdapter is not null &&
            targets.Any(target => target.DisplayAdapter is not null &&
                target.DisplayAdapter.Luid != RenderAdapter.Luid))
        {
            state = "同一块卡（系统把同一物理 GPU 枚举了两次）";
        }

        var platform = Platform switch
        {
            GpuPlatformKind.Desktop => "台式机",
            GpuPlatformKind.Laptop => "笔记本",
            _ => "未知"
        };

        var details = $"平台={platform}，架构={HybridModeText}，联卡={LinkModeText}";
        if (HybridMode != GpuHybridMode.None)
            details += $"，动态MUX设备={(HasDisplayMux ? "有" : "无")}";

        return $"显卡分工：{targetText}；渲染={render} → {state}；{details}";
    }

    private static string DescribeTarget(GpuRenderTarget target)
    {
        var display = target.DisplayAdapter is null
            ? "未知"
            : $"{target.DisplayAdapter.Name} (LUID 0x{target.DisplayAdapter.Luid:X})";

        var panel = target.IsInternalPanel ? "内屏" : "外接/未知";
        if (target.IsInternalPanel && target.DisplayAdapter is not null)
        {
            panel += target.DisplayAdapter.IsHybridIntegrated
                ? "（接核显）"
                : target.DisplayAdapter.IsHybridDiscrete
                    ? "（接独显）"
                    : string.Empty;
        }

        return $"「{target.Monitor.Label}」输出={display}，{panel}";
    }

    private string HybridModeText => HybridMode switch
    {
        GpuHybridMode.NvidiaOptimus => "NVIDIA Optimus",
        GpuHybridMode.AmdSwitchableGraphics => "AMD Switchable Graphics",
        _ => "无"
    };

    private string LinkModeText => LinkMode switch
    {
        GpuLinkMode.NvidiaSli => "NVIDIA SLI",
        GpuLinkMode.AmdCrossFire => "AMD CrossFire",
        _ => "无"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(ref SystemPowerStatus status);
}
