using System.Text.Json;
using DimensionalRadio.Core.Media.Comments;

namespace DimensionalRadio.Core.Tests;

/// <summary>网易云热评返回解析测试，用内嵌 JSON，不连网络。</summary>
public class NetEaseCommentsTests
{
    [Fact]
    public void 从热评返回里取出正文作者与点赞数()
    {
        using var document = JsonDocument.Parse("""
            {
              "code": 200,
              "hotComments": [
                { "content": "第一条热评", "likedCount": 823327, "user": { "nickname": "蛋蛋是圆D" } },
                { "content": "第二条热评", "likedCount": 12, "user": { "nickname": "路人" } }
              ]
            }
            """);

        var comments = NetEaseComments.ParseHot(document.RootElement);

        Assert.Equal(2, comments.Count);
        Assert.Equal(new NetEaseHotComment("第一条热评", "蛋蛋是圆D", 823327), comments[0]);
        Assert.Equal(new NetEaseHotComment("第二条热评", "路人", 12), comments[1]);
    }

    [Fact]
    public void 没有热评字段或字段为空时返回空列表()
    {
        using var empty = JsonDocument.Parse("""{ "code": 200, "hotComments": [], "comments": [] }""");
        using var missing = JsonDocument.Parse("""{ "code": 200 }""");
        using var nulled = JsonDocument.Parse("""{ "code": 200, "hotComments": null }""");

        Assert.Empty(NetEaseComments.ParseHot(empty.RootElement));
        Assert.Empty(NetEaseComments.ParseHot(missing.RootElement));
        Assert.Empty(NetEaseComments.ParseHot(nulled.RootElement));
    }

    [Fact]
    public void 跳过空正文并容忍缺失的昵称和点赞数()
    {
        using var document = JsonDocument.Parse("""
            {
              "hotComments": [
                { "content": "   ", "likedCount": 5 },
                { "content": "只有正文" }
              ]
            }
            """);

        var comments = NetEaseComments.ParseHot(document.RootElement);

        var comment = Assert.Single(comments);
        Assert.Equal("只有正文", comment.Content);
        Assert.Equal(string.Empty, comment.Author);
        Assert.Equal(0, comment.Likes);
    }
}
