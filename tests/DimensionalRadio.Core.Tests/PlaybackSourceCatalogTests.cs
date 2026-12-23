using DimensionalRadio.Core.Media.Playback;

namespace DimensionalRadio.Core.Tests;

[Trait("Category", "Acceptance")]
public class PlaybackSourceCatalogTests
{
    [Theory]
    [InlineData("cloudmusic.exe", "netease", "网易云音乐", PlaybackTimelineKind.MemorySupplement)]
    [InlineData("Tencent.QQMusic", "qqmusic", "QQ 音乐", PlaybackTimelineKind.Smtc)]
    [InlineData("KuGou.exe", "kugou", "酷狗音乐", PlaybackTimelineKind.MemorySupplement)]
    [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa!AppleMusic", "apple", "Apple Music", PlaybackTimelineKind.AppleMusicClock)]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "spotify", "Spotify", PlaybackTimelineKind.Smtc)]
    public void 常见播放器身份映射到稳定画像(string sourceId, string key, string name, PlaybackTimelineKind timeline)
    {
        var profile = PlaybackSourceCatalog.Resolve(sourceId);
        Assert.Equal(key, profile.Key);
        Assert.Equal(name, profile.DisplayName);
        Assert.Equal(timeline, profile.Timeline);
    }

    [Fact]
    public void 未知来源退回通用画像并保留可推导进程名()
    {
        var profile = PlaybackSourceCatalog.Resolve("Foo.BarPlayer.exe");
        Assert.Equal("generic", profile.Key);
        Assert.Equal("Foo", profile.DisplayName);
        Assert.Contains("Foo.BarPlayer", profile.ProcessNames);
        Assert.Contains("BarPlayer", profile.ProcessNames);
        Assert.Contains("BarPlayer.exe", profile.ExecutableNames);
    }

    [Fact]
    public void 网易云可解析出桌面进程与可执行文件名()
    {
        var profile = PlaybackSourceCatalog.Resolve("cloudmusic.exe");
        Assert.False(profile.Packaged);
        Assert.Contains("cloudmusic", profile.ProcessNames);
        Assert.Contains("cloudmusic.exe", profile.ExecutableNames);
        Assert.False(profile.PreciseDuration);
    }
}