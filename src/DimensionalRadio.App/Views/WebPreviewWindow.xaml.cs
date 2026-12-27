using System.Drawing;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;
using Microsoft.Web.WebView2.Core;

namespace DimensionalRadio.App.Views;

/// <summary>基于内置 WebView2 的网页壁纸实时预览窗（支持本地路径与在线 .drweb 异步拉取秒开）。</summary>
public partial class WebPreviewWindow : Window
{
    private const string VirtualHost = "dradio.local";
    private const string OriginPrefix = "https://dradio.local/";

    private readonly RadioRuntime _runtime;
    private readonly CancellationTokenSource _resolveCts = new();
    private readonly Func<CancellationToken, Task<(string WebPath, string? CleanupDir)?>>? _webResolver;

    private string _resourcePath;
    private string? _cleanupDirectory;
    private CoreWebView2Controller? _controller;
    private IntPtr _hostHandle;
    private bool _initStarted;
    private bool _closed;

    public WebPreviewWindow(string webPath, RadioRuntime runtime, string? title = null, string? cleanupDirectory = null)
        : this(webPath, runtime, title, cleanupDirectory, webResolver: null)
    {
    }

    /// <summary>异步准备模式：窗口秒开并展示加载提示，后台拉取解压完成后自动渲染，关窗即取消并清理临时目录。</summary>
    public WebPreviewWindow(
        Func<CancellationToken, Task<(string WebPath, string? CleanupDir)?>> webResolver,
        RadioRuntime runtime,
        string title)
        : this(string.Empty, runtime, title, cleanupDirectory: null, webResolver)
    {
    }

    private WebPreviewWindow(
        string webPath,
        RadioRuntime runtime,
        string? title,
        string? cleanupDirectory,
        Func<CancellationToken, Task<(string WebPath, string? CleanupDir)?>>? webResolver)
    {
        _resourcePath = webPath;
        _runtime = runtime;
        _cleanupDirectory = cleanupDirectory;
        _webResolver = webResolver;
        InitializeComponent();

        var project = !string.IsNullOrWhiteSpace(webPath) ? WeWebProject.TryLoad(webPath) : null;
        var displayTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : !string.IsNullOrWhiteSpace(project?.Title)
                ? project.Title
                : Path.GetFileName(webPath);
        TitleText.Text = displayTitle;
        TitleText.ToolTip = displayTitle;
        Title = $"网页壁纸预览 - {displayTitle}";

        if (_webResolver is not null)
        {
            OverlayHint.Text = "正在准备网页壁纸…";
            Loaded += async (_, _) => await ResolveWebAsync();
        }

        WebHost.HandleCreated += handle =>
        {
            _hostHandle = handle;
            TryStartInitialize();
        };
        WebHost.SizeChanged += (_, _) => UpdateControllerBounds();
        Closed += OnClosed;
    }

