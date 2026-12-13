using System.Text.Json;

namespace DimensionalRadio.Core.Netdisk;

/// <summary>QQ 的接口字段类型不太稳定，数字经常混着字符串给，这里统一收一下。</summary>
internal static class QqJson
{
    /// <summary>接口偶尔回 HTML，别把 JsonException 直接甩给界面。</summary>
    public static JsonDocument Parse(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new QqShareException("接口返回的不是 JSON");
        }
    }

    /// <summary>取字符串；数字也按原文返回，取不到就是 null。</summary>
    public static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    public static string String(JsonElement element, string name, string fallback = "")
        => Text(element, name) ?? fallback;

    public static int Int(JsonElement element, string name, int fallback = 0)
    {
        if (!element.TryGetProperty(name, out var value)) return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => fallback
        };
    }

    public static long Long(JsonElement element, string name, long fallback = 0)
    {
        if (!element.TryGetProperty(name, out var value)) return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var number) => number,
            _ => fallback
        };
    }
}
