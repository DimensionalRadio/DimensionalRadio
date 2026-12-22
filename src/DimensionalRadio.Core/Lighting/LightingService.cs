using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using NAudio.CoreAudioApi;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// RGB 灯效总调度：接收网页壁纸推上来的画面帧，或者用次元电台内置灯效按封面主色和音量生成帧，
/// 再按开关分发给 iCUE、Chroma、ASUS Aura、Maxsun Sync、七彩虹、精粤、机械键盘和 HID LampArray（Windows 动态光效设备）。
/// 演出开启时内置灯效优先；平时网页壁纸有帧就让壁纸接管，没有帧再退回内置灯效。
/// 原先的 WinRT + 稀疏 MSIX 后台控光已冻结在 WindowsLightingBackend，等有正式数字签名后再启用。
/// </summary>
public sealed class LightingService : IDisposable
{
    private const string LogTag = "壁纸灯效";
    private const int LoopIntervalMs = 50;
    private const long WallpaperFrameFreshMs = 2500;
    private static readonly LedColor DefaultAccent = new(0x7D, 0xD3, 0xFC);

    private readonly object _gate = new();
    private readonly BuiltinLightingRenderer _builtin = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CorsairLightingBackend _icue = new();
    private readonly ChromaLightingBackend _chroma = new();
    private readonly AsusAuraLightingBackend _aura = new();
    private readonly MaxsunLightingBackend _maxsun = new();
    private readonly ColorfulLightingBackend _colorful = new();
    private readonly JginyueLightingBackend _jginyue = new();
    private readonly KeyboardLightingBackend _keyboard = new();
    private readonly ClevoLightingBackend _clevo = new();
    private readonly HidLampArrayBackend _hidLamps = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private bool _enableIcue;
    private bool _enableChroma;
    private bool _enableAsus;
    private bool _enableMaxsun;
    private bool _enableColorful;
    private bool _enableJginyue;
    private bool _enableKeyboard;
    private bool _enableClevo;
    private bool _enableWindows;
    private bool _autoOffWhenIdle = true;
    private bool _sessionLocked;
    private bool _powerSuspended;
    private bool _audioMuted;
    private bool _isAutoOff;
    private long _nextMuteCheckAt;
    private bool _allowWallpaper;
    private BuiltinLightingMode _builtinMode = BuiltinLightingMode.Off;
    private bool _webActive;
    private bool _showActive;
    private LedColor _accent = DefaultAccent;
    private WallpaperSpectrumReader? _spectrumReader;
    private long _lastWebFrameAt;
    private WebLedFrame? _pendingFrame;
    private WebLedFrame? _lastActiveFrame;
    private bool _hasPending;
    private long _testUntil;
    private bool _testWasActive;
    private bool _disposed;

    public LightingService()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void SetSessionLocked(bool locked)
    {
        lock (_gate)
        {
            if (_disposed || _sessionLocked == locked) return;
            _sessionLocked = locked;
        }
        SignalWake();
    }

    public void SetPowerSuspended(bool suspended)
    {
        lock (_gate)
        {
            if (_disposed || _powerSuspended == suspended) return;
            _powerSuspended = suspended;
        }
        SignalWake();
    }

