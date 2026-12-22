using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Telemetry;

/// <summary>一次 GPU 过载保护现场的诊断快照；只带统计需要的字段，不带本地路径。</summary>
public sealed record GpuOverloadReport
{
    public required string AppVersion { get; init; }
    public double ProcessGpuPercent { get; init; }
    public double SystemGpuPercent { get; init; }
    public double CpuPercent { get; init; }
    public double RamPercent { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public int Occurrences24h { get; init; }
    public string WallpaperName { get; init; } = string.Empty;
    public string WallpaperWork { get; init; } = string.Empty;
    public string VideoResolution { get; init; } = string.Empty;
    public double VideoFps { get; init; }
    public string VideoCodec { get; init; } = string.Empty;
    public string VideoPixelFormat { get; init; } = string.Empty;
    public string VideoHwdec { get; init; } = string.Empty;
    public double VideoBitrateMbps { get; init; }
    public string VideoQuality { get; init; } = string.Empty;
    public string ShowName { get; init; } = string.Empty;
}

/// <summary>插件在时间窗内反复抛异常、被自动停用时上报的事件数据。</summary>
public sealed record PluginCrashReport
{
    public required string AppVersion { get; init; }
    public required string PluginId { get; init; }
    public string PluginName { get; init; } = string.Empty;
    public string PluginVersion { get; init; } = string.Empty;
    public string Operation { get; init; } = string.Empty;
    public int Crashes { get; init; }
    public int WindowMinutes { get; init; }
    public string ErrorType { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
}

/// <summary>网页壁纸引擎异常诊断快照（初始化失败、加载失败、渲染进程崩溃或脚本未捕获错误）。</summary>
public sealed record WebWallpaperErrorReport
{
    public required string AppVersion { get; init; }
    public required string Stage { get; init; }
    public string ErrorType { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string WebViewVersion { get; init; } = string.Empty;
}

/// <summary>
/// 极简匿名使用统计（Umami Cloud /api/send）：
/// - 使用本地随机生成的统一匿名 ID（payload.id），支持跨天/跨网络准确去重并将启动与崩溃关联；
/// - 零第三方 SDK、完全异步、超时或断网静默忽略，绝不阻塞启动；
/// - url 设为 /v/{版本号}，在 Umami 首页「页面」栏直接查看各版本分布。
/// </summary>
public static partial class UmamiTelemetry
{
    private const string Endpoint = "https://cloud.umami.is/api/send";
    private const string WebsiteId = "74e4c996-e782-49b7-b018-664fbe78d359";
    private const string Hostname = "dimensionalradio.app";

    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, long> WebErrorCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private const long WebErrorThrottleMs = 60_000;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        // Umami 要求标准浏览器 User-Agent，否则会被判定为爬虫静默丢弃。
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    /// <summary>确保本地已生成统一匿名随机 ID（不绑定硬件或账号，清空数据目录即重置）。</summary>
    public static string EnsureClientId(SettingsStore store)
    {
        if (!string.IsNullOrWhiteSpace(store.Current.AnonymousClientId))
            return store.Current.AnonymousClientId;

        var id = Guid.NewGuid().ToString("N");
        store.Current.AnonymousClientId = id;
        store.Save(store.Current);
        return id;
    }

    /// <summary>异步上报一次匿名启动记录；用户关闭统计时直接返回，不产生任何网络请求。</summary>
    public static void TrackAppStarted(SettingsStore store, string appVersion, string screenResolution)
    {
        if (!store.Current.TelemetryEnabled) return;

        var id = EnsureClientId(store);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{appVersion}",
                title = $"DimensionalRadio v{appVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                screen = screenResolution,
                referrer = "",
                id
            }
        };

        SendAsync(payload);
    }

    /// <summary>异步上报一次脱敏后的未处理异常摘要（同一匿名 ID，便于在事件栏排查高频崩溃）。</summary>
    public static void TrackError(SettingsStore store, string appVersion, Exception exception)
    {
        if (!store.Current.TelemetryEnabled) return;

        var id = EnsureClientId(store);
        var sanitized = SanitizeMessage(exception.Message);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{appVersion}",
                title = $"DimensionalRadio v{appVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                referrer = "",
                id,
                name = "app_error",
                data = new
                {
                    version = appVersion,
                    os = Environment.OSVersion.Version.ToString(),
                    type = exception.GetType().Name,
                    source = exception.Source ?? string.Empty,
                    message = sanitized
                }
            }
        };

