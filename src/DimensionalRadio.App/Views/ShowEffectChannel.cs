using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 演出特效通道：自己一张交换链，作为顶层 visual 压在 WPF 表面之上。
/// 管线、清屏、常量缓冲和提交归它管，具体画什么交给 <see cref="IStageEffect"/>。
/// </summary>
internal sealed class ShowEffectChannel : IDisposable
{
    private const int ConstantBufferSize = 112;
    private const int SpectrumBandCount = 16;
    private const int MaxRenderWidth = 1600;
    private const int MaxRenderHeight = 900;
    private const int MinFrameMs = 32;
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);

    public event Action? DeviceLost;

    private readonly IntPtr _device;
    private readonly IntPtr _context;
    private readonly IntPtr _dxgiDevice;
    private readonly IntPtr _compositionDevice;
    private readonly IntPtr _compositionTarget;
    private readonly IntPtr _wpfVisual;
    private readonly Func<Span<float>, bool>? _readSpectrum;
    private readonly Func<StageFx>? _readStageFx;
    private readonly Thread _renderThread;
    private readonly object _pipeLock = new();
    private readonly object _sceneLock = new();

    private readonly List<IStageEffect> _effects = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly float[] _clearColor = [0f, 0f, 0f, 0f];
    private readonly byte[] _constantData = new byte[ConstantBufferSize];
    private readonly float[] _spectrum = new float[SpectrumBandCount];
    private readonly float[] _energy = new float[3];   // low / mid / high

    private IntPtr _swapChain;
    private IntPtr _renderTarget;
    private IntPtr _constantBuffer;
    private IntPtr _screenFxBuffer;
    private IntPtr _visual;
    private IntPtr _groupVisual;
    private IntPtr _premultipliedBlend;
    private IntPtr _additiveBlend;
    private IntPtr _cullNone;
    private bool _visualAttached = true;
    private SpriteAtlas? _atlas;
    private ParticleBatch? _particles;
    private StageContext? _stage;
    private StageDrawContext? _draw;
    private float _beat;
    private float _previousLow;
    private float _intensity = 1f;
    private Vector4 _dominantColor;
    private float _songProgress;
    private string _title = string.Empty;
    private string _lyric = string.Empty;
    private int _lyricGeneration;
    private float _lyricChangedAt;
    private StagePresetCatalog? _presetCatalog;
    private StagePresetProfile _profile = StagePresetProfile.Empty;
    private StagePresetProfile? _debugProfile;
    private StageFx _appliedFx = StageFx.None;
    private BackdropEffect? _backdrop;
    private StardustEffect? _stardust;
    private float _backdropOpacity = 1f;
    private bool _backdropGlass;
    private bool _backdropBlock;
    private bool _backdropVignette;
    private float _effectOpacity = 1f;
    private string _presetTitle = string.Empty;
    private float _visibility;
    private uint _syncInterval = 1;
    private int _targetWidth;
    private int _targetHeight;
    private int _width;
    private int _height;
    private float _lastSeconds;
    private volatile bool _idle;
    private volatile bool _running;
    private volatile bool _disposed;

    public ShowEffectChannel(IntPtr device, IntPtr context, IntPtr dxgiDevice,
        IntPtr compositionDevice, IntPtr compositionTarget, IntPtr wpfVisual,
        Func<Span<float>, bool>? readSpectrum, Func<StageFx>? readStageFx = null)
    {
        _device = device;
        _context = context;
        _dxgiDevice = dxgiDevice;
        _compositionDevice = compositionDevice;
        _compositionTarget = compositionTarget;
        _wpfVisual = wpfVisual;
        _readSpectrum = readSpectrum;
        _readStageFx = readStageFx;

        // 宿主来自舞台线程的回调，那儿没有消息循环，DispatcherTimer 只会跑第一次
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "ShowEffectRender"
        };
    }

    public bool IsReady { get; private set; }

    /// <summary>背景由 D3D 画的时候，WPF 那层背景要收起，不然会把特效挡死。</summary>
    public bool UsesGpuBackdrop => _backdrop is not null;

    /// <summary>建交换链、常量和 visual 树。哪一步塌了都把自己拆干净，别连累 GDI 兜底。</summary>
    public bool Create(int width, int height)
    {
        _targetWidth = Math.Max(1, width);
        _targetHeight = Math.Max(1, height);
        (_width, _height) = ComputeRenderSize(_targetWidth, _targetHeight);

        _swapChain = D3D11.CreateCompositionSwapChain(_dxgiDevice, _device, _width, _height);
        if (_swapChain == IntPtr.Zero) return Fail("交换链");

        _renderTarget = D3D11.CreateBackBufferRenderTargetView(_device, _swapChain);
        if (_renderTarget == IntPtr.Zero) return Fail("渲染目标");

        _constantBuffer = D3D11.CreateConstantBuffer(_device, ConstantBufferSize);
        if (_constantBuffer == IntPtr.Zero) return Fail("常量缓冲");

        _premultipliedBlend = D3D11.CreatePremultipliedBlend(_device);
        _additiveBlend = D3D11.CreateAdditiveBlend(_device);
        _cullNone = D3D11.CreateCullNoneRasterizer(_device);
        if (_premultipliedBlend == IntPtr.Zero || _additiveBlend == IntPtr.Zero ||
            _cullNone == IntPtr.Zero) return Fail("混合状态");

        // 按显示器刷新率取整数分频，把帧率控制在 ~30fps
        var refreshRate = QueryRefreshRate();
        _syncInterval = (uint)Math.Clamp((int)Math.Round(refreshRate / 30.0), 1, 4);
        RadioLog.Info($"演出特效层：刷新率 {refreshRate}Hz，Present 间隔 {_syncInterval}");

        // 图集只有 sprite 验证页用得上，正式特效全走 SDF，别白烤一张贴图占显存
        var mode = Environment.GetEnvironmentVariable("DIMRADIO_FX");
        _atlas = string.Equals(mode, "sprite", StringComparison.OrdinalIgnoreCase)
            ? SpriteAtlas.TryBake(_device)
            : null;

        _particles = new ParticleBatch(_device, _atlas);
        if (!_particles.IsReady) return Fail("粒子批");

        // 全屏特效的私有参数，b1。没有全屏效果挂载时也就是块闲置的 96 字节
        _screenFxBuffer = D3D11.CreateConstantBuffer(_device, 96);

        _stage = new StageContext
        {
            Device = _device,
            Context = _context,
            Width = _width,
            Height = _height,
            Particles = _particles,
            Atlas = _atlas
        };
        _draw = new StageDrawContext
        {
            Device = _device,
            Context = _context,
            Width = _width,
            Height = _height,
            PremultipliedBlend = _premultipliedBlend,
            AdditiveBlend = _additiveBlend,
            ScreenFxBuffer = _screenFxBuffer
        };

        // 正式路径全部建好，由预设调度决定谁上场。DIMRADIO_FX 只做单层调试覆盖
        _presetCatalog = StagePresetCatalog.Load();

        switch (mode?.ToLowerInvariant())
        {
            case "test":
                _effects.Add(new ParticleTestEffect());
                break;
            case "sprite":
                _effects.Add(new SpriteProbeEffect());
                break;
            case "snow":
                _effects.Add(new SnowEffect());
                _debugProfile = new StagePresetProfile(true, false, false, false, PvOverlayModules.None);
                break;
            case "stardust":
                _effects.Add(new StardustEffect());
                _debugProfile = new StagePresetProfile(false, true, false, false, PvOverlayModules.None);
                break;
            case "firework":
                _effects.Add(new FireworkEffect());
                _debugProfile = new StagePresetProfile(false, false, true, false, PvOverlayModules.None);
                break;
            case "pulse":
                _effects.Add(new LyricBurstEffect());
                _debugProfile = new StagePresetProfile(false, false, false, true, PvOverlayModules.None);
                break;
            case "glow":
                _effects.Add(new PvOverlayEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.Shockwave | PvOverlayModules.EdgeGlow | PvOverlayModules.Sweep);
                break;
            case "decor":
                _effects.Add(new PvOverlayEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.HudFrame | PvOverlayModules.SpeedLines |
                    PvOverlayModules.Ticks | PvOverlayModules.ScanLines | PvOverlayModules.Spectrum);
                break;
            case "cyber":
                _effects.Add(new LyricBurstEffect());
                _effects.Add(new PvOverlayEffect());
                _debugProfile = new StagePresetProfile(false, false, false, true,
                    PvOverlayModules.PerspectiveGrid | PvOverlayModules.HudFrame |
                    PvOverlayModules.ScanLines | PvOverlayModules.Shockwave |
                    PvOverlayModules.Sweep | PvOverlayModules.Ticks | PvOverlayModules.SpeedLines);
                break;
            case "pop":
                _effects.Add(new LyricBurstEffect());
                _effects.Add(new PvOverlayEffect());
                _debugProfile = new StagePresetProfile(false, false, false, true,
                    PvOverlayModules.Halftone | PvOverlayModules.SpeedLines | PvOverlayModules.Shockwave);
                break;
            case "cinema":
                _effects.Add(new PvOverlayEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.Vignette | PvOverlayModules.Letterbox |
                    PvOverlayModules.EdgeGlow | PvOverlayModules.Sweep);
                break;
            case "hysteric":
                _effects.Add(new StageTemplateEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.None, StageTemplateStyle.Hysteric);
                break;
            case "popstripes":
                _effects.Add(new StageTemplateEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.None, StageTemplateStyle.PopStripes);
                break;
            case "blueprint":
                _effects.Add(new LyricBurstEffect());
                _effects.Add(new StageTemplateEffect());
                _debugProfile = new StagePresetProfile(false, false, false, true,
                    PvOverlayModules.None, StageTemplateStyle.Blueprint);
                break;
            case "ruler":
                _effects.Add(new RulerBlocksEffect());
                _effects.Add(new StageTemplateEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.None, StageTemplateStyle.Ruler);
                break;
            case "holo":
                _effects.Add(new PvShowEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.None, null, PvShowStyle.HoloScope);
                break;
            case "crime":
                _effects.Add(new PvShowEffect());
                _debugProfile = new StagePresetProfile(false, false, false, false,
                    PvOverlayModules.None, null, PvShowStyle.CrimeScene);
                break;
            case "full":
                _effects.Add(new SnowEffect());
                _effects.Add(new StardustEffect());
                _effects.Add(new FireworkEffect());
                _effects.Add(new LyricBurstEffect());
                _effects.Add(new RulerBlocksEffect());
                _effects.Add(new PvOverlayEffect());
                _effects.Add(new StageTemplateEffect());
                _effects.Add(new PvShowEffect());
                _debugProfile = new StagePresetProfile(true, true, true, true,
                    PvOverlayModules.HudFrame | PvOverlayModules.SpeedLines | PvOverlayModules.ScanLines |
                    PvOverlayModules.Shockwave | PvOverlayModules.EdgeGlow | PvOverlayModules.Sweep |
                    PvOverlayModules.Ticks | PvOverlayModules.Spectrum | PvOverlayModules.Letterbox |
                    PvOverlayModules.PerspectiveGrid | PvOverlayModules.Halftone | PvOverlayModules.Vignette,
                    StageTemplateStyle.Hysteric);
                break;
            default:
                // 背景垫在最前，先把它画进 swapchain，粒子全屏层叠在上面
                _backdrop = new BackdropEffect();
                _effects.Add(_backdrop);
                _effects.Add(new SnowEffect());
                _stardust = new StardustEffect();
                _effects.Add(_stardust);
                _effects.Add(new FireworkEffect());
                _effects.Add(new LyricBurstEffect());
                _effects.Add(new RulerBlocksEffect());
                _effects.Add(new PvOverlayEffect());
                _effects.Add(new StageTemplateEffect());
                _effects.Add(new PvShowEffect());
                break;
        }

        ResolveProfile(string.Empty);

        RadioLog.Info($"演出特效：挂载 {_effects.Count} 层{(mode is null ? "（跟随预设）" : $"（调试 {mode}）")}");
        foreach (var effect in _effects) effect.OnInit(_stage);

        if (!CreateVisualTree()) return Fail("visual");

        IsReady = true;

        lock (_pipeLock)
        {
            Render();
            Commit();
        }

        _running = true;
        _renderThread.Start();

        RadioLog.Info($"演出特效层已就绪：{_width}×{_height}（缩放至 {_targetWidth}×{_targetHeight}）");
        return true;
    }

    /// <summary>换显示器或改分辨率时重建缓冲。着色器一个都不用重编，宽高比走常量缓冲。</summary>
    public void Resize(int width, int height)
    {
        if (_disposed || !IsReady || _swapChain == IntPtr.Zero) return;

        var targetW = Math.Max(1, width);
        var targetH = Math.Max(1, height);
        var (renderW, renderH) = ComputeRenderSize(targetW, targetH);

        lock (_pipeLock)
        {
            if (targetW == _targetWidth && targetH == _targetHeight) return;

            _targetWidth = targetW;
            _targetHeight = targetH;

            if (renderW != _width || renderH != _height)
            {
                ReleaseRenderTarget();

                // BufferCount 传 0 表示沿用原来的双缓冲
                var result = D3D11.ResizeBuffers(_swapChain, 0, (uint)renderW, (uint)renderH);
                if (result != 0)
                {
                    RadioLog.Warn($"演出特效层：调整缓冲尺寸失败 0x{result:X8}");
                    return;
                }

                _width = renderW;
                _height = renderH;

                _renderTarget = D3D11.CreateBackBufferRenderTargetView(_device, _swapChain);
                if (_renderTarget == IntPtr.Zero)
                {
                    RadioLog.Warn("演出特效层：换尺寸后重建渲染目标失败");
                    return;
                }

                _stage!.Width = renderW;
                _stage.Height = renderH;
                _draw!.Width = renderW;
                _draw.Height = renderH;

                foreach (var effect in _effects) effect.OnResize(renderW, renderH);
            }

            ApplyVisualScale();
            Render();
            Commit();
        }

        RadioLog.Info($"演出特效层已换尺寸：{_width}×{_height}（缩放至 {_targetWidth}×{_targetHeight}）");
    }

    private static (int Width, int Height) ComputeRenderSize(int targetW, int targetH)
    {
        if (targetW <= MaxRenderWidth && targetH <= MaxRenderHeight)
            return (targetW, targetH);

        var scale = Math.Min((double)MaxRenderWidth / targetW, (double)MaxRenderHeight / targetH);
        var w = Math.Max(2, ((int)Math.Round(targetW * scale)) & ~1);
        var h = Math.Max(2, ((int)Math.Round(targetH * scale)) & ~1);
        return (w, h);
    }

    /// <summary>演出层收起来时停绘，别在看不见的时候还 30 帧空转。</summary>
    public void Suspend()
    {
        if (_disposed || !IsReady) return;

        _running = false;

        lock (_pipeLock)
        {
            _idle = true;
            RenderIdle();
        }
    }

    public void Resume()
    {
        if (_disposed || !IsReady) return;

        _idle = false;
        _running = true;
    }

    /// <summary>主线程推过来的场景状态，不用每帧都变，变了就塞一次。</summary>
    public void SetScene(float intensity, Vector4 dominantColor, float songProgress,
        string? title = null, string? lyric = null,
        float backdropOpacity = 1f, bool glass = false, bool blockDesktop = false, bool vignette = false,
        float effectOpacity = 1f)
    {
        // 用自己的一把锁，别和渲染线程的 Present 抢
        lock (_sceneLock)
        {
            var nextIntensity = Math.Clamp(intensity, 0f, 1f);
            var nextBackdropOpacity = Math.Clamp(backdropOpacity, 0f, 1f);
            if (!nextIntensity.Equals(_intensity) ||
                !nextBackdropOpacity.Equals(_backdropOpacity) ||
                !_dominantColor.Equals(dominantColor) ||
                glass != _backdropGlass ||
                blockDesktop != _backdropBlock ||
                vignette != _backdropVignette)
            {
                _idle = false;
            }

            _intensity = nextIntensity;
            _dominantColor = dominantColor;
            _songProgress = Math.Clamp(songProgress, 0f, 1f);
            _backdropOpacity = nextBackdropOpacity;
            _backdropGlass = glass;
            _backdropBlock = blockDesktop;
            _backdropVignette = vignette;

            // 亮度是滑杆拖出来的，变了得把空转的渲染线程叫醒
            var nextEffect = Math.Clamp(effectOpacity, 0f, 1f);
            if (!nextEffect.Equals(_effectOpacity))
            {
                _effectOpacity = nextEffect;
                _idle = false;
            }

            // 换歌得把 idle 叫醒。渲染线程空转时压根不进 Render，光改状态它看不见
            if (title is not null && !string.Equals(_title, title, StringComparison.Ordinal))
            {
                _title = title;
                _idle = false;
            }

            if (lyric is not null && !string.Equals(_lyric, lyric, StringComparison.Ordinal))
            {
                _lyric = lyric;
                _lyricGeneration++;
                _lyricChangedAt = (float)_clock.Elapsed.TotalSeconds;
                _idle = false;
            }
        }
    }

    private void RenderLoop()
    {
        while (!_disposed)
        {
            if (!_running || _idle)
            {
                // 空载也得瞅一眼套装：放着歌但当前套装不带特效时这里在睡，
                // 用户在演出页切到全息这类套装，只有发现差异才醒得过来
                if (_running && _idle && (_readStageFx?.Invoke() ?? StageFx.None) != _appliedFx)
                {
                    _idle = false;
                    continue;
                }

                Thread.Sleep(50);
                continue;
            }

            try
            {
                var frameStart = _clock.ElapsedMilliseconds;
                lock (_pipeLock) Render();
                var elapsed = _clock.ElapsedMilliseconds - frameStart;
                if (elapsed < MinFrameMs) Thread.Sleep((int)(MinFrameMs - elapsed));
            }
            catch (Exception exception)
            {
                RadioLog.Warn("演出特效层渲染失败", exception);
                Thread.Sleep(200);
            }
        }
    }

    private bool Fail(string stage)
    {
        RadioLog.Warn($"演出特效层：{stage} 没建起来，退回纯 WPF 合成");
        Dispose();
        return false;
    }

    private bool CreateVisualTree()
    {
        var hr = Vt<CreateVisualDelegate>(_compositionDevice, 7)(_compositionDevice, out _visual);
        if (hr != 0) return false;

        hr = Vt<SetContentDelegate>(_visual, 15)(_visual, _swapChain);
        if (hr != 0) return false;

        hr = Vt<CreateVisualDelegate>(_compositionDevice, 7)(_compositionDevice, out _groupVisual);
        if (hr != 0) return false;

        // 得先把根换成空组，WPF 表面才是自由身。直接往树上挂一个还是根的 visual 会吃 E_INVALIDARG。
        hr = Vt<SetRootDelegate>(_compositionTarget, 3)(_compositionTarget, _groupVisual);
        if (hr != 0) return false;

        // WPF 表面在上，特效垫在它下面，文字和封面才压得住。
        // 背景也画在同一张 swapchain 里，Draw 顺序上排在特效前面
        hr = Vt<AddVisualDelegate>(_groupVisual, 16)(_groupVisual, _wpfVisual, 0, IntPtr.Zero);
        if (hr != 0) return false;

        ApplyVisualScale();
        return Vt<AddVisualDelegate>(_groupVisual, 16)(_groupVisual, _visual, 0, _wpfVisual) == 0;
    }

    private void ApplyVisualScale()
    {
        if (_visual == IntPtr.Zero || _width <= 0 || _height <= 0) return;

        var hrMode = Vt<SetBitmapInterpolationModeDelegate>(_visual, 11)(_visual, 1);
        var matrix = Matrix3x2.CreateScale((float)_targetWidth / _width, (float)_targetHeight / _height);
        // MSVC COM 虚表中同组重载逆序排布：7 是 IDCompositionTransform*，8 才是 const D2D_MATRIX_3X2_F&
        var hrTx = Vt<SetTransformMatrixDelegate>(_visual, 8)(_visual, ref matrix);
        if (hrMode != 0 || hrTx != 0)
            RadioLog.Warn($"演出特效层：Visual 缩放设置失败 mode=0x{hrMode:X8} tx=0x{hrTx:X8}");
    }

    private void Render()
    {
        if (_disposed || !IsReady || _renderTarget == IntPtr.Zero || _draw is null) return;

        try
        {
            var seconds = (float)_clock.Elapsed.TotalSeconds;
            var delta = Math.Clamp(seconds - _lastSeconds, 0f, 0.1f);
            _lastSeconds = seconds;

            float intensity;
            Vector4 dominant;
            float progress;
            string title;
            string lyric;
            int lyricGeneration;
            float lyricAge;
            float backdropOpacity;
            bool backdropGlass;
            bool backdropBlock;
            bool backdropVignette;
            float effectOpacity;

            lock (_sceneLock)
            {
                intensity = _intensity;
                dominant = _dominantColor;
                progress = _songProgress;
                title = _title;
                lyric = _lyric;
                lyricGeneration = _lyricGeneration;
                lyricAge = seconds - _lyricChangedAt;
                backdropOpacity = _backdropOpacity;
                backdropGlass = _backdropGlass;
                backdropBlock = _backdropBlock;
                backdropVignette = _backdropVignette;
                effectOpacity = _effectOpacity;
            }

            if (_backdrop is not null)
            {
                _backdrop.StageOpacity = intensity;
                _backdrop.BackgroundOpacity = backdropOpacity;
                _backdrop.Glass = backdropGlass;
                _backdrop.BlockDesktop = backdropBlock;
                _backdrop.Vignette = backdropVignette;
            }

            // 换歌或换套装就重挑预设，并且从全透明淡进来。
            // 这一段必须在空闲判定之前，否则一旦摘了 visual 就再也发现不了新预设
            var stageFx = _readStageFx?.Invoke() ?? StageFx.None;
            if (!string.Equals(title, _presetTitle, StringComparison.Ordinal) || stageFx != _appliedFx)
            {
                _presetTitle = title;
                ResolveProfile(title);
                _visibility = HasDynamicEffect() ? 0f : 1f;
            }

            if (!HasActiveEffect())
            {
                if (_idle) return;

                _idle = true;
                RenderIdle();
                return;
            }

            _idle = false;

            if (!_visualAttached)
            {
                // 先让缓冲里是干净的一帧，再挂回树上，否则切歌瞬间会闪出上一首的残留
                D3D11.ClearRenderTarget(_context, _renderTarget, _clearColor);
                D3D11.Present(_swapChain, _syncInterval, 0);

                _visualAttached = true;
                Vt<SetContentDelegate>(_visual, 15)(_visual, _swapChain);
                Commit();
                RadioLog.Info("演出特效：重新挂载 visual");
            }

            ReadAudio(delta);

            _visibility = Math.Min(1f, _visibility + delta * 0.8f);

            var frame = new StageFrame(seconds, progress, _beat,
                _energy[0], _energy[1], _energy[2],
                // 亮度滑杆直接乘进整层强度，底层和每个光效的 shader 输出都吃这一个数
                intensity * _visibility * effectOpacity,
                new Vector2(_width, _height), dominant, title, lyric,
                lyricGeneration, lyricAge, _spectrum);

            _particles?.Begin();

            D3D11.ClearRenderTarget(_context, _renderTarget, _clearColor);
            D3D11.SetRenderTarget(_context, _renderTarget);
            D3D11.SetViewport(_context, _width, _height);
            D3D11.SetRasterizer(_context, _cullNone);
            UpdateConstants(frame);
            D3D11.BindConstantBuffer(_context, _constantBuffer);

            foreach (var effect in _effects)
            {
                // 没排上的连更新一起跳过：OnUpdate 会把粒子塞进共享 batch，
                // Flush 一交就漏到屏幕上，光挡 OnDraw 挡不住
                if (!Scheduled(effect)) continue;

                effect.OnUpdate(delta, in frame);

                // 每个效果开画前把状态拨回默认，免得上一个改过的混合和拓扑带过来
                D3D11.SetBlendState(_context, _premultipliedBlend);
                effect.OnDraw(_draw);
            }

            // 所有特效 Emit 完，粒子统一两次 DrawCall 交掉
            _particles?.Flush(_draw);

            var result = D3D11.Present(_swapChain, _syncInterval, 0);
            if (result == DxgiErrorDeviceRemoved || result == DxgiErrorDeviceReset)
            {
                RadioLog.Warn($"演出特效层：GPU 设备丢失或重置 0x{result:X8}，停止特效渲染");
                _running = false;
                _idle = true;
                ThreadPool.QueueUserWorkItem(_ => DeviceLost?.Invoke());
                return;
            }
            if (result != 0) RadioLog.Warn($"演出特效层：Present 0x{result:X8}");

            // 若当前只有静态背景且淡入已完成，直接进入休眠，保持 visual 挂载但不再 30fps 空画
            if (!HasDynamicEffect() && _visibility >= 0.999f)
                _idle = true;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("演出特效层渲染失败", exception);
        }
    }

    /// <summary>
    /// 定这一轮画什么。调试变量压过一切，其次是套装自带的特效，最后才轮到 effects.json 的曲目表。
    /// </summary>
    private void ResolveProfile(string title)
    {
        var stageFx = _readStageFx?.Invoke() ?? StageFx.None;
        _appliedFx = stageFx;

        if (_debugProfile is not null)
        {
            _profile = _debugProfile.Value;
        }
        else if (stageFx != StageFx.None)
        {
            _profile = StagePresetProfile.Reconcile(title, StagePresetProfile.Of(stageFx));
            RadioLog.Info($"演出特效：套装特效 {stageFx} · {title}");
        }
        else if (_presetCatalog is not null)
        {
            var preset = _presetCatalog.Resolve(title);
            _profile = StagePresetProfile.Reconcile(title, StagePresetProfile.Of(preset));
            RadioLog.Info($"演出特效：预设 {preset} · {title}");
        }
        else
        {
            _profile = StagePresetProfile.Empty;
        }

        // 全息下星尘只留在两侧，别糊到歌词上；其它套装照旧铺满
        if (_stardust is not null) _stardust.SideOnly = _profile.Show == PvShowStyle.HoloScope;
    }

    /// <summary>什么都不画，只清一次全透明让画面彻底消失。</summary>
    private void RenderIdle()
    {
        if (_renderTarget == IntPtr.Zero) return;

        D3D11.ClearRenderTarget(_context, _renderTarget, _clearColor);
        D3D11.Present(_swapChain, 0, 0);

        // 只停 Present 还不够，visual 挂在树上 DWM 照样每帧合成这块全屏缓冲。
        // 把内容摘掉，空载才是真的零开销。
        if (!_visualAttached) return;

        var hr = Vt<SetContentDelegate>(_visual, 15)(_visual, IntPtr.Zero);
        if (hr != 0) return;

        _visualAttached = false;
        Commit();
        RadioLog.Info("演出特效：无效果可画，已清屏并摘除 visual");
    }

    private bool HasActiveEffect()
    {
        foreach (var effect in _effects)
            if (effect.IsActive && Scheduled(effect)) return true;

        return false;
    }

    private bool HasDynamicEffect()
    {
        foreach (var effect in _effects)
        {
            if (ReferenceEquals(effect, _backdrop)) continue;
            if (effect.IsActive && Scheduled(effect)) return true;
        }

        return false;
    }

    /// <summary>
    /// 本帧这层该不该上场。单层调试模式全放；正式模式按预设展开的开关表走。
    /// 全屏叠加层的子模块也在这里一并下发。
    /// </summary>
    private bool Scheduled(IStageEffect effect)
    {
        var profile = _debugProfile ?? _profile;

        if (effect is PvOverlayEffect overlay)
        {
            overlay.SetModules(profile.Overlay);
            // 警戒线的光效锁暖黄、边光压到一成半，常态只剩深底那条极淡的呼吸
            var crime = _appliedFx == StageFx.CrimeScene || profile.Show == PvShowStyle.CrimeScene;
            overlay.TintOverride = crime ? 1f : 0f;
            overlay.EdgeGain = crime ? 0.16f : 1f;
            return profile.Overlay != PvOverlayModules.None;
        }

        // 整套模板同一时刻只跑一套，换风格就是换个像素入口，还是一趟全屏
        if (effect is StageTemplateEffect template)
        {
            if (profile.Template is not { } style) return false;
            template.SetStyle(style);
            return true;
        }

        // 带编排的整场演出，跟模板套装互斥
        if (effect is PvShowEffect show)
        {
            if (profile.Show is not { } style) return false;
            show.SetStyle(style);
            return true;
        }

        if (_debugProfile is not null) return true;

        return effect switch
        {
            SnowEffect => profile.Snow,
            StardustEffect => profile.Stardust,
            FireworkEffect => profile.Firework,
            LyricBurstEffect => profile.LyricBurst,
            RulerBlocksEffect => profile.Template == StageTemplateStyle.Ruler,
            _ => true
        };
    }

    /// <summary>系统音频回环切三段能量，鼓点取低频的上升沿。</summary>
    private void ReadAudio(float delta)
    {
        var silent = _readSpectrum is null || !_readSpectrum(_spectrum);

        if (silent)
        {
            for (var index = 0; index < _energy.Length; index++)
                _energy[index] = Math.Max(0f, _energy[index] - delta * 4f);

            _beat = Math.Max(0f, _beat - delta * 5f);
            _previousLow = _energy[0];
        }
        else
        {
            _energy[0] = Average(_spectrum, 0, 5);
            _energy[1] = Average(_spectrum, 5, 11);
            _energy[2] = Average(_spectrum, 11, SpectrumBandCount);

            var rise = Math.Max(0f, _energy[0] - _previousLow);
            _previousLow = _energy[0];
            _beat = Math.Max(_beat * 0.82f, Math.Min(1f, rise * 6f));
        }
    }

    private static float Average(float[] source, int start, int end)
    {
        var sum = 0f;
        for (var index = start; index < end; index++) sum += source[index];
        return end > start ? sum / (end - start) : 0f;
    }

    /// <summary>
    /// b0 前 48 字节：xy 像素尺寸、z 宽高比、w 累计秒数；低中高能量加鼓点；主色 RGB 加淡入权重。
    /// 后 64 字节是 16 段频谱，全屏叠加层拿它画实时柱。总共 112 字节。
    /// </summary>
    private void UpdateConstants(in StageFrame frame)
    {
        var span = _constantData.AsSpan();
        BitConverter.TryWriteBytes(span[0..], frame.ViewportSize.X);
        BitConverter.TryWriteBytes(span[4..], frame.ViewportSize.Y);
        BitConverter.TryWriteBytes(span[8..], _width / (float)_height);
        BitConverter.TryWriteBytes(span[12..], frame.Time);
        BitConverter.TryWriteBytes(span[16..], frame.LowEnergy);
        BitConverter.TryWriteBytes(span[20..], frame.MidEnergy);
        BitConverter.TryWriteBytes(span[24..], frame.HighEnergy);
        BitConverter.TryWriteBytes(span[28..], frame.BeatEnergy);
        BitConverter.TryWriteBytes(span[32..], frame.DominantColor.X);
        BitConverter.TryWriteBytes(span[36..], frame.DominantColor.Y);
        BitConverter.TryWriteBytes(span[40..], frame.DominantColor.Z);
        BitConverter.TryWriteBytes(span[44..], frame.Intensity);

        var spectrum = frame.Spectrum;
        for (var index = 0; index < SpectrumBandCount; index++)
            BitConverter.TryWriteBytes(span[(48 + index * 4)..], spectrum is null ? 0f : spectrum[index]);

        D3D11.UpdateConstantBuffer(_context, _constantBuffer, _constantData);
    }

    private void Commit() => Vt<CommitDelegate>(_compositionDevice, 3)(_compositionDevice);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr dc, int index);

    private const int VRefresh = 116;

    /// <summary>拿主显示器的刷新率，查不到就按 60 算。</summary>
    private static int QueryRefreshRate()
    {
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return 60;

        var hz = GetDeviceCaps(dc, VRefresh);
        ReleaseDC(IntPtr.Zero, dc);

        return hz is >= 30 and <= 480 ? hz : 60;
    }

    private void ReleaseRenderTarget()
    {
        if (_context != IntPtr.Zero)
            D3D11.UnbindRenderTarget(_context);

        if (_renderTarget == IntPtr.Zero) return;
        Marshal.Release(_renderTarget);
        _renderTarget = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        if (_renderThread.IsAlive && Thread.CurrentThread != _renderThread)
            _renderThread.Join(1000);

        lock (_pipeLock)
        {
            foreach (var effect in _effects) effect.Dispose();
            _effects.Clear();

            _particles?.Dispose();
            _particles = null;

            _atlas?.Dispose();
            _atlas = null;

            // 先把根还给 WPF 表面，别让已经拆掉的 visual 挂在树上
            if (_compositionTarget != IntPtr.Zero && _wpfVisual != IntPtr.Zero)
                Vt<SetRootDelegate>(_compositionTarget, 3)(_compositionTarget, _wpfVisual);

            if (_groupVisual != IntPtr.Zero)
            {
                Vt<RemoveAllVisualsDelegate>(_groupVisual, 18)(_groupVisual);
                Marshal.Release(_groupVisual);
                _groupVisual = IntPtr.Zero;
            }

            if (_compositionDevice != IntPtr.Zero)
                Commit();

            if (_visual != IntPtr.Zero)
            {
                Marshal.Release(_visual);
                _visual = IntPtr.Zero;
            }

            ReleaseRenderTarget();

            if (_constantBuffer != IntPtr.Zero)
            {
                Marshal.Release(_constantBuffer);
                _constantBuffer = IntPtr.Zero;
            }

            if (_screenFxBuffer != IntPtr.Zero)
            {
                Marshal.Release(_screenFxBuffer);
                _screenFxBuffer = IntPtr.Zero;
            }

            if (_premultipliedBlend != IntPtr.Zero)
            {
                Marshal.Release(_premultipliedBlend);
                _premultipliedBlend = IntPtr.Zero;
            }

            if (_additiveBlend != IntPtr.Zero)
            {
                Marshal.Release(_additiveBlend);
                _additiveBlend = IntPtr.Zero;
            }

            if (_cullNone != IntPtr.Zero)
            {
                Marshal.Release(_cullNone);
                _cullNone = IntPtr.Zero;
            }

            if (_swapChain != IntPtr.Zero)
            {
                Marshal.Release(_swapChain);
                _swapChain = IntPtr.Zero;
            }
        }

        IsReady = false;
    }

    private static T Vt<T>(IntPtr instance, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVisualDelegate(IntPtr device, out IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetContentDelegate(IntPtr visual, IntPtr content);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddVisualDelegate(IntPtr visual, IntPtr child, int insertAbove, IntPtr reference);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RemoveAllVisualsDelegate(IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRootDelegate(IntPtr target, IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CommitDelegate(IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetTransformMatrixDelegate(IntPtr visual, ref Matrix3x2 matrix);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetBitmapInterpolationModeDelegate(IntPtr visual, int mode);
}
