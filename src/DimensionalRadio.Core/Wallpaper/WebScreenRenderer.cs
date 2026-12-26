using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using DimensionalRadio.Core.Lighting;
using Microsoft.Web.WebView2.Core;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 单块显示器上的网页壁纸渲染器：WorkerW 桌面上挂一个 WebView2 控制器。
/// 本地网页走虚拟域名托管，不暴露 file://；所有页面注入次元电台自己的 window.dradio 桥，
/// WE 项目再额外注入兼容垫片。
/// </summary>
internal sealed class WebScreenRenderer : IDisposable
{
    private const string VirtualHost = "dradio.local";
    private const string OriginPrefix = "https://dradio.local/";

    private readonly int _monitorIndex;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private DesktopWallpaperWindow? _window;
    private CoreWebView2Controller? _controller; // 只在壁纸线程碰
    private CoreWebView2? _core;                 // 同上
    private MonitorBounds? _bounds;
    private readonly object _scenePropertyGate = new();
    private JsonObject _sceneProperties = new();
    private WeWebProject? _sceneProject;
    private string? _bridgeScriptId;
    private string? _shimScriptId;
    private long _scriptRefreshGeneration;
    private long _sceneGeneration;
    private readonly WebRateWindow _pageMessageRate = new(WebBridgeLimits.MaxPageMessagesPerSecond);
    private readonly WebRateWindow _pageCharRate = new(int.MaxValue, WebBridgeLimits.MaxPageCharsPerSecond);
    private readonly WebRateWindow _randomFileRate = new(WebBridgeLimits.MaxRandomFileCallsPerSecond);
    private int _randomFileImports;
    private long _lastRateErrorAt;
    private long _lastRandomFileErrorAt;
    private volatile bool _interactive;
    private volatile string? _currentPath;
    private volatile bool _playing = true;
    private volatile bool _audioRequested;
    private volatile bool _wantsStatus;
    private volatile bool _wantsProperties;
    private volatile bool _wantsThumbnail;
    private volatile bool _wantsPlayback;
    private volatile bool _wantsTimeline;
    private volatile bool _wantsLyrics;
    private volatile bool _lightingEnabled;
    private volatile bool _audioEnabled;
    private double _audioVolume = 70;
    private bool _disposed;

    public int MonitorIndex => _monitorIndex;

    public WebScreenRenderer(int monitorIndex)
    {
        _monitorIndex = monitorIndex;
    }

    public bool IsAvailable => WebViewEnvironment.IsRuntimeAvailable();

    public IntPtr WindowHandle => _window is { IsAlive: true } window ? window.Handle : IntPtr.Zero;

    public bool ContainsPoint(int x, int y)
    {
        if (!_interactive) return false;
        var bounds = _bounds;
        return bounds is not null &&
               x >= bounds.Left && x < bounds.Left + bounds.Width &&
               y >= bounds.Top && y < bounds.Top + bounds.Height;
    }

    public void ForwardMouse(DesktopMouseAction action, int screenX, int screenY, int delta = 0)
    {
        if (!_interactive) return;
        var window = _window;
        if (window is null) return;

        window.Post(() => ForwardMouseOnThread(action, screenX, screenY, delta));
    }

    public void ForwardMouseLeave()
    {
        var window = _window;
        if (window is null) return;

        window.Post(() => ForwardMouseOnThread(DesktopMouseAction.Leave, 0, 0, 0));
    }

    public bool WantsAudio => _audioRequested;

    public bool WantsMedia(string kind) => kind switch
    {
        "status" => _wantsStatus,
        "properties" => _wantsProperties,
        "thumbnail" => _wantsThumbnail,
        "playback" => _wantsPlayback,
        "timeline" => _wantsTimeline,
        "lyrics" => _wantsLyrics,
        _ => false
    };

    /// <summary>页面刚注册音频或媒体回调，把对应的通道名报给后端补发当前状态。</summary>
    public event Action<string>? ListenerActivated;

    /// <summary>页面通过 dradio.setProperty / setProperties 回写属性值。</summary>
    public event Action<JsonObject>? PropertyUpdateRequested;

    /// <summary>页面通过 wpPlugins.led 推上来的一帧灯效。</summary>
    public event Action<WebLedFrame>? LedFrameRequested;

    /// <summary>页面通过 window.cue 调上来的 iCUE 查询或写灯请求。</summary>
    public event Action<WebCueRequest>? CueRequested;

    /// <summary>页面通过 dradio.playback 发起的播控指令。</summary>
    public event Action<WebPlaybackCommand>? PlaybackCommandRequested;

    /// <summary>页面通过 dradio.pickFile 发起的系统文件选择请求。</summary>
    public event Action<WebPickFileRequest>? PickFileRequested;

    /// <summary>网页壁纸引擎运行异常（stage, errorType, message, webViewVersion）。</summary>
    public event Action<string, string, string, string>? EngineErrorOccurred;

    private string _webViewVersion = string.Empty;

    public async Task SetSceneAsync(string resourcePath, JsonObject? effectiveProperties = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed) throw new WallpaperException("壁纸后端已经释放了");
            if (!IsAvailable) throw new WallpaperException("缺少 WebView2 Runtime，请安装 Microsoft Edge WebView2 后重试");
            if (string.IsNullOrWhiteSpace(resourcePath)) throw new WallpaperException("这个场景还没有指定壁纸文件");

            var fullPath = Path.GetFullPath(resourcePath);
            if (!File.Exists(fullPath)) throw new WallpaperException($"壁纸文件不存在：{resourcePath}");

