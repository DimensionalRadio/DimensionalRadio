using DimensionalRadio.Core.Media.Notes;

namespace DimensionalRadio.Core.Tests;

/// <summary>纪念墙留言按系统语言挑选展示文本的测试。</summary>
public class KeyWishTextTests
{
    private static KeyWishItem Wish(string content, string language, string? zh = null, string? ja = null, string? en = null) =>
        new(content, "匿名", language, zh, ja, en);

    [Fact]
    public void 中文系统优先显示中文译文()
    {
        var wish = Wish("ありがとう", "日本語", "谢谢", "ありがとう", "Thank you");

        Assert.Equal("谢谢", KeyWishText.Pick(wish, "zh"));
        Assert.Equal("谢谢", KeyWishText.Pick(wish, "zh-CN"));
    }

    [Fact]
    public void 没有中文译文的外语原句会被清洗掉()
    {
        Assert.Null(KeyWishText.Pick(Wish("ありがとう", "日本語", null, null, "Thank you"), "zh"));
        Assert.Null(KeyWishText.Pick(Wish("Thank you", "English", null, "ありがとう"), "zh"));
    }

    [Fact]
    public void 原文本来就是对应语言时直接显示原文()
    {
        Assert.Equal("晚安", KeyWishText.Pick(Wish("晚安", "中文"), "zh"));
        Assert.Equal("ありがとう", KeyWishText.Pick(Wish("ありがとう", "日本語"), "ja"));
        Assert.Equal("Thank you", KeyWishText.Pick(Wish("Thank you", "English"), "en"));
    }

    [Fact]
    public void 日语和英语系统各取各的译文()
    {
        var wish = Wish("ありがとう", "日本語", "谢谢", "ありがとう", "Thank you");

        Assert.Equal("ありがとう", KeyWishText.Pick(wish, "ja"));
        Assert.Equal("Thank you", KeyWishText.Pick(wish, "en"));
        Assert.Equal("ありがとう", KeyWishText.Pick(wish, "ja-JP"));
    }

    [Fact]
    public void 不认识的语言代码按中文处理()
    {
        Assert.Equal("谢谢", KeyWishText.Pick(Wish("Thank you", "English", "谢谢"), "fr"));
        Assert.Null(KeyWishText.Pick(Wish("Thank you", "English"), "fr"));
    }
}
