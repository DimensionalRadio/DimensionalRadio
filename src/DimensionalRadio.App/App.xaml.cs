using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DimensionalRadio.App.Themes;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core.Diagnostics;
using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Themes;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Telemetry;
using DimensionalRadio.Core.Wallpaper;
using Microsoft.Win32;

namespace DimensionalRadio.App;

public partial class App : Application
{
    private RadioRuntime? _runtime;
    private SettingsStore? _settings;
    private TrayIcon? _tray;
    private GlobalHotkeyManager? _hotkeys;
    private GpuOverloadGuard? _gpuGuard;
    private bool _topologyCheckRunning;
    private bool _sessionStarted;
    private CancellationTokenSource? _displayChangeDebounce;
    private static ResourceDictionary? _paletteSlot;

    /// <summary>占用住这个命名互斥体，一个用户会话里就只能有一份在跑。</summary>
    private static Mutex? _instanceLock;

    /// <summary>第二次启动时广播给已经开着的那个，让它的窗口亮出来。</summary>
    private static readonly int ActivateMessage = RegisterWindowMessage("DimensionalRadio.Activate");

    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    /// <summary>托盘图标。主窗口收起来之后还能从这里叫回来。</summary>
    internal static TrayIcon? Tray { get; private set; }

    /// <summary>插件宿主。托盘菜单的挂件管理从这里走，没建好之前是 null。</summary>
    internal static PluginHost? Host { get; private set; }

    /// <summary>核心运行时，供托盘菜单、全局热键与主窗口快捷操作复用。</summary>
    internal static RadioRuntime? Runtime { get; private set; }

    /// <summary>全局快捷键管理器，设置页改键后实时调用 Apply 刷新。</summary>
    internal static GlobalHotkeyManager? Hotkeys { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 提权唤起助手：带专用参数启动时只跑本机管道循环，不进入正常界面和单实例流程。
        if (ElevatedActivationHelper.TryRunAsHelper(e.Args))
        {
            Shutdown();
            return;
        }

        // 一个用户只开一个：再点一次就把已经开着的叫到前台，自己退掉。
        var launchPackPath = ExtractPackArgument(e.Args);
        _instanceLock = new Mutex(initiallyOwned: true, @"Local\DimensionalRadio.SingleInstance", out var isFirst);

        if (!isFirst)
        {
            if (!string.IsNullOrWhiteSpace(launchPackPath))
                WritePendingPackHandoff(launchPackPath);
            PostMessage(HwndBroadcast, ActivateMessage, IntPtr.Zero, IntPtr.Zero);
            Shutdown();
            return;
        }

        // 为当前用户注册作品包、演出包、网页壁纸包和特供视频壁纸关联，双击直接用次元电台打开。
        EnsureDrPackFileAssociation();
        EnsurePackFileAssociation(ShowPresetTransfer.FileExtension, "DimensionalRadio.ShowPack", "次元电台演出套装");
        EnsurePackFileAssociation(WebWallpaperPackager.FileExtension, "DimensionalRadio.WebWallpaper", "次元电台网页壁纸包");
        EnsurePackFileAssociation(DrVidPackager.FileExtension, "DimensionalRadio.EncryptedVideo", "次元电台特供视频壁纸");
        EnsureDrVidThumbnailAssociation();

        // 所有窗口——包括插件自己弹的——统一圆角和标题栏配色，别每个窗口抄一遍。
        WindowAppearance.RegisterForAllWindows();

        DispatcherUnhandledException += OnUnhandledException;
        CrashDumpWriter.Initialize();

        try
        {
            var appVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

            // 检测到 1.0.0 以前留下的旧数据时，在任何数据库/插件加载前整目录清空并自动重启。
            if (DataVersionGuard.ResetIfLegacy(AppPaths.Root, appVersion))
            {
                RestartCurrentProcess();
                return;
            }

            AppPaths.EnsureCreated();
            var abnormalExit = CrashSession.Begin();
            _sessionStarted = true;
            SongTitleNormalizer.WarmUp();

            var settings = new SettingsStore();
            settings.Load();
            _settings = settings;
            var safeMode = abnormalExit && !settings.Current.AllowUnverifiedPlugins;
            if (safeMode)
                RadioLog.Warn("检测到上次异常退出，本次以安全模式启动：跳过扩展加载");
            else if (abnormalExit)
                RadioLog.Info("检测到上次异常退出，但已开启开发者模式，本次不进入安全模式");
            WpfColorManagement.Enabled = settings.Current.EnableIccColorManagement;
            ApplyColorScheme(settings.Current.ColorScheme);

            // 首次启动（或通过环境变量 DIMRADIO_SHOW_ONBOARDING=1 预览）先走三页引导流程。
            var forceOnboarding = string.Equals(
                Environment.GetEnvironmentVariable("DIMRADIO_SHOW_ONBOARDING"), "1", StringComparison.Ordinal);
            if (!settings.Current.OnboardingCompleted || forceOnboarding)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var onboarding = new Views.OnboardingWindow(settings.Current, settings.Save);
                var accepted = onboarding.ShowDialog() == true;
                if (!accepted)
                {
                    Shutdown();
                    return;
                }
            }
            else
            {
                var privacyMarkdown = AppUpdateChecker.LoadBestLocalPrivacyMarkdown();
                var parsedPrivacyVersion = AppUpdateChecker.ExtractPrivacyPolicyVersion(privacyMarkdown);
                var currentPrivacyVersion = string.CompareOrdinal(
                    parsedPrivacyVersion, RadioSettings.CurrentPrivacyPolicyVersion) > 0
                    ? parsedPrivacyVersion
                    : RadioSettings.CurrentPrivacyPolicyVersion;

                if (!string.Equals(
                    settings.Current.AcceptedPrivacyPolicyVersion,
                    currentPrivacyVersion,
                    StringComparison.Ordinal))
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    var accepted = Views.TextContentWindow.ShowPrivacyUpdatePrompt(null, privacyMarkdown);
                    if (!accepted)
                    {
                        Shutdown();
                        return;
                    }

                    settings.Current.AcceptedPrivacyPolicyVersion = currentPrivacyVersion;
                    settings.Save(settings.Current);
                }

                // 后台静默更新隐私政策缓存，不阻塞冷启动。
                var privacyAppVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
                _ = AppUpdateChecker.FetchPrivacyMarkdownAsync(privacyAppVersion, settings.Current.PluginMirror);
            }

