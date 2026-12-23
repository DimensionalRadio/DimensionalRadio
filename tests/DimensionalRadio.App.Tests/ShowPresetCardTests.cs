using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.Tests;

/// <summary>自定义演出卡片缩略图：元素比舞台还大时也要能画出来，不能在保存时把界面打崩。</summary>
public class ShowPresetCardTests
{
    [Fact]
    public void 元素比舞台更大时缩略图仍能生成()
    {
        var scene = new ShowScene
        {
            Elements =
            [
                new ShowSceneElement
                {
                    Kind = ShowElementKind.LyricsPanel,
                    Name = "歌词面板",
                    X = 931.8,
                    Y = 216,
                    Width = 1268.13,
                    Height = 1133.50
                }
            ]
        };
        var preset = new ShowPreset(
            "custom-test", "自定义", "CUSTOM", "自定义版式", "#7FB6FF",
            ShowBackgroundSource.Glass, true, true, true, 1, 1,
            IsBuiltIn: false, Layout: StageLayout.Custom, Scene: scene);

        var card = new ShowPresetCard(preset, isActive: false);

        var block = Assert.Single(card.ThumbBlocks);
        Assert.InRange(block.Width, 2, 216);
        Assert.InRange(block.Height, 2, 121.5);
        Assert.InRange(block.Left, 0, 216 - block.Width);
        Assert.InRange(block.Top, 0, 121.5 - block.Height);
    }
}
