using System.Text.RegularExpressions;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 酷狗专辑封面地址。只认 imge.kugou.com 的 stdmusic 路径，模板和固定尺寸都换成 4096 原图。
/// </summary>
internal static class KuGouCover
{
    private static readonly Regex SizeSegment = new(
        @"stdmusic/\d+(?=/)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static string? Normalize(string? image)
    {
        if (string.IsNullOrWhiteSpace(image) ||
            !image.Contains("imge.kugou.com", StringComparison.OrdinalIgnoreCase) ||
            !image.Contains("stdmusic", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var url = image
            .Trim()
            .Replace("http://", "https://", StringComparison.OrdinalIgnoreCase)
            .Replace("{size}", "4096", StringComparison.OrdinalIgnoreCase);

        return SizeSegment.Replace(url, "stdmusic/4096");
    }
}
