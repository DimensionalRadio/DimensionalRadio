using System.Text.Json.Nodes;

namespace DimensionalRadio.Core.Lighting;

/// <summary>一个灯珠的 RGB 颜色。</summary>
public readonly record struct LedColor(byte R, byte G, byte B)
{
    public static LedColor Black => new(0, 0, 0);

    public static LedColor FromObject(JsonObject? value)
    {
        if (value is null) return Black;
        return new LedColor(ReadByte(value["r"]), ReadByte(value["g"]), ReadByte(value["b"]));
    }

    public static LedColor FromArray(JsonArray? value)
    {
        if (value is null || value.Count < 3) return Black;
        return new LedColor(ReadByte(value[0]), ReadByte(value[1]), ReadByte(value[2]));
    }

    private static byte ReadByte(JsonNode? node)
    {
        if (node is null) return 0;
        try
        {
            return (byte)Math.Clamp(node.GetValue<double>(), 0, 255);
        }
        catch
        {
            return 0;
        }
    }
}

/// <summary>网页 LED 插件推上来的一帧灯效：纯色或者按像素排好的 RGB 图。</summary>
public sealed class WebLedFrame
{
    private WebLedFrame(LedColor? solid, byte[]? pixels, int width, int height, LedColor? singleZoneColor = null)
    {
        Solid = solid;
        Pixels = pixels;
        Width = width;
        Height = height;
        SingleZoneColor = singleZoneColor;
    }

    public LedColor? Solid { get; }
    public byte[]? Pixels { get; }
    public int Width { get; }
    public int Height { get; }
    /// <summary>内置光效为单区设备（笔记本键盘、单灯鼠标等）单独调优的颜色，避免采样波谷或频谱空隙发暗。</summary>
    public LedColor? SingleZoneColor { get; }

    public bool IsImage => Pixels is not null && Width > 0 && Height > 0;

    public static WebLedFrame FromColor(LedColor color) => new(color, null, 0, 0, color);

    public static WebLedFrame? FromImage(byte[] pixels, int width, int height, LedColor? singleZoneColor = null)
    {
        // WE 建议 100×20 左右；上限拦到 200×200，防止页面一次塞几兆把消息通道顶爆。
        if (width <= 0 || height <= 0 || width > 200 || height > 200) return null;
        if (pixels.Length < width * height * 3) return null;
        if (pixels.Length != width * height * 3)
            Array.Resize(ref pixels, width * height * 3);
        return new WebLedFrame(null, pixels, width, height, singleZoneColor);
    }

    /// <summary>单区设备专用色：优先使用内置光效为单区调优的颜色，否则回退纯色或中心采样。</summary>
    public LedColor ResolveSingleZoneColor() => SingleZoneColor ?? Solid ?? SampleNormalized(0.5, 0.5);

    public LedColor SampleNormalized(double u, double v)
    {
        if (Solid is { } solid) return solid;
        if (Pixels is null || Width <= 0 || Height <= 0) return LedColor.Black;

        var x = Math.Clamp((int)Math.Round(Math.Clamp(u, 0, 1) * (Width - 1)), 0, Width - 1);
        var y = Math.Clamp((int)Math.Round(Math.Clamp(v, 0, 1) * (Height - 1)), 0, Height - 1);
        var offset = (y * Width + x) * 3;
        return new LedColor(Pixels[offset], Pixels[offset + 1], Pixels[offset + 2]);
    }

    /// <summary>取整帧平均色，给没有逐灯位置的鼠标、耳机、鼠标垫用。</summary>
    public LedColor AverageColor()
    {
        if (Solid is { } solid) return solid;
        if (Pixels is null || Width <= 0 || Height <= 0) return LedColor.Black;

        long r = 0, g = 0, b = 0, count = 0;
        var stepX = Math.Max(1, Width / 16);
        var stepY = Math.Max(1, Height / 8);
        for (var y = 0; y < Height; y += stepY)
        {
            for (var x = 0; x < Width; x += stepX)
            {
                var offset = (y * Width + x) * 3;
                r += Pixels[offset];
                g += Pixels[offset + 1];
                b += Pixels[offset + 2];
                count++;
            }
        }

        if (count == 0) return LedColor.Black;
        return new LedColor((byte)(r / count), (byte)(g / count), (byte)(b / count));
    }
}

/// <summary>网页 window.cue 调上来的一条请求。</summary>
public sealed record WebCueRequest(int RequestId, string Op, JsonObject Args);