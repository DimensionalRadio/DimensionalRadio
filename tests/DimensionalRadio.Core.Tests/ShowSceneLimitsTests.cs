using DimensionalRadio.Core.Show;

namespace DimensionalRadio.Core.Tests;

/// <summary>歌词面板这类重元素一场演出只能放有限几个，绘制时也要丢掉多出来的份。</summary>
public class ShowSceneLimitsTests
{
    [Fact]
    public void 歌词面板只能放一个()
    {
        var existing = new[]
        {
            new ShowSceneElement { Kind = ShowElementKind.LyricsPanel }
        };

        Assert.Equal("歌词面板一场演出最多放 1 个", ShowSceneLimits.BlockReason(existing, ShowElementKind.LyricsPanel));
        Assert.Null(ShowSceneLimits.BlockReason(existing, ShowElementKind.Title));
    }

    [Fact]
    public void 绘制时丢掉超出上限的歌词面板()
    {
        var first = new ShowSceneElement { Kind = ShowElementKind.LyricsPanel, Name = "一" };
        var second = new ShowSceneElement { Kind = ShowElementKind.LyricsPanel, Name = "二" };
        var title = new ShowSceneElement { Kind = ShowElementKind.Title, Name = "标题" };

        var visible = ShowSceneLimits.VisibleElements([first, second, title]);

        Assert.Equal(2, visible.Count);
        Assert.Same(first, visible[0]);
        Assert.Same(title, visible[1]);
    }

    [Fact]
    public void 元素总数到顶就不能再加()
    {
        var existing = Enumerable.Range(0, ShowSceneLimits.MaxElements)
            .Select(_ => new ShowSceneElement { Kind = ShowElementKind.Text })
            .ToList();

        Assert.Equal($"一场演出最多 {ShowSceneLimits.MaxElements} 个元素",
            ShowSceneLimits.BlockReason(existing, ShowElementKind.Text));
    }
}
