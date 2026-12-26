using System.Text.Json.Nodes;
using DimensionalRadio.Core.Lighting;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 壁纸总引擎：视频/图片交给进程内 libmpv，本地网页和 Wallpaper Engine 网页项目交给 WebView2。
/// 同一时间只跑一种后端，切类型时先把旧后端收起来；画质设置只对 libmpv 生效。
/// </summary>
public sealed class WallpaperEngine : IWallpaperProvider, IDisposable
{
    private readonly string _mpvDllPath;
    private readonly List<int> _configuredMonitorIndexes;
    private readonly List<int> _monitorIndexes;
    private string _displaySignature;

    private MpvWallpaperProvider? _mpvBackend;
    private WebWallpaperBackend? _webBackend;
    private SceneResourceType? _activeType;
    private string? _activePath;
    private Dictionary<int, (string Path, SceneResourceType Type)>? _activeMonitorScenes;

    private MpvQualityOptions _quality = new(false, false, true);
    private bool _audioEnabled;
    private double _audioVolume = 70;
    private WallpaperScaleMode _scaleMode = WallpaperScaleMode.Fill;
    private WallpaperVideoLoadMode _loadMode = WallpaperVideoLoadMode.MemoryCache;
    private WallpaperTransitionStyle _transitionStyle = WallpaperTransitionStyle.Fade;
    private WallpaperTransitionOverlay? _activeTransition;
    private WallpaperSpectrumReader? _spectrumReader;
    private WallpaperMediaState? _media;
    private JsonObject? _webProperties;
    private bool _playing = true;
    private volatile bool _webLightingEnabled;
    private bool _disposed;

    /// <summary>网页壁纸页面已经接管媒体信息（只对 WE 网页项目触发）。</summary>
    public event Action? WebMediaTakenOver;

    /// <summary>网页页面回写属性值，交给宿主校验存盘；参数是当前网页资源路径和页面给的键值表。</summary>
    public event Action<string, JsonObject>? WebPropertyUpdateRequested;

    /// <summary>网页页面推上来的一帧灯效。</summary>
    public event Action<WebLedFrame>? WebLedFrameRequested;

    /// <summary>网页页面通过 window.cue 调上来的请求。</summary>
    public event Action<WebCueRequest>? WebCueRequested;

    /// <summary>网页壁纸是否订阅了实时歌词。</summary>
    public event Action<bool>? WebLyricsSubscriptionChanged;

    /// <summary>网页壁纸发起的双向播控指令。</summary>
    public event Action<WebPlaybackCommand>? WebPlaybackCommandRequested;

    /// <summary>网页壁纸发起的系统文件选择请求。</summary>
    public event Action<WebPickFileRequest>? WebPickFileRequested;

    /// <summary>网页壁纸引擎运行异常（stage, errorType, message, webViewVersion）。</summary>
    public event Action<string, string, string, string>? WebWallpaperErrorOccurred;

    /// <summary>网页壁纸当前是否应该向灯效后端输出（加载完成或从暂停恢复为 true，切走/暂停为 false）。</summary>
    public event Action<bool>? WebActivityChanged;

    public WallpaperEngine(string mpvDllPath, IEnumerable<int> monitorIndexes)
    {
        _mpvDllPath = mpvDllPath;
        _configuredMonitorIndexes = monitorIndexes.Distinct().Order().ToList();
        if (_configuredMonitorIndexes.Count == 0) _configuredMonitorIndexes.Add(0);
        _monitorIndexes = [.. DisplayLayout.ResolveMonitorIndexes(_configuredMonitorIndexes, Monitors.All().Count)];
        _displaySignature = DisplayLayout.Signature(DisplayLayout.Snapshot());
    }

    /// <summary>显示配置变化后的恢复统计，写进诊断包用。</summary>
    public int DisplayRecoveryAttempts { get; private set; }
    public int DisplayRecoveryFailures { get; private set; }
    public DateTimeOffset? LastDisplayRecoveryAt { get; private set; }

    public string ProviderName => "内置壁纸引擎";