            DrWebVirtualPackage? virtualPackage = null;
            WeWebProject? project = null;
            string rootDirectory;
            string entryRelativePath;
            if (WebWallpaperPackager.IsDrWebFile(fullPath))
            {
                virtualPackage = DrWebVirtualPackage.Open(fullPath);
                project = virtualPackage.Project;
                rootDirectory = fullPath;
                entryRelativePath = project.EntryRelativePath;
            }
            else
            {
                project = WeWebProject.TryLoad(fullPath);
                if (project is not null)
                {
                    rootDirectory = project.RootDirectory;
                    entryRelativePath = project.EntryRelativePath;
                }
                else if (WeWebProject.IsHtml(fullPath))
                {
                    rootDirectory = Path.GetDirectoryName(fullPath) ?? throw new WallpaperException("网页文件路径无效");
                    entryRelativePath = Path.GetFileName(fullPath);
                }
                else
                {
                    throw new WallpaperException("网页壁纸需要一个 HTML 文件或网页项目");
                }
            }

            _interactive = false;
            var window = EnsureWindow();
            window.Show(false);
            var playing = _playing;

            await window.RunAsync(async () =>
            {
                CloseControllerOnThread();

                var controller = await CreateControllerAsync(window.Handle);
                var core = controller.CoreWebView2;

                _controller = controller;
                _core = core;
                BrowserProcessId = unchecked((int)core.BrowserProcessId);
                ResetListenerFlags();
                try
                {
                    ConfigureCore(core);

                    core.NewWindowRequested += OnNewWindowRequested;
                    core.DownloadStarting += OnDownloadStarting;
                    core.PermissionRequested += OnPermissionRequested;
                    core.NavigationStarting += OnNavigationStarting;
                    core.WebMessageReceived += OnWebMessageReceived;
                    core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += OnWebResourceRequested;
                    core.ProcessFailed += OnProcessFailed;
                    try { _webViewVersion = core.Environment.BrowserVersionString ?? string.Empty; } catch { }

                    _singleFileEntry = project is null
                        ? BuildEntryUrl(entryRelativePath)
                        : null;
                    _virtualPackage = virtualPackage;
                    Directory.CreateDirectory(AppPaths.WebAssetDirectory);
                    if (virtualPackage is null)
                        core.SetVirtualHostNameToFolderMapping(VirtualHost, rootDirectory, CoreWebView2HostResourceAccessKind.DenyCors);
                    core.SetVirtualHostNameToFolderMapping(WebAssetStore.AssetsHost, AppPaths.WebAssetDirectory, CoreWebView2HostResourceAccessKind.Allow);

                    var initialProperties = project is not null
                        ? effectiveProperties ?? project.DefaultProperties
                        : new JsonObject();
                    lock (_scenePropertyGate) _sceneProperties = (JsonObject)initialProperties.DeepClone();
                    _sceneProject = project;
                    _bridgeScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(DradioBridgeScript.Build(initialProperties, _lightingEnabled, project));
                    if (project is not null)
                        _shimScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(WeShimScript.Build(project, effectiveProperties, !playing, _lightingEnabled));

                    var navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    CoreWebView2WebErrorStatus navError = CoreWebView2WebErrorStatus.Unknown;
                    void OnCompleted(object? _, CoreWebView2NavigationCompletedEventArgs args)
                    {
                        if (!args.IsSuccess) navError = args.WebErrorStatus;
                        navigation.TrySetResult(args.IsSuccess);
                    }
                    core.NavigationCompleted += OnCompleted;

                    try
                    {
                        core.Navigate(BuildEntryUrl(entryRelativePath));
                        if (await Task.WhenAny(navigation.Task, Task.Delay(TimeSpan.FromSeconds(15))) != navigation.Task)
                        {
                            EngineErrorOccurred?.Invoke("navigation", "Timeout", "网页壁纸加载超时", _webViewVersion);
                            throw new WallpaperException("网页壁纸加载超时");
                        }
                        if (!await navigation.Task)
                        {
                            EngineErrorOccurred?.Invoke("navigation", navError.ToString(), $"Navigation failed: {navError}", _webViewVersion);
                            throw new WallpaperException("网页壁纸加载失败，检查入口文件和项目资源是否完整");
                        }
                    }
                    finally
                    {
                        core.NavigationCompleted -= OnCompleted;
                    }

                    var monitor = Monitors.Of(_monitorIndex);
                    try
                    {
                        controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
                        controller.Bounds = new Rectangle(0, 0, monitor.Width, monitor.Height);
                    }
                    catch (Exception exception)
                    {
                        RadioLog.Warn("WebView2 控制器尺寸设置失败，使用默认随窗口大小", exception);
                    }

                    controller.IsVisible = true;
                    window.Show(true);

                    _bounds = monitor;
                    _interactive = true;

                    if (!playing)
                    {
                        core.PostWebMessageAsJson("{\"kind\":\"paused\",\"paused\":true}");
                        _ = core.ExecuteScriptAsync(BuildPauseScript(true));
                    }

                    ApplyAudioOnThread();

                    return true;
                }
                catch
                {
                    CloseControllerOnThread();
                    window.Show(false);
                    throw;
                }
            }, 25000);

