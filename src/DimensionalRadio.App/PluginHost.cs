using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Media;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Telemetry;
using DimensionalRadio.Core.Themes;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App;

/// <summary>被最低安全版本策略停用的插件。版本号来自本地已加载实例，保证是真实在跑的版本。</summary>
public sealed record BlockedPlugin(
    string Id,
    string Name,
    string Version,
    string MinVersion,
    string Reason);

/// <summary>
/// 插件宿主：持有已加载的插件、插件目录和信任表，负责安装、卸载、重载。
///
/// 插件不能直接摸数据库、不能碰壁纸后端 —— 想存东西只能通过自己的设置项。
/// </summary>
public sealed class PluginHost : IDisposable
{
    private readonly RadioRuntime _runtime;
    private readonly object _trustedGate = new();
    private readonly Dictionary<string, HashSet<string>> _trusted;
    private readonly AudioSpectrumService _audioSpectrum = new();

    /// <summary>同一个插件在这个时间窗里抛够次数就自动停用。</summary>
    private const int CrashDisableThreshold = 3;
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, List<DateTime>> _pluginCrashTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoDisabled = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _crashGate = new();
    private FileSystemWatcher? _devWatcher;
    private System.Windows.Threading.DispatcherTimer? _devReloadTimer;
    private string? _pendingReloadFile;
    private bool _disposed;

    /// <summary>开发者模式下是否挂着插件目录监听；诊断面板拿它核对热重载状态。</summary>
    public bool DeveloperWatchActive => _devWatcher is not null;

    /// <summary>本次会话处于安全模式：不加载任何扩展，等正常退出一次后再恢复。</summary>
    public bool SafeMode { get; }

    /// <summary>供主程序页面直接复用共享频谱引擎，避免再开第二条 WASAPI 采集。</summary>
    internal bool ReadAudioSpectrum(Span<float> destination) => _audioSpectrum.ReadLevels(destination);

    public PluginHost(RadioRuntime runtime, string directory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> trusted, PluginLoadResult result, bool safeMode = false)
    {
        _runtime = runtime;
        Directory = directory;
        SafeMode = safeMode;
        _trusted = CloneTrusted(trusted);
        Rejected = safeMode ? [] : result.Rejected;

        // 断网时也按上一次成功拉到的策略过滤，别让已知有问题的插件先跑起来。
        _securityPolicy = PluginSecurityPolicyCatalog.LoadCached() ?? PluginSecurityPolicy.Empty;
        Loaded = safeMode ? [] : FilterSecurityBlocked(result.Loaded, shutdown: false, replaceBlocks: true);

        // 换歌/播放状态变化就喊面板重摆：跟随封面主色的频谱要跟着换颜色。
        runtime.StateChanged += OnRuntimeStateChanged;
        // 换主题或样式包时同步广播桌面面板，让跟随程序主题的组件实时换装。
        App.ThemeChanged += OnThemeChanged;

        if (!safeMode) InitializePlugins();
        SyncDeveloperWatcher();
    }

    /// <summary>
    /// 开发者模式下盯住插件目录里的 DLL，停稳 1.2 秒再重载；关掉开发者模式或安全模式时直接收掉监听。
    /// </summary>
    private void SyncDeveloperWatcher()
    {
        var shouldWatch = !_disposed && !SafeMode && _runtime.Settings.AllowUnverifiedPlugins;
        if (shouldWatch && _devWatcher is null) StartDeveloperWatcher();
        else if (!shouldWatch) StopDeveloperWatcher();
    }

