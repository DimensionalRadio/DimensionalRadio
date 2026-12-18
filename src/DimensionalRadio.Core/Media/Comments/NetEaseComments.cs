using System.Text.Json;

namespace DimensionalRadio.Core.Media.Comments;

/// <summary>网易云评论区里的一条热评：正文、作者昵称、点赞数。</summary>
public sealed record NetEaseHotComment(string Content, string Author, int Likes);

/// <summary>
/// 按网易云歌曲 ID 拉评论区的精彩评论（hotComments）。
/// ID 来自歌词搜索阶段或网易云内存读取，这里只按 ID 直查对应歌曲的评论区，不再按歌名另搜；
/// 请求失败或没有热评都返回空列表，界面不弹错。
/// </summary>
public sealed class NetEaseComments
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
        return client;
    }

    /// <summary>按歌曲 ID 拿热评；没有热评或接口失败时返回空。</summary>
    public async Task<IReadOnlyList<NetEaseHotComment>> GetHotAsync(string songId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(songId)) return [];

        try
        {
            // limit 只管普通评论，热评固定最多 15 条，传 0 让返回体小一点。
            var url = $"https://music.163.com/api/v1/resource/comments/R_SO_4_{Uri.EscapeDataString(songId.Trim())}?limit=0&offset=0";
            using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return [];

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return ParseHot(document.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            RadioLog.Info($"网易云热评获取失败（{songId}）：{exception.Message}");
            return [];
        }
    }

    /// <summary>从评论接口的返回里挑出 hotComments；字段缺了或不是数组都按没有热评算。</summary>
    public static IReadOnlyList<NetEaseHotComment> ParseHot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return [];
        if (!root.TryGetProperty("hotComments", out var hot) || hot.ValueKind != JsonValueKind.Array) return [];

        var comments = new List<NetEaseHotComment>(hot.GetArrayLength());
        foreach (var item in hot.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var content = ReadString(item, "content")?.Trim();
            if (string.IsNullOrEmpty(content)) continue;

            var author = item.TryGetProperty("user", out var user) ? ReadString(user, "nickname")?.Trim() ?? string.Empty : string.Empty;
            var likes = item.TryGetProperty("likedCount", out var liked) &&
                        liked.ValueKind == JsonValueKind.Number && liked.TryGetInt32(out var count)
                ? count
                : 0;

            comments.Add(new NetEaseHotComment(content, author, likes));
        }

        return comments;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