            _currentPath = fullPath;
            RadioLog.Info(project is not null
                ? $"WebView2：已切到 Wallpaper Engine 网页项目 {project.Title}（{rootDirectory}）"
                : $"WebView2：已切到网页 {fullPath}");
        }
        catch (WallpaperException)
        {
            throw;
        }
        catch (Exception exception)
        {
            EngineErrorOccurred?.Invoke("init", exception.GetType().Name, exception.Message, _webViewVersion);
            throw new WallpaperException($"网页壁纸启动失败：{exception.Message}");
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>把属性变更消息送到页面；属性面板改完值实时生效，不重新加载网页。</summary>
    public void PushWebProperties(string payloadJson)
    {
        // 宿主留完整属性表给 randomFile 找目录，发给页面的那份抹掉 directory 的本机路径。
        MergeSceneProperties(payloadJson);
        var message = WebPropertyVisibility.MessageForPage(payloadJson);
        var window = _window;
        if (window is null) return;

        // 页面若自己刷新，启动脚本必须带上刚改过的属性。打开壁纸时写入的那份不会跟着变。
        window.Post(async () =>
        {
            await RefreshDocumentScriptsAsync();
            PushWebMessageOnThread(message);
        });
    }

    /// <summary>用当前属性表重写页面启动脚本，避免刷新后仍读到打开壁纸时的旧值。</summary>
    private async Task RefreshDocumentScriptsAsync()
    {
        var core = _core;
        if (_disposed || core is null) return;
        var generation = Interlocked.Increment(ref _scriptRefreshGeneration);
        var sceneGeneration = Volatile.Read(ref _sceneGeneration);

        JsonObject properties;
        lock (_scenePropertyGate) properties = (JsonObject)_sceneProperties.DeepClone();
        var project = _sceneProject;

        try
        {
            if (!string.IsNullOrEmpty(_bridgeScriptId))
            {
                core.RemoveScriptToExecuteOnDocumentCreated(_bridgeScriptId);
                _bridgeScriptId = null;
            }
            if (!string.IsNullOrEmpty(_shimScriptId))
            {
                core.RemoveScriptToExecuteOnDocumentCreated(_shimScriptId);
                _shimScriptId = null;
            }

            var newBridgeId = await core.AddScriptToExecuteOnDocumentCreatedAsync(
                DradioBridgeScript.Build(properties, _lightingEnabled, project));
            if (_disposed || generation != Volatile.Read(ref _scriptRefreshGeneration) ||
                sceneGeneration != Volatile.Read(ref _sceneGeneration) || !ReferenceEquals(core, _core))
            {
                try { core.RemoveScriptToExecuteOnDocumentCreated(newBridgeId); } catch { }
                return;
            }
            _bridgeScriptId = newBridgeId;

            if (project is not null)
            {
                var newShimId = await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    WeShimScript.Build(project, properties, !_playing, _lightingEnabled));
                if (_disposed || generation != Volatile.Read(ref _scriptRefreshGeneration) ||
                    sceneGeneration != Volatile.Read(ref _sceneGeneration) || !ReferenceEquals(core, _core))
                {
                    try { core.RemoveScriptToExecuteOnDocumentCreated(newShimId); } catch { }
                    return;
                }
                _shimScriptId = newShimId;
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("网页壁纸启动脚本更新失败", exception);
        }
    }

    private void MergeSceneProperties(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return;
            lock (_scenePropertyGate)
            {
                foreach (var property in data.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Object) continue;
                    var node = JsonNode.Parse(property.Value.GetRawText());
                    if (node is not null) _sceneProperties[property.Name] = node;
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>宿主 → 页面单条消息的字符数上限；超了不发，回一条 bridgeError 让页面能收到。</summary>
    private const int MaxHostMessageChars = WebBridgeLimits.MaxHostMessageChars;
    private const int MaxPageMessageChars = WebBridgeLimits.MaxPageMessageChars;

    /// <summary>无条件发给页面的宿主消息；页面自己按消息内容分流。</summary>
    public void PushWebMessage(string payloadJson)
    {
        if (_disposed) return;
        var window = _window;
        if (window is null) return;

        window.Post(() => PushWebMessageOnThread(payloadJson));
    }

    private void PushWebMessageOnThread(string payloadJson)
    {
        if (_disposed || _core is null) return;
        if (!WebBridgeLimits.IsHostMessageAllowed(payloadJson.Length))
        {
            ReportBridgeError("host_message_too_large", $"宿主消息过大（{payloadJson.Length} 字符，上限 {MaxHostMessageChars}），已丢弃");
            return;
        }

        try
        {
            _core.PostWebMessageAsJson(payloadJson);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("网页壁纸消息发送失败", exception);
            ReportBridgeError("host_message_failed", $"宿主消息发送失败：{exception.Message}");
        }
    }

    /// <summary>通道出错：写日志并给页面回一条 bridgeError（页面可挂 dradio.onError 收）。</summary>
    private void ReportBridgeError(string code, string message)
    {
        RadioLog.Warn($"[网页壁纸] {message}（{code}）");
        var core = _core;
        if (core is null) return;

        try
        {
            var payload = new JsonObject
            {
                ["kind"] = "bridgeError",
                ["code"] = code,
                ["message"] = message
            }.ToJsonString();
            core.PostWebMessageAsJson(payload);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("网页壁纸错误消息发送失败", exception);
        }
    }

    /// <summary>灯效开关变化时通知已打开的页面，补发或停用 WE LED 插件的 onPluginLoaded。</summary>
    public void SetLightingEnabled(bool enabled)
    {
        if (_disposed) return;
        _lightingEnabled = enabled;
        var window = _window;
        if (window is null) return;

        var flag = enabled ? "true" : "false";
        window.Post(async () =>
        {
            var core = _core;
            if (_disposed || core is null) return;
            await RefreshDocumentScriptsAsync();
            if (_disposed || !ReferenceEquals(core, _core)) return;
            try
            {
                _ = core.ExecuteScriptAsync(
                    $"window.__dradioSetLighting && window.__dradioSetLighting({flag}); window.__dradioWeSetPlugins && window.__dradioWeSetPlugins({flag});");
            }
            catch (Exception exception)
            {
                RadioLog.Warn("网页壁纸灯效插件状态推送失败", exception);
            }
        });
    }

    public async Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default)
    {
        _playing = playing;
        if (_disposed) return;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_window is null || _disposed) return;
            try
            {
                await _window.RunAsync(() =>
                {
                    if (_core is null) return Task.CompletedTask;
                    _core.PostWebMessageAsJson(playing ? "{\"kind\":\"paused\",\"paused\":false}" : "{\"kind\":\"paused\",\"paused\":true}");
                    return _core.ExecuteScriptAsync(BuildPauseScript(!playing));
                }, 5000);
            }
            catch (Exception exception) when (exception is WallpaperException or InvalidOperationException)
            {
                RadioLog.Warn("网页壁纸暂停状态没切过来", exception);
            }
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _interactive = false;
            _window?.Show(false);
            if (_window is not null)
            {
                try
                {
                    await _window.RunAsync(() =>
                    {
                        CloseControllerOnThread();
                        return Task.CompletedTask;
                    }, 4000);
                }
                catch (WallpaperException exception)
                {
                    RadioLog.Warn("关闭网页壁纸超时", exception);
                }
            }
            _currentPath = null;
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>给页面推一条宿主消息；只发给注册过对应回调的页面。</summary>
    public void PushMessage(string json, string channel)
    {
        var window = _window;
        if (window is null || _disposed) return;

        window.Post(() =>
        {
            if (_core is null) return;
            var wanted = channel switch
            {
                "audio" => _audioRequested,
                "status" => _wantsStatus,
                "properties" => _wantsProperties,
                "thumbnail" => _wantsThumbnail,
                "playback" => _wantsPlayback,
                "timeline" => _wantsTimeline,
                "lyrics" => _wantsLyrics,
                _ => false
            };
            if (!wanted) return;

            try
            {
                _core.PostWebMessageAsJson(json);
            }
            catch (Exception exception)
            {
                RadioLog.Warn("网页壁纸消息发送失败", exception);
            }
        });
    }

    public void UpdateAudio(bool enabled, double volume)
    {
        _audioEnabled = enabled;
        _audioVolume = Math.Clamp(volume, 0, 100);
        var window = _window;
        if (window is null || _disposed) return;
        window.Post(ApplyAudioOnThread);
    }

    private void ApplyAudioOnThread()
    {
        var core = _core;
        if (core is null) return;
        try
        {
            var muted = !_audioEnabled || _audioVolume <= 0;
            core.IsMuted = muted;
            var level = Math.Clamp(_audioVolume / 100.0, 0, 1)
                .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            _ = core.ExecuteScriptAsync(
                $"(() => {{ window.__dradioAudioVolume = {level}; document.querySelectorAll('video,audio').forEach((el) => {{ el.volume = {level}; }}); }})();");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("更新网页壁纸音量失败", exception);
        }
    }

    /// <summary>直接给页面回传一条宿主响应消息（如文件选择结果），不依赖订阅通道。</summary>
    public void PushRawMessage(string json)
    {
        var window = _window;
        if (window is null || _disposed) return;

        window.Post(() =>
        {
            if (_core is null) return;
            if (!WebBridgeLimits.IsHostMessageAllowed(json.Length))
            {
                ReportBridgeError("host_message_too_large", $"宿主响应消息过大（{json.Length} 字符，上限 {MaxHostMessageChars}），已丢弃");
                return;
            }
            try { _core.PostWebMessageAsJson(json); }
            catch (Exception exception) { RadioLog.Warn("网页壁纸响应消息发送失败", exception); }
        });
    }

    /// <summary>把当前网页画面截成 JPEG，首页拿去做场景预览；只有正显示这个页面时才截。</summary>
    public bool TryCapture(string resourcePath, string imagePath)
    {
        if (_disposed) return false;
        if (!_gate.Wait(0)) return false;

        try
        {
            var window = _window;
            if (window is null) return false;

            string fullPath;
            try { fullPath = Path.GetFullPath(resourcePath); }
            catch { return false; }
            if (!string.Equals(_currentPath, fullPath, StringComparison.OrdinalIgnoreCase)) return false;

            return window.RunAsync(async () =>
            {
                if (_disposed || _core is null) return false;

                var tempPath = imagePath + ".tmp";
                try
                {
                    var directory = Path.GetDirectoryName(imagePath);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        await _core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);

                    File.Move(tempPath, imagePath, overwrite: true);
                    return true;
                }
                catch (Exception exception)
                {
                    RadioLog.Warn("网页壁纸截图失败", exception);
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    return false;
                }
            }, 6000).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("网页壁纸截图超时", exception);
            return false;
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private DesktopWallpaperWindow EnsureWindow()
    {
        if (_window is { IsAlive: true }) return _window;

        _window?.Destroy();
        var window = new DesktopWallpaperWindow();
        if (!window.Create(_monitorIndex))
        {
            window.Destroy();
            throw new WallpaperException("创建桌面壁纸窗口失败");
        }

        _window = window;
        return window;
    }

    private void ForwardMouseOnThread(DesktopMouseAction action, int screenX, int screenY, int delta)
    {
        if (_disposed || _core is null) return;

        // 直接给 WebView2 子窗口 PostMessage 鼠标消息会被 Chromium 当成非活跃输入丢掉，
        // 统一走页面里的指针桥派发 PointerEvent / MouseEvent / WheelEvent。
        var payload = action switch
        {
            DesktopMouseAction.Leave => JsonSerializer.Serialize(new { kind = "desktopPointer", action = "leave" }),
            DesktopMouseAction.Move when _bounds is { } bounds => BuildPointerPayload("move", screenX, screenY, 0, bounds),
            DesktopMouseAction.LeftDown when _bounds is { } bounds => BuildPointerPayload("down", screenX, screenY, 0, bounds),
            DesktopMouseAction.LeftUp when _bounds is { } bounds => BuildPointerPayload("up", screenX, screenY, 0, bounds),
            DesktopMouseAction.Wheel when _bounds is { } bounds => BuildPointerPayload("wheel", screenX, screenY, delta, bounds),
            _ => null
        };
        if (payload is null) return;
        try { _core.PostWebMessageAsJson(payload); } catch { }
    }

    private static string BuildPointerPayload(string action, int screenX, int screenY, int delta, MonitorBounds bounds) =>
        JsonSerializer.Serialize(new
        {
            kind = "desktopPointer",
            action,
            x = screenX,
            y = screenY,
            delta,
            bounds = new { left = bounds.Left, top = bounds.Top, width = bounds.Width, height = bounds.Height }
        });

    private static async Task<CoreWebView2Controller> CreateControllerAsync(IntPtr hwnd)
    {
        var environment = await WebViewEnvironment.GetAsync();
        return await environment.CreateCoreWebView2ControllerAsync(hwnd);
    }

    private static void ConfigureCore(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsScriptEnabled = true;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        // 自己的 dradio 桥和 WE 兼容垫片都靠 web message 跟宿主通信，普通网页也要开。
        settings.IsWebMessageEnabled = true;
    }

    private static string BuildEntryUrl(string relativePath)
    {
        var segments = relativePath.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        return OriginPrefix + string.Join('/', segments);
    }

    private static string BuildPauseScript(bool paused)
    {
        var flag = paused ? "true" : "false";
        return $$"""
            (() => {
                const paused = {{flag}};
                const animated = window.__dradioPausedAnimations || (window.__dradioPausedAnimations = new WeakSet());
                document.querySelectorAll('video,audio').forEach((element) => {
                    if (paused) {
                        if (!element.paused) {
                            element.dataset.dradioWasPlaying = '1';
                            element.pause();
                        }
                    } else if (element.dataset.dradioWasPlaying) {
                        delete element.dataset.dradioWasPlaying;
                        const played = element.play();
                        if (played && typeof played.catch === 'function') played.catch(() => {});
                    }
                });
                try {
                    for (const animation of document.getAnimations()) {
                        if (paused) {
                            if (animation.playState === 'running') {
                                animated.add(animation);
                                animation.pause();
                            }
                        } else if (animated.has(animation)) {
                            animated.delete(animation);
                            animation.play();
                        }
                    }
                } catch (_) {}
            })();
            """;
    }

    private static bool IsLocalSource(string? uri) =>
        !string.IsNullOrEmpty(uri) &&
        (uri.Equals("https://dradio.local", StringComparison.OrdinalIgnoreCase) ||
         uri.StartsWith(OriginPrefix, StringComparison.OrdinalIgnoreCase) ||
         uri.StartsWith(WebAssetStore.AssetsOriginPrefix, StringComparison.OrdinalIgnoreCase));

    private string? _singleFileEntry;
    private DrWebVirtualPackage? _virtualPackage;

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var uri = args.Request?.Uri;
        if (string.IsNullOrEmpty(uri)) return;

        // 允许同源本地文件以及 data:/blob: 内联资源，拦截外部网络外联。
        var isInline = uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                       uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
        if (isInline) return;

        // 资产域名只放行资产库生成的媒体文件，避免页面借 file 映射读取资产目录里的其他文件。
        if (uri.StartsWith(WebAssetStore.AssetsOriginPrefix, StringComparison.OrdinalIgnoreCase) &&
            !WebAssetStore.IsAssetUrl(uri))
        {
            var env = _core?.Environment;
            if (env is not null)
                args.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);
            return;
        }

        if (!IsLocalSource(uri))
        {
            var env = _core?.Environment;
            if (env is not null)
                args.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);
            return;
        }

        // .drweb 虚拟包直接从内存解密返回资源，全程不把明文落到磁盘。
        if (_virtualPackage is not null && uri.StartsWith(OriginPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var env = _core?.Environment;
            if (env is null) return;

            var rel = uri[OriginPrefix.Length..];
            var qIdx = rel.IndexOfAny(['?', '#']);
            if (qIdx >= 0) rel = rel[..qIdx];
            rel = Uri.UnescapeDataString(rel).TrimStart('/');
            if (string.IsNullOrEmpty(rel)) rel = _virtualPackage.Project.EntryRelativePath;

            if (!_virtualPackage.TryGetEntry(rel, out var data, out var contentType))
            {
                args.Response = env.CreateWebResourceResponse(null, 404, "Not Found", string.Empty);
                return;
            }

            if (TryServeRangeResponse(env, args, data, contentType))
                return;

            var headers = $"Content-Type: {contentType}\r\nAccept-Ranges: bytes\r\nContent-Length: {data.Length}\r\nCache-Control: no-store";
            args.Response = env.CreateWebResourceResponse(new MemoryStream(data, writable: false), 200, "OK", headers);
            return;
        }

        // 单文件 HTML（非项目目录）只允许读取入口文件本身及用户授权的 web-assets 媒体目录。
        if (_singleFileEntry is not null && !uri.StartsWith(WebAssetStore.AssetsOriginPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var queryIndex = uri.IndexOfAny(['?', '#']);
            var baseUri = queryIndex >= 0 ? uri[..queryIndex] : uri;
            if (!string.Equals(baseUri, _singleFileEntry, StringComparison.OrdinalIgnoreCase))
            {
                var env = _core?.Environment;
                if (env is not null)
                    args.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);
            }
        }
    }

    private static bool TryServeRangeResponse(
        CoreWebView2Environment env,
        CoreWebView2WebResourceRequestedEventArgs args,
        byte[] data,
        string contentType)
    {
        if (args.Request?.Headers is null || !args.Request.Headers.Contains("Range")) return false;
        var rangeHeader = args.Request.Headers.GetHeader("Range");
        if (string.IsNullOrWhiteSpace(rangeHeader) || !rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;

        var total = data.Length;
        if (total == 0) return false;

        var spec = rangeHeader[6..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;

        var startStr = spec[..dash].Trim();
        var endStr = spec[(dash + 1)..].Trim();

        long start;
        long end;
        if (string.IsNullOrEmpty(startStr))
        {
            if (!long.TryParse(endStr, out var suffix) || suffix <= 0) return false;
            start = Math.Max(0, total - suffix);
            end = total - 1;
        }
        else
        {
            if (!long.TryParse(startStr, out start) || start < 0 || start >= total)
            {
                args.Response = env.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{total}");
                return true;
            }
            end = string.IsNullOrEmpty(endStr) || !long.TryParse(endStr, out var parsedEnd)
                ? total - 1
                : Math.Min(parsedEnd, total - 1);
            if (end < start) return false;
        }

        var count = (int)(end - start + 1);
        var headers =
            $"Content-Type: {contentType}\r\n" +
            $"Accept-Ranges: bytes\r\n" +
            $"Content-Range: bytes {start}-{end}/{total}\r\n" +
            $"Content-Length: {count}\r\n" +
            $"Cache-Control: no-store";
        args.Response = env.CreateWebResourceResponse(new MemoryStream(data, (int)start, count, writable: false), 206, "Partial Content", headers);
        return true;
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsLocalSource(args.Uri))
        {
            args.Cancel = true;
            RadioLog.Warn($"网页壁纸试图跳转到外部地址，已拦截：{args.Uri}");
        }
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args) => args.Handled = true;

    private static void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args) => args.Cancel = true;

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs args) =>
        args.State = CoreWebView2PermissionState.Deny;

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsLocalSource(args.Source)) return;

        var rawMessage = args.WebMessageAsJson;
        if (!WebBridgeLimits.IsPageMessageAllowed(rawMessage.Length))
        {
            ReportBridgeError("page_message_too_large", $"页面消息过大（{rawMessage.Length} 字符，上限 {MaxPageMessageChars}），已丢弃");
            return;
        }

        // 超频的消息直接丢，错误提示每秒最多回一条，免得报错本身又刷爆通道。
        if (!_pageMessageRate.TryTake(rawMessage.Length) || !_pageCharRate.TryTake(rawMessage.Length))
        {
            var now = Environment.TickCount64;
            if (now - _lastRateErrorAt >= 1000)
            {
                _lastRateErrorAt = now;
                ReportBridgeError("page_message_rate_limited", "页面消息发送太频繁，超出的部分已丢弃");
            }
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(rawMessage);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("type", out var typeElement)) return;

            var messageType = typeElement.GetString();
            if (messageType is "dradio.we.led" or "dradio.bridge.setLighting")
            {
                HandleLedMessage(root);
                return;
            }

            if (messageType == "dradio.we.cue")
            {
                HandleCueMessage(root);
                return;
            }

            if (messageType == "dradio.we.randomFile")
            {
                HandleRandomFileMessage(root);
                return;
            }

            if (messageType == "dradio.bridge.randomFile")
            {
                HandleBridgeRandomFileMessage(root);
                return;
            }

            if (messageType == "dradio.bridge.setProperties")
            {
                if (!root.TryGetProperty("values", out var valuesElement) || valuesElement.ValueKind != JsonValueKind.Object)
                    return;

                var values = new JsonObject();
                var dropped = 0;
                foreach (var property in valuesElement.EnumerateObject())
                {
                    if (values.Count >= WebBridgeLimits.MaxPropertyCount)
                    {
                        dropped++;
                        continue;
                    }
                    var raw = property.Value.GetRawText();
                    if (raw.Length > WebBridgeLimits.MaxPropertyValueChars)
                    {
                        dropped++;
                        continue;
                    }
                    values[property.Name] = JsonNode.Parse(raw);
                }
                if (dropped > 0)
                    ReportBridgeError("property_update_dropped", $"属性更新有 {dropped} 项超过上限（单项 4096 字符、整次 64 项），已忽略");
                if (values.Count > 0) PropertyUpdateRequested?.Invoke(values);
                return;
            }

            if (messageType == "dradio.bridge.pageError")
            {
                var kind = root.TryGetProperty("kind", out var kindEl) ? (kindEl.GetString() ?? "error") : "error";
                var msg = root.TryGetProperty("message", out var msgEl) ? (msgEl.GetString() ?? string.Empty) : string.Empty;
                EngineErrorOccurred?.Invoke("js_error", kind, msg, _webViewVersion);
                return;
            }

            if (messageType == "dradio.bridge.pickFile")
            {
                if (!root.TryGetProperty("requestId", out var reqIdEl) || !reqIdEl.TryGetInt32(out var requestId)) return;
                var accept = root.TryGetProperty("accept", out var acceptEl) ? acceptEl.GetString() : "media";
                accept = accept is "image" or "video" or "audio" ? accept : "media";
                PickFileRequested?.Invoke(new WebPickFileRequest(requestId, accept));
                return;
            }

            if (messageType == "dradio.bridge.playback")
            {
                var action = root.TryGetProperty("action", out var actionEl) ? actionEl.GetString() : null;
                if (action is "playPause" or "next" or "previous")
                {
                    PlaybackCommandRequested?.Invoke(new WebPlaybackCommand(action));
                }
                else if (action == "seek"
                    && root.TryGetProperty("seconds", out var secEl)
                    && secEl.TryGetDouble(out var seconds)
                    && double.IsFinite(seconds)
                    && seconds >= 0)
                {
                    PlaybackCommandRequested?.Invoke(new WebPlaybackCommand("seek", seconds));
                }
                return;
            }

            var isAudio = messageType is "dradio.we.audio" or "dradio.bridge.audio";
            var isMedia = messageType is "dradio.we.media" or "dradio.bridge.media";
            if (!isAudio && !isMedia) return;

            var active = root.TryGetProperty("active", out var activeElement) && activeElement.ValueKind == JsonValueKind.True;
            if (isAudio)
            {
                _audioRequested = active;
                if (active) ListenerActivated?.Invoke("audio");
            }
            else
            {
                var kind = root.TryGetProperty("kind", out var kindElement) ? kindElement.GetString() : null;
                switch (kind)
                {
                    case "status": _wantsStatus = active; break;
                    case "properties": _wantsProperties = active; break;
                    case "thumbnail": _wantsThumbnail = active; break;
                    case "playback": _wantsPlayback = active; break;
                    case "timeline": _wantsTimeline = active; break;
                    case "lyrics": _wantsLyrics = active; break;
                    default: return;
                }

                if (active) ListenerActivated?.Invoke(kind);
            }
        }
        catch (JsonException)
        {
            // 页面伪造/损坏的消息直接忽略。
        }
    }

    private void HandleLedMessage(JsonElement root)
    {
        if (!_lightingEnabled) return;
        if (!root.TryGetProperty("op", out var opElement)) return;
        var op = opElement.GetString();
        if (op == "color")
        {
            var color = new LedColor(ReadByte(root, "r"), ReadByte(root, "g"), ReadByte(root, "b"));
            LedFrameRequested?.Invoke(WebLedFrame.FromColor(color));
            return;
        }

        if (op != "image") return;
        if (!root.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.String) return;
        var base64 = dataElement.GetString();
        if (string.IsNullOrEmpty(base64)) return;
        if (base64.Length > WebBridgeLimits.MaxLedImageChars)
        {
            ReportBridgeError("led_image_too_large", $"LED 图像数据 {base64.Length} 字符，超过上限 400000，已忽略");
            return;
        }

        var width = ReadInt(root, "width");
        var height = ReadInt(root, "height");
        if (width <= 0 || height <= 0 || width > 200 || height > 200) return;

        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length != width * height * 3) return;
            var frame = WebLedFrame.FromImage(bytes, width, height);
            if (frame is not null) LedFrameRequested?.Invoke(frame);
        }
        catch (FormatException)
        {
            // 坏掉的图片数据直接忽略。
        }
    }

    private void HandleCueMessage(JsonElement root)
    {
        if (!_lightingEnabled) return;
        if (!root.TryGetProperty("requestId", out var idElement) || !idElement.TryGetInt32(out var requestId)) return;
        if (!root.TryGetProperty("op", out var opElement)) return;
        var op = opElement.GetString();
        if (string.IsNullOrWhiteSpace(op)) return;

        JsonObject? args = null;
        if (root.TryGetProperty("args", out var argsElement) && argsElement.ValueKind == JsonValueKind.Object)
        {
            var raw = argsElement.GetRawText();
            if (raw.Length > WebBridgeLimits.MaxCueArgsChars)
            {
                // 回一条失败结果，别让页面干等 10 秒超时
                var failed = new JsonObject
                {
                    ["kind"] = "cueResult",
                    ["requestId"] = requestId,
                    ["ok"] = false,
                    ["data"] = null,
                    ["message"] = $"cue 参数过大（{raw.Length} 字符，上限 600000），已丢弃"
                }.ToJsonString();
                try { _core?.PostWebMessageAsJson(failed); } catch { }
                ReportBridgeError("cue_args_too_large", $"cue 参数 {raw.Length} 字符，超过上限 600000，请求已丢弃");
                return;
            }
            try { args = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { }
        }

        CueRequested?.Invoke(new WebCueRequest(requestId, op, args ?? []));
    }

    /// <summary>directory 属性只让页面按属性名要一张随机图，路径永远取宿主存盘值，不接受页面传路径。</summary>
    private void HandleRandomFileMessage(JsonElement root)
    {
        if (!root.TryGetProperty("requestId", out var idElement) || !idElement.TryGetInt32(out var requestId)) return;
        var propertyName = root.TryGetProperty("property", out var propertyElement) ? propertyElement.GetString() : null;
        if (!TryResolveDirectoryProperty(propertyName, out var directory))
        {
            SendRandomFileResult(requestId, null, legacy: true);
            return;
        }

        var sceneGen = Volatile.Read(ref _sceneGeneration);
        _ = Task.Run(() =>
        {
            var file = PickRandomDirectoryFile(directory);
            var window = _window;
            if (_disposed || window is null || sceneGen != Volatile.Read(ref _sceneGeneration)) return;
            window.Post(() =>
            {
                if (_disposed || sceneGen != Volatile.Read(ref _sceneGeneration)) return;
                SendRandomFileResult(requestId, file, legacy: true);
            });
        });
    }

    /// <summary>次元电台自己的目录随机媒体接口，直接返回资产库里的 URL，不暴露本机路径。</summary>
    private void HandleBridgeRandomFileMessage(JsonElement root)
    {
        if (!root.TryGetProperty("requestId", out var idElement) || !idElement.TryGetInt32(out var requestId)) return;
        var propertyName = root.TryGetProperty("property", out var propertyElement) ? propertyElement.GetString() : null;
        if (!TryResolveDirectoryProperty(propertyName, out var directory))
        {
            SendRandomFileResult(requestId, null, legacy: false);
            return;
        }

        var sceneGen = Volatile.Read(ref _sceneGeneration);
        _ = Task.Run(() =>
        {
            var file = PickRandomDirectoryFile(directory);
            var window = _window;
            if (_disposed || window is null || sceneGen != Volatile.Read(ref _sceneGeneration)) return;
            window.Post(() =>
            {
                if (_disposed || sceneGen != Volatile.Read(ref _sceneGeneration)) return;
                SendRandomFileResult(requestId, file, legacy: false);
            });
        });
    }

    private void SendRandomFileResult(int requestId, WebPickedFile? file, bool legacy)
    {
        if (legacy)
        {
            var legacyPayload = new JsonObject
            {
                ["kind"] = "randomFileResult",
                ["requestId"] = requestId,
                ["path"] = file is null ? string.Empty : "file:///" + file.Url
            }.ToJsonString();
            try { _core?.PostWebMessageAsJson(legacyPayload); } catch { }
            return;
        }

        var payload = new JsonObject
        {
            ["kind"] = "bridgeRandomFileResult",
            ["requestId"] = requestId
        };
        payload["file"] = file is null
            ? null
            : new JsonObject
            {
                ["url"] = file.Url,
                ["name"] = file.Name,
                ["kind"] = file.Kind
            };
        try { _core?.PostWebMessageAsJson(payload.ToJsonString()); } catch { }
    }

    /// <summary>randomFile 的频率和总量闸门。超了返回 false，并每秒最多提示一次。</summary>
    private bool AllowRandomFileCall()
    {
        if (_randomFileRate.TryTake() && Volatile.Read(ref _randomFileImports) < WebBridgeLimits.MaxRandomFileImportsPerLoad)
            return true;

        var now = Environment.TickCount64;
        if (now - _lastRandomFileErrorAt >= 1000)
        {
            _lastRandomFileErrorAt = now;
            ReportBridgeError("random_file_limited",
                $"randomFile 调用太频繁，或本次加载已导入 {WebBridgeLimits.MaxRandomFileImportsPerLoad} 个文件，已拒绝");
        }
        return false;
    }

    private bool TryResolveDirectoryProperty(string? propertyName, out string directory)
    {
        directory = string.Empty;
        if (string.IsNullOrWhiteSpace(propertyName)) return false;
        if (!AllowRandomFileCall()) return false;

        lock (_scenePropertyGate)
        {
            if (!_sceneProperties.TryGetPropertyValue(propertyName, out var node) ||
                node is not JsonObject definition ||
                definition["value"] is not JsonValue value ||
                !value.TryGetValue<string>(out var raw) ||
                string.IsNullOrWhiteSpace(raw))
                return false;
            var type = definition["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var typeText)
                ? typeText
                : string.Empty;
            if (!string.Equals(type, "directory", StringComparison.OrdinalIgnoreCase))
                return false;

            // 拒绝 UNC / 网络共享路径，避免触发 SMB 外联泄露 NTLM 凭据。
            if (IsUncPath(raw)) return false;
            directory = raw;
            return true;
        }
    }

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ||
        path.StartsWith("//", StringComparison.Ordinal) ||
        (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsUnc);

    private WebPickedFile? PickRandomDirectoryFile(string directory)
    {
        if (IsUncPath(directory)) return null;
        try
        {
            var files = Directory.EnumerateFiles(directory)
                .Where(WebAssetStore.IsSupportedMediaFile)
                .ToList();
            if (files.Count == 0) return null;
            var picked = files[Random.Shared.Next(files.Count)];
            var alreadyStored = IsAlreadyStored(picked);
            var imported = WebAssetStore.ImportFile(picked);
            // 只数真正新复制进来的文件，反复抽到同一个文件不占额度。
            if (imported is not null && !alreadyStored) Interlocked.Increment(ref _randomFileImports);
            return imported;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>粗略判断这个文件是不是已经在素材库里：按大小找同后缀文件，找不到就当新文件。</summary>
    private static bool IsAlreadyStored(string sourcePath)
    {
        try
        {
            var size = new FileInfo(sourcePath).Length;
            var ext = Path.GetExtension(sourcePath);
            return Directory.Exists(AppPaths.WebAssetDirectory) &&
                   Directory.EnumerateFiles(AppPaths.WebAssetDirectory, "*" + ext)
                       .Any(file => new FileInfo(file).Length == size);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static int ReadInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element)) return 0;
        if (element.TryGetInt32(out var value)) return value;
        if (element.TryGetDouble(out var number) && double.IsFinite(number))
            return (int)Math.Clamp(Math.Round(number), int.MinValue, int.MaxValue);
        return 0;
    }

    private static byte ReadByte(JsonElement root, string name) =>
        (byte)Math.Clamp(ReadInt(root, name), 0, 255);

    private void ResetListenerFlags()
    {
        // 每次重新加载页面，消息频率窗口和 randomFile 导入额度都重新算。
        _pageMessageRate.Reset();
        _pageCharRate.Reset();
        _randomFileRate.Reset();
        _randomFileImports = 0;
        _audioRequested = false;
        _wantsStatus = false;
        _wantsProperties = false;
        _wantsThumbnail = false;
        _wantsPlayback = false;
        _wantsTimeline = false;
        _wantsLyrics = false;
    }

    public int BrowserProcessId { get; private set; }

    private void CloseControllerOnThread()
    {
        Interlocked.Increment(ref _sceneGeneration);
        Interlocked.Increment(ref _scriptRefreshGeneration);
        _interactive = false;
        BrowserProcessId = 0;
        lock (_scenePropertyGate) _sceneProperties = new();
        _sceneProject = null;
        _bridgeScriptId = null;
        _shimScriptId = null;

        var controller = _controller;
        var core = _core;
        _controller = null;
        _core = null;
        _singleFileEntry = null;
        _virtualPackage?.Dispose();
        _virtualPackage = null;
        ResetListenerFlags();
        if (core is not null)
        {
            try
            {
                core.NewWindowRequested -= OnNewWindowRequested;
                core.DownloadStarting -= OnDownloadStarting;
                core.PermissionRequested -= OnPermissionRequested;
                core.NavigationStarting -= OnNavigationStarting;
                core.WebMessageReceived -= OnWebMessageReceived;
                core.WebResourceRequested -= OnWebResourceRequested;
                core.ProcessFailed -= OnProcessFailed;
            }
            catch
            {
                // 控制器可能已失效。
            }
        }
        if (controller is null) return;

        try
        {
            controller.Close();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("关闭 WebView2 控制器时出错", exception);
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        RadioLog.Warn($"WebView2 进程异常：{args.ProcessFailedKind} ({args.Reason})");
        EngineErrorOccurred?.Invoke("process_failed", args.ProcessFailedKind.ToString(), args.Reason.ToString(), _webViewVersion);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_window is not null)
                _window.RunAsync(() =>
                {
                    CloseControllerOnThread();
                    return Task.CompletedTask;
                }, 2500).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception exception)
        {
            RadioLog.Warn("释放网页壁纸控制器超时", exception);
        }

        _window?.Destroy();
        _window = null;
        var acquired = false;
        try { acquired = _gate.Wait(TimeSpan.FromMilliseconds(500)); } catch (ObjectDisposedException) { }
        try
        {
            _gate.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _ = acquired;
        }
    }
}