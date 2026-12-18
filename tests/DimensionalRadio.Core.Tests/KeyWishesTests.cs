using System.Text.Json;
using DimensionalRadio.Core.Media.Notes;

namespace DimensionalRadio.Core.Tests;

/// <summary>Key 社寄语接口返回解析测试，用内嵌 JSON，不连网络。</summary>
public class KeyWishesTests
{
    [Fact]
    public void 从寄语返回里取出原文署名语种中文译文()
    {
        using var document = JsonDocument.Parse("""
            {
              "items": [
                {
                  "署名": "A.D",
                  "内容": "Thank you.\nRest well.",
                  "语种": "English",
                  "译文": { "zh": "谢谢你。\n好好休息。", "ja": "ありがとう" }
                },
                { "署名": "匿名", "内容": "晚安，麻枝准老师", "语种": "中文", "译文": {} }
              ],
              "total": 2,
              "next": 2
            }
            """);

        var wishes = KeyWishes.Parse(document.RootElement);

        Assert.Equal(2, wishes.Count);
        Assert.Equal(new KeyWishItem("Thank you.\nRest well.", "A.D", "English", "谢谢你。\n好好休息。", "ありがとう"), wishes[0]);
        Assert.Equal(new KeyWishItem("晚安，麻枝准老师", "匿名", "中文", null), wishes[1]);
    }

    [Fact]
    public void 缺条目或字段为空时按没有寄语处理()
    {
        using var missing = JsonDocument.Parse("""{ "total": 0 }""");
        using var wrongType = JsonDocument.Parse("""{ "items": "oops" }""");
        using var emptyContent = JsonDocument.Parse("""
            { "items": [ { "内容": "  ", "署名": "x" }, { "署名": "y" } ] }
            """);

        Assert.Empty(KeyWishes.Parse(missing.RootElement));
        Assert.Empty(KeyWishes.Parse(wrongType.RootElement));
        Assert.Empty(KeyWishes.Parse(emptyContent.RootElement));
    }

    [Fact]
    public void 译文不是对象时不影响原文读取()
    {
        using var document = JsonDocument.Parse("""
            { "items": [ { "内容": "晚安", "署名": "匿名", "语种": "中文", "译文": null } ] }
            """);

        var wish = Assert.Single(KeyWishes.Parse(document.RootElement));
        Assert.Equal("晚安", wish.Content);
        Assert.Null(wish.TranslationZh);
    }

    [Fact]
    public void 缓存秒数读取正常值缺省或非法时按十二小时()
    {
        using var document = JsonDocument.Parse("""{ "cacheSeconds": 43200, "items": [] }""");
        using var missing = JsonDocument.Parse("""{ "items": [] }""");
        using var wrong = JsonDocument.Parse("""{ "cacheSeconds": "很久" }""");
        using var zero = JsonDocument.Parse("""{ "cacheSeconds": 0 }""");

        Assert.Equal(43200, KeyWishes.ParseCacheSeconds(document.RootElement));
        Assert.Equal(43200, KeyWishes.ParseCacheSeconds(missing.RootElement));
        Assert.Equal(43200, KeyWishes.ParseCacheSeconds(wrong.RootElement));
        Assert.Equal(43200, KeyWishes.ParseCacheSeconds(zero.RootElement));
    }
}
