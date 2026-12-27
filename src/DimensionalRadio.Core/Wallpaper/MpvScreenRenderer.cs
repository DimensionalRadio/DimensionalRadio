using System.Globalization;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>画质增强开关。RTX/Intel VSR 走 D3D11 硬件滤镜，AMD FSR / Anime4K / NIS 走着色器，去色带走 mpv 内置 deband，ICC 色彩管理自动避让系统 HDR / ACM。</summary>
public sealed record MpvQualityOptions(
    bool EnableVsr,
    bool EnableRtxHdr,
    bool EnableNis,
    bool EnableIntelVsr = false,
    bool EnableDeband = false,
    bool EnableFsr = false,
    bool EnableAnime4K = false,
    bool EnableIccColorManagement = true,
    WallpaperVideoFpsLimit VideoFpsLimit = WallpaperVideoFpsLimit.Unlimited)
{
    public static MpvQualityOptions FromSettings(Storage.RadioSettings settings) =>
        new(settings.EnableVsr, settings.EnableRtxHdr, settings.EnableNis,
            settings.EnableIntelVsr, settings.EnableDeband,
            settings.EnableFsr, settings.EnableAnime4K,
            settings.EnableIccColorManagement,
            settings.WallpaperVideoFpsLimit);
}

/// <summary>GPU 过载统计要记录的视频源参数。</summary>
public sealed record WallpaperVideoParameters(
    int Width,
    int Height,
    double Fps,
    string Codec,
    string PixelFormat,
    string Hwdec,
    double BitrateMbps,
    string Quality,
    string Screen);

/// <summary>
/// 单块显示器上的 libmpv 壁纸渲染器：进程内渲染到桌面 WorkerW 层。
///
/// 核心优势是能读真实播放位置（time-pos），进度对齐从"按百分比盲猜"变成闭环校准。
/// 关闭 = 销毁 mpv 实例和窗口，没有外部进程的时序不确定。
/// 多屏由 <see cref="MpvWallpaperProvider"/> 按显示器各起一份。
/// </summary>
internal sealed class MpvScreenRenderer : IWallpaperProvider
{
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly string _dllPath;
    private readonly int _monitorIndex;

    /// <summary>
    /// 内存缓存模式下 libmpv 前向预读的总上限。这只是停止继续读包的阈值，不是预分配：
    /// mpv 按实际读到的 packet 逐块申请内存，文件不足 128 MiB 时只占文件本身的大小。
    /// 回退缓存设为 0，所以缓存总占用不会超过这个上限，也不会保留已播过的旧数据。
    /// </summary>
    private const string MemoryCacheMaxBytes = "128MiB";

    private MpvInterop? _mpv;
    private DesktopWallpaperWindow? _window;
    private string? _currentPath;
    private MpvQualityOptions _quality = new(false, false, true);
    private bool _qualityDirty;
    private WallpaperVideoLoadMode _loadMode = WallpaperVideoLoadMode.MemoryCache;
    private bool _loadModeDirty;
    private bool _pendingVsrCalibrate;
    private bool _audioEnabled;
    private double _audioVolume = 70;
    private WallpaperScaleMode _scaleMode = WallpaperScaleMode.Fill;
    private CancellationTokenSource? _eventLoop;
    private bool _disposed;

    public int MonitorIndex => _monitorIndex;

    public MpvScreenRenderer(string dllPath, int monitorIndex)
    {
        _dllPath = dllPath;
        _monitorIndex = monitorIndex;
        IsAvailable = CanLoad(dllPath);
    }

