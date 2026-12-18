using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.Spectrum;

/// <summary>演出里的频谱。采样、平滑和绘制仍走桌面频谱的实现，样式和颜色由演出选。</summary>
internal sealed class EmbeddedSpectrumPanel : IShowPanelStyle, IShowPanelAccent, IShowPanelRefresh
{
    private readonly DesktopSpectrumWindow _window;
    private readonly Func<SpectrumConfig> _readConfig;
    private string _style;
    private string? _accent;

    public EmbeddedSpectrumPanel(IPluginContext context, Func<string, SpectrumConfig> readConfig,
        Action<string, string> writeSetting, string style = SpectrumStyleCatalog.DefaultShowStyleName)
    {
        _style = style;
        _readConfig = () =>
        {
            var config = readConfig(_style);
            return string.IsNullOrWhiteSpace(_accent)
                ? config
                : config with { Foreground = SpectrumRules.ParseColor(_accent) };
        };
        _window = new DesktopSpectrumWindow(context, _readConfig, writeSetting, embedded: true);
    }

    public object Content => _window.EmbeddedContent;

    public void SetStyle(string style)
    {
        if (_style == style) return;
        _style = style;
        _window.RefreshEmbedded();
    }

    /// <summary>演出指定柱色，盖过插件自己的配色设置。传空回到插件设置。</summary>
    public void SetAccent(string hex)
    {
        if (string.Equals(_accent, hex, StringComparison.OrdinalIgnoreCase)) return;
        _accent = string.IsNullOrWhiteSpace(hex) ? null : hex;
        _window.RefreshEmbedded();
    }

    /// <summary>切歌后封面主色变了，重读一次颜色。</summary>
    public void Refresh() => _window.RefreshEmbedded();

    public void Dispose() => _window.Close();
}
