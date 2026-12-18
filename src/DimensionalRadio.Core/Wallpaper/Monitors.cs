using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 一块显示器。Index 跟壁纸设置里的数字是同一套编号，0 是主屏。
/// DeviceName 是 GDI 的 \\.\DISPLAYn，用来问 WDDM 这块屏到底由哪张卡扫描输出。
/// </summary>
public sealed record MonitorBounds(int Index, int Left, int Top, int Width, int Height, string DeviceName = "")
{
    /// <summary>设置页下拉里显示的名字。</summary>
    public string Label => Index == 0
        ? $"主显示器 · {Width}×{Height}"
        : $"显示器 {Index + 1} · {Width}×{Height}";
}

/// <summary>
/// 接在这台机器上的显示器。壁纸后端和设置界面共用这一套编号，
/// 免得界面里选"显示器 2"落到另一块屏上。
/// </summary>
public static class Monitors
{
    private const uint MonitorInfoPrimary = 1;

    /// <summary>按真实坐标枚举，主屏用 MONITORINFOF_PRIMARY 认，不靠“左上角是不是 0,0”猜。</summary>
    public static IReadOnlyList<MonitorBounds> All()
    {
        var found = new List<(MonitorBounds Bounds, bool Primary)>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, rect, _) =>
        {
            if (rect == IntPtr.Zero) return true;

            var native = Marshal.PtrToStructure<NativeRect>(rect);
            var info = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };

            if (GetMonitorInfo(monitor, ref info))
            {
                native = info.rcMonitor;
                found.Add((new MonitorBounds(0, native.Left, native.Top,
                    native.Right - native.Left, native.Bottom - native.Top, info.szDevice),
                    (info.dwFlags & MonitorInfoPrimary) != 0));
            }
            else
            {
                found.Add((new MonitorBounds(0, native.Left, native.Top,
                    native.Right - native.Left, native.Bottom - native.Top), false));
            }

            return true;
        }, IntPtr.Zero);

        if (found.Count == 0)
            return Array.Empty<MonitorBounds>();

        var primary = found.FirstOrDefault(item => item.Primary).Bounds;
        if (primary.Width <= 0)
            primary = found[0].Bounds;

        var list = new List<MonitorBounds>(found.Count)
        {
            primary with { Index = 0 }
        };

        var others = found
            .Where(item => item.Bounds.Left != primary.Left || item.Bounds.Top != primary.Top)
            .Select(item => item.Bounds)
            .OrderBy(bounds => bounds.Left)
            .ThenBy(bounds => bounds.Top)
            .ToList();

        for (var index = 0; index < others.Count; index++)
            list.Add(others[index] with { Index = index + 1 });

        return list;
    }

    /// <summary>按编号取一块显示器，编号超出范围就用主屏。</summary>
    public static MonitorBounds Of(int index)
    {
        var all = All();

        return index >= 0 && index < all.Count ? all[index] : all[0];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool EnumMonitorsDelegate(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, EnumMonitorsDelegate callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
}