    private static bool CanLoad(string dllPath) =>
        !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath);

    /// <summary>
    /// 设一个 mpv 参数。设不上不算致命（比如老版本不支持 d3d11-flip），
    /// 但得在日志里留一句，不然下次又是"切了但桌面没画面"查半天。
    /// </summary>
    private static void SetOption(MpvInterop mpv, string name, string value)
    {
        if (mpv.SetOption(name, value)) return;

        RadioLog.Warn($"libmpv 没接受这个参数，跳过了：{name} = {value}");
    }

    public string ProviderName => "libmpv 壁纸";
    public bool IsAvailable { get; }

    public IntPtr WindowHandle => _window is { IsAlive: true } window ? window.Handle : IntPtr.Zero;

    public void UpdateQuality(MpvQualityOptions quality)
    {
        lock (_gate)
        {
            _quality = quality;
            _qualityDirty = true;
        }
    }

    /// <summary>壁纸声音开关和音量，设了立即作用到当前 mpv，不用等下一次切场景。</summary>
    public void UpdateAudio(bool enabled, double volume)
    {
        _audioEnabled = enabled;
        _audioVolume = Math.Clamp(volume, 0, 100);

        lock (_gate)
        {
            if (_mpv is null) return;
            _mpv.SetProperty("mute", _audioEnabled ? "no" : "yes");
            _mpv.SetProperty("volume", _audioVolume.ToString("0"));
        }
    }

    /// <summary>切换视频壁纸加载方式（内存缓存 / 直接读磁盘）。缓存参数在建 mpv 时生效，需要重建实例。</summary>
    public void UpdateVideoLoadMode(WallpaperVideoLoadMode mode)
    {
        lock (_gate)
        {
            if (_loadMode == mode) return;
            _loadMode = mode;
            _loadModeDirty = true;
        }
    }

    /// <summary>切换壁纸画面填充方式（填充 / 适应 / 拉伸 / 居中），立即生效。</summary>
    public void UpdateScaleMode(WallpaperScaleMode mode)
    {
        _scaleMode = mode;

        lock (_gate)
        {
            if (_mpv is null) return;
            var (keepAspect, panscan, unscaled) = GetScaleModeArgs(mode);
            _mpv.SetProperty("keepaspect", keepAspect);
            _mpv.SetProperty("panscan", panscan);
            _mpv.SetProperty("video-unscaled", unscaled);
        }
    }

    private static (string KeepAspect, string Panscan, string Unscaled) GetScaleModeArgs(WallpaperScaleMode mode) => mode switch
    {
        WallpaperScaleMode.Fit => ("yes", "0.0", "no"),
        WallpaperScaleMode.Stretch => ("no", "0.0", "no"),
        WallpaperScaleMode.Center => ("yes", "0.0", "yes"),
        _ => ("yes", "1.0", "no")
    };

    public async Task SetSceneAsync(string resourcePath, SceneResourceType resourceType, CancellationToken cancellationToken = default)
    {
        if (resourceType == SceneResourceType.Web) throw new WallpaperException("网页壁纸不能交给 libmpv 渲染");
        var job = Task.Run(() => SetSceneCore(resourcePath), CancellationToken.None);
        var finished = await Task.WhenAny(job, Task.Delay(SwitchTimeout));

        // mpv 在网络流上卡死时，切场景的调用可能几十秒回不来。
        // 调度循环不能陪着它停，到点就按失败处理。
        if (finished != job) throw new WallpaperException("切换壁纸超时，mpv 那边卡住了");

        await job;
    }

    private void SetSceneCore(string resourcePath)
    {
        lock (_gate)
        {
            if (_disposed) throw new WallpaperException("壁纸后端已经释放了");
            if (!IsAvailable) throw new WallpaperException("没有找到内置 libmpv DLL，请重新安装次元电台");
            if (string.IsNullOrWhiteSpace(resourcePath)) throw new WallpaperException("这个场景还没有指定壁纸文件");
            if (!File.Exists(resourcePath)) throw new WallpaperException($"壁纸文件不存在：{resourcePath}");

            // 已经有一份能用的 mpv 和窗口，换个文件就行。
            // d3d11-flip 的交换链绑在窗口上，重建窗口、或者重建 mpv 都容易接不上 ——
            // 表现就是歌换了、日志也写了"已切到"，桌面还停在上一首的画面上。
            if (!_qualityDirty && !_loadModeDirty && _mpv is not null && _window is { IsAlive: true })
            {
                _window.Show(true);
                _mpv.Command("loadfile", ToMpvLoadTarget(resourcePath), "replace");
                _mpv.SetProperty("pause", "no");
                _currentPath = resourcePath;
                _pendingVsrCalibrate = _quality.EnableVsr || _quality.EnableIntelVsr;
                RadioLog.Info($"libmpv：已切到 {resourcePath}");
                return;
            }

            // 仅画质或加载方式变化且壁纸窗口仍存活时，只重建 mpv 实例、原地复用已挂载的桌面窗口，
            // 避免在播放中反复 DestroyWindow / SetParent 惊动 explorer 窗口树引发 AppHangXProcB1。
            DesktopWallpaperWindow? reusableWindow = null;
            if ((_qualityDirty || _loadModeDirty) && _window is { IsAlive: true })
            {
                _mpv?.Command("stop");
                TeardownMpv();
                _currentPath = null;
                reusableWindow = _window;
                reusableWindow.Show(true);
            }
            else
            {
                TearDown();
            }

            var interop = MpvInterop.TryLoad(_dllPath)
                ?? throw new WallpaperException("libmpv DLL 加载失败");

            var window = reusableWindow ?? new DesktopWallpaperWindow();
            if (reusableWindow is null && !window.Create(_monitorIndex))
            {
                window.Destroy();
                interop.Dispose();
                throw new WallpaperException("创建桌面壁纸窗口失败");
            }

            if (!ConfigureAndStart(interop, window.Handle, resourcePath))
            {
                if (reusableWindow is null) window.Destroy();
                interop.Dispose();
                throw new WallpaperException("libmpv 初始化失败，看看日志里的具体原因");
            }

            _mpv = interop;
            _window = window;
            _currentPath = resourcePath;
            _qualityDirty = false;
            _loadModeDirty = false;
            _pendingVsrCalibrate = _quality.EnableVsr || _quality.EnableIntelVsr;
            StartEventLoop();

            RadioLog.Info($"libmpv：已切到 {resourcePath}");
        }
    }

    private bool ConfigureAndStart(MpvInterop mpv, IntPtr hwnd, string resourcePath)
    {
        if (!mpv.Create()) return false;

        // 日志只记警告与错误，避免每帧刷大量 shader 调试文本拖慢磁盘 I/O。
        // 多屏时每块屏的 mpv 各写各的，别抢同一个文件。
        var logName = _monitorIndex == 0 ? "mpv-wallpaper.log" : $"mpv-wallpaper-{_monitorIndex}.log";
        var logFile = Path.Combine(AppPaths.LogDirectory, logName);
        SetOption(mpv, "log-file", logFile);
        SetOption(mpv, "msg-level", "all=warn");

        // 让 mpv 直接画到我们的桌面窗口，不建自己的窗口。
        SetOption(mpv, "wid", hwnd.ToInt64().ToString());

        // 墙纸该有的行为：循环、图片无限停留、无 OSD、无输入绑定、不弹终端。
        // 音频轨道保持启用，默认静音；设置里打开壁纸声音就现场取消静音。
        SetOption(mpv, "audio", "yes");
        SetOption(mpv, "mute", _audioEnabled ? "no" : "yes");
        SetOption(mpv, "volume", _audioVolume.ToString("0"));
        var (keepAspect, panscan, unscaled) = GetScaleModeArgs(_scaleMode);
        SetOption(mpv, "keepaspect", keepAspect);
        SetOption(mpv, "panscan", panscan);
        SetOption(mpv, "video-unscaled", unscaled);
        SetOption(mpv, "loop-file", "inf");
        SetOption(mpv, "image-display-duration", "inf");
        SetOption(mpv, "osc", "no");
        SetOption(mpv, "osd-level", "0");
        SetOption(mpv, "input-default-bindings", "no");
        SetOption(mpv, "terminal", "no");
        SetOption(mpv, "keep-open", "yes");
        SetOption(mpv, "stop-screensaver", "no");

        // 最小权限加固：壁纸只放本地文件，禁用外部脚本、ytdl 与非 file 协议，阻断恶意播放列表/SSRF。
        SetOption(mpv, "load-scripts", "no");
        SetOption(mpv, "ytdl", "no");
        SetOption(mpv, "demuxer-lavf-o", "protocol_whitelist=file");

        ApplyVideoLoadOptions(mpv, _loadMode);

        // D3D11 渲染 + 直接硬解：保持 vo=gpu 避免 gpu-next 在 Win11 桌面层触发全屏隐藏任务栏。
        SetOption(mpv, "vo", "gpu");
        SetOption(mpv, "gpu-context", "d3d11");
        SetOption(mpv, "gpu-api", "d3d11");
        SetOption(mpv, "hwdec", "d3d11va");
        SetOption(mpv, "taskbar-progress", "no");

        // 必须强制 flip-model 呈现：挂在桌面层（WorkerW/Progman）下的是子窗口，
        // libplacebo 对子窗口默认用 bitblt 呈现，内容要经父窗口的 GDI 重定向才能上屏，
        // 而 WorkerW 根本不配合，画面永远出不来。flip-model 直接把表面提交给 DWM，子窗口也能显示。
        SetOption(mpv, "d3d11-flip", "yes");

        ApplyQualityOptions(mpv, _quality, "壁纸", deferVsrScale: true, monitorIndex: _monitorIndex);
        ApplyAdaptiveMemoryOptions(mpv, _quality, _monitorIndex);

        if (!mpv.Initialize()) return false;
        mpv.RegisterDrVidStream();

        var loaded = mpv.Command("loadfile", ToMpvLoadTarget(resourcePath));

        // 这三个属性决定画面到底去哪了：wid 是否被接受、vo 是否真的起来。
        RadioLog.Info($"libmpv：wid={mpv.GetPropertyString("wid") ?? "无"} vo={mpv.GetPropertyString("current-vo") ?? "(未初始化)"} gpu={mpv.GetPropertyString("gpu-context") ?? "无"} flip={mpv.GetPropertyString("d3d11-flip") ?? "无"} hwdec={mpv.GetPropertyString("hwdec-current") ?? "无"} loadfile={loaded} 日志={logFile}");

        return loaded;
    }

    private static string ToMpvLoadTarget(string resourcePath) =>
        DrVidPackager.IsDrVidFile(resourcePath)
            ? "drvid://" + Uri.EscapeDataString(Path.GetFullPath(resourcePath))
            : resourcePath;

    /// <summary>
    /// 本地视频的读盘策略。内存缓存模式显式开启 demuxer cache，前向预读上限 128 MiB、回退缓存为 0；
    /// <c>demuxer-max-bytes</c> 只是停止继续读包的阈值，mpv 不会在启动时预分配满额内存，小视频只占实际大小。
    /// 磁盘模式关闭缓存，直接从源文件按需读取，不生成随播放增长的临时缓存文件。
    /// </summary>
    internal static void ApplyVideoLoadOptions(MpvInterop mpv, WallpaperVideoLoadMode mode)
    {
        SetOption(mpv, "cache-on-disk", "no");

        if (mode == WallpaperVideoLoadMode.Disk)
        {
            SetOption(mpv, "cache", "no");
            // 兜个小上限，防止某些封装在 cache=no 下仍按默认大队列缓冲。
            SetOption(mpv, "demuxer-max-bytes", "16MiB");
            SetOption(mpv, "demuxer-max-back-bytes", "0");
            return;
        }

        SetOption(mpv, "cache", "yes");
        SetOption(mpv, "demuxer-max-bytes", MemoryCacheMaxBytes);
        SetOption(mpv, "demuxer-max-back-bytes", "0");
        SetOption(mpv, "demuxer-donate-buffer", "no");
    }

    /// <summary>
    /// 按画质增强开关自适应收紧硬解缓冲帧与中间帧缓冲精度：
    /// 未开 HDR / VSR / 去色带 / 超分 / ICC 时才切到 rgba8 并压低额外帧数，避免影响画质或引发掉帧。
    /// </summary>
    private static void ApplyAdaptiveMemoryOptions(MpvInterop mpv, MpvQualityOptions quality, int monitorIndex)
    {
        var applied = new List<string>(2);

        if (!quality.EnableRtxHdr)
        {
            var extraFrames = (quality.EnableVsr || quality.EnableIntelVsr) ? "4" : "3";
            SetOption(mpv, "hwdec-extra-frames", extraFrames);
            applied.Add($"hwdec-extra-frames={extraFrames}");
        }

        var iccActive = quality.EnableIccColorManagement &&
                        !quality.EnableRtxHdr &&
                        !DisplayColorProfile.GetForMonitor(monitorIndex).SystemColorManaged;

        if (!quality.EnableRtxHdr && !quality.EnableDeband && !quality.EnableAnime4K && !quality.EnableFsr && !iccActive)
        {
            SetOption(mpv, "fbo-format", "rgba8");
            applied.Add("fbo-format=rgba8");
        }

        if (applied.Count > 0)
            RadioLog.Info($"libmpv(壁纸)：自适应内存策略 {string.Join(", ", applied)}");
    }

    /// <summary>壁纸与预览播放器共用同一套画质增强配置（帧率上限、RTX/Intel VSR、RTX HDR、NIS 锐化、去色带、ICC 色彩管理）。</summary>
    internal static void ApplyQualityOptions(MpvInterop mpv, MpvQualityOptions quality, string targetLabel, bool deferVsrScale = false, int monitorIndex = 0)
    {
        var vfFilters = new List<string>(2);
        if (quality.VideoFpsLimit != WallpaperVideoFpsLimit.Unlimited)
            vfFilters.Add($"fps={(int)quality.VideoFpsLimit}");

        if (deferVsrScale && (quality.EnableVsr || quality.EnableIntelVsr))
        {
            if (quality.EnableRtxHdr)
            {
                SetOption(mpv, "target-colorspace-hint", "yes");
                vfFilters.Add("d3d11vpp=nvidia-true-hdr");
            }
        }
        else if (quality.EnableIntelVsr && !quality.EnableVsr)
        {
            vfFilters.Add("d3d11vpp=scaling-mode=intel:scale=2.0");
        }
        else if (quality.EnableVsr || quality.EnableRtxHdr)
        {
            var vppArgs = new List<string>();
            if (quality.EnableVsr)
            {
                vppArgs.Add("scaling-mode=nvidia");
                vppArgs.Add("scale=2.0");
            }
            if (quality.EnableRtxHdr)
            {
                SetOption(mpv, "target-colorspace-hint", "yes");
                vppArgs.Add("nvidia-true-hdr");
            }

            vfFilters.Add($"d3d11vpp={string.Join(':', vppArgs)}");
        }

        if (vfFilters.Count > 0)
        {
            var filter = string.Join(',', vfFilters);
            SetOption(mpv, "vf", filter);
            RadioLog.Info($"libmpv({targetLabel})：已配置视频滤镜 vf={filter}");
        }

        if (!quality.EnableVsr && !quality.EnableIntelVsr)
        {
            if (quality.EnableAnime4K)
            {
                var files = new[]
                {
                    "Anime4K_Clamp_Highlights.glsl",
                    "Anime4K_Restore_CNN_M.glsl",
                    "Anime4K_Upscale_CNN_x2_M.glsl"
                };
                var resolved = files.Select(ResolveShaderPath).Where(File.Exists).ToArray();
                if (resolved.Length > 0)
                {
                    // Windows 下 libmpv 的 glsl-shaders 用分号串接多个着色器。
                    SetOption(mpv, "glsl-shaders", string.Join(';', resolved));
                    RadioLog.Info($"libmpv({targetLabel})：已启用 Anime4K 动漫超分（{resolved.Length} 阶段着色器）");
                }
                else
                {
                    RadioLog.Warn($"libmpv({targetLabel})：没有找到 Anime4K 着色器，跳过动漫超分");
                }
            }
            else if (quality.EnableFsr)
            {
                var shader = ResolveShaderPath("FSR.glsl");
                if (File.Exists(shader))
                {
                    SetOption(mpv, "glsl-shaders", shader);
                    RadioLog.Info($"libmpv({targetLabel})：已启用 AMD FSR 超分（{shader}）");
                }
                else
                {
                    RadioLog.Warn($"libmpv({targetLabel})：没有找到 FSR.glsl，跳过 AMD FSR 超分");
                }
            }
            else if (quality.EnableNis)
            {
                var shader = ResolveShaderPath("NVScaler.glsl");
                if (File.Exists(shader))
                {
                    // libmpv 的 mpv_set_option_string 只认复数 glsl-shaders（单数 glsl-shader 仅 CLI 别名会被跳过）。
                    SetOption(mpv, "glsl-shaders", shader);
                    RadioLog.Info($"libmpv({targetLabel})：已启用 NIS 锐化（{shader}）");
                }
                else
                {
                    RadioLog.Warn($"libmpv({targetLabel})：没有找到 NVScaler.glsl，跳过 NIS 锐化");
                }
            }
        }

        if (quality.EnableDeband)
        {
            SetOption(mpv, "deband", "yes");
            SetOption(mpv, "deband-iterations", "2");
            SetOption(mpv, "deband-threshold", "35");
            SetOption(mpv, "deband-range", "20");
            SetOption(mpv, "deband-grain", "12");
            RadioLog.Info($"libmpv({targetLabel})：已启用画面去色带（deband）");
        }

        if (quality.EnableIccColorManagement)
        {
            if (quality.EnableRtxHdr)
            {
                RadioLog.Info($"libmpv({targetLabel})：RTX HDR 已开启，跳过 mpv ICC 色彩管理避免冲突");
            }
            else
            {
                var iccInfo = DisplayColorProfile.GetForMonitor(monitorIndex);
                if (iccInfo.SystemColorManaged)
                {
                    RadioLog.Info($"libmpv({targetLabel})：显示器已启用系统 HDR / ACM，跳过 mpv ICC 避免双重色彩管理");
                }
                else
                {
                    var iccCacheDir = Path.Combine(AppPaths.Root, "mpv-icc");
                    Directory.CreateDirectory(iccCacheDir);
                    SetOption(mpv, "icc-cache-dir", iccCacheDir);
                    SetOption(mpv, "icc-profile-auto", "yes");
                    var profileLabel = string.IsNullOrWhiteSpace(iccInfo.IccProfilePath)
                        ? "系统默认"
                        : Path.GetFileName(iccInfo.IccProfilePath);
                    RadioLog.Info($"libmpv({targetLabel})：已启用 ICC 色彩管理（{profileLabel}）");
                }
            }
        }
    }

    private static string ResolveShaderPath(string fileName)
    {
        var userShader = Path.Combine(AppPaths.Root, "shaders", fileName);
        return File.Exists(userShader)
            ? userShader
            : Path.Combine(AppContext.BaseDirectory, "Assets", "shaders", fileName);
    }

    public Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _mpv?.SetProperty("pause", playing ? "no" : "yes");
        }

        return Task.CompletedTask;
    }

    /// <summary>按秒精确 seek，供闭环校准用。</summary>
    public bool SeekSeconds(double seconds)
    {
        lock (_gate)
        {
            if (_mpv is null) return false;

            // 越过片尾的 seek 在碎片 MP4 上会让解码器顶到文件尾打转，卡死整个进程。
            // 宁可少跳半秒，也不许它去撞尾巴。
            var duration = _mpv.GetPropertyDouble("duration", out var total) ? total : 0;
            var goal = duration > 0 ? Math.Clamp(seconds, 0, Math.Max(0, duration - 0.5)) : Math.Max(0, seconds);

            return _mpv.Command("seek", goal.ToString("0.###", CultureInfo.InvariantCulture), "absolute");
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        var job = Task.Run(() =>
        {
            lock (_gate) Halt();
        }, CancellationToken.None);

        // 关壁纸也得有个上限，不然调度循环会一直等在这儿。
        var finished = await Task.WhenAny(job, Task.Delay(CloseTimeout));
        if (finished != job)
        {
            RadioLog.Warn("关闭壁纸超时，mpv 还在收尾，先不等了");
            return;
        }

        await job;
    }

    /// <summary>
    /// 读当前播放位置。这里不等锁：界面每几百毫秒来读一次，撞上后台正好在 seek
    /// 就让这一拍空着，卡在锁上会把界面连同任务栏一起拖住。
    /// </summary>
    public double? ReadPositionSeconds()
    {
        if (!Monitor.TryEnter(_gate, 0)) return null;

        try
        {
            return _mpv is not null && _mpv.GetPropertyDouble("time-pos", out var value) ? value : null;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public double? ReadDurationSeconds()
    {
        if (!Monitor.TryEnter(_gate, 0)) return null;

        try
        {
            return _mpv is not null && _mpv.GetPropertyDouble("duration", out var value) ? value : null;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>
    /// 读当前视频源的参数，给 GPU 过载统计用。读不到就返回 null，不影响保护流程；
    /// 最多等 50ms，撞上后台正在切场景时宁可这一条不报，也不让守护线程卡住。
    /// </summary>
    public WallpaperVideoParameters? GetVideoParameters()
    {
        // 守护线程可以等一小会儿：mpv 每 50ms 会短暂进一次锁，给它一个交汇窗口。
        if (!Monitor.TryEnter(_gate, 50)) return null;

        try
        {
            var mpv = _mpv;
            if (mpv is null || _currentPath is null) return null;
            if (!mpv.GetPropertyDouble("width", out var width) || width <= 0 ||
                !mpv.GetPropertyDouble("height", out var height) || height <= 0)
            {
                return null;
            }

            var fps = mpv.GetPropertyDouble("container-fps", out var containerFps) && containerFps > 0
                ? containerFps
                : (mpv.GetPropertyDouble("estimated-vf-fps", out var vfFps) && vfFps > 0 ? vfFps : 0);

            var bitrate = 0.0;
            if (mpv.GetPropertyDouble("file-size", out var fileSize) && fileSize > 0 &&
                mpv.GetPropertyDouble("duration", out var duration) && duration > 0)
            {
                bitrate = fileSize * 8 / duration / 1_000_000;
            }

            var monitor = Monitors.Of(_monitorIndex);
            return new WallpaperVideoParameters(
                (int)Math.Round(width),
                (int)Math.Round(height),
                fps,
                mpv.GetPropertyString("video-codec") ?? string.Empty,
                mpv.GetPropertyString("video-format") ?? string.Empty,
                mpv.GetPropertyString("hwdec-current") ?? string.Empty,
                bitrate,
                DescribeQuality(_quality),
                $"{monitor.Width}x{monitor.Height}");
        }
        catch
        {
            return null;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private static string DescribeQuality(MpvQualityOptions quality)
    {
        var parts = new List<string>(7);
        if (quality.EnableVsr) parts.Add("RTX VSR");
        if (quality.EnableIntelVsr) parts.Add("Intel VSR");
        if (quality.EnableRtxHdr) parts.Add("RTX HDR");
        if (quality.EnableFsr) parts.Add("FSR");
        if (quality.EnableAnime4K) parts.Add("Anime4K");
        if (quality.EnableNis) parts.Add("NIS");
        if (quality.EnableDeband) parts.Add("Deband");
        return parts.Count == 0 ? "无" : string.Join("+", parts);
    }

    private void StartEventLoop()
    {
        _eventLoop?.Cancel();
        _eventLoop?.Dispose();
        _eventLoop = new CancellationTokenSource();
        var token = _eventLoop.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        _mpv?.DrainEvents();
                        TryCalibrateVsr();
                    }
                    await Task.Delay(50, token);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出。
            }
        }, token);
    }

    /// <summary>拿到视频真实分辨率与帧率后，把 VSR 超分倍率锁在显示器分辨率以内，避免把高帧率高清片或 4K 强算拖垮 GPU。</summary>
    private void TryCalibrateVsr()
    {
        if (!_pendingVsrCalibrate || _mpv is null) return;
        if (!_mpv.GetPropertyDouble("width", out var vw) || vw <= 0 ||
            !_mpv.GetPropertyDouble("height", out var vh) || vh <= 0)
        {
            return;
        }

        var fps = _mpv.GetPropertyDouble("container-fps", out var containerFps) && containerFps > 0
            ? containerFps
            : (_mpv.GetPropertyDouble("estimated-vf-fps", out var vfFps) && vfFps > 0 ? vfFps : 0);

        _pendingVsrCalibrate = false;
        var mon = Monitors.Of(_monitorIndex);
        var filter = BuildVppFilter(_quality, (int)vw, (int)vh, fps, mon.Width, mon.Height, out var skipReason);
        _mpv.SetProperty("vf", filter);

        RadioLog.Info(skipReason is not null
            ? $"libmpv(壁纸)：视频 {(int)vw}×{(int)vh}@{fps:0.#}fps（屏幕 {mon.Width}×{mon.Height}），跳过 VSR 超分（{skipReason}）"
            : $"libmpv(壁纸)：自适应 VSR {(int)vw}×{(int)vh}@{fps:0.#}fps → {mon.Width}×{mon.Height}，vf={filter}");
    }

    private static string BuildVppFilter(
        MpvQualityOptions quality,
        int videoW,
        int videoH,
        double fps,
        int targetW,
        int targetH,
        out string? skipReason)
    {
        string WithFpsPrefix(string vppFilter)
        {
            if (quality.VideoFpsLimit == WallpaperVideoFpsLimit.Unlimited)
                return vppFilter;
            var fpsFilter = $"fps={(int)quality.VideoFpsLimit}";
            return string.IsNullOrEmpty(vppFilter) ? fpsFilter : $"{fpsFilter},{vppFilter}";
        }

        string SkipResult(string reason, out string? outReason)
        {
            outReason = reason;
            return WithFpsPrefix(quality.EnableRtxHdr ? "d3d11vpp=nvidia-true-hdr" : string.Empty);
        }

        if (videoW >= targetW && videoH >= targetH)
            return SkipResult("分辨率已不低于屏幕", out skipReason);

        var scale = Math.Clamp(Math.Max((double)targetW / videoW, (double)targetH / videoH), 1.0, 2.0);
        if (scale < 1.20)
            return SkipResult($"放大倍率 {scale:F2}x 低于 1.20x", out skipReason);

        if (fps >= 50 && (long)videoW * videoH >= 1920L * 1080L)
            return SkipResult("高帧率高清片源", out skipReason);

        skipReason = null;
        var scaleText = scale.ToString("F2", CultureInfo.InvariantCulture);

        if (quality.EnableIntelVsr && !quality.EnableVsr)
            return WithFpsPrefix($"d3d11vpp=scaling-mode=intel:scale={scaleText}");

        var args = new List<string>(3)
        {
            "scaling-mode=nvidia",
            $"scale={scaleText}"
        };
        if (quality.EnableRtxHdr) args.Add("nvidia-true-hdr");
        return WithFpsPrefix($"d3d11vpp={string.Join(':', args)}");
    }

    private void TearDown()
    {
        // 网络流卡在读取时 terminate 会一直等。先 stop 把解码器打断，再收 mpv 和窗口。
        _mpv?.Command("stop");

        TeardownMpv();

        _window?.Destroy();
        _window = null;
        _currentPath = null;
    }

    /// <summary>
    /// 把壁纸收起来：mpv 停掉，窗口藏起来。窗口和 mpv 都不销毁 ——
    /// 每切一次歌就拆一次窗口，等于每首歌唱完都去敲一遍 explorer 的窗口树，
    /// 撞上它在收拾桌面就两边互相等（事件日志里的 AppHangXProcB1）。
    /// </summary>
    private void Halt()
    {
        // 先把窗口藏起来：mpv 万一卡在解码器里，至少桌面已经不显示它了。
        _window?.Show(false);
        _mpv?.Command("stop");
        _currentPath = null;
    }

    /// <summary>
    /// 把桌面当前画面存成一张图，首页拿它当场景预览。
    /// 只在正播的就是这个文件时截，否则截到的是上一段画面。
    /// </summary>
    public bool TryCaptureFrame(string resourcePath, string imagePath)
    {
        lock (_gate)
        {
            if (_mpv is null) return false;
            if (!string.Equals(_currentPath, resourcePath, StringComparison.OrdinalIgnoreCase)) return false;

            return _mpv.Command("screenshot-to-file", imagePath, "video");
        }
    }

    private void TeardownMpv()
    {
        _eventLoop?.Cancel();
        _eventLoop?.Dispose();
        _eventLoop = null;

        _mpv?.Dispose();
        _mpv = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var job = Task.Run(() =>
        {
            lock (_gate) TearDown();
        });

        // 退出流程不能被 mpv 拖死：给它两秒，超了就先走，剩下的交给进程退出时回收。
        if (!job.Wait(TimeSpan.FromSeconds(2)))
            RadioLog.Warn("壁纸后端释放超时，先放着不管了");
    }
}