    private async Task ResolveWebAsync()
    {
        if (_webResolver is null || _closed) return;
        try
        {
            var resolved = await _webResolver(_resolveCts.Token);
            if (_closed || _resolveCts.IsCancellationRequested)
            {
                CleanupDir(resolved?.CleanupDir);
                return;
            }
            if (resolved is null || string.IsNullOrWhiteSpace(resolved.Value.WebPath))
            {
                OverlayHint.Text = "未能获取网页壁纸内容";
                return;
            }

            _resourcePath = resolved.Value.WebPath;
            _cleanupDirectory = resolved.Value.CleanupDir;
            TryStartInitialize();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                RadioLog.Warn($"在线网页壁纸预览失败：{TitleText.Text}", ex);
                OverlayHint.Text = $"网页预览失败：{ex.Message}";
            }
        }
    }

    private void TryStartInitialize()
    {
        if (_closed || _initStarted || _hostHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(_resourcePath)) return;
        _initStarted = true;
        _ = InitializeWebViewAsync(_hostHandle);
    }

    private async Task InitializeWebViewAsync(IntPtr handle)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()))
            {
                OverlayHint.Text = "未检测到 WebView2 运行时，无法预览网页壁纸";
                return;
            }
        }
        catch
        {
            OverlayHint.Text = "未检测到 WebView2 运行时，无法预览网页壁纸";
            return;
        }

        try
        {
            var project = WeWebProject.TryLoad(_resourcePath);
            string rootDirectory;
            string entryRelativePath;
            if (project is not null)
            {
                rootDirectory = project.RootDirectory;
                entryRelativePath = project.EntryRelativePath;
            }
            else if (File.Exists(_resourcePath))
            {
                rootDirectory = Path.GetDirectoryName(Path.GetFullPath(_resourcePath)) ?? AppPaths.Root;
                entryRelativePath = Path.GetFileName(_resourcePath);
            }
            else
            {
                OverlayHint.Text = "找不到网页壁纸文件";
                return;
            }

            var userDataDir = Path.Combine(AppPaths.Root, "webview2-preview");
            Directory.CreateDirectory(userDataDir);
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--disable-background-timer-throttling --autoplay-policy=no-user-gesture-required " +
                    "--disable-features=msWebOOUI,msPdfOOUI,msSmartScreenProtection"
            };
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, options);
            if (_closed) return;

            var controller = await env.CreateCoreWebView2ControllerAsync(handle);
            if (_closed)
            {
                try { controller.Close(); } catch { }
                return;
            }

            _controller = controller;
            controller.DefaultBackgroundColor = System.Drawing.Color.Black;
            UpdateControllerBounds();
            controller.IsVisible = true;

            var core = controller.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;

            core.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith(OriginPrefix, StringComparison.OrdinalIgnoreCase))
                    args.Cancel = true;
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, args) => args.Cancel = true;

            Directory.CreateDirectory(AppPaths.WebAssetDirectory);
            core.SetVirtualHostNameToFolderMapping(VirtualHost, rootDirectory, CoreWebView2HostResourceAccessKind.DenyCors);
            core.SetVirtualHostNameToFolderMapping(WebAssetStore.AssetsHost, AppPaths.WebAssetDirectory, CoreWebView2HostResourceAccessKind.Allow);

            var initialProperties = project is not null
                ? _runtime.BuildEffectiveWallpaperProperties(_resourcePath, project)
                : new JsonObject();
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                DradioBridgeScript.Build(initialProperties, lightingEnabled: false, project));
            if (project is not null)
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    WeShimScript.Build(project, initialProperties, initiallyPaused: false, lightingEnabled: false));
            }

            core.NavigationCompleted += (_, args) =>
            {
                if (_closed) return;
                OverlayHint.Text = args.IsSuccess ? string.Empty : "网页壁纸加载失败";
            };

            core.Navigate(BuildEntryUrl(entryRelativePath));
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                RadioLog.Warn($"网页壁纸预览启动失败：{_resourcePath}", ex);
                OverlayHint.Text = $"网页预览启动失败：{ex.Message}";
            }
        }
    }

    private void UpdateControllerBounds()
    {
        if (_controller is null || _closed) return;
        var dpi = VisualTreeHelper.GetDpi(WebHost);
        var sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var w = Math.Max(1, (int)Math.Round(WebHost.ActualWidth * sx));
        var h = Math.Max(1, (int)Math.Round(WebHost.ActualHeight * sy));
        _controller.Bounds = new Rectangle(0, 0, w, h);
    }

    private static string BuildEntryUrl(string relativePath)
    {
        var segments = relativePath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        return OriginPrefix + string.Join('/', segments);
    }

    private static void CleanupDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            var full = Path.GetFullPath(dir);
            var tempRoot = Path.GetFullPath(Path.GetTempPath());
            var appRoot = Path.GetFullPath(AppPaths.Root);
            if (!AppPaths.IsInside(tempRoot, full) && !AppPaths.IsInside(appRoot, full))
            {
                RadioLog.Warn($"[网页预览安全] 拒绝清理非受控目录：{full}");
                return;
            }
            if (Directory.Exists(full))
                Directory.Delete(full, recursive: true);
        }
        catch { }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        try { _resolveCts.Cancel(); } catch { }
        _resolveCts.Dispose();

        var controller = _controller;
        _controller = null;
        if (controller is not null)
        {
            try { controller.Close(); } catch { }
        }

        CleanupDir(_cleanupDirectory);
    }
}
