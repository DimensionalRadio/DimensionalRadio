using System.Reflection;

[assembly: AssemblyMetadata("PluginFooter",
    "语录数据来源：一言 Hitokoto（v1.hitokoto.cn），内容版权归原作者与作品方所有\n本插件仅用于个人桌面展示，选择「自定义」时完全离线运行")]

namespace DimensionalRadio.Plugins.Hitokoto;

internal sealed record HitokotoConfig(
    string Category,
    TimeSpan? RefreshInterval,
    bool UseCardStyle,
    double FontSize,
    double MaxWidth,
    bool ShowSource,
    bool AutoInverse,
    bool AlwaysOnTop,
    bool PinToDesktop,
    bool Locked,
    bool ClickThrough);

/// <summary>
/// 桌面一言挂件插件：在桌面上展示精选动画/游戏/文学语录，
/// 支持定时换句、双击刷新、背景自动反色与离线兜底句库。
/// </summary>
public sealed class HitokotoPlugin : IDesktopPanelPlugin, ILockablePanelPlugin, ILegalNoticePlugin
{
    private IPluginContext? _context;
    private HitokotoWindow? _window;

    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public string Id => "hitokoto";

    public string Name => "桌面一言";

    public string Description => "桌面语录挂件，支持动画/游戏/诗词分类、自定义语录与一键收藏、自动换句及离线兜底";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    public string PrivacyPolicy =>
        """
        - **网络请求**：仅在选择在线分类时，向第三方公开接口一言 Hitokoto（`v1.hitokoto.cn`）请求随机语录；选择「自定义」分类时不发起任何网络请求。
        - **数据范围**：请求仅包含所选分类参数（如 `c=a`），不携带设备标识、播放记录或任何个人身份信息；对应请求受该第三方服务商的隐私政策约束。
        - **本地存储**：收藏与手动添加的自定义句子仅保存在本机 `%LOCALAPPDATA%\DimensionalRadio\plugins-data\hitokoto\custom-quotes.txt`，不会上传或同步至任何服务器。
        - **离线兜底**：断网或接口限流时自动切换为插件内置语录。
        """;

    public string TermsOfUse =>
        """
        - 本插件仅用于个人桌面欣赏与语录展示，不提供批量抓取、数据导出或再分发服务。
        - 在线语录内容来源于一言 Hitokoto（`v1.hitokoto.cn`）及对应投稿者，版权归原作者与作品方所有。
        """;

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用桌面一言", "", PluginSettingType.Flag, "false"),
        new("category", "句子分类", "", PluginSettingType.Choice, "二次元",
            ["二次元", "动画", "游戏", "文学诗词", "全部", "自定义"]),
        new("interval", "自动换句间隔", "", PluginSettingType.Choice, "15 分钟",
            ["5 分钟", "15 分钟", "30 分钟", "1 小时", "仅手动"]),
        new("style", "外观风格", "", PluginSettingType.Choice, "透明极简",
            ["透明极简", "毛玻璃卡片"]),
        new("font-size", "字体大小", "", PluginSettingType.Choice, "中",
            ["小", "中", "大"]),
        new("show-source", "显示出处", "", PluginSettingType.Flag, "true"),
        new("auto-inverse", "背景自动反色", "根据壁纸亮度自动切换深浅字色", PluginSettingType.Flag, "true"),
        new("pinToDesktop", "固定于桌面", "贴在桌面底层，不遮挡其他窗口", PluginSettingType.Flag, "false", Group: "位置与窗口"),
        new("always-on-top", "窗口置顶", "", PluginSettingType.Flag, "true", Group: "位置与窗口", ShowWhen: "pinToDesktop=false"),
        new("click-through", "点击穿透", "锁定时穿透空白区", PluginSettingType.Flag, "false", Group: "位置与窗口")
    ];

    public void Initialize(IPluginContext context) => _context = context;

    public void RefreshPanel()
    {
        var enabled = ReadBool("enabled");
        var config = ReadConfig();

        if (enabled && _window is null)
        {
            _window = new HitokotoWindow(config, WriteSetting, () => WriteSetting("enabled", "false"))
            {
                Title = Name
            };
            _window.Show();
        }
        else if (!enabled && _window is not null)
        {
            _window.Close();
            _window = null;
        }
        else if (enabled && _window is not null)
        {
            _window.ApplyConfig(config);
        }
    }

    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    private HitokotoConfig ReadConfig()
    {
        var size = Read("font-size");
        var (fontSize, maxWidth) = size switch
        {
            "小" => (14.0, 360.0),
            "大" => (20.0, 540.0),
            _ => (16.5, 440.0)
        };

        return new HitokotoConfig(
            Read("category", "二次元"),
            ParseInterval(Read("interval", "15 分钟")),
            Read("style") == "毛玻璃卡片",
            fontSize,
            maxWidth,
            ReadBool("show-source", true),
            ReadBool("auto-inverse", true),
            ReadBool("always-on-top", true),
            ReadBool("pinToDesktop"),
            ReadBool("locked"),
            ReadBool("click-through"));
    }

    private static TimeSpan? ParseInterval(string value) => value switch
    {
        "5 分钟" => TimeSpan.FromMinutes(5),
        "30 分钟" => TimeSpan.FromMinutes(30),
        "1 小时" => TimeSpan.FromHours(1),
        "仅手动" => null,
        _ => TimeSpan.FromMinutes(15)
    };

    private string Read(string key, string fallback = "")
    {
        var value = _context?.GetSetting(key);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private bool ReadBool(string key, bool fallback = false)
    {
        var value = _context?.GetSetting(key);
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return value is "true" or "True" or "1";
    }

    private void WriteSetting(string key, string value) => _context?.SetSetting(key, value);
}
