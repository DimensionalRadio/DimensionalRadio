using DimensionalRadio.Core.Media.Notes;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Core.Tests;

/// <summary>麻枝准相关曲目识别测试：歌名特判、艺人/专辑署名、官方曲目表、歌词署名行。</summary>
public class KeyWishPolicyTests
{
    [Theory]
    [InlineData("Jun Maeda")]
    [InlineData("jun maeda")]
    [InlineData("Maeda Jun")]
    [InlineData("麻枝准")]
    [InlineData("作词 : 麻枝 準")]
    [InlineData("麻枝　准")]
    public void 常见写法都能认出麻枝准(string text)
    {
        Assert.True(KeyWishPolicy.ContainsMarker(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("周杰伦")]
    [InlineData("小さなてのひら")]
    [InlineData("maeda")]
    [InlineData("麻枝")]
    public void 无关文本或只有半截词时不算命中(string? text)
    {
        Assert.False(KeyWishPolicy.ContainsMarker(text));
    }

    [Fact]
    public void 歌手字段命中就算()
    {
        var playback = new PlaybackSnapshot { Title = "鸟之诗", Artist = "Jun Maeda" };
        Assert.True(KeyWishPolicy.Matches(playback, []));
    }

    [Fact]
    public void 歌词署名行命中就算()
    {
        var playback = new PlaybackSnapshot { Title = "小さなてのひら", Artist = "riya" };
        var lyrics = new LyricDocument(
        [
            new LyricLine(0, 1, "ありがとう", null, null, []),
            new LyricLine(1, 2, "谢谢", null, null, [])
        ], "网易云")
        {
            Credits = ["作词 : 麻枝 準", "作曲 : 麻枝 準"]
        };

        Assert.True(KeyWishPolicy.Matches(playback, [lyrics]));
    }

    [Fact]
    public void 歌词正文提到名字不算命中()
    {
        var playback = new PlaybackSnapshot { Title = "夏の終わり", Artist = "Someone" };
        var lyrics = new LyricDocument(
        [
            new LyricLine(0, 1, "麻枝准写的歌", null, null, []),
            new LyricLine(1, 2, "Jun Maeda", null, null, [])
        ], "网易云");

        Assert.False(KeyWishPolicy.Matches(playback, [lyrics]));
    }

    [Theory]
    [InlineData("だんご大家族", "茶太", true)]
    [InlineData("だんご大家族", "周杰伦", false)]
    [InlineData("ＢＲＡＶＥＬＹ ＹＯＵ", "Lia", true)]
    [InlineData("風の辿り着く場所", "彩菜 / Ayana", true)]
    [InlineData("灼け落ちない翼 (燃烧未落的羽翼) (Inst.)",
        "VISUAL ARTS/Key Sounds Label (キー・サウンズ・レーベル)/多田葵 (ただ あおい)", true)]
    [InlineData("Bravely You (Remix)", "Lia", true)]
    [InlineData("Bravely You (Remix)", "周杰伦", false)]
    public void 官方曲目表要歌名和艺人同时对得上(string title, string artist, bool expected)
    {
        Assert.Equal(expected, KeyWishPolicy.MatchesTrack(title, artist));
    }

    [Fact]
    public void 普通歌曲不命中()
    {
        var playback = new PlaybackSnapshot { Title = "晴天", Artist = "周杰伦", Album = "叶惠美" };
        var lyrics = new LyricDocument([new LyricLine(0, 1, "故事的小黄花", null, null, [])], "QQ 音乐");
        lyrics = lyrics with { Credits = ["作词 : 周杰伦", "作曲 : 周杰伦"] };

        Assert.False(KeyWishPolicy.Matches(playback, [lyrics]));
    }
}