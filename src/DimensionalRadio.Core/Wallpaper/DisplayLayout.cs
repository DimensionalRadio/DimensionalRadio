using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>一块屏当前的几何和刷新率。前后两次快照对不上，就说明显示配置变了。</summary>
public sealed record DisplayModeSnapshot(
    int Index,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    int RefreshHz);

/// <summary>
/// 显示器布局快照与恢复规划。
/// 多屏、拔插屏、改分辨率、混合刷新率（155/300/60Hz）都靠这份统一快照判断，
/// 不直接拿 Monitors.All() 比较，因为那里没有刷新率。
/// </summary>
public static class DisplayLayout
{
    private const int EnumCurrentSettings = -1;

    public static IReadOnlyList<DisplayModeSnapshot> Snapshot()
    {
        var monitors = Monitors.All();
        if (monitors.Count == 0) return Array.Empty<DisplayModeSnapshot>();

        var result = new List<DisplayModeSnapshot>(monitors.Count);
        foreach (var monitor in monitors)
        {
            var refresh = ReadRefreshRate(monitor.DeviceName);
            result.Add(new DisplayModeSnapshot(
                monitor.Index,
                monitor.DeviceName,
                monitor.Left,
                monitor.Top,
                monitor.Width,
                monitor.Height,
                refresh));
        }

        return result;
    }

    /// <summary>签名里带数量、位置、分辨率和刷新率；任一变化都要触发壁纸后端重建。</summary>
    public static string Signature(IReadOnlyList<DisplayModeSnapshot> snapshot)
    {
        if (snapshot.Count == 0) return "none";
        return string.Join(";", snapshot.OrderBy(item => item.Index).Select(item =>
            $"{item.Index}:{item.Left},{item.Top}:{item.Width}x{item.Height}@{item.RefreshHz}:{item.DeviceName}"));
    }

    /// <summary>
    /// 配置里勾的显示器编号可能因为拔屏变得越界。越界的剔掉，全没了退回主屏；
    /// 不能留着重复编号，否则同一个屏幕会起两份壁纸窗口。
    /// </summary>
    public static IReadOnlyList<int> ResolveMonitorIndexes(IEnumerable<int> configured, int availableCount)
    {
        if (availableCount <= 0) return [0];

        var result = configured
            .Where(index => index >= 0 && index < availableCount)
            .Distinct()
            .Order()
            .ToList();

        return result.Count > 0 ? result : [0];
    }

    public static bool HasMixedRefreshRates(IReadOnlyList<DisplayModeSnapshot> snapshot) =>
        snapshot.Select(item => item.RefreshHz).Where(rate => rate > 1).Distinct().Count() > 1;

    public static string Describe(IReadOnlyList<DisplayModeSnapshot> snapshot) =>
        snapshot.Count == 0
            ? "没有读出显示器"
            : string.Join(" / ", snapshot.OrderBy(item => item.Index).Select(item =>
                $"{item.Index}:{item.Width}x{item.Height}@{item.RefreshHz}Hz"));

    private static int ReadRefreshRate(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return 0;

        try
        {
            var mode = new DevMode { dmSize = (short)Marshal.SizeOf<DevMode>() };
            return EnumDisplaySettings(deviceName, EnumCurrentSettings, ref mode)
                ? (int)mode.dmDisplayFrequency
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DevMode devMode);
}