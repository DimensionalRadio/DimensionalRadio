using System.Globalization;

namespace DimensionalRadio.Core.Show;

/// <summary>唱片盘面颜色。设置、演出页和舞台共用同一套默认值和解析，坏 hex 一律退回白胶。</summary>
public static class ShowVinylColors
{
    public const string Default = "#F1EDF6";

    public static string Normalize(string? hex) => TryNormalize(hex, out var normalized) ? normalized : Default;

    public static bool IsDefault(string? hex) =>
        string.Equals(Normalize(hex), Default, StringComparison.OrdinalIgnoreCase);

    public static bool TryNormalize(string? hex, out string normalized)
    {
        normalized = Default;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        var text = hex.Trim();
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length == 3)
            text = string.Concat(text[0], text[0], text[1], text[1], text[2], text[2]);
        if (text.Length == 8) text = text[2..];
        if (text.Length != 6) return false;
        if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) return false;

        normalized = "#" + text.ToUpperInvariant();
        return true;
    }
}
