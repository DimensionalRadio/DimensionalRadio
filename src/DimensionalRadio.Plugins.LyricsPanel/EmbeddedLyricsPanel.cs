
namespace DimensionalRadio.Plugins.LyricsPanel;

/// <summary>演出里的歌词面板。视觉和动画仍由 LyricsPanelWindow 的同一份实现负责。</summary>
internal sealed class EmbeddedLyricsPanel : ILyricsShowPanel
{
    private readonly LyricsPanelWindow _window;

    public EmbeddedLyricsPanel(IPluginContext context)
    {
        _window = new LyricsPanelWindow(context.GetSetting, context.SetSetting, embedded: true, leftAligned: true);
    }

    public object Content => _window.EmbeddedContent;

    public void Render(LyricsPanelFrame frame) => _window.Render(frame);

    public void Dispose() => _window.Close();
}