    private static bool QuerySystemMuted()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return device.AudioEndpointVolume.Mute;
        }
        catch
        {
            return false;
        }
    }

    public void Configure(bool enableIcue, bool enableChroma, bool enableAsus, bool enableMaxsun, bool enableColorful, bool enableJginyue, bool enableKeyboard, bool enableClevo, bool enableWindows, bool allowWallpaper, BuiltinLightingMode builtinMode, bool autoOffWhenIdle = true)
    {
        bool effectiveActive;
        lock (_gate)
        {
            if (_disposed) return;
            var changed = _enableIcue != enableIcue || _enableChroma != enableChroma ||
                          _enableAsus != enableAsus || _enableMaxsun != enableMaxsun ||
                          _enableColorful != enableColorful || _enableJginyue != enableJginyue ||
                          _enableKeyboard != enableKeyboard || _enableClevo != enableClevo ||
                          _enableWindows != enableWindows || _allowWallpaper != allowWallpaper ||
                          _builtinMode != builtinMode || _autoOffWhenIdle != autoOffWhenIdle;
            if (!changed) return;
            _enableIcue = enableIcue;
            _enableChroma = enableChroma;
            _enableAsus = enableAsus;
            _enableMaxsun = enableMaxsun;
            _enableColorful = enableColorful;
            _enableJginyue = enableJginyue;
            _enableKeyboard = enableKeyboard;
            _enableClevo = enableClevo;
            _enableWindows = enableWindows;
            _autoOffWhenIdle = autoOffWhenIdle;
            _allowWallpaper = allowWallpaper;
            _builtinMode = builtinMode;
            if (!allowWallpaper)
            {
                _pendingFrame = null;
                _hasPending = false;
            }
            effectiveActive = ComputeEffectiveActiveLocked();
            if (!effectiveActive) _lastActiveFrame = null;
        }

        _icue.Configure(enableIcue);
        _chroma.Configure(enableChroma);
        _aura.Configure(enableAsus);
        _maxsun.Configure(enableMaxsun);
        _colorful.Configure(enableColorful);
        _jginyue.Configure(enableJginyue);
        _keyboard.Configure(enableKeyboard);
        _clevo.Configure(enableClevo);
        _hidLamps.Configure(enableWindows);
        ApplyBackendActive(effectiveActive);
        SignalWake();
        RadioLog.Info($"{LogTag}：iCUE {(enableIcue ? "开" : "关")}，Razer Chroma {(enableChroma ? "开" : "关")}，ASUS Aura {(enableAsus ? "开" : "关")}，Maxsun Sync {(enableMaxsun ? "开" : "关")}，七彩虹 {(enableColorful ? "开" : "关")}，精粤 {(enableJginyue ? "开" : "关")}，机械键盘 {(enableKeyboard ? "开" : "关")}，蓝天/同方键盘 {(enableClevo ? "开" : "关")}，Windows 动态光效(HID) {(enableWindows ? "开" : "关")}，自动息灯 {(autoOffWhenIdle ? "开" : "关")}，壁纸接管 {(allowWallpaper ? "开" : "关")}，内置灯效 {builtinMode}");
    }

    /// <summary>网页壁纸开始或停止出帧；内置灯效开着时提供方不会因为壁纸停了就被关掉。</summary>
    public void SetActive(bool active)
    {
        bool effectiveActive;
        lock (_gate)
        {
            if (_disposed || _webActive == active) return;
            _webActive = active;
            if (!active || !_allowWallpaper)
            {
                _pendingFrame = null;
                _hasPending = false;
            }
            effectiveActive = ComputeEffectiveActiveLocked();
        }

        ApplyBackendActive(effectiveActive);
        SignalWake();
    }

    /// <summary>演出开着时让内置灯效优先于网页壁纸帧。</summary>
    public void SetShowActive(bool showActive)
    {
        lock (_gate)
        {
            if (_disposed || _showActive == showActive) return;
            _showActive = showActive;
        }
        SignalWake();
    }

    /// <summary>当前歌曲封面强调色；拿不到时由调用方给主题强调色或传 null 用默认色。</summary>
    public void SetAccentHex(string? accentHex)
    {
        var color = ParseAccent(accentHex);
        lock (_gate)
        {
            if (_disposed || _accent == color) return;
            _accent = color;
        }
        SignalWake();
    }

    public void SetSpectrumReader(WallpaperSpectrumReader? reader) => Volatile.Write(ref _spectrumReader, reader);

    private bool AnyProviderEnabledLocked() =>
        _enableIcue || _enableChroma || _enableAsus || _enableMaxsun ||
        _enableColorful || _enableJginyue || _enableKeyboard || _enableClevo || _enableWindows;

    private bool ComputeEffectiveActiveLocked() =>
        AnyProviderEnabledLocked() &&
        (Environment.TickCount64 < _testUntil || _builtinMode != BuiltinLightingMode.Off || (_webActive && _allowWallpaper));

    /// <summary>生成当前已启用灯效提供方的实时体检与排查清单（Markdown）。</summary>
    public string BuildTroubleshootingMarkdown()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# 灯光疑难解答");
        sb.AppendLine();

        // 1. Windows 动态光效检测
        var (globalOn, deviceCount) = HidLampArrayBackend.QueryWindowsDynamicLightingState();
        sb.AppendLine("## 1. Windows 动态光效检测");
        if (globalOn || deviceCount > 0)
        {
            var detail = deviceCount > 0
                ? $"全局开关：{(globalOn ? "已开启" : "已关闭")} · 单独开启设备数：{deviceCount}"
                : "全局开关：已开启";
            sb.AppendLine($"- **检测到已开启**（{detail}）");
            sb.AppendLine("- 请前往 **Windows 设置 → 个性化 → 动态光效** 关闭「在我的设备上使用动态光效」或关闭对应设备的开关，否则系统会与次元电台抢灯。");
        }
        else
        {
            sb.AppendLine("- 已关闭 / 未启用");
        }
        sb.AppendLine();

        // 2. 冲突灯控软件检测
        sb.AppendLine("## 2. 后台冲突软件检测");
        (string ProcessName, string Label)[] conflictRules =
        [
            ("GHelper", "G-Helper（华硕笔记本背光超时或灯效会覆盖键盘灯）"),
            ("ArmouryCrate", "ASUS Armoury Crate（可能与 TUF 背光直控冲突）"),
            ("SignalRgb", "SignalRGB（可能抢占 HID / 机械键盘通道）"),
            ("OpenRGB", "OpenRGB（可能抢占 HID / 主板灯控通道）"),
            ("AULA", "狼蛛官方驱动（会抢占键盘 HID 通道导致闪烁或无法接管）"),
            ("AULA_F87", "狼蛛官方驱动（会抢占键盘 HID 通道导致闪烁或无法接管）"),
            ("AULA_F75", "狼蛛官方驱动（会抢占键盘 HID 通道导致闪烁或无法接管）"),
            ("AULA_F99", "狼蛛官方驱动（会抢占键盘 HID 通道导致闪烁或无法接管）"),
            ("lghub_agent", "Logitech G HUB（可能与鼠标 HID LampArray 抢灯）")
        ];

        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (procName, label) in conflictRules)
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                var running = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (running) found.Add(label);
            }
            catch
            {
                // 忽略进程枚举权限异常。
            }
        }

        if (found.Count > 0)
        {
            foreach (var item in found) sb.AppendLine($"- 检测到运行中：**{item}**");
        }
        else
        {
            sb.AppendLine("- 未检测到常见冲突灯控软件");
        }
        sb.AppendLine();

        // 3. 当前提供方状态
        sb.AppendLine("## 3. 当前设备状态");
        foreach (var line in GetStatusSummary().Split('\n'))
            sb.AppendLine($"- {line}");
        sb.AppendLine();

        // 4. 排查清单
        sb.AppendLine("## 4. 常见问题排查");
        sb.AppendLine("- **华硕 TUF / 天选笔记本**：若使用 G-Helper，请在「额外设置」关闭键盘背光超时并保持静态模式；亮度为 0 时请按 `Fn + ↑` 拉起。");
        sb.AppendLine("- **机械键盘（如狼蛛 F75 / F87 / F87 Pro / F99）**：蓝牙与 2.4G 模式不开放单键控灯接口，请插线并将开关拨到**有线模式**；按 `Fn + W` 切至 Windows 模式，并退出官方驱动与 SignalRGB。");
        sb.AppendLine("- **鼠标 / 其他 HID LampArray 设备**：关闭 Windows 动态光效与对应品牌驱动的灯效接管。");
        sb.AppendLine("- **仍未点亮**：点击「灯没亮？」提交反馈，并允许次元电台附带 HID 硬件信息（`VID:PID` / 接口 / 报告长度）。");

        return sb.ToString().TrimEnd();
    }

    /// <summary>生成当前已连接键盘与控灯外设的 HID 诊断文本（只读枚举元信息，不抢占设备）。</summary>
    public static string BuildHidDiagnosticReport() => HidDeviceApi.BuildDiagnosticReport();

    /// <summary>返回当前已启用灯效提供方的状态摘要，无 I/O、不阻塞。</summary>
    public string GetStatusSummary()
    {
        bool icue, chroma, asus, maxsun, colorful, jginyue, keyboard, clevo, windows, autoOff;
        lock (_gate)
        {
            icue = _enableIcue;
            chroma = _enableChroma;
            asus = _enableAsus;
            maxsun = _enableMaxsun;
            colorful = _enableColorful;
            jginyue = _enableJginyue;
            keyboard = _enableKeyboard;
            clevo = _enableClevo;
            windows = _enableWindows;
            autoOff = _isAutoOff;
        }

        var lines = new List<string>();
        if (autoOff) lines.Add("状态：已自动息灯（锁屏 / 休眠 / 静音）");
        if (icue) lines.Add($"Corsair iCUE：{_icue.StatusText}");
        if (chroma) lines.Add($"Razer Chroma：{_chroma.StatusText}");
        if (asus) lines.Add($"ASUS Aura：{_aura.StatusText}");
        if (maxsun) lines.Add($"铭瑄 Maxsun：{_maxsun.StatusText}");
        if (colorful) lines.Add($"七彩虹：{_colorful.StatusText}");
        if (jginyue) lines.Add($"精粤：{_jginyue.StatusText}");
        if (keyboard) lines.Add($"机械键盘：{_keyboard.StatusText}");
        if (clevo) lines.Add($"蓝天 / 同方键盘：{_clevo.StatusText}");
        if (windows) lines.Add($"Windows 动态光效：{_hidLamps.StatusText}");

        return lines.Count == 0 ? "未启用任何设备提供方" : string.Join("\n", lines);
    }

    /// <summary>对所有已启用的设备提供方推送 2 秒彩虹呼吸测试帧，结束后自动恢复原状。</summary>
    public void TriggerTestFlash()
    {
        bool anyEnabled;
        lock (_gate)
        {
            if (_disposed) return;
            anyEnabled = AnyProviderEnabledLocked();
            if (!anyEnabled) return;
            _testUntil = Environment.TickCount64 + 2000;
            _testWasActive = true;
        }
        ApplyBackendActive(true);
        SignalWake();
    }

    private void ApplyBackendActive(bool active)
    {
        _icue.SetActive(active);
        _chroma.SetActive(active);
        _aura.SetActive(active);
        _maxsun.SetActive(active);
        _colorful.SetActive(active);
        _jginyue.SetActive(active);
        _keyboard.SetActive(active);
        _clevo.SetActive(active);
        _hidLamps.SetActive(active);
    }

    public void PushFrame(WebLedFrame frame)
    {
        lock (_gate)
        {
            if (_disposed || !_webActive || !_allowWallpaper) return;
            _pendingFrame = frame;
            _hasPending = true;
            _lastWebFrameAt = Environment.TickCount64;
        }
        SignalWake();
    }

    private async Task LoopAsync(CancellationToken token)
    {
        var lastTimestamp = Stopwatch.GetTimestamp();
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool idle;
                lock (_gate) idle = !ComputeEffectiveActiveLocked();

                if (idle)
                {
                    await _wake.WaitAsync(token);
                    lastTimestamp = Stopwatch.GetTimestamp();
                }
                else
                {
                    await _wake.WaitAsync(LoopIntervalMs, token);
                }

                var timestamp = Stopwatch.GetTimestamp();
                var deltaSeconds = Math.Clamp(
                    (float)Stopwatch.GetElapsedTime(lastTimestamp, timestamp).TotalSeconds, 0.001f, 0.25f);
                lastTimestamp = timestamp;

                WebLedFrame? frame = null;
                bool active, testing, restoreAfterTest = false;
                bool icueOn, chromaOn, asusOn, maxsunOn, colorfulOn, jginyueOn, keyboardOn, clevoOn, windowsOn;
                bool builtinDrives = false;
                BuiltinLightingMode builtinMode;
                LedColor accent;
                WallpaperSpectrumReader? spectrumReader;
                lock (_gate)
                {
                    var now = Environment.TickCount64;
                    testing = now < _testUntil;
                    if (!testing && _testWasActive)
                    {
                        _testWasActive = false;
                        restoreAfterTest = true;
                    }
                    active = ComputeEffectiveActiveLocked();
                    icueOn = _enableIcue;
                    chromaOn = _enableChroma;
                    asusOn = _enableAsus;
                    maxsunOn = _enableMaxsun;
                    colorfulOn = _enableColorful;
                    jginyueOn = _enableJginyue;
                    keyboardOn = _enableKeyboard;
                    clevoOn = _enableClevo;
                    windowsOn = _enableWindows;
                    builtinMode = _builtinMode;
                    accent = _accent;
                    spectrumReader = Volatile.Read(ref _spectrumReader);
                    if (active && !testing)
                    {
                        var wallpaperFresh = _allowWallpaper && _webActive &&
                                             now - _lastWebFrameAt <= WallpaperFrameFreshMs;
                        builtinDrives = _builtinMode != BuiltinLightingMode.Off && (_showActive || !wallpaperFresh);
                        if (builtinDrives)
                        {
                            // 内置灯效接管时清掉积压的网页帧，免得两个来源来回切。
                            _pendingFrame = null;
                            _hasPending = false;
                        }
                        else if (wallpaperFresh && _hasPending)
                        {
                            frame = _pendingFrame;
                            _pendingFrame = null;
                            _hasPending = false;
                        }
                    }
                }

                if (restoreAfterTest) ApplyBackendActive(active);
                if (!active) continue;

                var nowTick = Environment.TickCount64;
                bool shouldAutoOff;
                bool sendBlackOnce = false;
                bool restoreFromAutoOff = false;
                if (nowTick >= _nextMuteCheckAt)
                {
                    _nextMuteCheckAt = nowTick + 500;
                    var muted = _autoOffWhenIdle && QuerySystemMuted();
                    lock (_gate) _audioMuted = muted;
                }
                lock (_gate)
                {
                    shouldAutoOff = !testing && _autoOffWhenIdle && (_sessionLocked || _powerSuspended || _audioMuted);
                    if (shouldAutoOff && !_isAutoOff)
                    {
                        _isAutoOff = true;
                        sendBlackOnce = true;
                    }
                    else if (!shouldAutoOff && _isAutoOff)
                    {
                        _isAutoOff = false;
                        restoreFromAutoOff = true;
                    }
                }

                if (shouldAutoOff)
                {
                    if (!sendBlackOnce) continue;
                    frame = WebLedFrame.FromColor(LedColor.Black);
                }
                else if (testing)
                    frame = BuildTestFrame(_clock.Elapsed.TotalSeconds);
                else if (builtinDrives)
                    frame = _builtin.Render(builtinMode, accent, spectrumReader, _clock.Elapsed.TotalSeconds, deltaSeconds);
                else if (restoreFromAutoOff && frame is null)
                    frame = _lastActiveFrame;

                if (frame is null) continue;

                if (!shouldAutoOff && !testing) _lastActiveFrame = frame;

                if (icueOn) _icue.Send(frame);
                if (windowsOn) _hidLamps.Send(frame);
                if (chromaOn) _chroma.Send(frame);
                if (asusOn) _aura.Send(frame);
                if (maxsunOn) _maxsun.Send(frame);
                if (colorfulOn) _colorful.Send(frame);
                if (jginyueOn) _jginyue.Send(frame);
                if (keyboardOn) _keyboard.Send(frame);
                if (clevoOn) _clevo.Send(frame);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
    }

    private static WebLedFrame BuildTestFrame(double elapsedSeconds)
    {
        var hue = (elapsedSeconds * 180.0) % 360.0;
        var sector = hue / 60.0;
        var index = (int)Math.Floor(sector) % 6;
        var frac = sector - Math.Floor(sector);
        var q = 1.0 - frac;
        (double r, double g, double b) = index switch
        {
            0 => (1.0, frac, 0.0),
            1 => (q, 1.0, 0.0),
            2 => (0.0, 1.0, frac),
            3 => (0.0, q, 1.0),
            4 => (frac, 0.0, 1.0),
            _ => (1.0, 0.0, q)
        };
        return WebLedFrame.FromColor(new LedColor((byte)(r * 255), (byte)(g * 255), (byte)(b * 255)));
    }

    private static LedColor ParseAccent(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return DefaultAccent;
        var text = hex.Trim().TrimStart('#');
        if (text.Length != 6 || !uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var raw))
            return DefaultAccent;
        return new LedColor((byte)(raw >> 16), (byte)(raw >> 8), (byte)raw);
    }

    /// <summary>处理页面 window.cue 的一条调用，返回要回传给页面的消息 JSON。</summary>
    public string HandleCue(WebCueRequest request)
    {
        var ok = true;
        object? data = null;
        bool icueAllowed;
        lock (_gate)
        {
            icueAllowed = _enableIcue && _allowWallpaper &&
                          !(_builtinMode != BuiltinLightingMode.Off && _showActive);
        }
        try
        {
            switch (request.Op)
            {
                case "protocol":
                {
                    var details = icueAllowed ? _icue.GetProtocolDetails() : new CorsairProtocolView(string.Empty, string.Empty, 0, 0, false);
                    data = new
                    {
                        sdkVersion = details.SdkVersion,
                        serverVersion = details.ServerVersion,
                        sdkProtocolVersion = details.SdkProtocolVersion,
                        serverProtocolVersion = details.ServerProtocolVersion,
                        breakingChanges = details.BreakingChanges
                    };
                    break;
                }
                case "count":
                    data = icueAllowed ? _icue.GetDeviceCount() : 0;
                    break;
                case "info":
                {
                    var index = ReadInt(request.Args, "index", -1);
                    var info = icueAllowed ? _icue.GetDeviceInfo(index) : null;
                    data = info is null ? null : new
                    {
                        type = info.Type,
                        model = info.Model,
                        physicalLayout = info.PhysicalLayout,
                        logicalLayout = info.LogicalLayout,
                        ledCount = info.LedCount,
                        capsMask = info.CapsMask
                    };
                    break;
                }
                case "positions":
                {
                    var index = ReadInt(request.Args, "index", -1);
                    var positions = icueAllowed ? _icue.GetLedPositions(index) : [];
                    data = positions.Select(position => new
                    {
                        ledId = position.LedId,
                        ledIdName = position.LedIdName,
                        top = position.Top,
                        left = position.Left,
                        width = position.Width,
                        height = position.Height
                    }).ToArray();
                    break;
                }
                case "setColors":
                {
                    var colors = ReadColorList(request.Args);
                    if (icueAllowed) _icue.SetLedsColors(colors);
                    break;
                }
                case "setAll":
                {
                    if (!icueAllowed) break;
                    var devices = ReadDeviceIndexes(request.Args?["devices"]);
                    var color = LedColor.FromObject(request.Args?["color"] as JsonObject);
                    _icue.SetAllLedsColors(devices, color);
                    break;
                }
                case "setImage":
                {
                    if (!icueAllowed) break;
                    var devices = ReadDeviceIndexes(request.Args?["devices"]);
                    var frame = ReadImageFrame(request.Args);
                    if (frame is not null) _icue.SetImage(devices, frame);
                    else ok = false;
                    break;
                }
                default:
                    ok = false;
                    break;
            }
        }
        catch (Exception exception)
        {
            ok = false;
            RadioLog.Warn($"{LogTag}：处理页面 cue 请求 {request.Op} 失败", exception);
        }

        return JsonSerializer.Serialize(new { kind = "cueResult", requestId = request.RequestId, ok, data });
    }

    private static int ReadInt(JsonObject? args, string name, int fallback)
    {
        try
        {
            return args?[name]?.GetValue<int>() ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static IReadOnlyList<int> ReadDeviceIndexes(JsonNode? node)
    {
        var result = new List<int>();
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                try { result.Add(item?.GetValue<int>() ?? 0); } catch { }
            }
        }
        else if (node is not null)
        {
            try { result.Add(node.GetValue<int>()); } catch { }
        }
        return result;
    }

    private static IReadOnlyList<(uint LedId, LedColor Color)> ReadColorList(JsonObject? args)
    {
        var result = new List<(uint, LedColor)>();
        if (args?["colors"] is not JsonArray array) return result;

        foreach (var node in array)
        {
            if (result.Count >= 2048) break;
            if (node is not JsonObject item) continue;
            uint ledId;
            try
            {
                var raw = item["ledId"]?.GetValue<double>() ?? -1;
                if (!double.IsFinite(raw) || raw < 0) continue;
                ledId = unchecked((uint)(long)Math.Round(raw));
            }
            catch
            {
                continue;
            }

            result.Add((ledId, LedColor.FromObject(item)));
        }
        return result;
    }

    private static WebLedFrame? ReadImageFrame(JsonObject? args)
    {
        if (args is null) return null;
        try
        {
            var data = args["data"]?.GetValue<string>();
            var width = args["width"]?.GetValue<int>() ?? 0;
            var height = args["height"]?.GetValue<int>() ?? 0;
            if (string.IsNullOrEmpty(data) || width <= 0 || height <= 0 || width > 200 || height > 200) return null;
            var expectedBytes = width * height * 4;
            // Base64 膨胀约 4/3，先挡掉超大载荷再解码，避免大对象堆抖动。
            if (data.Length > expectedBytes * 2 + 16) return null;
            var bytes = Convert.FromBase64String(data);
            return WebLedFrame.FromImage(bytes, width, height);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _webActive = false;
            _showActive = false;
            _pendingFrame = null;
            _lastActiveFrame = null;
            _hasPending = false;
        }

        _cts.Cancel();
        SignalWake();
        try { _loop.Wait(TimeSpan.FromMilliseconds(400)); } catch { }
        Task.WaitAll(
            Task.Run(_icue.Dispose),
            Task.Run(_chroma.Dispose),
            Task.Run(_aura.Dispose),
            Task.Run(_maxsun.Dispose),
            Task.Run(_colorful.Dispose),
            Task.Run(_jginyue.Dispose),
            Task.Run(_keyboard.Dispose),
            Task.Run(_clevo.Dispose),
            Task.Run(_hidLamps.Dispose));
        _wake.Dispose();
        _cts.Dispose();
    }

    private void SignalWake()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (ObjectDisposedException)
        {
            // 正在退出。
        }
        catch (SemaphoreFullException)
        {
            // 已有待处理唤醒信号。
        }
    }
}