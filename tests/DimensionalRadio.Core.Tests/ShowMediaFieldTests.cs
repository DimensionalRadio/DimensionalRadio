using DimensionalRadio.Core.Show;

namespace DimensionalRadio.Core.Tests;

/// <summary>媒体文本字段和外观属性要能跟着元素一起复制，旧数据缺字段时也要落到默认值。</summary>
public class ShowMediaFieldTests
{
    [Fact]
    public void 未知字段回落到歌曲标题()
    {
        Assert.Equal("Title", ShowMediaFields.Normalize(null));
        Assert.Equal("Title", ShowMediaFields.Normalize("NotAField"));
        Assert.Equal("专辑", ShowMediaFields.LabelOf("Album"));
    }

    [Fact]
    public void 复制元素会带上媒体字段和外观()
    {
        var element = new ShowSceneElement
        {
            Kind = ShowElementKind.MediaText,
            MediaField = "Remaining",
            FontFamily = "KaiTi",
            ShadowEnabled = true,
            StrokeEnabled = true,
            BorderEnabled = true,
            BorderThickness = 3
        };

        var copy = element.Clone();
        Assert.Equal("Remaining", copy.MediaField);
        Assert.Equal("KaiTi", copy.FontFamily);
        Assert.True(copy.ShadowEnabled);
        Assert.True(copy.StrokeEnabled);
        Assert.True(copy.BorderEnabled);
        Assert.Equal(3, copy.BorderThickness);
    }
}
