using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 桌面舞台宿主。
///
/// WPF 的分层子窗口在 Progman 下不会参与桌面合成，窗口在但画面空。
/// 这里改成原生分层子窗口：WPF 只负责把舞台画成位图，GDI 负责贴到桌面层，
/// 再用颜色键抠掉背景，才能既在图标下面，又叠在视频壁纸上面。
/// </summary>
internal sealed class ShowStageHost : IDisposable
{
    private const string WindowClassName = "DimensionalRadioShowLayer";
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int StagePixelWidth = 1600;
    private const int StagePixelHeight = 900;
    private const int LwaColorKey = 0x00000001;
    private const int ColorKey = 0x00000000; // 透明背景按黑色键控

    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpFrameChanged = 0x0020;
    private const uint WmPaint = 0x000F;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmMouseActivate = 0x0021;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const int Halftone = 4;
    private const uint SrcCopy = 0x00CC0020;

    // 每块屏一个舞台实例，窗口过程按 hwnd 找对应实例来画。
    private static readonly Dictionary<IntPtr, ShowStageHost> Instances = new();
    private static bool _classRegistered;
    private static readonly WndProcDelegate WindowProcedure = WindowProc;

    private readonly ShowViewModel _viewModel;
    private readonly int _monitorIndex;
    private readonly DispatcherTimer _renderTimer;
    private readonly Thread _beatThread;
    private readonly object _compositionLock = new();
    private volatile bool _beatActive;
    private volatile bool _disposed;

    private IntPtr _handle;
    private IntPtr _desktopHost;
    private IntPtr _desktopInsertAfter;
    private IntPtr _memoryDc;
    private IntPtr _dib;
    private IntPtr _oldBitmap;
    private IntPtr _bits;

    private ShowStageView? _stageView;
    private RenderTargetBitmap? _renderTarget;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _windowWidth;
    private int _windowHeight;
    private volatile bool _attached;
    private volatile bool _visible;
    private bool _rendering;
    private bool _renderErrorLogged;
    private bool _gpuActive;
    private bool _gpuPending;
    private volatile int _sourceGeneration;
    private int _compositionGeneration;

    private ShowStageSource? _source;
    private ShowEffectChannel? _effects;
    private IntPtr _compositionDevice;
    private readonly Dispatcher _uiDispatcher = Dispatcher.CurrentDispatcher;
    private IntPtr _compositionTarget;
    private IntPtr _compositionVisual;
    private IntPtr _compositionSurface;
    private IntPtr _d3dDevice;
    private IntPtr _d3dContext;
    private IntPtr _dxgiDevice;
    private readonly float[] _spectrumScratch = new float[16];
    private static readonly float[] _silenceScratch = new float[16];

    public ShowStageHost(ShowViewModel viewModel, int monitorIndex)
    {
        _viewModel = viewModel;
        _monitorIndex = monitorIndex;

        _renderTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(800)
        };
        _renderTimer.Tick += (_, _) =>
        {
            if (_visible) RenderFrame();
        };

