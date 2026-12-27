namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 选片面板里的预览播放器。和壁纸那套用同一个 libmpv，差别在于：
/// 这个是普通子窗口、有声音、播一遍就停，不循环也不压桌面。
/// </summary>
public sealed class MpvPreviewPlayer : IDisposable
{
    // B 站 CDN 认桌面浏览器 UA 和 Referer，缺一样直接 403；预览走网络流，这两项必须带。
    private const string Referer = "https://www.bilibili.com/";
    private const string BrowserUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private readonly string _dllPath;
    private readonly MpvQualityOptions _quality;
    private readonly bool _loop;
    private readonly string _logFileName;
    private readonly string? _cookie;
    private readonly bool _startPaused;
    private readonly double _startPosition;
    private readonly object _gate = new();

    private MpvInterop? _mpv;
    private IntPtr _hwnd;
    private bool _disposed;

    // 这几个值自己留一份，mpv 还没 attach 或者读不出来的时候也有数。
    private double _volume;
    private bool _muted;
    private double _speed;

    public MpvPreviewPlayer(
        string dllPath,
        double volume = 70,
        bool muted = false,
        double speed = 1,
        MpvQualityOptions? quality = null,
        bool loop = false,
        string logFileName = "mpv-preview.log",
        bool startPaused = false,
        double startPosition = 0,
        string? cookie = null)
    {
        _dllPath = dllPath;
        _quality = quality ?? new MpvQualityOptions(false, false, false);
        _loop = loop;
        _logFileName = string.IsNullOrWhiteSpace(logFileName) ? "mpv-preview.log" : logFileName;
        _cookie = cookie;
        _startPaused = startPaused;
        _startPosition = startPosition > 0 ? startPosition : 0;
        _volume = Math.Clamp(volume, 0, 100);
        _muted = muted;
        _speed = speed is >= 0.25 and <= 4 ? speed : 1;
        IsAvailable = !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath);
    }

    public bool IsAvailable { get; }

    /// <summary>把 mpv 挂到这个子窗口上。同一个句柄重复调用不会重建实例。</summary>
    public bool Attach(IntPtr hwnd)
    {
        lock (_gate)
        {
            if (_disposed || !IsAvailable || hwnd == IntPtr.Zero) return false;
            if (_mpv is not null && _hwnd == hwnd) return true;

            ReleaseCore();

            var interop = MpvInterop.TryLoad(_dllPath);
            if (interop is null) return false;

            if (!interop.Create())
            {
                interop.Dispose();
                return false;
            }

            interop.SetOption("wid", hwnd.ToInt64().ToString());
            interop.SetOption("audio", "yes");
            interop.SetOption("volume", _volume.ToString("0"));
            interop.SetOption("mute", _muted ? "yes" : "no");
            interop.SetOption("speed", _speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            interop.SetOption("loop-file", _loop ? "inf" : "no");
            if (_startPaused) interop.SetOption("pause", "yes");
            if (_startPosition > 0.05) interop.SetOption("start", _startPosition.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            interop.SetOption("osc", "no");
            interop.SetOption("osd-level", "0");
            interop.SetOption("input-default-bindings", "no");
            interop.SetOption("terminal", "no");
            interop.SetOption("keep-open", "yes");

            // 网络流带桌面浏览器 UA；Referer 仅在播放 B 站流时按 URL 动态设置，避免误发给 QQ 闪传等源引发 400。
            interop.SetOption("user-agent", BrowserUa);
            var safeCookie = SanitizeHeaderValue(_cookie);
            if (!string.IsNullOrWhiteSpace(safeCookie))
                interop.SetOption("http-header-fields", "Cookie: " + safeCookie);
            interop.SetOption("load-scripts", "no");
            interop.SetOption("ytdl", "no");

            // B 站偶尔有连上不动的 CDN 节点，默认等 60 秒太久，关窗口也拽不回来。
            interop.SetOption("network-timeout", "10");

            // 和壁纸同一条渲染链路：D3D11 + 硬解，子窗口必须 flip 才画得出来；开启 VSR/HDR 时对齐 d3d11va。
            interop.SetOption("vo", "gpu");
            interop.SetOption("gpu-context", "d3d11");
            interop.SetOption("gpu-api", "d3d11");
            interop.SetOption("hwdec", _quality.EnableVsr || _quality.EnableIntelVsr || _quality.EnableRtxHdr ? "d3d11va" : "auto-safe");
            interop.SetOption("d3d11-flip", "yes");

            MpvScreenRenderer.ApplyQualityOptions(interop, _quality, "预览");

            var logFile = Path.Combine(AppPaths.LogDirectory, _logFileName);
            interop.SetOption("log-file", logFile);

            if (!interop.Initialize())
            {
                interop.Dispose();
                RadioLog.Warn($"预览播放器初始化失败，细节看 {logFile}");
                return false;
            }

            interop.RegisterDrVidStream();
            _mpv = interop;
            _hwnd = hwnd;
            return true;
        }
    }

    public bool Play(string url, string? cookie = null)
    {
        var target = DrVidPackager.IsDrVidFile(url) && File.Exists(url)
            ? "drvid://" + Uri.EscapeDataString(Path.GetFullPath(url))
            : url;
        lock (_gate)
        {
            if (_mpv is null) return false;
            var effectiveCookie = SanitizeHeaderValue(cookie ?? _cookie);
            _mpv.SetProperty("http-header-fields", string.IsNullOrWhiteSpace(effectiveCookie) ? string.Empty : "Cookie: " + effectiveCookie);
            _mpv.SetProperty("referrer", NeedsBilibiliReferer(target) ? Referer : string.Empty);
            return _mpv.Command("loadfile", target, "replace");
        }
    }

    private static string SanitizeHeaderValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();

    private static bool IsHostOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static bool NeedsBilibiliReferer(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host;
        return IsHostOrSubdomain(host, "bilibili.com")
               || IsHostOrSubdomain(host, "bilivideo.com")
               || IsHostOrSubdomain(host, "bilivideo.cn")
               || IsHostOrSubdomain(host, "bilivideo.net")
               || IsHostOrSubdomain(host, "hdslb.com");
    }

    public void SetPaused(bool paused)
    {
        lock (_gate) _mpv?.SetProperty("pause", paused ? "yes" : "no");
    }

    /// <summary>前后跳，单位秒，负数往回。</summary>
    public bool SeekRelative(double seconds)
    {
        lock (_gate) return _mpv?.Command("seek", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)) ?? false;
    }

    /// <summary>跳到某个时间点。滑块松手时用这个。</summary>
    public bool SeekAbsolute(double seconds)
    {
        lock (_gate) return _mpv is not null && _mpv.Command("seek", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "absolute");
    }

    public bool IsPaused
    {
        get { lock (_gate) return string.Equals(_mpv?.GetPropertyString("pause"), "yes", StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>网络流卡住了，mpv 正在填缓冲。</summary>
    public bool Buffering
    {
        get { lock (_gate) return string.Equals(_mpv?.GetPropertyString("paused-for-cache"), "yes", StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>当前拉流速度（字节/秒）。</summary>
    public double? CacheSpeedBytesPerSec
    {
        get { lock (_gate) return _mpv is not null && _mpv.GetPropertyDouble("cache-speed", out var value) ? value : null; }
    }

    /// <summary>缓冲是否已暂停拉流（如已缓冲满，此时速度归 0 不算慢速）。</summary>
    public bool CacheIdle
    {
        get { lock (_gate) return string.Equals(_mpv?.GetPropertyString("demuxer-cache-idle"), "yes", StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>累计丢帧数（输出丢帧 + 解码丢帧）。</summary>
    public long DroppedFrames
    {
        get
        {
            lock (_gate)
            {
                if (_mpv is null) return 0;
                var vo = _mpv.GetPropertyDouble("frame-drop-count", out var voDrops) ? (long)voDrops : 0;
                var dec = _mpv.GetPropertyDouble("decoder-frame-drop-count", out var decDrops) ? (long)decDrops : 0;
                return Math.Max(0, vo) + Math.Max(0, dec);
            }
        }
    }

    /// <summary>播到结尾了。keep-open 会停在最后一帧，用它决定按钮显示"重播"。</summary>
    public bool Ended
    {
        get { lock (_gate) return string.Equals(_mpv?.GetPropertyString("eof-reached"), "yes", StringComparison.OrdinalIgnoreCase); }
    }

    public void Stop()
    {
        lock (_gate) _mpv?.Command("stop");
    }

    public double? Position
    {
        get { lock (_gate) return _mpv is not null && _mpv.GetPropertyDouble("time-pos", out var value) ? value : null; }
    }

    public double? Duration
    {
        get { lock (_gate) return _mpv is not null && _mpv.GetPropertyDouble("duration", out var value) ? value : null; }
    }

    /// <summary>0-100 的音量。选片窗口自己记一份，不跟壁纸混着。</summary>
    public double Volume
    {
        get { lock (_gate) return _volume; }
        set
        {
            lock (_gate)
            {
                _volume = Math.Clamp(value, 0, 100);
                _mpv?.SetProperty("volume", _volume.ToString("0"));
            }
        }
    }

    public bool Muted
    {
        get { lock (_gate) return _muted; }
        set
        {
            lock (_gate)
            {
                _muted = value;
                _mpv?.SetProperty("mute", value ? "yes" : "no");
            }
        }
    }

    public double Speed
    {
        get { lock (_gate) return _speed; }
        set
        {
            lock (_gate)
            {
                _speed = Math.Clamp(value, 0.25, 4);
                _mpv?.SetProperty("speed", _speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>清空事件队列。UI 定时器每拍调一次，不然 libmpv 内部会积压。</summary>
    public void Pump()
    {
        lock (_gate) _mpv?.DrainEvents();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseCore();
        }
    }

    private void ReleaseCore()
    {
        _mpv?.Dispose();
        _mpv = null;
        _hwnd = IntPtr.Zero;
    }
}
