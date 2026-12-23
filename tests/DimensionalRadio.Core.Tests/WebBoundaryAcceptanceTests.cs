using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Tests;

[Trait("Category", "Acceptance")]
public class WebBoundaryAcceptanceTests
{
    [Theory]
    [InlineData("https://dradio-assets.local/a394368dde4fa111.jpg", true)]
    [InlineData("https://dradio-assets.local/b120151429d25a2d.mp4", true)]
    [InlineData("https://dradio-assets.local/c120151429d25a2d.ogg", true)]
    [InlineData("https://dradio-assets.local/b120151429d25a2d.mp4?x=1#t=2", true)]
    [InlineData("https://dradio-assets.local/a394368dde4fa111.jpg.exe", false)]
    [InlineData("https://dradio-assets.local/project.json", false)]
    [InlineData("https://dradio-assets.local/../secret.png", false)]
    [InlineData("https://dradio-assets.local/%2e%2e/secret.png", false)]
    [InlineData("https://dradio-assets.local/a394368dde4fa111.png%00.jpg", false)]
    [InlineData("https://dradio-assets.local\\a394368dde4fa111.jpg", false)]
    [InlineData("http://dradio-assets.local/a394368dde4fa111.jpg", false)]
    [InlineData("https://evil.example/a394368dde4fa111.jpg", false)]
    [InlineData("https://user@dradio-assets.local/a394368dde4fa111.jpg", false)]
    [InlineData("https://dradio-assets.local:444/a394368dde4fa111.jpg", false)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("", false)]
    public void 资产地址只放行虚拟域的规范媒体文件(string url, bool expected)
    {
        Assert.Equal(expected, WebAssetStore.IsAssetUrl(url));
    }

    [Fact]
    public void 从属性存档收集素材时忽略非媒体和本地路径()
    {
        var raw = """
            {"image":"https://dradio-assets.local/a394368dde4fa111.jpg",
             "video":"https://dradio-assets.local/b120151429d25a2d.mp4?x=1",
             "bad":"https://dradio-assets.local/readme.txt",
             "local":"file:///C:/secret.png"}
            """;

        var names = WebAssetStore.CollectAssetFileNames([raw]);
        Assert.Equal(["a394368dde4fa111.jpg", "b120151429d25a2d.mp4"], names.OrderBy(x => x));
    }

    [Fact]
    public void 宿主和页面消息边界在临界值两侧一致()
    {
        Assert.True(WebBridgeLimits.IsHostMessageAllowed(WebBridgeLimits.MaxHostMessageChars));
        Assert.False(WebBridgeLimits.IsHostMessageAllowed(WebBridgeLimits.MaxHostMessageChars + 1));
        Assert.True(WebBridgeLimits.IsPageMessageAllowed(WebBridgeLimits.MaxPageMessageChars));
        Assert.False(WebBridgeLimits.IsPageMessageAllowed(WebBridgeLimits.MaxPageMessageChars + 1));
        Assert.False(WebBridgeLimits.IsPageMessageAllowed(-1));
    }
}