        // 鼓点、频谱这些高频推送统一交给一条专属后台线程，不用线程池也不用 UI Dispatcher：
        // 点扩展中心/其他插件、线程池繁忙时都能稳定按 30fps 采样，不跟着主线程一起卡。
        _beatThread = new Thread(BeatLoop)
        {
            IsBackground = true,
            Name = "次元电台演出音频推送",
            Priority = ThreadPriority.AboveNormal
        };
        _beatThread.Start();

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Progress.PropertyChanged += OnProgressPropertyChanged;
    }

    /// <summary>
    /// 专属推送线程主循环：稳定 33ms 一拍，按真实时间计时避免漂移；隐藏或暂停时低频休眠。
    /// </summary>
    private void BeatLoop()
    {
        var clock = new Stopwatch();
        long nextMs = 0;

        while (!_disposed)
        {
            if (!_beatActive || !_visible || !_viewModel.IsPlaying)
            {
                Thread.Sleep(20);
                clock.Reset();
                nextMs = 0;
                continue;
            }

            if (!clock.IsRunning) clock.Start();

            BeatTick();

            nextMs += 33;
            var remaining = nextMs - clock.ElapsedMilliseconds;
            if (remaining > 0)
            {
                Thread.Sleep((int)remaining);
            }
            else if (remaining < -66)
            {
                // 偶发长时间阻塞（系统休眠、调度挤压）后不补帧，直接重新对齐节奏
                clock.Restart();
                nextMs = 0;
            }
        }
    }

    private void BeatTick()
    {
        if (!_visible || _disposed || !_viewModel.IsPlaying) return;

        try
        {
            var source = _source;
            if (source is null) return;

            // 舞台线程自己拿不到音频服务，频谱只能在这边读好再塞过去；
            // 静音时也推一份空频谱，舞台那边才能分清「真的没声音」和「主线程正忙没推上来」
            if (_viewModel.ReadSpectrum(_spectrumScratch)) source.PushSpectrum(_spectrumScratch);
            else source.PushSpectrum(_silenceScratch);
            source.PushBeat(_viewModel.BeatPulse);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("演出层音频推送失败", exception);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_disposed || !_visible || !_attached) return;
        // 鼓点 60 冲自己走轻量通道，别触发整帧重建
        if (e.PropertyName == nameof(ShowViewModel.BeatPulse)) return;
        PushFrame();
    }

    private void OnProgressPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_disposed || !_visible || !_attached) return;
        PushFrame();
    }

    public bool IsVisible => _visible;

    /// <summary>建原生窗口并挂到 Progman 的图标层下面。</summary>
    public bool Prepare()
    {
        if (_handle != IntPtr.Zero) return _attached;

        var progman = FindDesktopHost();
        if (progman == IntPtr.Zero)
        {
            RadioLog.Warn("演出层：没有找到桌面 Progman");
            return false;
        }

        var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView == IntPtr.Zero)
        {
            RadioLog.Warn("演出层：没有找到桌面图标层 SHELLDLL_DefView");
            return false;
        }

        if (!RegisterWindowClass())
        {
            RadioLog.Warn("演出层：注册原生窗口类失败");
            return false;
        }

        var monitor = Monitors.Of(_monitorIndex);
        _desktopHost = progman;
        _desktopInsertAfter = defView;

        _handle = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            WindowClassName,
            string.Empty,
            WS_POPUP | WS_CLIPSIBLINGS,
            0, 0, monitor.Width, monitor.Height,
            IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

        if (_handle == IntPtr.Zero)
        {
            RadioLog.Warn("演出层：创建原生窗口失败");
            return false;
        }

        Instances[_handle] = this;
        SetParent(_handle, _desktopHost);
        var attachError = Marshal.GetLastWin32Error();
        var actualParent = GetAncestor(_handle, 1);
        if (actualParent != _desktopHost)
            RadioLog.Warn($"演出层 SetParent(Progman 0x{_desktopHost.ToInt64():X}) 未生效，actual=0x{actualParent.ToInt64():X}, err={attachError}");
        var style = GetWindowLongPtr(_handle, -16).ToInt64();
        SetWindowLongPtr(_handle, -16,
            (IntPtr)((style & ~(long)WS_POPUP) | WS_CHILD | WS_VISIBLE |
                     WS_CLIPSIBLINGS | WS_CLIPCHILDREN));

        SetLayeredWindowAttributes(_handle, ColorKey, 0, LwaColorKey);
        AttachToDesktop(monitor);

        // 源线程一就绪就会回调 OnSourceReady，先标好已挂载，别让 DirectComposition 误判成还没挂上。
        _attached = true;
        _source = CreateSource(monitor);

        // 舞台源窗口在后台线程建，主线程先用 GDI 顶着，源就绪后再切 DirectComposition。
        _gpuActive = false;
        _gpuPending = true;
        CreateRenderSurface(monitor.Width, monitor.Height);

        if (!_gpuActive) RenderFrame();
        else PushFrame();

        RadioLog.Info($"演出层已挂到桌面：Progman 0x{_desktopHost.ToInt64():X}，图标层 0x{_desktopInsertAfter.ToInt64():X}，合成={(_gpuActive ? "DirectComposition" : "GDI")}");
        return true;
    }

    public void Show()
    {
        if (_handle == IntPtr.Zero) return;

        var monitor = Monitors.Of(_monitorIndex);

        // Hide 会释放源窗口、合成层和 GDI 缓冲；再次显示时按首次挂载的同一条路径重建：
        // 先恢复 GDI 兜底，源窗口就绪后再升级到 DirectComposition。
        EnsureRenderSurface(monitor);
        if (_source is null)
        {
            ReleaseComposition();
            _gpuActive = false;
            _gpuPending = true;
            _source = CreateSource(monitor);
        }

        ShowWindow(_handle, SwShowNoActivate);
        _visible = true;
        _beatActive = true;
        _source?.Show();
        PlaceToMonitor(_monitorIndex);
        if (!_gpuActive)
        {
            RenderFrame();
            if (!_gpuPending) _renderTimer.Start();
        }
        else
        {
            PushFrame();
        }

        _effects?.Resume();
    }

    public void Hide()
    {
        _renderTimer.Stop();
        _beatActive = false;
        _visible = false;
        if (_handle != IntPtr.Zero) ShowWindow(_handle, SwHide);

        // 隐藏期间把舞台占用的资源全部还掉：合成层、特效线程、源窗口和 GDI 位图，
        // 恢复显示时 Show 会原样重建。所有释放顺序都是先拆上层引用再拆底层对象。
        ReleaseComposition();
        StopSource();
        _gpuActive = false;
        _gpuPending = false;
        ReleaseRenderSurface();
    }

    private ShowStageSource CreateSource(MonitorBounds monitor)
    {
        int generation;
        lock (_compositionLock) generation = ++_sourceGeneration;

        var source = new ShowStageSource(_viewModel);
        source.Ready += handle => OnSourceReady(source, generation, handle);
        source.Start(monitor);
        return source;
    }

    private void StopSource()
    {
        lock (_compositionLock) _sourceGeneration++;

        var source = _source;
        _source = null;
        source?.Dispose();
    }

    /// <summary>贴到指定显示器，坐标相对 Progman。</summary>
    public void PlaceToMonitor(int monitorIndex)
    {
        if (!_attached || _handle == IntPtr.Zero || _desktopHost == IntPtr.Zero || _desktopInsertAfter == IntPtr.Zero)
            return;

        var monitor = Monitors.Of(monitorIndex);
        if (!GetWindowRect(_desktopHost, out var hostRect)) return;

        _windowWidth = Math.Max(1, monitor.Width);
        _windowHeight = Math.Max(1, monitor.Height);

        if (_source is not null)
        {
            _source.SetMonitor(monitor);
        }

        if (!_gpuActive)
        {
            EnsureRenderSurface(monitor);
            RenderFrame();
        }

        // 换显示器 / 改分辨率时特效层的交换链尺寸得跟着走，不然图形会被拉伸
        _effects?.Resize(monitor.Width, monitor.Height);

        SetWindowPos(_handle, _desktopInsertAfter,
            monitor.Left - hostRect.Left,
            monitor.Top - hostRect.Top,
            monitor.Width,
            monitor.Height,
            SwpNoActivate);
    }

    private void AttachToDesktop(MonitorBounds monitor)
    {
        if (!GetWindowRect(_desktopHost, out var hostRect)) return;

        SetWindowPos(_handle, _desktopInsertAfter,
            monitor.Left - hostRect.Left,
            monitor.Top - hostRect.Top,
            monitor.Width,
            monitor.Height,
            SwpNoActivate | SwpShowWindow | SwpFrameChanged);
    }

    private bool TryCreateComposition(IntPtr sourceHandle, int generation)
    {
        lock (_compositionLock)
        {
            if (_disposed || !_attached || generation != _sourceGeneration ||
                sourceHandle == IntPtr.Zero || _handle == IntPtr.Zero)
                return false;

            // 调试开关：DIMRADIO_FX=off 完全不进 DirectComposition，用来量纯 WPF 基线
            if (string.Equals(Environment.GetEnvironmentVariable("DIMRADIO_FX"), "off", StringComparison.OrdinalIgnoreCase))
                return false;

            const int driverHardware = 1;
            const int createBgra = 0x20;
            const int sdkVersion = 7;
            var d3dResult = D3D11CreateDevice(IntPtr.Zero, driverHardware, IntPtr.Zero, createBgra,
                IntPtr.Zero, 0, sdkVersion, out _d3dDevice, out _, out _d3dContext);
            if (d3dResult != 0 || _d3dDevice == IntPtr.Zero)
            {
                RadioLog.Warn($"演出层：D3D11 设备创建失败 0x{d3dResult:X8}");
                return false;
            }

            var dxgiIid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            if (Marshal.QueryInterface(_d3dDevice, in dxgiIid, out _dxgiDevice) != 0 || _dxgiDevice == IntPtr.Zero)
            {
                RadioLog.Warn("演出层：拿不到 IDXGIDevice");
                ReleaseCompositionLocked();
                return false;
            }

            var iid = new Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
            var result = DCompositionCreateDevice(_dxgiDevice, ref iid, out _compositionDevice);
            if (result != 0 || _compositionDevice == IntPtr.Zero)
            {
                RadioLog.Warn($"演出层：DirectComposition 设备创建失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            result = CreateTarget(_compositionDevice, _handle, 0, out _compositionTarget);
            if (result != 0)
            {
                RadioLog.Warn($"演出层：DirectComposition 目标创建失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            result = CreateVisual(_compositionDevice, out _compositionVisual);
            if (result != 0)
            {
                RadioLog.Warn($"演出层：DirectComposition visual 创建失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            result = CreateSurfaceFromHwnd(_compositionDevice, sourceHandle, out _compositionSurface);
            if (result != 0)
            {
                RadioLog.Warn($"演出层：DirectComposition 源表面创建失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            result = SetVisualContent(_compositionVisual, _compositionSurface);
            if (result != 0)
            {
                RadioLog.Warn($"演出层：DirectComposition 内容绑定失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            result = SetTargetRoot(_compositionTarget, _compositionVisual);
            if (result != 0)
            {
                RadioLog.Warn($"演出层：DirectComposition 根节点绑定失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            // 特效层自己一张 swapchain，压在 WPF 表面上面当前景。建不起来不影响主画面，GDI 那条路照走。
            _effects = new ShowEffectChannel(_d3dDevice, _d3dContext, _dxgiDevice,
                _compositionDevice, _compositionTarget, _compositionVisual, _viewModel.ReadSpectrum,
                () => _viewModel.CurrentStageFx);
            if (!_effects.Create(_windowWidth, _windowHeight))
            {
                _effects.Dispose();
                _effects = null;
            }

            result = CommitComposition(_compositionDevice);
            if (result != 0)
            {
                RadioLog.Warn($"演出层：DirectComposition 提交失败 0x{result:X8}");
                ReleaseCompositionLocked();
                return false;
            }

            _compositionGeneration = generation;
            return true;
        }
    }

    private void ReleaseComposition()
    {
        lock (_compositionLock)
            ReleaseCompositionLocked();
    }

    /// <summary>只拆指定代的合成层：过期的源线程回调不能把后来新建的合成层一起拆掉。</summary>
    private void ReleaseCompositionIfGeneration(int generation)
    {
        lock (_compositionLock)
        {
            if (_compositionGeneration == generation) ReleaseCompositionLocked();
        }
    }

    private void ReleaseCompositionLocked()
    {
        _compositionGeneration = 0;

        // 特效层持有 composition 的 visual，必须先拆，否则根节点上挂着已经释放的对象
        if (_effects is not null)
        {
            _effects.DeviceLost -= OnEffectsDeviceLost;
            _effects.Dispose();
            _effects = null;
        }

        if (_compositionSurface != IntPtr.Zero)
        {
            Marshal.Release(_compositionSurface);
            _compositionSurface = IntPtr.Zero;
        }

        if (_compositionVisual != IntPtr.Zero)
        {
            Marshal.Release(_compositionVisual);
            _compositionVisual = IntPtr.Zero;
        }

        if (_compositionTarget != IntPtr.Zero)
        {
            Marshal.Release(_compositionTarget);
            _compositionTarget = IntPtr.Zero;
        }

        if (_compositionDevice != IntPtr.Zero)
        {
            Marshal.Release(_compositionDevice);
            _compositionDevice = IntPtr.Zero;
        }

        if (_dxgiDevice != IntPtr.Zero)
        {
            Marshal.Release(_dxgiDevice);
            _dxgiDevice = IntPtr.Zero;
        }

        if (_d3dContext != IntPtr.Zero)
        {
            Marshal.Release(_d3dContext);
            _d3dContext = IntPtr.Zero;
        }

        if (_d3dDevice != IntPtr.Zero)
        {
            Marshal.Release(_d3dDevice);
            _d3dDevice = IntPtr.Zero;
        }
    }

    private static IntPtr VtableMethod(IntPtr instance, int index) =>
        Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size);

    private static int CreateTarget(IntPtr device, IntPtr hwnd, int topmost, out IntPtr target)
    {
        var method = Marshal.GetDelegateForFunctionPointer<CreateTargetDelegate>(VtableMethod(device, 6));
        return method(device, hwnd, topmost, out target);
    }

    private static int CreateVisual(IntPtr device, out IntPtr visual)
    {
        var method = Marshal.GetDelegateForFunctionPointer<CreateVisualDelegate>(VtableMethod(device, 7));
        return method(device, out visual);
    }

    private static int CreateSurfaceFromHwnd(IntPtr device, IntPtr hwnd, out IntPtr surface)
    {
        var method = Marshal.GetDelegateForFunctionPointer<CreateSurfaceDelegate>(VtableMethod(device, 11));
        return method(device, hwnd, out surface);
    }

    private static int SetVisualContent(IntPtr visual, IntPtr surface)
    {
        var method = Marshal.GetDelegateForFunctionPointer<SetContentDelegate>(VtableMethod(visual, 15));
        return method(visual, surface);
    }

    private static int SetTargetRoot(IntPtr target, IntPtr visual)
    {
        var method = Marshal.GetDelegateForFunctionPointer<SetRootDelegate>(VtableMethod(target, 3));
        return method(target, visual);
    }

    private static int CommitComposition(IntPtr device)
    {
        var method = Marshal.GetDelegateForFunctionPointer<CommitDelegate>(VtableMethod(device, 3));
        return method(device);
    }

    private void CreateRenderSurface(int width, int height)
    {
        _windowWidth = Math.Max(1, width);
        _windowHeight = Math.Max(1, height);
        _pixelWidth = StagePixelWidth;
        _pixelHeight = StagePixelHeight;

        _stageView ??= new ShowStageView { DataContext = _viewModel };
        _renderTarget = new RenderTargetBitmap(_pixelWidth, _pixelHeight, 96, 96, PixelFormats.Pbgra32);

        ReleaseGdiSurface();

        _memoryDc = CreateCompatibleDC(IntPtr.Zero);
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = _pixelWidth,
                Height = -_pixelHeight,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
                SizeImage = _pixelWidth * _pixelHeight * 4
            }
        };

        _dib = CreateDIBSection(_memoryDc, ref info, 0, out _bits, IntPtr.Zero, 0);
        _oldBitmap = _dib != IntPtr.Zero ? SelectObject(_memoryDc, _dib) : IntPtr.Zero;
    }

    private void EnsureRenderSurface(MonitorBounds monitor)
    {
        if (_stageView is not null && _renderTarget is not null &&
            _memoryDc != IntPtr.Zero && _dib != IntPtr.Zero)
            return;

        CreateRenderSurface(monitor.Width, monitor.Height);
    }

    private void ReleaseGdiSurface()
    {
        if (_memoryDc != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero)
            {
                SelectObject(_memoryDc, _oldBitmap);
                _oldBitmap = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero)
            {
                DeleteObject(_dib);
                _dib = IntPtr.Zero;
            }
            DeleteDC(_memoryDc);
            _memoryDc = IntPtr.Zero;
        }
        else if (_dib != IntPtr.Zero)
        {
            DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }

        _oldBitmap = IntPtr.Zero;
        _bits = IntPtr.Zero;
    }

    private void ReleaseRenderSurface()
    {
        ReleaseGdiSurface();
        _renderTarget = null;
        if (_stageView is not null)
        {
            // 舞台视图订阅了 ViewModel 的属性变化，丢掉引用前先退订，否则每隐藏一次就漏一份视图。
            _stageView.DetachSource();
            _stageView = null;
        }
    }

    private void RenderFrame()
    {
        if (_gpuActive) return;
        if (_rendering || _memoryDc == IntPtr.Zero || _bits == IntPtr.Zero ||
            _stageView is null || _renderTarget is null)
            return;

        _rendering = true;
        try
        {
            _stageView.Measure(new Size(_pixelWidth, _pixelHeight));
            _stageView.Arrange(new Rect(0, 0, _pixelWidth, _pixelHeight));
            _stageView.UpdateLayout();

            _renderTarget.Render(_stageView);
            _renderTarget.CopyPixels(new Int32Rect(0, 0, _pixelWidth, _pixelHeight), _bits,
                _pixelWidth * 4 * _pixelHeight, _pixelWidth * 4);

            if (_handle != IntPtr.Zero)
            {
                InvalidateRect(_handle, IntPtr.Zero, false);
                UpdateWindow(_handle);
            }
        }
        catch (Exception exception)
        {
            if (!_renderErrorLogged)
            {
                _renderErrorLogged = true;
                RadioLog.Error($"演出层渲染失败：{exception}");
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>把 GDI 过渡层的位图清成透明色，别让旧帧从 DirectComposition 底下透出来。</summary>
    private void ClearGdiSurface()
    {
        if (_bits == IntPtr.Zero) return;

        var length = (UIntPtr)(uint)(_pixelWidth * _pixelHeight * 4);
        RtlZeroMemory(_bits, length);

        if (_handle != IntPtr.Zero)
        {
            InvalidateRect(_handle, IntPtr.Zero, false);
            UpdateWindow(_handle);
        }
    }

    private void Paint(IntPtr hwnd)
    {
        if (_memoryDc == IntPtr.Zero) return;

        var paint = new PaintStruct();
        var dc = BeginPaint(hwnd, ref paint);
        SetStretchBltMode(dc, Halftone);
        SetBrushOrgEx(dc, 0, 0, IntPtr.Zero);
        StretchBlt(dc, 0, 0, _windowWidth, _windowHeight,
            _memoryDc, 0, 0, _pixelWidth, _pixelHeight, SrcCopy);
        EndPaint(hwnd, ref paint);
    }

    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmNcHitTest) return new IntPtr(-1);
        if (msg == WmMouseActivate) return new IntPtr(3);
        if (msg == WmEraseBkgnd) return new IntPtr(1);

        if (msg == WmPaint)
        {
            if (Instances.TryGetValue(hwnd, out var host)) host.Paint(hwnd);
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static bool RegisterWindowClass()
    {
        if (_classRegistered) return true;

        var wc = new WindowClassEx
        {
            Size = Marshal.SizeOf<WindowClassEx>(),
            Style = 0x0002 | 0x0001, // CS_HREDRAW | CS_VREDRAW
            WndProc = Marshal.GetFunctionPointerForDelegate(WindowProcedure),
            Instance = GetModuleHandle(null),
            ClassName = WindowClassName
        };

        if (RegisterClassEx(ref wc) == 0)
        {
            RadioLog.Warn($"演出层：注册窗口类失败，错误码 {Marshal.GetLastWin32Error()}，结构大小 {Marshal.SizeOf<WindowClassEx>()}");
            return false;
        }
        _classRegistered = true;
        return true;
    }

    private static IntPtr FindDesktopHost()
    {
        var progman = GetShellWindow();
        if (progman != IntPtr.Zero && GetWindowClass(progman) == "Progman")
            return progman;
        return FindWindow("Progman", null);
    }

    private static string GetWindowClass(IntPtr hwnd)
    {
        var buffer = new char[64];
        var length = GetClassName(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    private void OnSourceReady(ShowStageSource source, int generation, IntPtr handle)
    {
        // 舞台源就绪和 DirectComposition 初始化都很重，别压在 UI 线程上。
        _ = Task.Run(() =>
        {
            var success = TryCreateComposition(handle, generation);

            _uiDispatcher.BeginInvoke(() =>
            {
                if (_disposed || !_attached || !ReferenceEquals(_source, source) ||
                    generation != _sourceGeneration || source.Handle != handle)
                {
                    if (success) ReleaseCompositionIfGeneration(generation);
                    return;
                }

                _gpuPending = false;
                if (success)
                {
                    // 清掉 GDI 那一层，否则 DirectComposition 的透明区域会把旧文字透出来。
                    ClearGdiSurface();
                    _gpuActive = true;
                    _renderTimer.Stop();
                    if (_effects is not null) _effects.DeviceLost += OnEffectsDeviceLost;
                    RadioLog.Info("演出层已切换到 DirectComposition");
                    if (_visible) PushFrame();
                    else _effects?.Suspend();
                }
                else
                {
                    RadioLog.Warn("演出层：舞台源就绪但 DirectComposition 失败，继续用 GDI");
                    source.Dispose();
                    if (ReferenceEquals(_source, source)) _source = null;
                    if (_visible)
                    {
                        RenderFrame();
                        _renderTimer.Start();
                    }
                }
            }, DispatcherPriority.Render);
        });
    }

    private void PushFrame()
    {
        var source = _source;
        if (source is null) return;

        var frame = BuildFrame();
        _effects?.SetScene((float)frame.StageOpacity, ParseAccent(frame.CoverAccentHex),
            (float)frame.ProgressFraction, frame.EffectTitle, frame.LyricText,
            (float)frame.BackgroundOpacity, frame.IsGlassBackdrop, frame.BlockDesktop,
            frame.IsBackdropVisible, (float)_viewModel.EffectOpacity);
        source.Push(frame);
    }

    /// <summary>封面主色转成归一化 RGB，给特效当调色用。</summary>
    private static Vector4 ParseAccent(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Vector4.Zero;

        var text = hex.TrimStart('#');
        if (text.Length == 8) text = text[2..];
        if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            return Vector4.Zero;

        return new Vector4(
            ((value >> 16) & 0xFF) / 255f,
            ((value >> 8) & 0xFF) / 255f,
            (value & 0xFF) / 255f,
            1f);
    }

    private StageSceneFrame BuildFrame()
    {
        var cover = _viewModel.Cover;
        // 位图在主线程生成，冻结后再交给舞台线程，避免跨线程访问共享的 WPF 对象。
        if (cover is Freezable freezable && freezable.CanFreeze && !freezable.IsFrozen)
            freezable.Freeze();

        return new StageSceneFrame
        {
            ShowName = _viewModel.ShowName,
            ShowEnglishName = _viewModel.ShowEnglishName,
            PlaybackStateText = _viewModel.PlaybackStateText,
            StageOpacity = _viewModel.StageOpacity,
            BackgroundOpacity = _viewModel.BackgroundOpacity,
            ContentScale = _viewModel.ContentScale,
            IsGlassBackdrop = _viewModel.IsGlassBackdrop,
            IsArtworkBackdrop = _viewModel.IsArtworkBackdrop,
            IsBackdropVisible = _viewModel.IsBackdropVisible,
            IsCoverVisible = _viewModel.IsCoverVisible,
            IsLyricVisible = _viewModel.IsLyricVisible,
            IsTranslationVisible = _viewModel.IsTranslationVisible,
            IsRomanizationVisible = _viewModel.IsRomanizationVisible,
            IsProgressVisible = _viewModel.IsProgressVisible,
            ShowStageHeader = _viewModel.ShowStageHeader,
            IsPlaying = _viewModel.IsPlaying,
            IsVinyl = _viewModel.IsVinyl,
            Layout = _viewModel.Layout,
            Scene = _viewModel.Scene,
            SpectrumStyle = _viewModel.SpectrumStyle,
            BlockDesktop = _viewModel.BlockDesktop,
            ShowLyrics = _viewModel.ShowLyrics,
            LyricsPanel = _viewModel.LyricsPanel,
            CoverColumnWidth = _viewModel.CoverColumnWidth,
            Cover = cover,
            CoverAccentHex = _viewModel.CoverAccentHex,
            VinylColor = _viewModel.VinylColor,
            Title = _viewModel.Title,
            EffectTitle = _viewModel.EffectTitle,
            Artist = _viewModel.Artist,
            Album = _viewModel.Album,
            SourceName = _viewModel.SourceName,
            LyricText = _viewModel.LyricText,
            LyricTranslation = _viewModel.LyricTranslation,
            LyricRomanization = _viewModel.LyricRomanization,
            ProgressFraction = _viewModel.Progress.Fraction,
            ProgressPosition = _viewModel.Progress.PositionText,
            ProgressDuration = _viewModel.Progress.DurationText,
            ProgressRemaining = _viewModel.Progress.RemainingText,
            // 背景交给 D3D 画，WPF 那层收起，特效才露得出来。
            // Artwork 底要封面原图，D3D 拿不到，那种情况还是 WPF 画
            HideBackdrop = _gpuActive && _effects?.UsesGpuBackdrop == true && !_viewModel.IsArtworkBackdrop,
            BeatPulse = _viewModel.BeatPulse
        };
    }

    private void OnEffectsDeviceLost()
    {
        int generation;
        lock (_compositionLock) generation = _compositionGeneration;

        _uiDispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_attached) return;

            // 已经隐藏重建或换过一代合成层时，这次设备丢失通知过期了，别拆掉新层。
            lock (_compositionLock)
            {
                if (_compositionGeneration != generation) return;
            }

            RadioLog.Warn("演出层：检测到 GPU 设备丢失，回退到 GDI 渲染");
            _gpuActive = false;
            _gpuPending = false;
            ReleaseComposition();
            if (_visible)
            {
                RenderFrame();
                _renderTimer.Start();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _attached = false;

        _renderTimer.Stop();
        _beatActive = false;
        _visible = false;

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Progress.PropertyChanged -= OnProgressPropertyChanged;

        ReleaseComposition();

        StopSource();

        if (_handle != IntPtr.Zero)
        {
            Instances.Remove(_handle);
            DestroyWindow(_handle);
            _handle = IntPtr.Zero;
        }

        ReleaseRenderSurface();

        _attached = false;
        _desktopHost = IntPtr.Zero;
        _desktopInsertAfter = IntPtr.Zero;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTargetDelegate(IntPtr device, IntPtr hwnd, int topmost, out IntPtr target);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVisualDelegate(IntPtr device, out IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSurfaceDelegate(IntPtr device, IntPtr hwnd, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetContentDelegate(IntPtr visual, IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRootDelegate(IntPtr target, IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CommitDelegate(IntPtr device);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr Hdc;
        public bool Erase;
        public NativeRect Paint;
        public bool Restore;
        public bool IncUpdate;
        public byte Reserved0, Reserved1, Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public int Colors;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public int Size;
        public int Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory")]
    private static extern void RtlZeroMemory(IntPtr destination, UIntPtr length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height,
        uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, int colorKey, byte alpha, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, ref PaintStruct paint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hwnd, ref PaintStruct paint);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, int usage, out IntPtr bits,
        IntPtr section, int offset);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr destDc, int x, int y, int width, int height,
        IntPtr sourceDc, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint rop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, char[] buffer, int maxCount);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software,
        int flags, IntPtr featureLevels, int featureLevelCount, int sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("dcomp.dll")]
    private static extern int DCompositionCreateDevice(IntPtr dxgiDevice, ref Guid iid, out IntPtr device);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();
}
