namespace DimensionalRadio.Plugins.Spectrum;

using System.Windows.Media;
using DimensionalRadio.Plugins.Shared;

/// <summary>
/// 桌面频谱插件。消费宿主统一采集的实时频谱数据，
/// 样式来自共享样式表（柱阵、镜像柱、像素柱、声波、光点、峰面，以及壁纸搬来的辉光柱、空心框、细线、残影、电弧、叠浪），
/// 样式参数都能在设置页调。视觉树照 AF Media Bar 移植。
/// </summary>
public sealed class SpectrumPlugin : IDesktopPanelPlugin, IShowPanelPlugin, ILockablePanelPlugin
{
    private IPluginContext? _context;
    private DesktopSpectrumWindow? _window;
    private bool _showHosted;

    /// <summary>窗口注册表：当前摆上桌面的频谱窗。收起时就是空数组，宿主全体锁定指令只发给在桌上的。</summary>
    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public string Id => "spectrum";

    public string Name => "桌面频谱";

    public string Description => "在桌面上摆一条实时频谱，抓系统正在放的声音，样式参数都能调";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用桌面频谱", "", PluginSettingType.Flag, "false"),
        new("style", "样式", "", PluginSettingType.Choice,
            SpectrumStyleCatalog.NameOf(SpectrumStyle.Area), SpectrumStyleCatalog.Names),
        new("bands", "柱数", "", PluginSettingType.Choice, "16",
            ["12", "16", "20", "24", "32"]),
        new("height", "高度", "", PluginSettingType.Choice, "40",
            ["24", "32", "40", "48", "56"]),
        new("color", "颜色", "", PluginSettingType.Choice, "默认",
            ["默认", "跟随系统强调色", "跟随封面主色", "跟随程序配色", "自定义"], "颜色与灵敏度"),
        new("colorHex", "自定义颜色", "", PluginSettingType.Color, "#FFFFFF", null, "颜色与灵敏度", null, "color=自定义"),
        new("sensitivity", "灵敏度", "百分比", PluginSettingType.Choice, "100",
            ["50", "80", "100", "150", "200", "300"], "颜色与灵敏度"),
        new("peaks", "显示峰值帽", "", PluginSettingType.Flag, "false", null, "颜色与灵敏度"),
        new("anchor", "初始位置", "手动拖动后以拖动位置为准", PluginSettingType.Choice, "底部居中",
            ["底部居中", "顶部居中"], "位置与窗口"),
        new("pinToDesktop", "固定于桌面", "贴在桌面底层，不遮挡其他窗口", PluginSettingType.Flag, "false", null, "位置与窗口"),
        new("immersive", "沉浸式铺底", "横跨屏幕底边或顶边镜像展开并向上渐隐", PluginSettingType.Flag, "false", null, "位置与窗口"),
        new("showFrame", "显示背景框", "", PluginSettingType.Flag, "true", null, "位置与窗口"),
        new("locked", "锁定位置", "", PluginSettingType.Flag, "false", null, "位置与窗口"),
        new("clickThrough", "点击穿透", "锁定且无背景框时穿透空白区", PluginSettingType.Flag, "false", null, "位置与窗口")
    ];

    public void Initialize(IPluginContext context) => _context = context;

    /// <summary>宿主在启动、重载、设置保存后调：按当前设置决定摆上桌面、收走还是重摆。</summary>
    /// <summary>为演出新建一份频谱内容；舞台只负责给位置和尺寸。</summary>
    public IShowPanel CreateShowPanel() => new EmbeddedSpectrumPanel(
        _context ?? throw new InvalidOperationException("插件尚未初始化"), ReadShowConfig, WriteSetting);

    /// <summary>演出用的频谱配置：样式听演出，颜色一直跟封面主色。</summary>
    internal SpectrumConfig ReadShowConfig(string style) => new(
        SpectrumRules.ParseStyle(style),
        48,
        ShowSpectrumHeight,
        SpectrumRules.DefaultSensitivityPercent,
        ReadCoverAccent() ?? ReadSystemAccent(),
        false,
        SpectrumAnchor.BottomCenter,
        true,
        false,
        false,
        true);

    private const double ShowSpectrumHeight = 96;

    /// <summary>演出里已经用了频谱，桌面窗口先收起；用户的启用设置原样保留。</summary>
    public bool ShowHosted
    {
        get => _showHosted;
        set
        {
            if (_showHosted == value) return;
            _showHosted = value;
            RefreshPanel();
        }
    }

    public void RefreshPanel()
    {
        var enabled = ReadBool("enabled") && !_showHosted;
        if (enabled && _window is null && _context is not null)
        {
            _window = new DesktopSpectrumWindow(_context, ReadConfig, WriteSetting)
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
        else if (enabled)
        {
            _window?.ApplyConfig(ReadConfig());
        }
    }

    /// <summary>宿主卸载、重载前收尾：关窗口，采集和引擎随窗口 OnClosed 释放。可能被调多次，这里天然幂等。</summary>
    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    /// <summary>
    /// 频谱上点锁、右键开关背景框和退出都走这里：设置写回宿主，
    /// 宿主落完盘会喊 RefreshPanel，窗口再按新设置重摆。
    /// </summary>
    internal void WriteSetting(string key, string value)
    {
        try
        {
            _context?.SetSetting(key, value);
        }
        catch (Exception exception)
        {
            RadioLogs.Warn($"写回设置 {key} 失败", exception);
        }
    }

    private SpectrumConfig ReadConfig()
    {
        var bands = int.TryParse(Read("bands"), out var parsedBands)
            ? SpectrumRules.ClampBandCount(parsedBands)
            : SpectrumRules.DefaultBandCount;
        var height = double.TryParse(Read("height"), System.Globalization.CultureInfo.InvariantCulture,
            out var parsedHeight)
            ? SpectrumRules.SnapHeightDip(parsedHeight)
            : SpectrumRules.DefaultHeightDip;
        var sensitivity = int.TryParse(Read("sensitivity"), out var parsedSensitivity)
            ? SpectrumRules.SnapSensitivityPercent(parsedSensitivity)
            : SpectrumRules.DefaultSensitivityPercent;

        return new SpectrumConfig(
            SpectrumRules.ParseStyle(Read("style")),
            bands,
            height,
            sensitivity,
            ResolveAccentColor(),
            ReadBool("peaks"),
            Read("anchor") == "顶部居中" ? SpectrumAnchor.TopCenter : SpectrumAnchor.BottomCenter,
            ReadBool("locked"),
            ReadBool("showFrame"),
            ReadBool("clickThrough"),
            ReadBool("immersive"),
            ReadBool("pinToDesktop"));
    }

    /// <summary>
    /// 按颜色设置解析出最终柱色。回退链照 AF 的语义：
    /// 封面取不到色就落系统强调色，系统读不到就白色，自定义色写错也回白，面板永远不该变成透明。
    /// </summary>
    private Color ResolveAccentColor()
    {
        var mode = Read("color");

        if (mode == "跟随系统强调色") return ReadSystemAccent();
        if (mode == "跟随封面主色") return ReadCoverAccent() ?? ReadSystemAccent();
        if (mode == "跟随程序配色") return SpectrumRules.ParseColor(Read("themeAccent"));
        if (mode == "自定义") return SpectrumRules.ParseColor(Read("colorHex"));

        return SpectrumRules.DefaultColor;
    }

    /// <summary>从宿主契约直接读取统一的封面直方图强调色，不再各自重复解码取色。</summary>
    private Color? ReadCoverAccent()
    {
        var hex = _context?.GetCoverAccent();
        if (string.IsNullOrWhiteSpace(hex)) return null;

        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读 Windows 个性化的系统强调色（注册表 AccentColorMenu，0xAARRGGBB）。
    /// 读不到就白色，别让面板变透明。
    /// </summary>
    private static Color ReadSystemAccent()
    {
        try
        {
            var value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Accent",
                "AccentColorMenu", null) as int?;

            if (value is not { } raw) return SpectrumRules.DefaultColor;

            return Color.FromArgb(255, (byte)(raw >> 16), (byte)(raw >> 8), (byte)raw);
        }
        catch (Exception)
        {
            return SpectrumRules.DefaultColor;
        }
    }

    private string Read(string key) => _context?.GetSetting(key) ?? string.Empty;

    private bool ReadBool(string key)
    {
        var value = Read(key);
        return value is "1" or "true" or "True";
    }
}