    public bool IsAvailable =>
        (!string.IsNullOrWhiteSpace(_mpvDllPath) && File.Exists(_mpvDllPath)) ||
        WebViewEnvironment.IsRuntimeAvailable();

    public SceneResourceType? ActiveType => _activeType;

    /// <summary>返回当前网页壁纸关联的外部渲染进程树 PID（供 GPU 过载保护一并采样）。</summary>
    public IReadOnlyList<int> GetExternalProcessIds() =>
        _activeType == SceneResourceType.Web && _webBackend is not null
            ? _webBackend.GetBrowserProcessTreeIds()
            : [];

    public async Task SetSceneAsync(string resourcePath, SceneResourceType resourceType, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new WallpaperException("壁纸引擎已经释放了");
        if (string.IsNullOrWhiteSpace(resourcePath)) throw new WallpaperException("这个场景还没有指定壁纸文件");
        if (!File.Exists(resourcePath)) throw new WallpaperException($"壁纸文件不存在：{resourcePath}");

        var previousType = _activeType;
        var previousHandles = previousType is not null && _transitionStyle != WallpaperTransitionStyle.None
            ? GetActiveWindowHandles(previousType.Value)
            : [];
        CancelActiveTransition();
        WallpaperTransitionOverlay? transition = previousHandles.Count > 0
            ? WallpaperTransitionOverlay.TryCaptureAndCover(previousHandles)
            : null;
        _activeTransition = transition;

        _activeType = null;
        _activePath = null;
        _activeMonitorScenes = null;
        if (previousType == SceneResourceType.Web) WebActivityChanged?.Invoke(false);

        try
        {
            if (resourceType == SceneResourceType.Web)
            {
                await CloseMpvBackendAsync(cancellationToken);
                var web = GetWebBackend();
                await web.SetSceneAsync(resourcePath, cancellationToken);
                // 切场景期间若并发改了播放状态，这里按最新 _playing 补齐一次同步。
                await web.SetPlayingAsync(_playing, cancellationToken);
            }
            else
            {
                await CloseWebBackendAsync(cancellationToken);
                var mpv = GetMpvBackend();
                await mpv.SetSceneAsync(resourcePath, resourceType, cancellationToken);
                await mpv.SetPlayingAsync(_playing, cancellationToken);
            }

            _activeType = resourceType;
            _activePath = resourcePath;
            if (resourceType == SceneResourceType.Web && _playing) WebActivityChanged?.Invoke(true);
            transition?.StartReveal(_transitionStyle, resourceType == SceneResourceType.Web ? 260 : 120);
        }
        catch
        {
            CancelActiveTransition();
            // 旧后端在切换前已经收起，失败后桌面就是空的，别把状态还记成上一个场景。
            _activeType = null;
            _activePath = null;
            throw;
        }
    }

    /// <summary>按显示器独立下发不同壁纸（支持 mpv 与 WebView2 混排）。</summary>
    public async Task SetMonitorScenesAsync(
        IReadOnlyDictionary<int, (string Path, SceneResourceType Type)> scenesByMonitor,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new WallpaperException("壁纸引擎已经释放了");

        var webMap = new Dictionary<int, string>();
        var mpvMap = new Dictionary<int, (string Path, SceneResourceType Type)>();
        foreach (var (monitorIndex, entry) in scenesByMonitor)
        {
            if (string.IsNullOrWhiteSpace(entry.Path) || !File.Exists(entry.Path)) continue;
            if (entry.Type == SceneResourceType.Web)
                webMap[monitorIndex] = entry.Path;
            else
                mpvMap[monitorIndex] = entry;
        }

        if (webMap.Count == 0 && mpvMap.Count == 0)
        {
            await CloseAsync(cancellationToken);
            return;
        }

        CancelActiveTransition();
        var hadWeb = _webBackend is not null;
        _activeType = null;
        _activePath = null;
        _activeMonitorScenes = null;

        try
        {
            if (webMap.Count > 0)
            {
                var web = GetWebBackend();
                await web.SetMonitorScenesAsync(webMap, cancellationToken);
                await web.SetPlayingAsync(_playing, cancellationToken);
            }
            else if (hadWeb)
            {
                await CloseWebBackendAsync(cancellationToken);
            }

            if (mpvMap.Count > 0)
            {
                var mpv = GetMpvBackend();
                await mpv.SetMonitorScenesAsync(mpvMap, cancellationToken);
                await mpv.SetPlayingAsync(_playing, cancellationToken);
            }
            else if (_mpvBackend is not null)
            {
                await CloseMpvBackendAsync(cancellationToken);
            }

            var activeMap = new Dictionary<int, (string Path, SceneResourceType Type)>(mpvMap);
            foreach (var (monitorIndex, webPath) in webMap)
                activeMap[monitorIndex] = (webPath, SceneResourceType.Web);

            _activeMonitorScenes = activeMap;
            var primary = activeMap.Values.First();
            _activePath = primary.Path;
            _activeType = primary.Type;
            WebActivityChanged?.Invoke(webMap.Count > 0 && _playing);
        }
        catch
        {
            _activeType = null;
            _activePath = null;
            _activeMonitorScenes = null;
            throw;
        }
    }

