using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

internal enum DesktopMouseAction
{
    Move,
    LeftDown,
    LeftUp,
    Wheel,
    Leave
}

/// <summary>
/// 壁纸窗口挂在桌面图标下面，里面的网页收不到真实的鼠标消息。
/// 这里用低级鼠标钩子看一眼桌面上的鼠标动作，再转给 WebView2；
/// 只观察不吞消息，桌面图标和右键菜单照常能用。
/// </summary>
internal sealed class DesktopMouseForwarder : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const uint WM_QUIT = 0x0012;
    private const uint PM_NOREMOVE = 0x0000;

    private readonly object _gate = new();
    private readonly Action<DesktopMouseAction, int, int, int> _handler;
    private readonly HookProcDelegate _hookProc;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private bool _leftDownForwarded;
    private long _lastMoveTick;
    private bool _disposed;

    public DesktopMouseForwarder(Action<DesktopMouseAction, int, int, int> handler)
    {
        _handler = handler;
        _hookProc = HookProc;
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (enabled) StartLocked();
            else StopLocked();
        }
    }

    private void StartLocked()
    {
        if (_thread is not null) return;

        using var ready = new ManualResetEventSlim();
        _hook = IntPtr.Zero;

        var thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            MSG probe;
            PeekMessage(out probe, IntPtr.Zero, 0, 0, PM_NOREMOVE);

            var hook = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, GetModuleHandle(IntPtr.Zero), 0);
            _hook = hook;
            ready.Set();
            if (hook == IntPtr.Zero)
            {
                RadioLog.Warn($"安装桌面鼠标钩子失败：{Marshal.GetLastWin32Error()}");
                return;
            }

            try
            {
                MSG message;
                while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            }
            finally
            {
                // 用线程局部变量卸载，避免 StopLocked 超时置空 _hook 后漏摘全局钩子。
                UnhookWindowsHookEx(hook);
                if (_hook == hook) _hook = IntPtr.Zero;
            }
        })
        {
            IsBackground = true,
            Name = "网页壁纸鼠标"
        };
        thread.Start();
        ready.Wait();

        if (_hook != IntPtr.Zero) _thread = thread;
        else
        {
            thread.Join(200);
            _threadId = 0;
        }
    }

    private void StopLocked()
    {
        var thread = _thread;
        if (thread is null) return;
        _thread = null;

        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(500);
        _threadId = 0;
        _leftDownForwarded = false;
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var message = wParam.ToInt64();
                if (message is WM_MOUSEMOVE or WM_LBUTTONDOWN or WM_LBUTTONUP or WM_MOUSEWHEEL)
                {
                    var now = Environment.TickCount64;
                    if (message == WM_MOUSEMOVE && now - _lastMoveTick < 16)
                        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

                    if (message == WM_MOUSEMOVE) _lastMoveTick = now;

                    var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                    if (message == WM_MOUSEWHEEL)
                    {
                        if (IsDesktopPoint(info.Point))
                            _handler(DesktopMouseAction.Wheel, info.Point.X, info.Point.Y,
                                unchecked((short)(info.MouseData >> 16)));
                    }
                    else if (message == WM_LBUTTONUP)
                    {
                        // 左键若曾在桌面按下，即便拖到别的窗口上松开也要补发 LeftUp 复位状态。
                        if (_leftDownForwarded)
                        {
                            _leftDownForwarded = false;
                            _handler(DesktopMouseAction.LeftUp, info.Point.X, info.Point.Y, 0);
                        }
                    }
                    else
                    {
                        var onDesktop = IsDesktopPoint(info.Point);
                        if (message == WM_MOUSEMOVE)
                        {
                            // 拖动中鼠标移出桌面区域也要继续送 Move，否则网页里拖拽和 pointer capture 会卡住。
                            if (onDesktop || _leftDownForwarded)
                                _handler(DesktopMouseAction.Move, info.Point.X, info.Point.Y, 0);
                            else
                                _handler(DesktopMouseAction.Leave, info.Point.X, info.Point.Y, 0);
                        }
                        else if (onDesktop)
                        {
                            _leftDownForwarded = true;
                            _handler(DesktopMouseAction.LeftDown, info.Point.X, info.Point.Y, 0);
                        }
                    }
                }
            }
            catch
            {
                // 低级钩子回调绝不能向系统抛出未捕获异常。
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool IsDesktopPoint(NativePoint point)
    {
        var current = WindowFromPoint(point);
        while (current != IntPtr.Zero)
        {
            var className = GetClassName(current);
            if (className is "Progman" or "WorkerW" or "SHELLDLL_DefView" or "SysListView32" or "DimensionalRadioWallpaper")
                return true;

            var parent = GetAncestor(current, 1);
            if (parent == current) break;
            current = parent;
        }

        return false;
    }

    private static string GetClassName(IntPtr hwnd)
    {
        var buffer = new char[64];
        var length = GetClassNameCore(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }

    private delegate IntPtr HookProcDelegate(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public NativePoint Point;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProcDelegate lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassNameCore(IntPtr hwnd, char[] buffer, int maxCount);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(IntPtr moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax, uint removeMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
}