namespace DimensionalRadio.Core;

/// <summary>
/// 程序运行时数据的位置。不写进安装目录，避免 Program Files 只读的问题。
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// 数据根目录。默认在本地应用数据下；跑测试时用环境变量指到临时目录，免得污染真实日志。
    /// </summary>
    public static string Root { get; } = ResolveRoot();

    public const string DataVersionFileName = "data-version.txt";

    public static string DataVersionPath => Path.Combine(Root, DataVersionFileName);
    public static string DatabasePath => Path.Combine(Root, "radio.db");
    public static string SettingsPath => Path.Combine(Root, "settings.json");
    public static string LogDirectory => Path.Combine(Root, "logs");
    public static string PluginDirectory => Path.Combine(Root, "plugins");

    /// <summary>插件数据目录；给每个插件分一个以 id 命名的子目录，别都堆在根上。</summary>
    public static string PluginDataDirectory => Path.Combine(Root, "plugins-data");

    public static string PluginDataDirectoryFor(string pluginId) =>
        Path.Combine(PluginDataDirectory, SanitizeName(pluginId, "plugin"));

    /// <summary>网页壁纸的 WebView2 独立用户数据目录，不碰系统里其他 WebView2 的缓存。</summary>
    public static string WebViewDirectory => Path.Combine(Root, "webview2");

    /// <summary>本地崩溃转储和对应的文字摘要。</summary>
    public static string CrashDirectory => Path.Combine(Root, "dumps");

    /// <summary>一键导出的诊断包存放目录。</summary>
    public static string DiagnosticsDirectory => Path.Combine(Root, "diagnostics");

    /// <summary>运行中标记：正常退出会删掉，下次启动还在就说明上次没好好收尾。</summary>
    public static string SessionMarkerPath => Path.Combine(Root, "session.lock");

    /// <summary>卸载时删不掉的文件记在这里，下次启动（插件还没加载）时补删。</summary>
    public static string PendingDeletePath => Path.Combine(Root, "pending-delete.txt");
    public static string ThemeDirectory => Path.Combine(Root, "themes");

    /// <summary>视频场景的预览帧，一个场景一张，抓到就存着复用。</summary>
    public static string ThumbnailDirectory => Path.Combine(Root, "thumbs");

    /// <summary>演出编辑器导入的图片和 GIF，复制一份放这里，原文件挪走也不影响。</summary>
    public static string ShowAssetDirectory => Path.Combine(Root, "show-assets");

    /// <summary>网页壁纸通过文件选择口子导入的背景图片与视频。</summary>
    public static string WebAssetDirectory => Path.Combine(Root, "web-assets");

    /// <summary>从 .drweb 导入的网页壁纸解压托管目录。</summary>
    public static string WebWallpapersDirectory => Path.Combine(Root, "web-wallpapers");

    /// <summary>
    /// 把外来的标识符变成安全的文件/目录名。
    /// 清单里的 id、压缩包里的条目都可能是任意字符串，只留字母数字和 - _ .，
    /// 别的一律丢掉。首尾的点也去掉 —— 单个 ".." 拼出来就是父目录。
    /// </summary>
    public static string SanitizeName(string value, string fallback)
    {
        var safe = new string(value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray()).Trim('.');
        return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
    }

    /// <summary>
    /// target 是不是真在 root 里面。
    /// 只比字符串前缀会漏：plugins\bilibili-evil 也以 plugins 开头，但它不在 plugins 里。
    /// </summary>
    public static bool IsInside(string root, string target)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(target));

        return !Path.IsPathRooted(relative)
            && !relative.StartsWith("..", StringComparison.Ordinal)
            && relative != ".";
    }

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(ThumbnailDirectory);
        Directory.CreateDirectory(ShowAssetDirectory);
        Directory.CreateDirectory(WebAssetDirectory);
        Directory.CreateDirectory(WebWallpapersDirectory);
        Directory.CreateDirectory(CrashDirectory);
        Directory.CreateDirectory(WebViewDirectory);
    }

    private static string ResolveRoot()
    {
        var custom = Environment.GetEnvironmentVariable("DIMENSIONAL_RADIO_HOME");
        return string.IsNullOrWhiteSpace(custom)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DimensionalRadio")
            : custom;
    }
}