    public async Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default)
    {
        _playing = playing;
        var hasWeb = _webBackend is not null && (_activeType == SceneResourceType.Web || _activeMonitorScenes?.Values.Any(v => v.Type == SceneResourceType.Web) == true);
        var hasMpv = _mpvBackend is not null && (_activeType is not null and not SceneResourceType.Web || _activeMonitorScenes?.Values.Any(v => v.Type != SceneResourceType.Web) == true);
        if (hasWeb)
        {
            WebActivityChanged?.Invoke(playing);
            await _webBackend!.SetPlayingAsync(playing, cancellationToken);
        }
        if (hasMpv)
        {
            await _mpvBackend!.SetPlayingAsync(playing, cancellationToken);
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        CancelActiveTransition();
        var wasWeb = _activeType == SceneResourceType.Web || _activeMonitorScenes?.Values.Any(v => v.Type == SceneResourceType.Web) == true;
        await CloseWebBackendAsync(cancellationToken);
        await CloseMpvBackendAsync(cancellationToken);
        _activeType = null;
        _activePath = null;
        _activeMonitorScenes = null;
        if (wasWeb) WebActivityChanged?.Invoke(false);
    }

    /// <summary>
    /// 显示器布局/分辨率/刷新率变了就重建后端，并把当前场景按新布局重新铺上去。
    /// 双屏恢复时 mpv 退出或 WebView2 IPC 超时也靠这条路兜底。
    /// </summary>
    public async Task<bool> RefreshDisplaysAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;

        var layout = DisplayLayout.Snapshot();
        var signature = DisplayLayout.Signature(layout);
        if (string.Equals(signature, _displaySignature, StringComparison.Ordinal)) return false;

        var oldSignature = _displaySignature;
        _displaySignature = signature;
        DisplayRecoveryAttempts++;
        LastDisplayRecoveryAt = DateTimeOffset.Now;

        var activeType = _activeType;
        var activePath = _activePath;
        var activeMonitorScenes = _activeMonitorScenes is { Count: > 0 }
            ? new Dictionary<int, (string Path, SceneResourceType Type)>(_activeMonitorScenes)
            : null;
        var nextMonitors = DisplayLayout.ResolveMonitorIndexes(_configuredMonitorIndexes, layout.Count);

        RadioLog.Info($"[壁纸恢复] 显示配置变化：{oldSignature} → {signature}；重建显示器 [{string.Join(",", nextMonitors)}]");

        CancelActiveTransition();
        _activeType = null;
        _activePath = null;
        _activeMonitorScenes = null;
        await CloseWebBackendAsync(cancellationToken);
        await CloseMpvBackendAsync(cancellationToken);
        DisposeBackends();

        _monitorIndexes.Clear();
        _monitorIndexes.AddRange(nextMonitors);

        if (activeMonitorScenes is not null)
        {
            try
            {
                await SetMonitorScenesAsync(activeMonitorScenes, cancellationToken);
                RadioLog.Info("[壁纸恢复] 已按新布局恢复多屏独立壁纸");
                return true;
            }
            catch (Exception exception)
            {
                DisplayRecoveryFailures++;
                RadioLog.Warn("[壁纸恢复] 按新布局恢复多屏独立壁纸失败", exception);
                return false;
            }
        }

        if (activeType is null || activePath is null) return true;

        try
        {
            await SetSceneAsync(activePath, activeType.Value, cancellationToken);
            RadioLog.Info($"[壁纸恢复] 已按新布局恢复场景 {activePath}");
            return true;
        }
        catch (Exception exception)
        {
            DisplayRecoveryFailures++;
            RadioLog.Warn("[壁纸恢复] 按新布局恢复场景失败", exception);
            return false;
        }
    }

    public string DescribeDisplayStatus()
    {
        var layout = DisplayLayout.Snapshot();
        var last = LastDisplayRecoveryAt is { } time ? time.ToString("yyyy-MM-dd HH:mm:ss") : "无";
        return $"显示器 {DisplayLayout.Describe(layout)}（{(DisplayLayout.HasMixedRefreshRates(layout) ? "混合刷新率" : "单一刷新率")}）" +
               $" | 当前后端 [{string.Join(",", _monitorIndexes)}] | 配置 [{string.Join(",", _configuredMonitorIndexes)}]" +
               $" | 恢复 {DisplayRecoveryAttempts} 次 / 失败 {DisplayRecoveryFailures} 次 / 最近 {last}";
    }

    private void DisposeBackends()
    {
        try
        {
            _webBackend?.Dispose();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("释放网页壁纸后端时出错", exception);
        }
        _webBackend = null;

        try
        {
            _mpvBackend?.Dispose();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("释放 libmpv 壁纸后端时出错", exception);
        }
        _mpvBackend = null;
    }

    public double? ReadPositionSeconds() =>
        _activeType == SceneResourceType.Web ? null : _mpvBackend?.ReadPositionSeconds();

    public double? ReadDurationSeconds() =>
        _activeType == SceneResourceType.Web ? null : _mpvBackend?.ReadDurationSeconds();

    public bool SeekSeconds(double seconds) =>
        _activeType != SceneResourceType.Web && _mpvBackend is not null && _mpvBackend.SeekSeconds(seconds);

    public void UpdateQuality(MpvQualityOptions quality)
    {
        _quality = quality;
        _mpvBackend?.UpdateQuality(quality);
    }

    public void UpdateAudio(bool enabled, double volume)
    {
        _audioEnabled = enabled;
        _audioVolume = Math.Clamp(volume, 0, 100);
        _mpvBackend?.UpdateAudio(_audioEnabled, _audioVolume);
        _webBackend?.UpdateAudio(_audioEnabled, _audioVolume);
    }

    public void UpdateScaleMode(WallpaperScaleMode mode)
    {
        _scaleMode = mode;
        _mpvBackend?.UpdateScaleMode(mode);
    }

    public void UpdateVideoLoadMode(WallpaperVideoLoadMode mode)
    {
        _loadMode = mode;
        _mpvBackend?.UpdateVideoLoadMode(mode);
    }

    public void UpdateTransition(WallpaperTransitionStyle style) => _transitionStyle = style;

    private IReadOnlyList<IntPtr> GetActiveWindowHandles(SceneResourceType activeType) =>
        activeType == SceneResourceType.Web
            ? (_webBackend?.GetWindowHandles() ?? [])
            : (_mpvBackend?.GetWindowHandles() ?? []);

    private void CancelActiveTransition()
    {
        var old = Interlocked.Exchange(ref _activeTransition, null);
        old?.Cancel();
    }

    public void UpdateSpectrumReader(WallpaperSpectrumReader? reader)
    {
        _spectrumReader = reader;
        _webBackend?.SetSpectrumReader(reader);
    }

    public void UpdateMedia(WallpaperMediaState? media)
    {
        _media = media;
        _webBackend?.UpdateMedia(media);
    }

    public bool HasWebLyricsSubscriber => _webBackend?.HasLyricsSubscriber == true;

    public void UpdateLyrics(WallpaperLyricsState? lyrics) => _webBackend?.UpdateLyrics(lyrics);

    /// <summary>网页灯效总开关；关掉后已打开的页面也会收到停用通知。</summary>
    public void SetWebLightingEnabled(bool enabled)
    {
        _webLightingEnabled = enabled;
        _webBackend?.SetLightingEnabled(enabled);
    }

    public void SendWebCueResult(string json) => _webBackend?.PushCueResult(json);

    public void SendWebPickFileResult(int requestId, WebPickedFile? file) => _webBackend?.SendPickFileResult(requestId, file);

    /// <summary>更新 WE 网页的属性表；changedKey 非空时只把改动的那条推给正在运行的页面。</summary>
    public void UpdateWebProperties(JsonObject? properties, string? changedKey = null)
    {
        _webProperties = properties?.DeepClone() as JsonObject;
        _webBackend?.SetProperties(_webProperties, changedKey);
    }

    public WallpaperVideoParameters? GetVideoParameters() =>
        _activeType == SceneResourceType.Web ? null : _mpvBackend?.GetVideoParameters();

    public bool TryCaptureFrame(string resourcePath, string imagePath)
    {
        if (_activeType == SceneResourceType.Web)
            return _webBackend?.TryCaptureFrame(resourcePath, imagePath) == true;
        return _activeType != SceneResourceType.Web && _mpvBackend is not null &&
               _mpvBackend.TryCaptureFrame(resourcePath, imagePath);
    }

    private MpvWallpaperProvider GetMpvBackend()
    {
        if (_mpvBackend is not null) return _mpvBackend;

        var mpv = new MpvWallpaperProvider(_mpvDllPath, _monitorIndexes);
        mpv.UpdateQuality(_quality);
        mpv.UpdateAudio(_audioEnabled, _audioVolume);
        mpv.UpdateScaleMode(_scaleMode);
        mpv.UpdateVideoLoadMode(_loadMode);
        _mpvBackend = mpv;
        return mpv;
    }

    private WebWallpaperBackend GetWebBackend()
    {
        if (_webBackend is not null) return _webBackend;

        var web = new WebWallpaperBackend(_monitorIndexes);
        web.MediaTakenOver += () => WebMediaTakenOver?.Invoke();
        web.PropertyUpdateRequested += (path, values) => WebPropertyUpdateRequested?.Invoke(path, values);
        web.LedFrameRequested += frame => WebLedFrameRequested?.Invoke(frame);
        web.EngineErrorOccurred += (stage, errorType, message, webViewVersion) =>
            WebWallpaperErrorOccurred?.Invoke(stage, errorType, message, webViewVersion);
        web.CueRequested += request => WebCueRequested?.Invoke(request);
        web.LyricsSubscriptionChanged += wants => WebLyricsSubscriptionChanged?.Invoke(wants);
        web.PlaybackCommandRequested += cmd => WebPlaybackCommandRequested?.Invoke(cmd);
        web.PickFileRequested += req => WebPickFileRequested?.Invoke(req);
        web.SetLightingEnabled(_webLightingEnabled);
        web.UpdateAudio(_audioEnabled, _audioVolume);
        web.SetSpectrumReader(_spectrumReader);
        if (_webProperties is not null) web.SetProperties(_webProperties);
        _ = web.SetPlayingAsync(_playing);
        if (_media is not null) web.UpdateMedia(_media);
        _webBackend = web;
        return web;
    }

    private async Task CloseMpvBackendAsync(CancellationToken cancellationToken)
    {
        if (_mpvBackend is null) return;
        try
        {
            await _mpvBackend.CloseAsync(cancellationToken);
        }
        catch (WallpaperException exception)
        {
            RadioLog.Warn("关闭 libmpv 壁纸时出错", exception);
        }
    }

    private async Task CloseWebBackendAsync(CancellationToken cancellationToken)
    {
        if (_webBackend is null) return;
        try
        {
            await _webBackend.CloseAsync(cancellationToken);
        }
        catch (WallpaperException exception)
        {
            RadioLog.Warn("关闭网页壁纸时出错", exception);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActiveTransition();
        WebActivityChanged?.Invoke(false);

        DisposeBackends();
        _activeType = null;
        _activePath = null;
    }
}