            var library = new LibraryStore();
            _runtime = new RadioRuntime(library, settings);
            Runtime = _runtime;
            _runtime.WebWallpaperErrorOccurred += (stage, errorType, message, webViewVersion) =>
            {
                var ver = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
                UmamiTelemetry.TrackWebWallpaperError(_settings, new WebWallpaperErrorReport
                {
                    AppVersion = ver,
                    Stage = stage,
                    ErrorType = errorType,
                    ErrorMessage = message,
                    WebViewVersion = webViewVersion
                });
            };
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSystemSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;

            // 用户可能在程序关着的时候手动删了视频：启动先按文件系统把壁纸记忆对一遍。
            _ = _runtime.ReconcileVideoMemoriesAsync();

            // 网页壁纸包装好后只留解开的项目，下载目录里残留的 .drweb 启动时清掉。
            _ = Task.Run(() => DeleteInstalledWebPackages(settings.Current.VideoDirectory));

            // 先开始监听再建界面：界面初始化时读到的监听状态才是准的。
            if (settings.Current.MonitorOnStartup) _runtime.StartMonitoring();

            // 下载目录里三天没播放也没绑成壁纸的 B 站视频，启动时在后台清一次。
            // 壁纸中心下载的视频和网页壁纸都不走这项。
            if (settings.Current.CleanUnusedVideos)
            {
                var current = settings.Current;
                _ = Task.Run(() =>
                {
                    var deleted = DownloadSweeper.Clean(
                        current.VideoDirectory, library.BoundResourcePaths(), library.ReadResourceUsage(),
                        TimeSpan.FromDays(3), current.DefaultScenePath, bilibiliOnly: true);
                    if (deleted.Count > 0) library.DeleteVideoMemories(deleted);
                });
            }

            // WE 网页壁纸默认不自动清。打开后也只删导入到本机的副本，壁纸中心下载的网页壁纸不动。
            if (settings.Current.CleanUnusedWebWallpapers)
            {
                var current = settings.Current;
                _ = Task.Run(() =>
                {
                    var deleted = WebWallpaperSweeper.Clean(
                        current.VideoDirectory,
                        WallpaperEngineLibrary.LoadImportIndex().Values.ToList(),
                        library.BoundResourcePaths(), library.ReadResourceUsage(),
                        TimeSpan.FromDays(3), current.DefaultScenePath, AppPaths.WebWallpapersDirectory);
                    foreach (var path in deleted)
                        _runtime.ForgetWebWallpaperData(path);
                });
            }

            // 运行日志只留最近三天，启动时清掉更早的，免得日志目录越攒越大。
            if (settings.Current.CleanOldLogs)
                _ = Task.Run(() => StorageAnalyzer.CleanOldLogs(TimeSpan.FromDays(3)));

            // 插件统一安装在用户数据目录（%LocalAppData%\DimensionalRadio\plugins），不随主程序打包内置。
            var pluginDirectory = AppPaths.PluginDirectory;
            ProcessPendingDeletes();
            _ = Task.Run(CleanupUpdatePackages);
            _ = Task.Run(CleanupLegacyMpv);

            var (trusted, trustNotice) = await ResolveTrustedPluginsAsync(settings);
            var loadResult = safeMode
                ? new PluginLoadResult([], [])
                : PluginLoader.LoadAll(pluginDirectory, trusted, skipVerification: settings.Current.AllowUnverifiedPlugins);

            if (safeMode) RadioLog.Info("安全模式：本次不加载任何扩展");
            else RadioLog.Info($"插件目录 {pluginDirectory}：登记 {trusted.Count} 个，加载 {loadResult.Loaded.Count} 个，拒绝 {loadResult.Rejected.Count} 个");

            var host = new PluginHost(_runtime, pluginDirectory, trusted, loadResult, safeMode);
            Host = host;
            _runtime.SetAudioSpectrumReader(host.ReadAudioSpectrum);

            var window = new MainWindow { DataContext = new MainViewModel(_runtime, host) };
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();

            if (safeMode) window.ShowToast("上次异常退出，已进入安全模式，本次不加载扩展");
            if (trustNotice is not null) window.ShowToast(trustNotice);

            // 没有歌的时候也要有桌面：把上次设的默认场景贴回去，别等第一首歌。
            _ = _runtime.RestoreDefaultSceneAsync();

            // 匿名启动统计（用户同意引导且开关开启时才异步上报，零启动阻塞）。
            var screen = $"{(int)SystemParameters.PrimaryScreenWidth}x{(int)SystemParameters.PrimaryScreenHeight}";
            UmamiTelemetry.TrackAppStarted(settings, appVersion, screen);

            // 启动 3 秒后静默检查一次新版本（走全局「仓库线路」加速），仅发现未忽略的新版本时弹出更新亮点。
            _ = CheckUpdateOnStartupAsync(appVersion, settings);
            // 同步一次插件最低安全版本策略：低于要求的插件立即停用，并引导去插件中心更新。
            _ = CheckPluginSecurityPolicyAsync();
            // 启动静默同步 GitHub 赞助者致谢名单到本地副本，离线时自动沿用上次缓存。
            _ = SponsorsStore.SyncFromGitHubAsync(settings.Current.PluginMirror);

            // 桌面面板插件（频谱这类）按设置上桌。窗口出来后再喊，面板才能拿对工作区尺寸。
            foreach (var panel in host.DesktopPanels)
            {
                if (host.IsPluginAutoDisabled(panel.Id)) continue;

                try
                {
                    panel.RefreshPanel();
                }
                catch (Exception exception)
                {
                    if (!host.ReportPluginException(panel, exception, "启动桌面面板"))
                        RadioLog.Warn($"桌面面板 {panel.Name} 启动失败", exception);
                }
            }

