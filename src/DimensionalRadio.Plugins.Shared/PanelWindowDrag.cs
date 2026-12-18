using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DimensionalRadio.Plugins.Shared;

/// <summary>
/// 桌面面板窗口拖拽：直接用 Win32 设备像素坐标和 SetWindowPos 搬窗口。
/// 不走 WPF 的 Left / Top —— 那套是 DIP，和鼠标的设备像素在缩放屏（125% / 150%）上对不上，
/// 每次设属性还要排一轮布局，拖起来会掉队。直接按像素搬窗口才跟手。
/// </summary>
internal static class PanelWindowDrag
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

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

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>按下那一刻的光标位置、窗口像素位置与当前显示器缩放。</summary>
    public readonly record struct Origin(int CursorX, int CursorY, int WindowLeft, int WindowTop, double ScaleX, double ScaleY);

    /// <summary>按下的那一刻记下起点；拿不到窗口句柄时返回 false。</summary>
    public static bool TryBegin(Window window, out Origin origin)
    {
        origin = default;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetCursorPos(out var cursor) || !GetWindowRect(hwnd, out var rect)) return false;

        var dpi = VisualTreeHelper.GetDpi(window);
        origin = new Origin(
            cursor.X, cursor.Y, rect.Left, rect.Top,
            dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1,
            dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1);
        return true;
    }

    /// <summary>按当前光标把窗口搬到对应的像素位置；返回相对起点的 DIP 位移（给 WPF 侧对齐用）。</summary>
    public static Point Move(Window window, Origin origin)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var cursor)) return default;

        var dx = cursor.X - origin.CursorX;
        var dy = cursor.Y - origin.CursorY;
        SetWindowPos(hwnd, IntPtr.Zero, origin.WindowLeft + dx, origin.WindowTop + dy, 0, 0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate);

        return new Point(dx / origin.ScaleX, dy / origin.ScaleY);
    }
}