    private void StartDeveloperWatcher()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var watcher = new FileSystemWatcher(Directory, "*.dll")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            watcher.Changed += OnDeveloperFileChanged;
            watcher.Created += OnDeveloperFileChanged;
            watcher.Deleted += OnDeveloperFileChanged;
            watcher.Renamed += OnDeveloperFileRenamed;
            watcher.Error += OnDeveloperWatcherError;
            _devWatcher = watcher;
            RadioLog.Info("[插件] 开发者热重载已开启");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("[插件] 开发者热重载监听没起来", exception);
        }
    }

    private void StopDeveloperWatcher()
    {
        var watcher = _devWatcher;
        _devWatcher = null;
        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnDeveloperFileChanged;
            watcher.Created -= OnDeveloperFileChanged;
            watcher.Deleted -= OnDeveloperFileChanged;
            watcher.Renamed -= OnDeveloperFileRenamed;
            watcher.Error -= OnDeveloperWatcherError;
            watcher.Dispose();
        }

        _devReloadTimer?.Stop();
        _devReloadTimer = null;
        _pendingReloadFile = null;
    }

    private void OnDeveloperFileChanged(object sender, FileSystemEventArgs e) => QueueDeveloperReload(e.Name);

    private void OnDeveloperFileRenamed(object sender, RenamedEventArgs e) => QueueDeveloperReload(e.Name);

    private void OnDeveloperWatcherError(object sender, ErrorEventArgs e)
    {
        RadioLog.Warn("[插件] 插件目录监听出错，重新挂一次", e.GetException());
        _ = System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            StopDeveloperWatcher();
            SyncDeveloperWatcher();
        });
    }

    private void QueueDeveloperReload(string? fileName) =>
        _ = System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _devWatcher is null) return;
            _pendingReloadFile = fileName;
            if (_devReloadTimer is null)
            {
                _devReloadTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1.2),
                };
                _devReloadTimer.Tick += OnDeveloperReloadTick;
            }

            _devReloadTimer.Stop();
            _devReloadTimer.Start();
        });

    private void OnDeveloperReloadTick(object? sender, EventArgs e)
    {
        _devReloadTimer?.Stop();
        if (_disposed || SafeMode || !_runtime.Settings.AllowUnverifiedPlugins) return;

        RadioLog.Info($"[插件] 插件目录有改动（{_pendingReloadFile ?? "dll"}），自动重载");
        Reload();
    }

    private void OnRuntimeStateChanged(object? sender, DimensionalRadio.Core.Models.RadioState e) => RefreshPanels();

    private void OnThemeChanged() => RefreshPanels();

    /// <summary>
    /// 清单刷新后把登记的文件 SHA-256 并进信任表，返回有没有变化。
    /// 不并的话，新装的插件会被启动时那份旧表挡住，加载器直接拒绝。
    /// </summary>
    public bool Trust(IEnumerable<PluginEntry> entries)
    {
        var changed = false;

        foreach (var entry in entries)
        {
            if (entry.HasFile) changed |= Register(entry.File!, entry.FileSha256!);

            foreach (var dep in entry.Deps ?? [])
            {
                if (!string.IsNullOrWhiteSpace(dep.File) && !string.IsNullOrWhiteSpace(dep.Sha256))
                    changed |= Register(dep.File, dep.Sha256);
            }
        }

        return changed;
    }

    private bool Register(string file, string sha256)
    {
        var normalized = sha256.Trim();
        if (normalized.Length == 0) return false;

        lock (_trustedGate)
        {
            if (!_trusted.TryGetValue(file, out var hashes))
            {
                hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _trusted[file] = hashes;
            }

            if (!hashes.Add(normalized)) return false;
        }

        // 只有文件真在插件目录里才值得为它重载一次：清单里大部分是没装的插件，
        // 每次首次打开扩展中心都白白把已加载插件全部重启一遍，桌面面板会集体闪一下。
        return File.Exists(Path.Combine(Directory, file));
    }

    private static Dictionary<string, HashSet<string>> CloneTrusted(IReadOnlyDictionary<string, IReadOnlySet<string>> source)
    {
        var copy = new Dictionary<string, HashSet<string>>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (file, hashes) in source)
            copy[file] = new HashSet<string>(hashes, StringComparer.OrdinalIgnoreCase);
        return copy;
    }

    private IReadOnlyDictionary<string, IReadOnlySet<string>> SnapshotTrusted()
    {
        lock (_trustedGate)
        {
            var snapshot = new Dictionary<string, IReadOnlySet<string>>(_trusted.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (file, hashes) in _trusted)
                snapshot[file] = new HashSet<string>(hashes, StringComparer.OrdinalIgnoreCase);
            return snapshot;
        }
    }

    /// <summary>本地文件变了（安装、卸载、重载）就通知界面刷新。</summary>
    public event Action? Changed;

    /// <summary>
    /// 卸载插件上下文之前的收口：放正在跑的插件调用退出（歌词广播取消搜词这类）。
    /// 不掐断的话，调用栈把插件实例钉住，上下文卸不掉，文件句柄放不开。
    /// </summary>
    public event Action? OnBeforeUnload;

    /// <summary>
    /// 插件自己写了设置（频谱上点锁定这类）。参数是插件 id、设置项 key 和新值，
    /// 设置页开着时靠它把控件同步成实际状态。
    /// </summary>
    public event Action<string, string, string>? SettingChanged;

    /// <summary>插件写设置后的统一出口：重摆桌面面板、再广播给界面。</summary>
    private void NotifySettingChanged(string pluginId, string key, string value)
    {
        RefreshPanels(pluginId);
        SettingChanged?.Invoke(pluginId, key, value);
    }

    /// <summary>
    /// 喊桌面面板按当前设置重摆。不传 id 就是全体喊一遍。
    /// 播放状态变化这条触发链来自 SMTC 回调线程，WPF 窗口只认 UI 线程，统一甩回去再动。
    /// </summary>
    public void RefreshPanels(string? pluginId = null)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshPanelsCore(pluginId);
            return;
        }

        dispatcher.BeginInvoke(() => RefreshPanelsCore(pluginId));
    }

    private readonly List<System.Windows.Window> _hiddenWindows = [];

    /// <summary>是否处于一键隐藏全部挂件状态（临时态，不改写用户已开启的插件配置）。</summary>
    public bool PanelsTemporarilyHidden { get; private set; }

    /// <summary>挂件显隐或锁定状态变化时通知界面刷新。</summary>
    public event Action? PanelStateChanged;

    /// <summary>一键隐藏或恢复所有桌面挂件窗口（含插件面板与主程序桌面歌词）。</summary>
    public void ToggleAllPanelsHidden()
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(ToggleAllPanelsHidden);
            return;
        }

        if (!PanelsTemporarilyHidden)
        {
            _hiddenWindows.Clear();
            foreach (System.Windows.Window win in app.Windows)
            {
                if (ReferenceEquals(win, app.MainWindow) || !win.IsVisible) continue;
                // 只收桌面挂件窗（不关正在弹着的模态对话框）
                if (win.Owner is not null) continue;
                win.Hide();
                _hiddenWindows.Add(win);
            }

            PanelsTemporarilyHidden = true;
            RadioLog.Info($"已一键隐藏 {_hiddenWindows.Count} 个桌面挂件");
        }
        else
        {
            PanelsTemporarilyHidden = false;
            foreach (var win in _hiddenWindows)
            {
                try { win.Show(); } catch { /* 窗口可能已随插件重载销毁 */ }
            }

            _hiddenWindows.Clear();
            RefreshPanelsCore();
            RadioLog.Info("已恢复全部桌面挂件");
        }

        PanelStateChanged?.Invoke();
    }

    private void RefreshPanelsCore(string? pluginId = null)
    {
        if (PanelsTemporarilyHidden) return;

        foreach (var panel in DesktopPanels.Where(panel => pluginId is null || panel.Id == pluginId))
        {
            if (IsPluginAutoDisabled(panel.Id)) continue;

            try
            {
                panel.RefreshPanel();
            }
            catch (Exception exception)
            {
                ReportPluginException(panel, exception, "刷新桌面面板");
            }
        }
    }

    public string Directory { get; }

    /// <summary>卸载时没删掉、等下次启动补删的文件。文件还在，但逻辑上已经不算装着了。</summary>
    private IReadOnlySet<string> _pendingDelete = ReadPendingDelete();

    public IReadOnlyList<IRadioPlugin> Loaded { get; private set; }

    /// <summary>本地有、但没通过校验的文件。</summary>
    public IReadOnlyList<RejectedPlugin> Rejected { get; private set; }

    /// <summary>当前生效的插件最低安全版本策略。</summary>
    private PluginSecurityPolicy _securityPolicy = PluginSecurityPolicy.Empty;

    /// <summary>因安全策略停用的已安装插件。</summary>
    private Dictionary<string, BlockedPlugin> _securityBlocked = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BlockedPlugin> SecurityBlocked => _securityBlocked.Values.ToArray();

    public BlockedPlugin? SecurityBlockFor(string pluginId) =>
        _securityBlocked.TryGetValue(pluginId, out var blocked) ? blocked : null;

    /// <summary>
    /// 应用最新的最低安全版本策略：已经加载的旧版插件立刻收尾并从宿主里摘掉，
    /// 后续重载也会继续按同一份策略过滤。策略本身拉不到时调用方不要调用这里，
    /// 避免把上一轮确认的风险名单清空。
    /// </summary>
    public void ApplySecurityPolicy(PluginSecurityPolicy policy)
    {
        // 策略没变就别折腾：重扫插件、重摆面板、广播 Changed 会把已经加载的插件和列表都刷一遍。
        if (_securityPolicy.IsSameAs(policy)) return;

        _securityPolicy = policy;

        // 策略放宽后，上一轮被停用的插件要重新扫描目录接回来，不能一直停到下次启动。
        if (_securityBlocked.Values.Any(blocked => !policy.IsBlocked(blocked.Id, blocked.Version)))
        {
            Reload();
            return;
        }

        Loaded = FilterSecurityBlocked(Loaded, shutdown: true, replaceBlocks: false);

        RefreshPanels();
        Changed?.Invoke();
    }

    private IReadOnlyList<IRadioPlugin> FilterSecurityBlocked(
        IEnumerable<IRadioPlugin> plugins,
        bool shutdown,
        bool replaceBlocks)
    {
        var kept = new List<IRadioPlugin>();
        var blocked = replaceBlocks
            ? new Dictionary<string, BlockedPlugin>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, BlockedPlugin>(_securityBlocked, StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins)
        {
            if (!_securityPolicy.IsBlocked(plugin.Id, plugin.Version))
            {
                kept.Add(plugin);
                blocked.Remove(plugin.Id);
                continue;
            }

            if (shutdown) TryShutdown(plugin);

            _securityPolicy.TryGetRule(plugin.Id, out var rule);
            blocked[plugin.Id] = new BlockedPlugin(
                plugin.Id,
                plugin.Name,
                plugin.Version,
                rule?.MinVersion ?? string.Empty,
                rule?.Reason ?? string.Empty);

            RadioLog.Warn($"插件「{plugin.Name}」v{plugin.Version} 低于安全策略要求的 v{rule?.MinVersion}，已停用");
        }

        _securityBlocked = blocked;
        return kept;
    }

    /// <summary>插件当前是否处于启用状态。未声明 enabled 设置的插件默认启用，设为 0 或反复崩溃被停用都算关。</summary>
    public bool IsPluginEnabled(string pluginId)
    {
        if (IsPluginAutoDisabled(pluginId)) return false;

        var value = GetSetting(pluginId, "enabled");
        if (string.IsNullOrEmpty(value))
        {
            var declared = Loaded.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.Ordinal))
                ?.Settings.FirstOrDefault(s => s.Key == "enabled")?.DefaultValue;
            value = string.IsNullOrEmpty(declared) ? "1" : declared;
        }

        return value is not ("0" or "false" or "False");
    }

    /// <summary>插件启停切换后通知所有监听者（歌词板、场景库、正在播放页）即时刷新。</summary>
    internal void NotifyPluginsStateChanged() => Changed?.Invoke();

    /// <summary>
    /// 这个插件此刻正被演出嵌着用：演出开着、当前一眼是唱片，面板已经挂在舞台上。
    /// 卸载和换 DLL 得等演出松手，不然舞台上的内容当场没了。
    /// </summary>
    public bool IsHeldByShow(string pluginId) =>
        Loaded.OfType<IShowPanelPlugin>()
            .Any(plugin => plugin.ShowHosted && string.Equals(plugin.Id, pluginId, StringComparison.Ordinal));

    public IReadOnlyList<IVideoSourcePlugin> VideoSources =>
        Loaded.OfType<IVideoSourcePlugin>().Where(p => IsPluginEnabled(p.Id)).ToArray();

    /// <summary>歌词源，可以并存好几个：换歌广播人人都收，自动模式优先 QQ 音乐。</summary>
    public IReadOnlyList<ILyricsPlugin> LyricsPlugins =>
        Loaded.OfType<ILyricsPlugin>().Where(p => IsPluginEnabled(p.Id)).ToArray();

    /// <summary>会把字幕文件解析成歌词的插件，和歌词插件互相独立，可以一个都没有。</summary>
    public IEnumerable<ILyricsImporter> LyricsImporters =>
        Loaded.OfType<ILyricsImporter>().Where(p => IsPluginEnabled(p.Id));

    /// <summary>
    /// 歌词偏移插件。偏移是全局一个值，装了多个也只认第一个 —— 调时间轴不需要两份答案。
    /// </summary>
    public ILyricsTimingPlugin? LyricsTiming =>
        Loaded.OfType<ILyricsTimingPlugin>().FirstOrDefault(p => IsPluginEnabled(p.Id));

    /// <summary>桌面美化面板插件，宿主只在启动、重载、设置保存后喊它们一声（开关由插件自己读 enabled 处理显隐）。</summary>
    public IReadOnlyList<IDesktopPanelPlugin> DesktopPanels => Loaded.OfType<IDesktopPanelPlugin>().ToArray();

    /// <summary>想在桌面上画歌词的面板插件，宿主每帧把歌词状态推给它们。</summary>
    public IReadOnlyList<ILyricsPanelPlugin> LyricsPanels =>
        Loaded.OfType<ILyricsPanelPlugin>().Where(p => IsPluginEnabled(p.Id)).ToArray();

    /// <summary>位置锁定纳入统一管理的桌面面板，窗口注册表和全体锁定指令都发给它们。</summary>
    public IReadOnlyList<ILockablePanelPlugin> LockablePanels =>
        Loaded.OfType<ILockablePanelPlugin>().ToArray();

    /// <summary>窗口注册表里的一行：哪个插件的哪个窗口、锁没锁、在哪。</summary>
    public sealed record ManagedPanelWindowSnapshot(
        string PluginId, string PluginName, string Title, bool Locked, PanelBounds Bounds);

    /// <summary>
    /// 窗口注册表快照：所有纳入管理面板的当前窗口。实时读自插件实例，不存副本，
    /// 插件一重摆这里自然就是新的。给"看看桌面上有哪些挂件、锁没锁、在哪"的界面或日志用。
    /// </summary>
    public IReadOnlyList<ManagedPanelWindowSnapshot> PanelWindowSnapshots() =>
    [
        .. LockablePanels.SelectMany(plugin => plugin.ManagedWindows.Select(window =>
            new ManagedPanelWindowSnapshot(plugin.Id, plugin.Name, window.Title, window.Locked, window.Bounds)))
    ];

    /// <summary>
    /// 给所有纳入管理的面板窗口下发锁定/解锁，返回实际改变了状态的窗口数。
    /// 插件收到指令按自家链路保存（写 locked 设置键），状态通报顺着设置链流回来。
    /// </summary>
    public int SetAllPanelsLocked(bool locked)
    {
        var changed = 0;

        foreach (var plugin in LockablePanels)
        {
            try
            {
                foreach (var window in plugin.ManagedWindows)
                {
                    if (window.Locked == locked) continue;

                    window.SetLocked(locked);
                    changed++;
                }
            }
            catch (Exception exception)
            {
                ReportPluginException(plugin, exception, "下发挂件锁定指令");
            }
        }

        RadioLog.Info($"全体挂件{(locked ? "锁定" : "解锁")}：改了 {changed} 个窗口");
        PanelStateChanged?.Invoke();
        return changed;
    }

    /// <summary>自动停用的插件列表（诊断包和测试用）。</summary>
    public IReadOnlyList<string> AutoDisabledPlugins
    {
        get
        {
            lock (_crashGate) return _autoDisabled.ToArray();
        }
    }

    public bool IsPluginAutoDisabled(string pluginId)
    {
        lock (_crashGate) return _autoDisabled.Contains(pluginId);
    }

    /// <summary>用户手动把插件重新启用时清掉自动停用标记和崩溃计数，给它一次重新来过的机会。</summary>
    public void ClearAutoDisabled(string pluginId)
    {
        lock (_crashGate)
        {
            _autoDisabled.Remove(pluginId);
            _pluginCrashTimes.Remove(pluginId);
        }
    }

    /// <summary>
    /// 记录一次插件抛出的异常。同一个插件在 10 分钟内累计到 3 次就自动停用：
    /// 落盘 enabled=0、关掉它的桌面窗口、上报匿名统计并弹窗告诉用户。
    /// 用户主动取消、或者插件按契约抛的 PluginException 不算崩溃。
    /// </summary>
    public bool ReportPluginException(IRadioPlugin plugin, Exception exception, string operation) =>
        ReportPluginException(plugin.Id, plugin.Name, plugin.Version, exception, operation);

    public bool ReportPluginException(string pluginId, Exception exception, string operation)
    {
        var plugin = Loaded.FirstOrDefault(item => string.Equals(item.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        return ReportPluginException(pluginId, plugin?.Name ?? pluginId, plugin?.Version ?? string.Empty, exception, operation);
    }

    private bool ReportPluginException(string pluginId, string name, string version, Exception exception, string operation)
    {
        if (SafeMode || string.IsNullOrWhiteSpace(pluginId)) return false;
        if (exception is OperationCanceledException or PluginException) return false;

        var now = DateTime.UtcNow;
        int count;
        var disabledNow = false;

        lock (_crashGate)
        {
            if (_autoDisabled.Contains(pluginId)) return false;

            if (!_pluginCrashTimes.TryGetValue(pluginId, out var times))
            {
                times = [];
                _pluginCrashTimes[pluginId] = times;
            }

            times.RemoveAll(time => now - time > CrashWindow);
            times.Add(now);
            count = times.Count;

            if (count >= CrashDisableThreshold)
            {
                _autoDisabled.Add(pluginId);
                disabledNow = true;
            }
        }

        if (!disabledNow)
        {
            RadioLog.Warn($"[插件异常] {name}（{pluginId}）{operation}：{exception.GetType().Name}: {exception.Message}", exception);
            return false;
        }

        RadioLog.Warn($"[插件异常] {name}（{pluginId}）在 {CrashWindow.TotalMinutes:0} 分钟内抛出 {count} 次异常，已自动停用（最后操作：{operation}）", exception);
        DisableCrashedPlugin(pluginId, name, version, exception, operation, count);
        return true;
    }

    private void DisableCrashedPlugin(string pluginId, string name, string version, Exception exception, string operation, int count)
    {
        // 启用开关先落盘，重启之后也不会再把它装回来。
        _runtime.Settings.SetPluginValue(pluginId, "enabled", "0");
        _runtime.SavePluginSettings();

        var appVersion = typeof(PluginHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        UmamiTelemetry.TrackPluginCrash(_runtime.Store, new PluginCrashReport
        {
            AppVersion = appVersion,
            PluginId = pluginId,
            PluginName = name,
            PluginVersion = version,
            Operation = operation,
            Crashes = count,
            WindowMinutes = (int)CrashWindow.TotalMinutes,
            ErrorType = exception.GetType().Name,
            ErrorMessage = exception.Message
        });

        void NotifyUi()
        {
            // 桌面挂件给它最后一次机会按 enabled=0 把自己的窗口收掉；再失败也不重试了。
            foreach (var panel in Loaded.OfType<IDesktopPanelPlugin>()
                         .Where(item => string.Equals(item.Id, pluginId, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    panel.RefreshPanel();
                }
                catch (Exception refreshError)
                {
                    RadioLog.Warn($"[插件异常] {name} 停用后收窗口失败：{refreshError.Message}");
                }
            }

            NotifySettingChanged(pluginId, "enabled", "0");
            PanelStateChanged?.Invoke();
            ShowAutoDisabledDialog(name);
        }

        var app = System.Windows.Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted)
        {
            NotifySettingChanged(pluginId, "enabled", "0");
            PanelStateChanged?.Invoke();
            return;
        }

        if (app.Dispatcher.CheckAccess()) NotifyUi();
        else app.Dispatcher.BeginInvoke(NotifyUi);
    }

    private static void ShowAutoDisabledDialog(string name)
    {
        var app = System.Windows.Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted) return;

        void Show()
        {
            try
            {
                Views.ConfirmWindow.Alert(app.MainWindow, "扩展已停用",
                    $"「{name}」插件重复崩溃，次元电台已禁用。\n相关问题已上报。");
            }
            catch (Exception exception)
            {
                RadioLog.Warn("显示插件停用提示失败", exception);
            }
        }

        if (app.Dispatcher.CheckAccess()) Show();
        else app.Dispatcher.BeginInvoke(Show);
    }

    /// <summary>从异常调用栈里找是不是插件程序集抛出来的；是的话记一次插件异常。</summary>
    public bool TryReportExceptionFromStackTrace(Exception exception, string operation)
    {
        if (SafeMode || Loaded.Count == 0) return false;
        var plugin = FindPluginInException(exception);
        return plugin is not null && ReportPluginException(plugin, exception, operation);
    }

    private IRadioPlugin? FindPluginInException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    if (FindPluginInException(inner) is { } nested) return nested;
            }

            StackFrame[] frames;
            try
            {
                frames = new StackTrace(current, false).GetFrames() ?? [];
            }
            catch
            {
                continue;
            }

            foreach (var frame in frames)
            {
                var assembly = frame.GetMethod()?.DeclaringType?.Assembly;
                if (assembly is null) continue;

                var name = assembly.GetName().Name;
                foreach (var plugin in Loaded)
                {
                    var pluginAssembly = plugin.GetType().Assembly;
                    if (ReferenceEquals(pluginAssembly, assembly)
                        || string.Equals(pluginAssembly.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                        return plugin;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 声明了开源库的插件，按插件分好组。开源许可窗口拿它画"插件使用的开源项目"：
    /// 分组头是插件自己的作者、版本、分发许可和 SDK 版本，下面每个库是谁带进来的、
    /// 用的什么协议一目了然。全部读程序集元数据，不依赖仓库清单。
    /// </summary>
    public IReadOnlyList<PluginOssGroup> OpenSourceGroups =>
        Loaded.OfType<IOpenSourcePlugin>()
            .Select(plugin =>
            {
                var assembly = plugin.GetType().Assembly;
                var author = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? string.Empty;
                var license = LicenseOf(plugin);
                var sdkVersion = assembly.GetReferencedAssemblies()
                    .FirstOrDefault(name => name.Name == PluginLoader.ContractAssemblyName)?.Version?.ToString(3);

                var parts = new List<string>();
                if (author.Length > 0) parts.Add(author);
                parts.Add($"v{plugin.Version}");
                if (license.Length > 0) parts.Add(license);
                if (sdkVersion is not null) parts.Add($"基于 SDK v{sdkVersion}");

                return new PluginOssGroup(plugin.Name, string.Join(" · ", parts),
                    plugin.OpenSourceNotices
                        .Select(notice => new OpenSourceEntry(notice.Name, notice.Version, notice.License, notice.Url, notice.Usage))
                        .ToArray());
            })
            .ToArray();

    /// <summary>致谢与版权弹窗里的一条已加载插件署名。</summary>
    public sealed record PluginCreditEntry(
        string Name,
        string Version,
        string Author,
        string Copyright,
        string License,
        string Homepage)
    {
        public bool HasHomepage => !string.IsNullOrWhiteSpace(Homepage);

        public string MetaLine
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(Author)) parts.Add(Author);
                if (!string.IsNullOrWhiteSpace(Copyright)) parts.Add(Copyright);
                if (!string.IsNullOrWhiteSpace(License)) parts.Add(License);
                return string.Join(" · ", parts);
            }
        }
    }

    /// <summary>所有已加载插件的作者与版权汇总，供「关于 → 致谢与版权」展示。</summary>
    public IReadOnlyList<PluginCreditEntry> PluginCredits =>
        Loaded
            .Select(plugin => new PluginCreditEntry(
                plugin.Name,
                plugin.Version,
                AuthorOf(plugin),
                CopyrightOf(plugin),
                LicenseOf(plugin),
                HomepageOf(plugin)))
            .ToArray();

    /// <summary>已加载插件提交的隐私政策与使用协议条目。</summary>
    public sealed record PluginLegalEntry(
        string Name,
        string Version,
        string Author,
        string? PrivacyPolicy,
        string? TermsOfUse);

    /// <summary>汇总已加载且声明了隐私政策或使用协议的插件，未安装或未声明的不在其中。</summary>
    public IReadOnlyList<PluginLegalEntry> PluginLegalNotices =>
        Loaded.OfType<ILegalNoticePlugin>()
            .Select(plugin => new PluginLegalEntry(
                plugin.Name,
                plugin.Version,
                AuthorOf(plugin),
                string.IsNullOrWhiteSpace(plugin.PrivacyPolicy) ? null : plugin.PrivacyPolicy.Trim(),
                string.IsNullOrWhiteSpace(plugin.TermsOfUse) ? null : plugin.TermsOfUse.Trim()))
            .Where(entry => entry.PrivacyPolicy is not null || entry.TermsOfUse is not null)
            .ToArray();

    /// <summary>读插件作者：优先契约属性，留空则回退读程序集 Company/Authors。</summary>
    public static string AuthorOf(IRadioPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Author)) return plugin.Author.Trim();
        return plugin.GetType().Assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company?.Trim() ?? string.Empty;
    }

    /// <summary>读插件版权声明：优先契约属性，留空则回退读程序集 Copyright。</summary>
    public static string CopyrightOf(IRadioPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Copyright)) return plugin.Copyright.Trim();
        return plugin.GetType().Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright?.Trim() ?? string.Empty;
    }

    /// <summary>读插件主页：优先契约属性，留空则回退读程序集 PluginHomepage 元数据。</summary>
    public static string HomepageOf(IRadioPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Homepage)) return plugin.Homepage.Trim();
        return plugin.GetType().Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "PluginHomepage")?.Value?.Trim() ?? string.Empty;
    }

    /// <summary>
    /// 读插件程序集上 SDK 注入的分发许可（清单条目另走 License 字段）。
    /// 没声明就空字符串，界面不要画出空标签。
    /// </summary>
    public static string LicenseOf(IRadioPlugin plugin) =>
        plugin.GetType().Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "PluginLicense")?.Value ?? string.Empty;

    /// <summary>读插件设置页最底部注脚（如第三方数据来源归属），没声明就空字符串。</summary>
    public static string FooterOf(IRadioPlugin plugin) =>
        plugin.GetType().Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "PluginFooter")?.Value?.Trim() ?? string.Empty;

    /// <summary>读某个插件的一项设置，跟插件内部拿到的是同一个值。宿主靠它知道要不要开桌面歌词。</summary>
    public string GetSetting(string pluginId, string key)
    {
        var plugin = Loaded.FirstOrDefault(item => string.Equals(item.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        var fallback = plugin?.Settings.FirstOrDefault(setting => setting.Key == key)?.DefaultValue ?? string.Empty;

        return _runtime.Settings.GetPluginValue(pluginId, key, fallback);
    }

    /// <summary>写入某个插件的设置项、落盘并刷新面板与监听界面。</summary>
    public void SetSetting(string pluginId, string key, string value)
    {
        _runtime.Settings.SetPluginValue(pluginId, key, value);
        _runtime.SavePluginSettings();
        NotifySettingChanged(pluginId, key, value);
        PanelStateChanged?.Invoke();
    }

    /// <summary>
    /// 本地这个清单条目是什么状态：装没装、有没有更新。
    /// 外部运行时（libmpv 这种）读不到版本号，只能拿文件 SHA-256 跟仓库登记的对；
    /// 自己编译的插件带程序集版本，还是按版本号比。
    /// </summary>
    public (bool Installed, bool UpdateAvailable) LocalState(PluginEntry entry)
    {
        // 样式包是一整个目录，按 theme.json 在不在判断；包里写了版本号就拿来比更新。
        if (entry.Kind == "theme")
        {
            var themeDir = ThemeDirectory(entry);
            var manifest = Path.Combine(themeDir, ThemePackageLoader.ManifestName);

            if (!File.Exists(manifest) || _pendingDelete.Contains(manifest)) return (false, false);

            return (true, PluginVersions.IsNewer(entry.Version, ThemePackageLoader.Load(themeDir)?.Version));
        }

        if (!entry.HasFile) return (false, false);

        var path = Path.Combine(entry.IsTool ? entry.ToolDirectory : Directory, entry.File!);

        // 卸了但文件还被占着、只记了待删的，按已经卸掉算：别再挂"已安装"，更别提示有更新。
        if (_pendingDelete.Contains(path)) return (false, false);

        if (entry.IsTool)
        {
            var hash = LocalFileSha256(entry);
            if (hash is null) return (false, false);

            var matches = string.Equals(hash, entry.FileSha256, StringComparison.OrdinalIgnoreCase);
            return (true, !matches);
        }

        if (!File.Exists(path)) return (false, false);

        // 插件被安全策略停用、还没重新载入时，Loaded 里找不到实例；
        // 直接读程序集元数据，别把“已停用”误判成“本地没装/一定有更新”。
        var loaded = Loaded.FirstOrDefault(plugin => plugin.Id == entry.Id)?.Version;
        var installed = loaded;
        if (string.IsNullOrWhiteSpace(installed))
        {
            try
            {
                installed = System.Reflection.AssemblyName.GetAssemblyName(path).Version?.ToString();
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"读取插件版本失败：{path}", exception);
            }
        }

        var newer = PluginVersions.IsNewer(entry.Version, installed);
        RadioLog.Info($"[插件状态] {entry.Id}: 清单 v{entry.Version} / 本地实例 v{loaded ?? "未找到"} / 本地文件 v{installed ?? "未知"} / Loaded=[{string.Join(", ", Loaded.Select(p => $"{p.Id}@{p.Version}"))}] → {(newer ? "有更新" : "最新")}");
        return (true, newer);
    }

    /// <summary>
    /// 本地这个插件文件的 SHA-256。工具和运行时装在自己目录，插件装插件目录。
    /// 文件不在、或者清单没写文件名，返回 null。
    /// </summary>
    public string? LocalFileSha256(PluginEntry entry)
    {
        if (!entry.HasFile) return null;

        var path = Path.Combine(entry.IsTool ? entry.ToolDirectory : Directory, entry.File!);
        if (!File.Exists(path)) return null;

        // 缓存跟着修改时间走：插件目录里换个 DLL，下次刷新就能看出来。
        var stamp = File.GetLastWriteTimeUtc(path);
        lock (_hashGate)
        {
            if (_hashCache.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Hash;
        }

        var hash = Sha256Of(path);
        lock (_hashGate) _hashCache[path] = new CachedHash(stamp, hash);
        return hash;
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>文件 SHA-256 按修改时间缓一下，省得每次筛列表都重读一遍几十 MB 的依赖。</summary>
    private readonly object _hashGate = new();
    private readonly Dictionary<string, CachedHash> _hashCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CachedHash(DateTime Stamp, string Hash);

    public async Task InstallAsync(
        PluginEntry entry,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var installer = new PluginInstaller();

        // 样式包装到 themes 下的独立目录，走样式包自己的解压（原子替换、校验清单）。
        if (entry.Kind == "theme")
        {
            var archive = await installer.DownloadArchiveAsync(entry, progress, cancellationToken);

            try
            {
                new ThemePackageStore().Install(archive, entry.Id);
            }
            catch (ThemePackageException exception)
            {
                throw new PluginInstallException(exception.Message);
            }
            finally
            {
                if (File.Exists(archive)) File.Delete(archive);
            }

            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return;
        }

        // 工具和运行时装到各自目录，不进插件目录、不参与加载；装完也要通知界面刷新状态。
        if (entry.IsTool)
        {
            await installer.InstallAsync(entry, entry.ToolDirectory, progress, cancellationToken);
            installer.ClearPending(entry, entry.ToolDirectory);
            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return;
        }

        // 先让每个插件收尾退订，再卸上下文 —— 插件实例订着宿主的长寿命事件时
        // 引用链不断，collectible 上下文被钉住，GC 收不掉，文件句柄放不开。
        OnBeforeUnload?.Invoke();
        foreach (var plugin in Loaded) TryShutdown(plugin);
        Loaded = [];
        Rejected = [];
        PluginLoader.Unload();

        try
        {
            await installer.InstallAsync(entry, Directory, progress, cancellationToken);
        }
        catch
        {
            // 装失败也得把插件恢复回来，别让界面落进"插件全没了"的状态。
            Reload();
            throw;
        }

        // 装回来就把之前记的待删路径划掉，不然下次启动会把这刚装的文件又删了。
        installer.ClearPending(entry, Directory);

        // 信任表按盘上真实的东西记，升级之后本地这份才算数。
        TrustInstalled(entry);

        Reload();
    }

    /// <summary>刚装好的文件逐个算 SHA-256 登记进内存里的信任表，覆盖旧值。</summary>
    private void TrustInstalled(PluginEntry entry)
    {
        var names = new List<string>();
        if (entry.HasFile) names.Add(entry.File!);
        if (entry.Deps is not null) names.AddRange(entry.Deps.Select(dep => dep.File));

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            var path = Path.Combine(Directory, name);
            if (File.Exists(path)) files[name] = Sha256Of(path);
        }

        if (files.Count == 0) return;

        lock (_trustedGate)
        {
            foreach (var (name, hash) in files)
            {
                if (!_trusted.TryGetValue(name, out var hashes))
                {
                    hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _trusted[name] = hashes;
                }
                hashes.Add(hash);
            }
        }
    }

    /// <summary>返回 false 表示有文件被占用，只记了待删、下次启动才彻底清掉。</summary>
    public bool Uninstall(PluginEntry entry)
    {
        var installer = new PluginInstaller();

        // 样式包整目录删，删不掉的文件留给待删清单。
        if (entry.Kind == "theme")
        {
            var themeDir = ThemeDirectory(entry);
            var themeClean = installer.UninstallDirectory(themeDir);

            if (!themeClean && System.IO.Directory.Exists(themeDir))
                installer.MarkForDelete(System.IO.Directory.EnumerateFiles(themeDir, "*", SearchOption.AllDirectories));

            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return themeClean;
        }

        if (entry.IsTool)
        {
            var toolClean = installer.Uninstall(entry, entry.ToolDirectory);

            // 运行时的 DLL 常被后台占着，删不掉就先记下，下次启动补删。
            if (!toolClean) installer.MarkForDelete(entry, entry.ToolDirectory);

            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return toolClean;
        }

        // 断开引用再卸上下文，尽量把文件句柄放开。
        // 卸载是全体回收（依赖 DLL 共享一个上下文），先让每个插件收尾关窗口、停任务。
        OnBeforeUnload?.Invoke();
        foreach (var plugin in Loaded) TryShutdown(plugin);
        Loaded = [];
        Rejected = [];
        PluginLoader.Unload();

        var clean = installer.Uninstall(entry, Directory);

        if (!clean) installer.MarkForDelete(entry, Directory);

        Reload();
        return clean;
    }

    /// <summary>插件收尾出错只记日志，不能影响卸载。</summary>
    private static void TryShutdown(IRadioPlugin plugin)
    {
        try
        {
            plugin.Shutdown();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"[插件] {plugin.Id} 收尾出错", exception);
        }
    }

    /// <summary>重新扫描目录并加载。装完、卸完都走这里。</summary>
    public void Reload()
    {
        SyncDeveloperWatcher();

        var hostedIds = Loaded.OfType<IShowPanelPlugin>()
            .Where(p => p.ShowHosted)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (Loaded.Count > 0)
        {
            OnBeforeUnload?.Invoke();
            foreach (var old in Loaded) TryShutdown(old);
            Loaded = [];
        }

        _pendingDelete = ReadPendingDelete();

        // 安全模式这轮不加载任何扩展，等正常退出后再恢复。
        if (SafeMode)
        {
            Loaded = [];
            Rejected = [];
            Changed?.Invoke();
            return;
        }

        var result = PluginLoader.LoadAll(Directory, SnapshotTrusted(), _pendingDelete,
            skipVerification: _runtime.Settings.AllowUnverifiedPlugins);
        Rejected = result.Rejected;
        Loaded = FilterSecurityBlocked(result.Loaded, shutdown: false, replaceBlocks: true);

        // 新实例重新算崩溃次数，旧的计数别带到重载后的插件身上。
        lock (_crashGate)
        {
            foreach (var plugin in Loaded) _pluginCrashTimes.Remove(plugin.Id);
        }

        InitializePlugins();

        if (hostedIds.Count > 0)
        {
            foreach (var showPanel in Loaded.OfType<IShowPanelPlugin>())
            {
                if (hostedIds.Contains(showPanel.Id)) showPanel.ShowHosted = true;
            }
        }

        // 面板插件重载后按设置重新上桌（旧实例的窗口随进程内旧引用一起被丢弃）。
        foreach (var panel in DesktopPanels)
        {
            if (IsPluginAutoDisabled(panel.Id)) continue;

            try
            {
                panel.RefreshPanel();
            }
            catch (Exception exception)
            {
                ReportPluginException(panel, exception, "重载桌面面板");
            }
        }

        Changed?.Invoke();
    }

    /// <summary>样式包装在哪：themes 下一个 id 一个目录。</summary>
    private static string ThemeDirectory(PluginEntry entry) =>
        Path.Combine(AppPaths.ThemeDirectory, AppPaths.SanitizeName(entry.Id, "theme"));

    private static IReadOnlySet<string> ReadPendingDelete()
    {
        var path = AppPaths.PendingDeletePath;

        if (!File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            return File.ReadAllLines(path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopDeveloperWatcher();
        _runtime.StateChanged -= OnRuntimeStateChanged;
        App.ThemeChanged -= OnThemeChanged;
        OnBeforeUnload?.Invoke();
        foreach (var plugin in Loaded) TryShutdown(plugin);
        Loaded = [];
        _audioSpectrum.Dispose();
    }

    private void InitializePlugins()
    {
        foreach (var plugin in Loaded)
        {
            try
            {
                plugin.Initialize(new Context(_runtime, plugin, this));
            }
            catch (Exception exception)
            {
                ReportPluginException(plugin, exception, "初始化");
            }
        }
    }

    private sealed class Context(RadioRuntime runtime, IRadioPlugin plugin, PluginHost host) : IPluginContext
    {
        public string GetSetting(string key)
        {
            var fallback = plugin.Settings.FirstOrDefault(setting => setting.Key == key)?.DefaultValue ?? string.Empty;
            return runtime.Settings.GetPluginValue(plugin.Id, key, fallback);
        }

        public void SetSetting(string key, string value)
        {
            // 先进内存再落盘，最后统一走宿主的通知：重摆面板 + 同步设置页。
            runtime.Settings.SetPluginValue(plugin.Id, key, value);
            runtime.SavePluginSettings();
            if (key == "enabled" && value is "1" or "true" or "True") host.ClearAutoDisabled(plugin.Id);
            host.NotifySettingChanged(plugin.Id, key, value);
        }

        public byte[]? GetCoverImage() => runtime.State.Playback.Artwork;

        public string? GetCoverAccent() => CoverAccentExtractor.ExtractHex(runtime.State.Playback.Artwork);

        public string GetThemeAccent()
        {
            // 主题强调色是 App 资源里的 SolidColorBrush，取出来转成 hex 给插件。
            if (System.Windows.Application.Current?.TryFindResource("AccentBrush") is not SolidColorBrush brush)
                return "#FFFFFF";

            var color = brush.Color;
            return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }

        public ThemePalette? GetThemePalette() => App.CurrentThemePalette;

        public PlaybackInfo? GetPlayback()
        {
            var playback = runtime.State.Playback;
            if (!playback.HasSession) return null;

            var position = DimensionalRadio.Core.Models.PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);
            return new PlaybackInfo(
                playback.HasSession,
                playback.IsPlaying,
                playback.Title,
                playback.Artist,
                playback.Album,
                position,
                playback.DurationSeconds);
        }

        public void SendMediaCommand(MediaCommand command, double? seekSeconds = null)
        {
            _ = SendMediaCommandAsync(command, seekSeconds);
        }

        public bool ReadAudioSpectrum(Span<float> destination) => host._audioSpectrum.ReadLevels(destination);

        public HostControlState? GetHostControlState()
        {
            var console = runtime.ReadWallpaperConsole();
            var sceneName = runtime.State.CurrentScene?.Name ?? string.Empty;
            var (showEnabled, showPaused) = ReadShowState();

            return new HostControlState(
                WallpaperActive: console is not null || !string.IsNullOrEmpty(sceneName),
                WallpaperPaused: runtime.IsWallpaperManuallyPaused,
                WallpaperAudioEnabled: runtime.Settings.WallpaperAudioEnabled,
                WallpaperTitle: sceneName,
                ShowEnabled: showEnabled,
                ShowPaused: showPaused,
                CanSeek: runtime.State.Playback.CanSeek);
        }

        public void SendHostCommand(HostControlCommand command)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;

            if (dispatcher.CheckAccess())
                ExecuteHostCommand(command);
            else
                dispatcher.BeginInvoke(() => ExecuteHostCommand(command));
        }

        private (bool Enabled, bool Paused) ReadShowState()
        {
            var app = System.Windows.Application.Current;
            if (app is null || app.Dispatcher.HasShutdownStarted) return (false, false);

            if (app.Dispatcher.CheckAccess())
                return app.MainWindow?.DataContext is ViewModels.MainViewModel vm
                    ? (vm.Show.Enabled, vm.Show.IsShowPaused)
                    : (false, false);

            return app.Dispatcher.Invoke(() =>
                app.MainWindow?.DataContext is ViewModels.MainViewModel vm
                    ? (vm.Show.Enabled, vm.Show.IsShowPaused)
                    : (false, false));
        }

        private void ExecuteHostCommand(HostControlCommand command)
        {
            try
            {
                var show = System.Windows.Application.Current?.MainWindow?.DataContext is ViewModels.MainViewModel vm
                    ? vm.Show
                    : null;

                switch (command)
                {
                    case HostControlCommand.ToggleWallpaperPause:
                        runtime.ToggleWallpaperPaused();
                        break;
                    case HostControlCommand.ToggleWallpaperAudio:
                        var updated = runtime.Settings.Clone();
                        updated.WallpaperAudioEnabled = !updated.WallpaperAudioEnabled;
                        runtime.UpdateSettings(updated);
                        break;
                    case HostControlCommand.ExitWallpaper:
                        _ = runtime.ExitWallpaperAsync();
                        break;
                    case HostControlCommand.ToggleShow:
                        if (show is not null) show.Enabled = !show.Enabled;
                        break;
                    case HostControlCommand.ToggleShowPause:
                        show?.ToggleShowPaused();
                        break;
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"[{plugin.Id}] 宿主控制指令 {command} 失败", exception);
            }
        }

        private async Task SendMediaCommandAsync(MediaCommand command, double? seekSeconds)
        {
            try
            {
                switch (command)
                {
                    case MediaCommand.PlayPause: await runtime.TryPlayPauseAsync(); break;
                    case MediaCommand.Previous: await runtime.TryPreviousAsync(); break;
                    case MediaCommand.Next: await runtime.TryNextAsync(); break;
                    case MediaCommand.Seek when seekSeconds is { } seconds: await runtime.TrySeekAsync(seconds); break;
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"[{plugin.Id}] 播控指令 {command} 失败", exception);
            }
        }

        public string GetPluginDataDirectory()
        {
            var directory = AppPaths.PluginDataDirectoryFor(plugin.Id);
            System.IO.Directory.CreateDirectory(directory);
            return directory;
        }

        public void Log(string message) => RadioLog.Info($"[{plugin.Id}] {message}");
    }
}