            // 任务栏封面按设置开机就生效，不用等用户点进设置页才应用。
            TaskbarThumbnail.SetEnabled(settings.Current.TaskbarCover);

            // 第二次启动发的激活消息从窗口消息接，走 WPF 自己的 Show，别用 Win32 硬拉 —— 状态会错。
            (PresentationSource.FromVisual(window) as HwndSource)?.AddHook(OnActivateMessage);

            _tray = new TrayIcon();
            Tray = _tray;

            _hotkeys = new GlobalHotkeyManager(OnHotkeyTriggered);
            Hotkeys = _hotkeys;
            _hotkeys.Apply(settings.Current.HotkeysEnabled, settings.Current.Hotkeys);

            _gpuGuard = new GpuOverloadGuard(
                _runtime, settings, appVersion,
                (MainWindow?.DataContext as MainViewModel)?.Show);

            // 启动画面稳定后再查一次显卡分工：渲染卡和壁纸 / 演出所在显示器的输出卡不一致时提示一次。
            // 笔记本 Optimus / Switchable Graphics、SLI / CrossFire 只记日志，由 GpuTopology 判断是否需要打扰。
            _ = CheckGpuTopologyAsync();

            if (!string.IsNullOrWhiteSpace(launchPackPath))
            {
                var pathToOpen = launchPackPath;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
                {
                    if (MainWindow?.DataContext is MainViewModel vm)
                        await OpenImportedPackageAsync(vm, pathToOpen);
                });
            }
        }
        catch (Exception exception)
        {
            RadioLog.Error("启动失败", exception);
            MessageBox.Show($"启动失败：{exception.Message}\n\n日志：{AppPaths.LogDirectory}",
                "次元电台", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// 渲染卡和壁纸 / 演出所在显示器的输出卡不是同一块时，DWM 合成每一帧都要跨卡复制。
    /// 两块屏分属不同显卡时，进程级偏好只能照顾一路，提示里会说明无法同时兼顾。
    /// 台式机和笔记本的跨卡都提示：笔记本标准 Optimus 通路会说明 MUX 冷启动和改用核显两条路，
    /// 独显输出、核显渲染的错位则直接建议在图形设置里改用输出显卡。
    /// </summary>
    private async Task CheckGpuTopologyAsync(bool startupDelay = true)
    {
        if (_topologyCheckRunning) return;
        _topologyCheckRunning = true;

        try
        {
            // 让启动期的窗口、托盘和插件先就位，别和首次启动引导抢注意力。
            if (startupDelay) await Task.Delay(TimeSpan.FromSeconds(6));
            if (Dispatcher.HasShutdownStarted) return;

            // 壁纸和演出可以各自放在不同显示器上；两块屏若分属不同显卡，进程级偏好无法同时兼顾。
            var settings = _runtime?.Settings;
            if (settings is null) return;

            if (!settings.GpuTopologyCheckEnabled)
            {
                RadioLog.Info("显卡分工检查已在开发者选项中关闭");
                return;
            }

            var monitorIndices = new List<int>(settings.EffectiveWallpaperMonitors());
            if (settings.ShowEnabled)
                monitorIndices.AddRange(settings.EffectiveShowMonitors());

            var topology = await Task.Run(() => GpuTopology.Detect(monitorIndices));
            RadioLog.Info(topology.Describe());

            if (!topology.ShouldWarn) return;

            var signature = topology.Signature;
            if (signature.Length == 0) return;
            if (string.Equals(_runtime?.Settings.GpuMismatchNoticeSignature, signature, StringComparison.Ordinal))
                return;

            if (Dispatcher.HasShutdownStarted) return;

            // 主窗口被别的模态框占着时先不叠弹窗，下次启动还会再检查。
            if (MainWindow is not { IsLoaded: true, IsVisible: true, IsEnabled: true } owner)
                return;

            Views.GpuAdapterWindow.ShowNotice(owner, topology);

            if (_runtime is null) return;
            var updated = _runtime.Settings.Clone();
            updated.GpuMismatchNoticeSignature = signature;
            _runtime.UpdateSettings(updated);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("显卡分工检查失败", exception);
        }
        finally
        {
            _topologyCheckRunning = false;
        }
    }

    /// <summary>开发者选项重新打开跨卡检测后，立刻按当前设置再查一次，不用等下次启动。</summary>
    internal void CheckGpuTopologyNow() => _ = CheckGpuTopologyAsync(startupDelay: false);

    private async Task CheckPluginSecurityPolicyAsync()
    {
        try
        {
            var policy = await PluginSecurityPolicyCatalog.FetchAsync();
            if (Dispatcher.HasShutdownStarted) return;

            await Dispatcher.InvokeAsync(() =>
            {
                // 拉不到就沿用启动时已经生效的缓存策略，这里只负责应用新拉到的那份。
                if (policy is not null) Host?.ApplySecurityPolicy(policy);

                if (Host is { SecurityBlocked.Count: > 0 } host && MainWindow is MainWindow main)
                    main.ShowToast($"有 {host.SecurityBlocked.Count} 个扩展需要更新后才能继续使用");
            });
        }
        catch (Exception exception)
        {
            RadioLog.Warn("启动检查插件安全策略失败", exception);
        }
    }

    private async Task CheckUpdateOnStartupAsync(string currentVersion, SettingsStore settings)
    {
        try
        {
            await Task.Delay(1200);
            var result = await AppUpdateChecker.CheckAsync(currentVersion, settings.Current.PluginMirror);
            if (result.Status != AppUpdateStatus.UpdateAvailable) return;
            if (!result.IsMandatory &&
                !string.IsNullOrWhiteSpace(result.LatestVersion) &&
                string.Equals(settings.Current.IgnoredUpdateVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (MainWindow is not { IsLoaded: true } owner) return;
                if (result.IsMandatory)
                {
                    Views.TextContentWindow.ShowMandatoryUpdatePrompt(owner, result, settings.Current.PluginMirror);
                    Shutdown();
                    return;
                }

                var markdown = $"# {result.Title}\n\n当前版本：`v{currentVersion}` → 最新版本：`v{result.LatestVersion}`\n\n{result.ReleaseNotes}";
                var choice = Views.TextContentWindow.ShowUpdatePrompt(owner, $"发现新版本 v{result.LatestVersion}", markdown);
                if (choice == Views.UpdatePromptChoice.Download)
                {
                    _ = DownloadAppUpdateAsync(result, settings.Current.PluginMirror);
                }
                else if (choice == Views.UpdatePromptChoice.IgnoreVersion && !string.IsNullOrWhiteSpace(result.LatestVersion))
                {
                    var updated = settings.Current.Clone();
                    updated.IgnoredUpdateVersion = result.LatestVersion;
                    _runtime?.UpdateSettings(updated);
                    if (owner is MainWindow main) main.ShowToast($"已忽略 v{result.LatestVersion} 更新提示");
                }
            });
        }
        catch (Exception exception)
        {
            RadioLog.Warn("启动自动检查更新异常", exception);
        }
    }

    /// <summary>
    /// 主程序更新内置下载入口：有 Release 二进制资产时走「仓库线路」+ 右下角 DownloadCenter 进度条，
    /// 下完自动在资源管理器定位安装包；无直接资产时回退打开 Release 页面。
    /// </summary>
    public static async Task DownloadAppUpdateAsync(AppUpdateResult result, PluginMirror mirror)
    {
        if (!result.HasDirectAsset)
        {
            if (!string.IsNullOrWhiteSpace(result.DownloadUrl)) Shell.OpenUrl(result.DownloadUrl);
            return;
        }

        var main = Current?.MainWindow as MainWindow;
        var downloads = (main?.DataContext as MainViewModel)?.Downloads;
        var task = downloads?.Begin($"次元电台 v{result.LatestVersion}");
        if (task is not null) task.Status = "正在下载安装包…";

        try
        {
            var progress = new Progress<double>(p =>
            {
                if (task is null || task.IsFinished || task.Token.IsCancellationRequested) return;
                task.Progress = p;
                task.Status = "正在下载安装包…";
            });

            var savedPath = await AppUpdateChecker.DownloadUpdateAsync(
                result.AssetDownloadUrl!,
                result.AssetName!,
                mirror,
                progress,
                result.ExpectedSha256,
                result.ChecksumFileUrl,
                task?.Token ?? CancellationToken.None);

            if (savedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (task is not null) downloads?.Finish(task, "正在启动安装程序…");
                main?.ShowToast($"v{result.LatestVersion} 校验通过，正在启动安装程序…");

                Process.Start(new ProcessStartInfo
                {
                    FileName = savedPath,
                    UseShellExecute = true
                });

                // 启动安装程序后自动退出当前主程序，避免覆盖安装时文件被占用；安装完成后由安装器自动重启新版。
                Current?.Shutdown();
            }
            else
            {
                if (task is not null) downloads?.Finish(task, "下载完成");
                main?.ShowToast($"v{result.LatestVersion} 已下载完成，已打开所在目录");

                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{savedPath}\"",
                    UseShellExecute = true
                });
            }
        }
        catch (OperationCanceledException) when (task?.Token.IsCancellationRequested == true)
        {
            if (task is not null) downloads?.Finish(task, "已取消", cancelled: true);
        }
        catch (InvalidDataException exception)
        {
            RadioLog.Warn("内置下载主程序校验失败", exception);
            if (task is not null) downloads?.Finish(task, "校验失败", failed: true);
            main?.ShowToast(exception.Message);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("内置下载主程序更新失败", exception);
            if (task is not null) downloads?.Finish(task, "下载失败", failed: true);
            main?.ShowToast("内置下载失败，请尝试切换仓库线路或前往发布页下载");
        }
    }

    private static string _activeScheme = "Dark";
    private static string? _coverAccentHex;
    private static string? _wallpaperAccentHex;

    /// <summary>当前生效的封面主色覆盖值；未开启或未播放带封面曲目时为 null。</summary>
    public static string? ActiveCoverAccentHex => _coverAccentHex;

    /// <summary>
    /// 动态覆盖当前主题的强调色（来自歌曲封面主色）；传 null 恢复当前配色方案原本的强调色。
    /// </summary>
    public static void SetCoverAccentOverride(string? hex)
    {
        var normalized = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim();
        if (string.Equals(_coverAccentHex, normalized, StringComparison.OrdinalIgnoreCase)) return;

        _coverAccentHex = normalized;
        ApplyColorScheme(_activeScheme);
    }

    /// <summary>
    /// 动态覆盖当前主题的强调色（来自 WE 网页壁纸的 schemecolor）；传 null 交还给配色方案。
    /// </summary>
    public static void SetWallpaperAccentOverride(string? hex)
    {
        var normalized = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim();
        if (string.Equals(_wallpaperAccentHex, normalized, StringComparison.OrdinalIgnoreCase)) return;

        _wallpaperAccentHex = normalized;
        ApplyColorScheme(_activeScheme);
    }

    /// <summary>
    /// 按设置里的名字应用配色：内置方案走 <see cref="ApplyPalette"/>，
    /// 装了样式包就走 <see cref="ApplyTheme"/>。名字对不上就退回默认。
    /// </summary>
    public static void ApplyColorScheme(string scheme)
    {
        _activeScheme = string.IsNullOrWhiteSpace(scheme) ? "Dark" : scheme;
        const string themePrefix = "theme:";

        if (scheme.StartsWith(themePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = scheme[themePrefix.Length..];
            var package = new ThemePackageStore().LoadAll().FirstOrDefault(item => item.Id == id);

            if (package is not null)
            {
                ApplyTheme(package);
                return;
            }

            RadioLog.Warn($"样式包「{id}」不存在，改用默认配色");
            ApplyPalette("Dark");
            return;
        }

        ApplyPalette(scheme);
    }

    /// <summary>应用一个样式包：配色覆盖到当前方案上，再挂背景图。</summary>
    public static void ApplyTheme(ThemePackage package)
    {
        try
        {
            // 样式包只声明它想改的那几个键，剩下的沿用暗色那套。
            var palette = PaletteCatalog.Build("Dark");

            foreach (var (key, value) in package.Colors)
            {
                if (!ThemePackage.ColorKeys.Contains(key, StringComparer.Ordinal)) continue;

                if (ColorConverter.ConvertFromString(value) is Color color)
                    palette[key] = new SolidColorBrush(color);
            }

            ApplyCoverAccentIfEnabled(palette);
            SetPalette(palette);

            IsLightTheme = palette["BgBrush"] is SolidColorBrush background &&
                           background.Color.R + background.Color.G + background.Color.B > 380;

            UpdateThemeSnapshot(palette, package.Icons);

            if (Current.MainWindow is MainWindow window)
            {
                window.ApplyTitleBarTheme(!IsLightTheme);
                window.ApplyBackdrop(package.BackgroundPath);
            }

            ThemeChanged?.Invoke();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"样式包「{package.Name}」应用失败", exception);
        }
    }

    /// <summary>已经装好的网页壁纸，下载目录里不该再留着原来的 .drweb。</summary>
    private static void DeleteInstalledWebPackages(string videoDirectory)
    {
        try
        {
            var indexPath = Path.Combine(AppPaths.Root, "wallpaper-downloads.json");
            if (!File.Exists(indexPath)) return;

            using var document = JsonDocument.Parse(File.ReadAllText(indexPath));
            var installedSha256s = new List<string>();
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (!TryReadIndexString(item.Value, "path", out var path) ||
                    string.IsNullOrWhiteSpace(path) ||
                    !File.Exists(path) ||
                    !AppPaths.IsInside(AppPaths.WebWallpapersDirectory, path))
                    continue;

                if (TryReadIndexString(item.Value, "sha256", out var sha256) && !string.IsNullOrWhiteSpace(sha256))
                    installedSha256s.Add(sha256);
            }

            WebWallpaperPackager.DeleteInstalledPackages(videoDirectory, installedSha256s);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("清理已安装的网页壁纸包失败", exception);
        }
    }

    private static bool TryReadIndexString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value.GetString() ?? string.Empty;
            return true;
        }

        return false;
    }

    /// <summary>更新完成重启后，自动清理 updates 目录里残留的安装包与未完成临时文件。</summary>
    private static void CleanupUpdatePackages()
    {
        var dir = Path.Combine(AppPaths.Root, "updates");
        if (!Directory.Exists(dir)) return;

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                File.Delete(file);
                removed++;
            }
            catch
            {
                // 若文件正被外部程序占用则先跳过，下次启动再清。
            }
        }

        if (removed > 0) RadioLog.Info($"已清理 {removed} 个残留更新包文件");
    }

    /// <summary>内置 libmpv 就位后，自动删掉老版本从扩展中心下载到数据目录里的外部 mpv。</summary>
    private static void CleanupLegacyMpv()
    {
        if (!MpvLibrary.IsAvailable()) return;

        var legacyDir = Path.Combine(AppPaths.Root, "mpv");
        if (!Directory.Exists(legacyDir)) return;

        var bundledDir = Path.GetDirectoryName(MpvLibrary.BundledPath);
        if (!string.IsNullOrEmpty(bundledDir) &&
            string.Equals(Path.GetFullPath(legacyDir).TrimEnd(Path.DirectorySeparatorChar),
                          Path.GetFullPath(bundledDir).TrimEnd(Path.DirectorySeparatorChar),
                          StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            Directory.Delete(legacyDir, recursive: true);
            RadioLog.Info($"已清理老版本遗留的外部 libmpv 目录：{legacyDir}");
        }
        catch
        {
            // 若文件正被占用则先跳过，下次启动再清。
        }
    }

    /// <summary>上次卸载时删不掉的文件，趁现在插件还没加载，补删掉。</summary>
    private static void ProcessPendingDeletes()
    {
        var path = AppPaths.PendingDeletePath;
        if (!File.Exists(path)) return;

        var remaining = new List<string>();

        foreach (var file in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(file)) continue;

            try
            {
                if (File.Exists(file)) File.Delete(file);
                RadioLog.Info($"补删待删文件：{file}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                remaining.Add(file);
            }
        }

        if (remaining.Count > 0) File.WriteAllLines(path, remaining);
        else File.Delete(path);
    }

    /// <summary>
    /// 拿「文件名 → SHA-256」信任表：优先读本地那份签过名的清单快照，没有或者验不过就现拉一份重建。
    /// 拉不到就不加载任何插件 —— 宁可少一个功能，也不要执行来路不明的代码。
    /// 第二项是给用户的提示：本地信任表被改过（且已重建）时才不是 null。
    /// </summary>
    private static async Task<(IReadOnlyDictionary<string, IReadOnlySet<string>> Trusted, string? Notice)> ResolveTrustedPluginsAsync(SettingsStore settings)
    {
        var (tampered, cached) = PluginIndexCache.Load();
        if (cached.Count > 0) return (cached, null);

        try
        {
            // FetchAsync 验签通过后会把这份签名清单存回本地信任表。
            var entries = await new PluginCatalog(settings.Current.PluginMirror).FetchAsync();
            return (PluginIndexCache.FromEntries(entries), tampered ? "插件信任表被篡改，已重建插件信任表" : null);
        }
        catch (PluginFeedException exception)
        {
            RadioLog.Warn($"拉不到插件清单，这次不加载任何插件：{exception.Message}");
            return (cached, tampered ? "插件信任表被篡改，重建失败，本次不加载扩展" : null);
        }
    }

    /// <summary>
    /// 换配色：只替换合并字典里的第 0 项，控件模板一个都不用动。
    /// 设置里写了不认识的方案名就退回默认，不让一个坏字符串把界面弄成黑白。
    /// </summary>
    /// <summary>当前是不是浅色主题，窗口初始化标题栏时要看它。</summary>
    public static bool IsLightTheme { get; private set; }

    /// <summary>当前生效主题的色盘快照，供桌面组件插件同步明暗与配色。</summary>
    public static DimensionalRadio.Plugins.ThemePalette? CurrentThemePalette { get; private set; }

    /// <summary>当前样式包声明的左侧导航自定义图标（键为 NavEntry.Key，值为本地图片路径）。</summary>
    public static IReadOnlyDictionary<string, string> CurrentThemeIcons { get; private set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>切换内置配色或样式包后广播，用于刷新左侧自定义图标与全部桌面组件。</summary>
    public static event Action? ThemeChanged;

    /// <summary>
    /// 统一安全加载样式包图片：先零解码校验体积与像素分辨率上限，再按长边封顶等比解码，
    /// 避免极端长宽比图或超高像素“图片炸弹”吃爆内存。
    /// </summary>
    internal static ImageSource? LoadSafeThemeBitmap(
        string? path,
        int maxDecodeSide,
        int maxSourceDimension,
        long maxFileBytes)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        try
        {
            var size = new FileInfo(path).Length;
            if (size > maxFileBytes)
            {
                RadioLog.Warn($"样式包图片体积超限（{size} 字节），已跳过：{path}");
                return null;
            }

            if (!ThemePackageStore.TryReadImageDimensions(path, out var width, out var height) ||
                width <= 0 || height <= 0 || width > maxSourceDimension || height > maxSourceDimension)
            {
                RadioLog.Warn($"样式包图片分辨率超限或文件头无效（{width}×{height}），已跳过：{path}");
                return null;
            }

            var sourceContext = WpfColorManagement.Enabled
                ? WpfColorManagement.TryReadSourceColorContext(path)
                : null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width >= height)
                bmp.DecodePixelWidth = Math.Min(width, maxDecodeSide);
            else
                bmp.DecodePixelHeight = Math.Min(height, maxDecodeSide);
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return WpfColorManagement.Apply(bmp, sourceContext);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"样式包图片加载失败：{path}", exception);
            return null;
        }
    }

    public static void ApplyPalette(string scheme)
    {
        try
        {
            var palette = PaletteCatalog.Build(scheme);

            // 浅色还是深色看背景亮度，不认名字 —— 以后 JSON 里多一套浅色也能自己判断。
            IsLightTheme = palette["BgBrush"] is SolidColorBrush background &&
                           background.Color.R + background.Color.G + background.Color.B > 380;

            ApplyCoverAccentIfEnabled(palette);
            SetPalette(palette);
            UpdateThemeSnapshot(palette, null);

            // 窗口已经起来了就顺手把标题栏和背景也刷一遍。
            if (Current.MainWindow is MainWindow window)
            {
                window.ApplyTitleBarTheme(!IsLightTheme);
                window.ApplyBackdrop(null);
            }

            ThemeChanged?.Invoke();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"配色「{scheme}」加载失败，保持当前配色", exception);

            // 启动时一套都没加载成功，界面会没有颜色可用，先拿默认那套顶住。
            if (_paletteSlot is null)
            {
                var fallback = PaletteCatalog.Build(PaletteCatalog.All[0]);
                SetPalette(fallback);
                UpdateThemeSnapshot(fallback, null);
            }
        }
    }

    private static void ApplyCoverAccentIfEnabled(ResourceDictionary palette)
    {
        // 封面主色优先；没开封面跟随或没有封面时，用网页壁纸自己的主题色。
        var accentHex = !string.IsNullOrWhiteSpace(_coverAccentHex) ? _coverAccentHex : _wallpaperAccentHex;
        if (string.IsNullOrWhiteSpace(accentHex)) return;
        if (ColorConverter.ConvertFromString(accentHex) is not Color accent) return;

        palette["AccentBrush"] = new SolidColorBrush(accent);
        palette["AccentSoftBrush"] = new SolidColorBrush(Color.FromArgb(0x2A, accent.R, accent.G, accent.B));

        // 按封面强调色感知亮度自动挑深字或白字，确保主按钮和选中胶囊文字始终清晰可读。
        var luminance = 0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B;
        palette["OnAccentBrush"] = new SolidColorBrush(
            luminance > 158 ? Color.FromRgb(0x10, 0x11, 0x16) : Colors.White);
    }

    private static void UpdateThemeSnapshot(ResourceDictionary palette, IReadOnlyDictionary<string, string>? icons)
    {
        static string HexOf(ResourceDictionary dict, string key, string fallback)
        {
            if (dict[key] is SolidColorBrush brush)
                return $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
            return fallback;
        }

        CurrentThemePalette = new DimensionalRadio.Plugins.ThemePalette(
            IsLightTheme,
            HexOf(palette, "BgBrush", "#101116"),
            HexOf(palette, "PanelBrush", "#191B23"),
            HexOf(palette, "PanelAltBrush", "#222530"),
            HexOf(palette, "TextBrush", "#F1F1F5"),
            HexOf(palette, "MutedBrush", "#9295A3"),
            HexOf(palette, "AccentBrush", "#8B9CF6"),
            HexOf(palette, "BorderBrush", "#2D303C"));

        CurrentThemeIcons = icons ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 配色字典固定插在第 0 位：Theme.xaml 里的 DynamicResource 都在它后面，
    /// 换主题时只替换这一项，控件模板一个都不用重载。
    /// </summary>
    private static void SetPalette(ResourceDictionary palette)
    {
        var dictionaries = Current.Resources.MergedDictionaries;

        if (_paletteSlot is not null && dictionaries.Contains(_paletteSlot))
            dictionaries[dictionaries.IndexOf(_paletteSlot)] = palette;
        else
            dictionaries.Insert(0, palette);

        _paletteSlot = palette;
    }

    /// <summary>收到"再来一份"的广播，把主窗口从托盘或者最小化里叫出来。</summary>
    private IntPtr OnActivateMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != ActivateMessage) return IntPtr.Zero;

        handled = true;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (MainWindow is not { } window) return;

            window.Show();

            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;

            window.Activate();

            // 前台窗口有系统限制，借一下 Topmost 再放下，基本都能到最前面。
            window.Topmost = true;
            window.Topmost = false;

            // 若是用户双击作品包、演出包或网页壁纸包唤起的，把待打开路径接过来弹出确认窗。
            var pendingPack = ConsumePendingPackHandoff();
            if (!string.IsNullOrWhiteSpace(pendingPack) && window.DataContext is MainViewModel vm)
                _ = OpenImportedPackageAsync(vm, pendingPack);
        }));

        return IntPtr.Zero;
    }

    private static string PendingPackHandoffPath => Path.Combine(AppPaths.Root, "pending-open-pack.txt");

    private static async Task OpenImportedPackageAsync(MainViewModel vm, string path)
    {
        try
        {
            var owner = Current.MainWindow;
            if (PackageImportConfirm.IsWebPack(path))
                await PackageImportConfirm.ImportConfirmedWebAsync(owner, path);
            else if (PackageImportConfirm.IsShowPack(path))
                PackageImportConfirm.ImportConfirmedShow(owner, path);
            else
                await vm.Library.ImportDroppedPackFileAsync(path);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"打开资源包失败：{path}", exception);
            ConfirmWindow.Alert(Current.MainWindow, "导入失败", exception.Message);
        }
    }

    private static string? ExtractPackArgument(string[] args)
    {
        foreach (var arg in args)
        {
            var trimmed = arg.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            if ((trimmed.EndsWith(WorkPackService.FullExtension, StringComparison.OrdinalIgnoreCase) ||
                 trimmed.EndsWith(WorkPackService.LightExtension, StringComparison.OrdinalIgnoreCase) ||
                 trimmed.EndsWith(ShowPresetTransfer.FileExtension, StringComparison.OrdinalIgnoreCase) ||
                 trimmed.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(trimmed))
            {
                return trimmed;
            }
        }
        return null;
    }

    private static void WritePendingPackHandoff(string filePath)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(PendingPackHandoffPath, filePath);
        }
        catch
        {
        }
    }

    private static string? ConsumePendingPackHandoff()
    {
        try
        {
            if (!File.Exists(PendingPackHandoffPath)) return null;
            var path = File.ReadAllText(PendingPackHandoffPath).Trim();
            File.Delete(PendingPackHandoffPath);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>在 HKCU\Software\Classes 注册 .drpack 关联与图标，无需管理员权限。</summary>
    private static void EnsureDrPackFileAssociation() =>
        EnsurePackFileAssociation(WorkPackService.FullExtension, "DimensionalRadio.WorkPack", "次元电台作品包");

    private static void EnsurePackFileAssociation(string extension, string progId, string displayName)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            var desiredCommand = $"\"{exePath}\" \"%1\"";

            using var existingCmd = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{progId}\shell\open\command");
            var currentCommand = existingCmd?.GetValue(null) as string;
            if (string.Equals(currentCommand, desiredCommand, StringComparison.OrdinalIgnoreCase))
                return;

            using (var extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{extension}"))
            {
                extKey.SetValue(null, progId);
            }
            using (var progKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
            {
                progKey.SetValue(null, displayName);
                using var iconKey = progKey.CreateSubKey("DefaultIcon");
                iconKey.SetValue(null, $"\"{exePath}\",0");
                using var cmdKey = progKey.CreateSubKey(@"shell\open\command");
                cmdKey.SetValue(null, desiredCommand);
            }

            SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
        }
        catch (Exception ex)
        {
            RadioLog.Info($"注册 {extension} 文件关联跳过：{ex.Message}");
        }
    }

    /// <summary>在 HKCU\Software\Classes 注册 .drvid 的缩略图提供程序、胶片边框与右下角图标角标，无需管理员权限。</summary>
    private static void EnsureDrVidThumbnailAssociation()
    {
        const string thumbProviderClsid = "{6F9A3C7E-4D1B-4E2A-9B8D-7C1E5F2A3B4C}";
        const string thumbHandlerIid = "{e357fccd-a995-4576-b01f-234630154e96}";
        const string progId = "DimensionalRadio.EncryptedVideo";
        const string thumbDllName = "DimensionalRadio.ShellThumbnail.comhost.dll";

        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            var exeDir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(exeDir)) return;

            var iconValue = $"\"{exePath}\",0";
            var thumbDllPath = Path.Combine(exeDir, "shell-thumbnail", thumbDllName);
            var hasThumbDll = File.Exists(thumbDllPath);
            var changed = false;

            using (var extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{DrVidPackager.FileExtension}"))
            {
                if (!string.Equals(extKey.GetValue("PerceivedType") as string, "video", StringComparison.OrdinalIgnoreCase))
                {
                    extKey.SetValue("PerceivedType", "video", RegistryValueKind.String);
                    changed = true;
                }
            }

            using (var progKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
            {
                if (progKey.GetValue("Treatment") is not int treatment || treatment != 3)
                {
                    progKey.SetValue("Treatment", 3, RegistryValueKind.DWord);
                    changed = true;
                }

                if (!string.Equals(progKey.GetValue("TypeOverlay") as string, iconValue, StringComparison.OrdinalIgnoreCase))
                {
                    progKey.SetValue("TypeOverlay", iconValue, RegistryValueKind.String);
                    changed = true;
                }
            }

            if (hasThumbDll)
            {
                using (var shellExKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{DrVidPackager.FileExtension}\ShellEx\{thumbHandlerIid}"))
                {
                    if (!string.Equals(shellExKey.GetValue(null) as string, thumbProviderClsid, StringComparison.OrdinalIgnoreCase))
                    {
                        shellExKey.SetValue(null, thumbProviderClsid, RegistryValueKind.String);
                        changed = true;
                    }
                }

                using (var clsidKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\CLSID\{thumbProviderClsid}"))
                {
                    const string desc = "DimensionalRadio .drvid Thumbnail Provider";
                    if (!string.Equals(clsidKey.GetValue(null) as string, desc, StringComparison.Ordinal))
                    {
                        clsidKey.SetValue(null, desc, RegistryValueKind.String);
                        changed = true;
                    }

                    using var inprocKey = clsidKey.CreateSubKey("InprocServer32");
                    if (!string.Equals(inprocKey.GetValue(null) as string, thumbDllPath, StringComparison.OrdinalIgnoreCase))
                    {
                        inprocKey.SetValue(null, thumbDllPath, RegistryValueKind.String);
                        changed = true;
                    }
                    if (!string.Equals(inprocKey.GetValue("ThreadingModel") as string, "Apartment", StringComparison.OrdinalIgnoreCase))
                    {
                        inprocKey.SetValue("ThreadingModel", "Apartment", RegistryValueKind.String);
                        changed = true;
                    }
                }
            }

            if (changed)
                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
        }
        catch (Exception ex)
        {
            RadioLog.Info($"注册 .drvid 缩略图扩展跳过：{ex.Message}");
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        RadioLog.Error("未处理的界面异常", e.Exception);
        RadioLog.Info($"未处理异常堆栈：{e.Exception}");
        // 界面异常通常可恢复，不在这里同步写全量 minidump，以免挂起进程冻结界面与壁纸。
        CrashDumpWriter.WriteTextSummary(e.Exception, "界面未处理异常");

        // 插件窗口自己弹的事件处理抛出来也能顺着调用栈找到是哪个插件。
        var autoDisabled = Host?.TryReportExceptionFromStackTrace(e.Exception, "界面异常") == true;

        if (_settings is not null)
        {
            var appVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            UmamiTelemetry.TrackError(_settings, appVersion, e.Exception);
        }

        // 已经弹出「扩展已停用」并说明已上报，就别再叠一个通用报错框。
        if (!autoDisabled)
        {
            MessageBox.Show($"出错了：{e.Exception.Message}\n\n详情在日志里：{AppPaths.LogDirectory}",
                "次元电台", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 界面异常不拖着整个进程崩掉，用户还能继续用别的页面。
        e.Handled = true;
    }

    private void OnHotkeyTriggered(string actionId)
    {
        switch (actionId)
        {
            case GlobalHotkeyManager.ActionTogglePanels:
                Host?.ToggleAllPanelsHidden();
                break;

            case GlobalHotkeyManager.ActionToggleLock:
                if (Host is { } host)
                {
                    var snapshots = host.PanelWindowSnapshots();
                    if (snapshots.Count > 0)
                    {
                        var allLocked = snapshots.All(s => s.Locked);
                        host.SetAllPanelsLocked(!allLocked);
                    }
                }
                break;

            case GlobalHotkeyManager.ActionToggleWallpaper:
                _runtime?.ToggleWallpaperPaused();
                break;

            case GlobalHotkeyManager.ActionStopWallpaper:
                if (_runtime is not null) _ = _runtime.ExitWallpaperAsync();
                break;

            case GlobalHotkeyManager.ActionToggleWallpaperAudio:
                if (_runtime is not null)
                {
                    var updated = _runtime.Settings.Clone();
                    updated.WallpaperAudioEnabled = !updated.WallpaperAudioEnabled;
                    _runtime.UpdateSettings(updated);
                }
                break;

            case GlobalHotkeyManager.ActionToggleShow:
                if (MainWindow?.DataContext is MainViewModel showVm)
                    showVm.Show.Enabled = !showVm.Show.Enabled;
                break;

            case GlobalHotkeyManager.ActionToggleDesktopLyrics:
                if (_runtime is not null)
                {
                    var updated = _runtime.Settings.Clone();
                    updated.DesktopLyrics = !updated.DesktopLyrics;
                    _runtime.UpdateSettings(updated);
                }
                break;

            case GlobalHotkeyManager.ActionToggleWindow:
                if (MainWindow is MainWindow main)
                {
                    if (main.IsVisible && main.WindowState != WindowState.Minimized)
                        main.HideToTray();
                    else
                        main.ShowFromTray();
                }
                break;
        }
    }

    private void RestartCurrentProcess()
    {
        // 先释放单实例互斥体，再拉起新进程，避免新进程撞锁直接退出。
        try
        {
            _instanceLock?.ReleaseMutex();
        }
        catch
        {
        }

        _instanceLock?.Dispose();
        _instanceLock = null;

        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory
            });
        }

        Shutdown();
    }

    private void OnSystemSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
            _runtime?.SetLightingSessionLocked(true);
        else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
            _runtime?.SetLightingSessionLocked(false);
    }

    private void OnSystemPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            _runtime?.SetLightingPowerSuspended(true);
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            _runtime?.SetLightingPowerSuspended(false);
    }

    /// <summary>拔插屏、改分辨率、改刷新率时系统会连续发好几次事件，等一秒半稳定后只重建一次壁纸后端。</summary>
    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _displayChangeDebounce, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        var token = cancellation.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, token);
                if (token.IsCancellationRequested || _runtime is null) return;
                await _runtime.HandleDisplayChangedAsync();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                RadioLog.Warn("响应显示配置变化失败", exception);
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        var displayDebounce = Interlocked.Exchange(ref _displayChangeDebounce, null);
        displayDebounce?.Cancel();
        displayDebounce?.Dispose();
        if (_sessionStarted) CrashSession.EndCleanly();
        _gpuGuard?.Dispose();
        _hotkeys?.Dispose();
        Hotkeys = null;
        Host?.Dispose();
        Host = null;
        _tray?.Dispose();
        Tray = null;
        _runtime?.Dispose();
        Runtime = null;
        base.OnExit(e);
    }
}
