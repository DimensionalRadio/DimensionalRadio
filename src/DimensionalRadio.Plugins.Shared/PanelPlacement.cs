// 桌面挂件共用的位置记忆：位置按「显示器设备名 + 分辨率」各记一份，
// 换屏、远程桌面改分辨率再回来还能回原位；读出来的位置一律钳进虚拟屏，免得挂件跑到屏幕外。
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;

namespace DimensionalRadio.Plugins.Shared;

internal static class PanelPlacement
{
    public sealed class Slot
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    public sealed class Memory
    {
        public bool Manual { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public Dictionary<string, Slot>? Slots { get; set; }
    }

    private const int MonitorDefaultToPrimary = 1;
    private const int MonitorDefaultToNearest = 2;

    /// <summary>读记忆文件。老格式只有 Left/Top/Manual，照样能读。</summary>
    public static Memory? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<Memory>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 取回窗口落点并钳进虚拟屏。优先用当前显示器和分辨率那份，没有就用最近一次的位置；
    /// 没手动摆过返回 null。返回的 Width/Height 只有记忆里存过才非 0。
    /// </summary>
    public static Slot? Restore(Memory? memory, Window window, double fallbackWidth, double fallbackHeight)
    {
        if (memory is null) return null;
        if (!memory.Manual && (memory.Slots is null || memory.Slots.Count == 0)) return null;

        Slot? slot = null;
        var key = MonitorKey(window);
        if (key is not null && memory.Slots is not null) memory.Slots.TryGetValue(key, out slot);

        var left = slot?.Left ?? memory.Left;
        var top = slot?.Top ?? memory.Top;
        var storedWidth = slot is { Width: > 0 } ? slot.Width : memory.Width;
        var storedHeight = slot is { Height: > 0 } ? slot.Height : memory.Height;
        var width = storedWidth > 0 ? storedWidth : fallbackWidth;
        var height = storedHeight > 0 ? storedHeight : fallbackHeight;
        if (!double.IsFinite(width)) width = 0;
        if (!double.IsFinite(height)) height = 0;

        var minLeft = SystemParameters.VirtualScreenLeft;
        var minTop = SystemParameters.VirtualScreenTop;
        var maxLeft = Math.Max(minLeft, minLeft + SystemParameters.VirtualScreenWidth - width);
        var maxTop = Math.Max(minTop, minTop + SystemParameters.VirtualScreenHeight - height);

        return new Slot
        {
            Left = Math.Clamp(left, minLeft, maxLeft),
            Top = Math.Clamp(top, minTop, maxTop),
            Width = storedWidth,
            Height = storedHeight
        };
    }

    /// <summary>记下窗口位置：顶层字段存最近一次，Slots 里按当前显示器和分辨率各存一份。</summary>
    public static void Remember(string path, Window window, double left, double top,
        double width = 0, double height = 0, bool manual = true)
    {
        try
        {
            var memory = Read(path) ?? new Memory();
            memory.Manual = manual;
            memory.Left = left;
            memory.Top = top;
            memory.Width = width;
            memory.Height = height;

            if (manual && MonitorKey(window) is { } key)
            {
                memory.Slots ??= new Dictionary<string, Slot>();
                memory.Slots[key] = new Slot { Left = left, Top = top, Width = width, Height = height };
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(memory));
        }
        catch
        {
            // 记不住就算了，下次回默认落点。
        }
    }

    // 当前窗口所在显示器的标识：设备名 + 物理分辨率。窗口还没建句柄时按主屏算。
    private static string? MonitorKey(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var monitor = hwnd != IntPtr.Zero
            ? MonitorFromWindow(hwnd, MonitorDefaultToNearest)
            : MonitorFromPoint(new NativePoint(), MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero) return null;

        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfo(monitor, ref info)) return null;
        return $"{info.DeviceName}|{info.Monitor.Right - info.Monitor.Left}x{info.Monitor.Bottom - info.Monitor.Top}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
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
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
}