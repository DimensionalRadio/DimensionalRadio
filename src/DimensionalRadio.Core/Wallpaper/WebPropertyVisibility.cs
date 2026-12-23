using System.Text.Json.Nodes;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 发给网页的属性表：directory 属性的值是用户电脑上的文件夹路径，页面不该看到。
/// 宿主自己留完整的一份给 randomFile 用，交给页面的一律换成空串。
/// </summary>
internal static class WebPropertyVisibility
{
    public static JsonObject ForPage(JsonObject? properties)
    {
        var result = properties?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var (_, node) in result)
        {
            if (node is not JsonObject definition) continue;
            if (definition["type"] is not JsonValue type || !type.TryGetValue<string>(out var typeText)) continue;
            if (!string.Equals(typeText, "directory", StringComparison.OrdinalIgnoreCase)) continue;
            definition["value"] = string.Empty;
        }

        return result;
    }

    /// <summary>属性变更消息 {"kind":"properties","data":{...}} 里的 directory 值同样抹掉；解析不了就原样返回。</summary>
    public static string MessageForPage(string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject payload ||
                payload["data"] is not JsonObject data)
                return payloadJson;

            payload["data"] = ForPage(data);
            return payload.ToJsonString();
        }
        catch (System.Text.Json.JsonException)
        {
            return payloadJson;
        }
    }
}