        SendAsync(payload);
    }

    /// <summary>上报网页壁纸引擎报错（同类错误 60 秒内最多一次），跟随 TelemetryEnabled 开关。</summary>
    public static void TrackWebWallpaperError(SettingsStore store, WebWallpaperErrorReport report)
    {
        if (!store.Current.TelemetryEnabled) return;

        var key = $"{report.Stage}:{report.ErrorType}";
        var now = Environment.TickCount64;
        if (WebErrorCooldowns.TryGetValue(key, out var last) && now - last < WebErrorThrottleMs)
            return;
        WebErrorCooldowns[key] = now;

        var id = EnsureClientId(store);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{report.AppVersion}",
                title = $"DimensionalRadio v{report.AppVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                referrer = "",
                id,
                name = "web_wallpaper_error",
                data = new
                {
                    version = report.AppVersion,
                    os = Environment.OSVersion.Version.ToString(),
                    webview = report.WebViewVersion,
                    stage = report.Stage,
                    type = report.ErrorType,
                    message = SanitizeMessage(report.ErrorMessage)
                }
            }
        };

        SendAsync(payload);
    }

    /// <summary>
    /// 上报一次 GPU 过载保护。和 app_error 一样走匿名事件；只在用户开着统计时发。
    /// 记录触发时正在放什么，便于判断是片源、画质增强还是演出叠层把显卡压满的。
    /// </summary>
    public static void TrackGpuOverload(SettingsStore store, GpuOverloadReport report)
    {
        if (!store.Current.TelemetryEnabled) return;

        var id = EnsureClientId(store);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{report.AppVersion}",
                title = $"DimensionalRadio v{report.AppVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                referrer = "",
                id,
                name = "gpu_overload",
                data = new
                {
                    version = report.AppVersion,
                    os = Environment.OSVersion.Version.ToString(),
                    process_gpu = Math.Round(report.ProcessGpuPercent, 1),
                    gpu = Math.Round(report.SystemGpuPercent, 1),
                    cpu = Math.Round(report.CpuPercent, 1),
                    ram = Math.Round(report.RamPercent, 1),
                    ram_used_gb = Math.Round(report.RamUsedGb, 1),
                    ram_total_gb = Math.Round(report.RamTotalGb, 1),
                    occurrences_24h = report.Occurrences24h,
                    wallpaper = SanitizeMessage(report.WallpaperName),
                    wallpaper_work = SanitizeMessage(report.WallpaperWork),
                    video_resolution = report.VideoResolution,
                    video_fps = Math.Round(report.VideoFps, 1),
                    video_codec = report.VideoCodec,
                    video_pixfmt = report.VideoPixelFormat,
                    video_hwdec = report.VideoHwdec,
                    video_bitrate_mbps = Math.Round(report.VideoBitrateMbps, 1),
                    video_quality = report.VideoQuality,
                    show = SanitizeMessage(report.ShowName)
                }
            }
        };

        SendAsync(payload);
        RadioLog.Info(
            $"[统计] GPU 过载事件：进程 {report.ProcessGpuPercent:0.#}% / 整机 GPU {report.SystemGpuPercent:0.#}% / " +
            $"CPU {report.CpuPercent:0.#}% / 内存 {report.RamPercent:0.#}%");
    }

    /// <summary>上报一次插件反复崩溃被自动停用；只在用户开着统计时发，异常消息先脱敏再带。</summary>
    public static void TrackPluginCrash(SettingsStore store, PluginCrashReport report)
    {
        if (!store.Current.TelemetryEnabled) return;

        var id = EnsureClientId(store);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{report.AppVersion}",
                title = $"DimensionalRadio v{report.AppVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                referrer = "",
                id,
                name = "plugin_crash",
                data = new
                {
                    version = report.AppVersion,
                    os = Environment.OSVersion.Version.ToString(),
                    plugin_id = report.PluginId,
                    plugin_name = SanitizeMessage(report.PluginName),
                    plugin_version = report.PluginVersion,
                    operation = SanitizeMessage(report.Operation),
                    crashes = report.Crashes,
                    window_minutes = report.WindowMinutes,
                    error_type = report.ErrorType,
                    message = SanitizeMessage(report.ErrorMessage)
                }
            }
        };

        SendAsync(payload);
        RadioLog.Info($"[统计] 插件重复崩溃：{report.PluginName}（{report.PluginId}）{report.Crashes} 次 / {report.WindowMinutes} 分钟");
    }

    private static void SendAsync(object body)
    {
        var json = JsonSerializer.Serialize(body);
        _ = Task.Run(async () =>
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await Http.PostAsync(Endpoint, content);
                if (!response.IsSuccessStatusCode)
                    RadioLog.Info($"[统计] Umami 上报未成功：HTTP {(int)response.StatusCode}");
            }
            catch
            {
                // 网络不可达或超时静默忽略，不影响主程序任何行为
            }
        });
    }

    /// <summary>剥离盘符路径、UNC 路径与用户名，并截断过长文本，避免异常消息泄露任何本地隐私。</summary>
    private static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var clean = message;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
            clean = clean.Replace(userProfile, "<user>", StringComparison.OrdinalIgnoreCase)
                         .Replace(userProfile.Replace('\\', '/'), "<user>", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(AppPaths.Root))
            clean = clean.Replace(AppPaths.Root, "<app>", StringComparison.OrdinalIgnoreCase)
                         .Replace(AppPaths.Root.Replace('\\', '/'), "<app>", StringComparison.OrdinalIgnoreCase);

        clean = WindowsPathRegex().Replace(clean, "<path>");
        clean = UncPathRegex().Replace(clean, "<path>");

        var userName = Environment.UserName;
        if (!string.IsNullOrEmpty(userName) && userName.Length >= 2)
            clean = clean.Replace(userName, "<user>", StringComparison.OrdinalIgnoreCase);

        clean = clean.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 160 ? clean[..160] + "…" : clean;
    }

    [GeneratedRegex(@"[A-Za-z]:[\\/][^\r\n""'<>|]+")]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"\\\\[^\s\\""'<>|]+\\[^\r\n""'<>|]+")]
    private static partial Regex UncPathRegex();
}
