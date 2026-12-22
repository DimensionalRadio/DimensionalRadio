using Microsoft.Web.WebView2.Core;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>整个进程共用一份 WebView2 环境和用户数据目录，每块屏只建自己的控制器。</summary>
internal static class WebViewEnvironment
{
    private static readonly object Gate = new();
    private static Task<CoreWebView2Environment>? _environment;
    private static volatile bool _iccColorManagement = true;

    internal static void ConfigureColorManagement(bool enabled) => _iccColorManagement = enabled;

    public static bool IsRuntimeAvailable()
    {
        try
        {
            return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch
        {
            return false;
        }
    }

    public static async Task<CoreWebView2Environment> GetAsync()
    {
        Task<CoreWebView2Environment> task;
        lock (Gate)
        {
            task = _environment ??= CreateAsync();
        }

        try
        {
            return await task;
        }
        catch
        {
            lock (Gate)
            {
                if (ReferenceEquals(_environment, task)) _environment = null;
            }
            throw;
        }
    }

    private static async Task<CoreWebView2Environment> CreateAsync()
    {
        _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
        var args =
            "--disable-background-timer-throttling --disable-backgrounding-occluded-windows " +
            "--disable-renderer-backgrounding --autoplay-policy=no-user-gesture-required " +
            "--disable-features=msWebOOUI,msPdfOOUI,msSmartScreenProtection";
        if (!_iccColorManagement)
            args += " --force-color-profile=srgb";

        var options = new CoreWebView2EnvironmentOptions
        {
            // 壁纸在桌面后面，窗口被判定遮挡时 Chromium 默认会降频；关掉这些节流并允许自动播放网页音频/视频。
            AdditionalBrowserArguments = args
        };
        Directory.CreateDirectory(AppPaths.WebViewDirectory);
        return await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDirectory, options);
    }
}