using DimensionalRadio.Core.Show;

namespace DimensionalRadio.Core.Tests;

/// <summary>旧自定义演出里的「标题与状态」要能拆成两个可单独摆放的元素。</summary>
public class ShowSceneHeaderSplitTests
{
    [Fact]
    public void 组合标题会拆成演出标题和播放状态()
    {
        var scene = new ShowScene
        {
            Elements =
            [
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Header,
                    Name = "标题与状态",
                    X = 86, Y = 58, Width = 1428, Height = 36,
                    FontSize = 17, Color = "#FFFFFF", Opacity = 0.86, Alignment = "Left"
                }
            ]
        };

        scene.SplitCombinedHeaders();

        Assert.Equal(2, scene.Elements.Count);
        Assert.Equal(ShowElementKind.ShowTitle, scene.Elements[0].Kind);
        Assert.Equal(ShowElementKind.PlaybackStatus, scene.Elements[1].Kind);
        Assert.Equal(86, scene.Elements[0].X);
        Assert.True(scene.Elements[1].X > scene.Elements[0].X);
        Assert.Equal("Right", scene.Elements[1].Alignment);
        Assert.DoesNotContain(scene.Elements, element => element.Kind == ShowElementKind.Header);
    }

    [Fact]
    public void 默认版式一开始就是拆开的()
    {
        var scene = ShowScene.CreateDefault();
        Assert.Contains(scene.Elements, element => element.Kind == ShowElementKind.ShowTitle);
        Assert.Contains(scene.Elements, element => element.Kind == ShowElementKind.PlaybackStatus);
        Assert.DoesNotContain(scene.Elements, element => element.Kind == ShowElementKind.Header);
    }
}
