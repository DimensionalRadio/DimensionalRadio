using System.Runtime.InteropServices;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 通用壁纸切换动画（快照幕布转场）：
/// 切壁纸前先用 PrintWindow 抓拍当前壁纸帧盖在同层桌面子窗口上（图标下方），
/// 等新壁纸首帧就绪后再以 60fps 缓动播完退出动画并立即销毁幕布，零常驻内存、零额外解码器。
/// </summary>
internal sealed class WallpaperTransitionOverlay : IDisposable
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOPARENTNOTIFY = 0x00100000;

    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoZorder = 0x0004;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpShowWindow = 0x0040;
    private const uint LwaAlpha = 0x00000002;
    private const uint PwRenderFullContent = 2;
    private const uint SrcCopy = 0x00CC0020;
    private const int Halftone = 4;
    private const int GaParent = 1;
    private const int SwShowNoActivate = 4;

    private const string ClassName = "DimensionalRadioTransition";
    private const int DurationMs = 480;
    private const int FrameStepMs = 16;

    private static readonly WndProcDelegate WindowProc = DefWndProc;
    private static readonly object ClassLock = new();
    private static bool _classRegistered;

    private static readonly WallpaperTransitionStyle[] RandomPool =
    [
        WallpaperTransitionStyle.Fade,
        WallpaperTransitionStyle.SlideLeft,
        WallpaperTransitionStyle.SlideUp,
        WallpaperTransitionStyle.ZoomFade,
        WallpaperTransitionStyle.WipeRight
    ];

    private sealed class SnapshotItem
    {
        public IntPtr Parent;
        public IntPtr InsertAfter;
        public IntPtr OverlayHwnd;
        public IntPtr MemDc;
        public IntPtr Bitmap;
        public IntPtr OldBitmap;
        public int RelX;
        public int RelY;
        public int Width;
        public int Height;
    }

    private readonly CancellationTokenSource _cts = new();
    private readonly List<SnapshotItem> _items = [];
    private Thread? _thread;
    private ManualResetEventSlim? _startSignal;
    private WallpaperTransitionStyle _style = WallpaperTransitionStyle.Fade;
    private int _delayMs = 120;
    private int _disposed;

    /// <summary>抓拍目标壁纸窗口并在同一桌面父层上创建幕布盖住切换瞬间的黑帧。</summary>
    public static WallpaperTransitionOverlay? TryCaptureAndCover(IReadOnlyList<IntPtr> targetHandles)
    {
        if (targetHandles.Count == 0) return null;

        var rawCaptures = new List<SnapshotItem>();
        foreach (var hwnd in targetHandles)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) continue;
            if (!GetWindowRect(hwnd, out var rect)) continue;

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) continue;

            var parent = GetAncestor(hwnd, GaParent);
            if (parent == IntPtr.Zero || !IsWindow(parent)) continue;

            var relX = rect.Left;
            var relY = rect.Top;
            if (GetWindowRect(parent, out var parentRect))
            {
                relX = rect.Left - parentRect.Left;
                relY = rect.Top - parentRect.Top;
            }

            // 如果父窗口是 Progman，插在 SHELLDLL_DefView 紧后面，保证绝不遮挡桌面图标。
            var insertAfter = FindWindowEx(parent, IntPtr.Zero, "SHELLDLL_DefView", null);

            var screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) continue;

            var memDc = CreateCompatibleDC(screenDc);
            var bmp = CreateCompatibleBitmap(screenDc, width, height);
            ReleaseDC(IntPtr.Zero, screenDc);

            if (memDc == IntPtr.Zero || bmp == IntPtr.Zero)
            {
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                continue;
            }

            var oldBmp = SelectObject(memDc, bmp);
            var captured = PrintWindow(hwnd, memDc, PwRenderFullContent);
            if (!captured)
            {
                // 回退：从目标窗口 DC 直接拷像素。
                var srcDc = GetDC(hwnd);
                if (srcDc != IntPtr.Zero)
                {
                    captured = BitBlt(memDc, 0, 0, width, height, srcDc, 0, 0, SrcCopy);
                    ReleaseDC(hwnd, srcDc);
                }
            }

            if (!captured)
            {
                SelectObject(memDc, oldBmp);
                DeleteObject(bmp);
                DeleteDC(memDc);
                continue;
            }

            rawCaptures.Add(new SnapshotItem
            {
                Parent = parent,
                InsertAfter = insertAfter,
                MemDc = memDc,
                Bitmap = bmp,
                OldBitmap = oldBmp,
                RelX = relX,
                RelY = relY,
                Width = width,
                Height = height
            });
        }

        if (rawCaptures.Count == 0) return null;

        var overlay = new WallpaperTransitionOverlay();
        overlay._items.AddRange(rawCaptures);
        if (!overlay.StartOverlayThread())
        {
            overlay.ReleaseBitmaps();
            return null;
        }

        return overlay;
    }

    private bool StartOverlayThread()
    {
        EnsureClassRegistered();
        using var ready = new ManualResetEventSlim();
        _startSignal = new ManualResetEventSlim();
        var created = false;

        _thread = new Thread(() =>
        {
            try
            {
                foreach (var item in _items)
                {
                    var hwnd = CreateWindowEx(
                        WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_NOPARENTNOTIFY,
                        ClassName,
                        string.Empty,
                        WS_CHILD,
                        item.RelX,
                        item.RelY,
                        item.Width,
                        item.Height,
                        item.Parent,
                        IntPtr.Zero,
                        GetModuleHandle(null),
                        IntPtr.Zero);

                    if (hwnd == IntPtr.Zero) continue;

                    item.OverlayHwnd = hwnd;
                    SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha);
                    var insert = item.InsertAfter != IntPtr.Zero ? item.InsertAfter : IntPtr.Zero;
                    SetWindowPos(hwnd, insert, item.RelX, item.RelY, item.Width, item.Height,
                        SwpNoActivate | SwpShowWindow);
                    ShowWindow(hwnd, SwShowNoActivate);
                    DrawItem(item, 0, 0, item.Width, item.Height);
                    created = true;
                }

                ready.Set();
                if (!created) return;

                // 等待新壁纸就绪后再播退出动画；期间也泵一下消息保证幕布不卡白。
                while (!_startSignal.IsSet && !_cts.IsCancellationRequested)
                {
                    PumpMessages();
                    Thread.Sleep(8);
                }

                if (_cts.IsCancellationRequested) return;

                var waitEnd = Environment.TickCount64 + Math.Max(0, _delayMs);
                while (Environment.TickCount64 < waitEnd && !_cts.IsCancellationRequested)
                {
                    PumpMessages();
                    Thread.Sleep(10);
                }

                if (_cts.IsCancellationRequested) return;

                var activeStyle = _style == WallpaperTransitionStyle.Random
                    ? RandomPool[Random.Shared.Next(RandomPool.Length)]
                    : _style;

                RunAnimation(activeStyle);
            }
            catch (Exception exception)
            {
                RadioLog.Warn("壁纸切换动画执行异常", exception);
            }
            finally
            {
                CleanupOnOwnerThread();
            }
        })
        {
            IsBackground = true,
            Name = "壁纸转场幕布"
        };

        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(1000);
        return created;
    }

    /// <summary>通知幕布：新壁纸已就绪，短暂等待首帧上屏后播退出动画。</summary>
    public void StartReveal(WallpaperTransitionStyle style, int delayMs = 120)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _style = style;
        _delayMs = delayMs;
        _startSignal?.Set();
    }

    /// <summary>立即打断并撤掉幕布（连续切歌或关闭壁纸时调用）。</summary>
    public void Cancel() => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _startSignal?.Set(); } catch { }
        try { _thread?.Join(600); } catch { }
        _startSignal?.Dispose();
        _cts.Dispose();
    }

    private void RunAnimation(WallpaperTransitionStyle style)
    {
        var startTick = Environment.TickCount64;
        while (!_cts.IsCancellationRequested)
        {
            var elapsed = Environment.TickCount64 - startTick;
            var raw = Math.Clamp(elapsed / (double)DurationMs, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - raw, 3); // easeOutCubic

            foreach (var item in _items)
            {
                if (item.OverlayHwnd == IntPtr.Zero) continue;

                switch (style)
                {
                    case WallpaperTransitionStyle.SlideLeft:
                        {
                            var dx = (int)Math.Round(item.Width * eased);
                            var alpha = (byte)Math.Clamp(Math.Round(255 * (1.0 - eased * 0.25)), 0, 255);
                            SetWindowPos(item.OverlayHwnd, IntPtr.Zero, item.RelX - dx, item.RelY,
                                item.Width, item.Height, SwpNoActivate | SwpNoZorder | SwpNoSize);
                            SetLayeredWindowAttributes(item.OverlayHwnd, 0, alpha, LwaAlpha);
                            break;
                        }
                    case WallpaperTransitionStyle.SlideUp:
                        {
                            var dy = (int)Math.Round(item.Height * eased);
                            var alpha = (byte)Math.Clamp(Math.Round(255 * (1.0 - eased * 0.25)), 0, 255);
                            SetWindowPos(item.OverlayHwnd, IntPtr.Zero, item.RelX, item.RelY - dy,
                                item.Width, item.Height, SwpNoActivate | SwpNoZorder | SwpNoSize);
                            SetLayeredWindowAttributes(item.OverlayHwnd, 0, alpha, LwaAlpha);
                            break;
                        }
                    case WallpaperTransitionStyle.ZoomFade:
                        {
                            var scale = 1.0 + 0.12 * eased;
                            var srcW = Math.Max(1, (int)Math.Round(item.Width / scale));
                            var srcH = Math.Max(1, (int)Math.Round(item.Height / scale));
                            var srcX = (item.Width - srcW) / 2;
                            var srcY = (item.Height - srcH) / 2;
                            var alpha = (byte)Math.Clamp(Math.Round(255 * (1.0 - eased)), 0, 255);
                            DrawItem(item, srcX, srcY, srcW, srcH);
                            SetLayeredWindowAttributes(item.OverlayHwnd, 0, alpha, LwaAlpha);
                            break;
                        }
                    case WallpaperTransitionStyle.WipeRight:
                        {
                            var cut = (int)Math.Round(item.Width * eased);
                            var remainW = Math.Max(1, item.Width - cut);
                            SetWindowPos(item.OverlayHwnd, IntPtr.Zero, item.RelX + cut, item.RelY,
                                remainW, item.Height, SwpNoActivate | SwpNoZorder);
                            DrawItem(item, cut, 0, remainW, item.Height);
                            break;
                        }
                    case WallpaperTransitionStyle.Fade:
                    default:
                        {
                            var alpha = (byte)Math.Clamp(Math.Round(255 * (1.0 - eased)), 0, 255);
                            SetLayeredWindowAttributes(item.OverlayHwnd, 0, alpha, LwaAlpha);
                            break;
                        }
                }
            }

            PumpMessages();
            if (raw >= 1.0) break;
            Thread.Sleep(FrameStepMs);
        }
    }

    private static void DrawItem(SnapshotItem item, int srcX, int srcY, int srcW, int srcH)
    {
        if (item.OverlayHwnd == IntPtr.Zero || item.MemDc == IntPtr.Zero) return;
        var dstDc = GetDC(item.OverlayHwnd);
        if (dstDc == IntPtr.Zero) return;

        try
        {
            if (srcW == item.Width && srcH == item.Height && srcX == 0 && srcY == 0)
            {
                BitBlt(dstDc, 0, 0, item.Width, item.Height, item.MemDc, 0, 0, SrcCopy);
            }
            else if (srcX > 0 && srcY == 0 && srcW == item.Width - srcX && srcH == item.Height)
            {
                BitBlt(dstDc, 0, 0, srcW, srcH, item.MemDc, srcX, 0, SrcCopy);
            }
            else
            {
                SetStretchBltMode(dstDc, Halftone);
                StretchBlt(dstDc, 0, 0, item.Width, item.Height, item.MemDc, srcX, srcY, srcW, srcH, SrcCopy);
            }
        }
        finally
        {
            ReleaseDC(item.OverlayHwnd, dstDc);
        }
    }

    private void CleanupOnOwnerThread()
    {
        foreach (var item in _items)
        {
            if (item.OverlayHwnd != IntPtr.Zero)
            {
                DestroyWindow(item.OverlayHwnd);
                item.OverlayHwnd = IntPtr.Zero;
            }
        }
        ReleaseBitmaps();
    }

    private void ReleaseBitmaps()
    {
        foreach (var item in _items)
        {
            if (item.MemDc != IntPtr.Zero)
            {
                if (item.OldBitmap != IntPtr.Zero)
                {
                    SelectObject(item.MemDc, item.OldBitmap);
                    item.OldBitmap = IntPtr.Zero;
                }
                DeleteDC(item.MemDc);
                item.MemDc = IntPtr.Zero;
            }
            if (item.Bitmap != IntPtr.Zero)
            {
                DeleteObject(item.Bitmap);
                item.Bitmap = IntPtr.Zero;
            }
        }
        _items.Clear();
    }

    private static void PumpMessages()
    {
        while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1))
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            var wc = new WndClass
            {
                lpfnWndProc = WindowProc,
                hInstance = GetModuleHandle(null),
                lpszClassName = ClassName
            };
            RegisterClass(ref wc);
            _classRegistered = true;
        }
    }

    private static IntPtr DefWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) =>
        DefWindowProc(hwnd, msg, wParam, lParam);

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClass(ref WndClass lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? win);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg lpMsg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg lpMsg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int cx, int cy, IntPtr src, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
}
