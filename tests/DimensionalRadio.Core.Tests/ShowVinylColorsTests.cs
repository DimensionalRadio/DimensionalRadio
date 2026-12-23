using DimensionalRadio.Core.Show;

namespace DimensionalRadio.Core.Tests;

/// <summary>唱片颜色坏值要退回白胶，带透明度的取色结果只留 RGB。</summary>
public class ShowVinylColorsTests
{
    [Fact]
    public void 空值和坏值退回白胶()
    {
        Assert.Equal(ShowVinylColors.Default, ShowVinylColors.Normalize(null));
        Assert.Equal(ShowVinylColors.Default, ShowVinylColors.Normalize(""));
        Assert.Equal(ShowVinylColors.Default, ShowVinylColors.Normalize("not-a-color"));
    }

    [Fact]
    public void 八位色去掉透明度()
    {
        Assert.Equal("#B4333A", ShowVinylColors.Normalize("#80B4333A"));
        Assert.True(ShowVinylColors.IsDefault("#f1edf6"));
    }
}
