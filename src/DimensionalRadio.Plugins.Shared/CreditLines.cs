using System.Text.RegularExpressions;

namespace DimensionalRadio.Plugins.Shared;

/// <summary>
/// 挑出歌词开头的制作署名行（作词、作曲、编曲之类）。过滤制作信息前先收一份挂到文档上，
/// 宿主靠它判断这首歌是不是麻枝准写的，不用去扫整段歌词正文。
/// </summary>
internal static class CreditLines
{
    // QQ 音乐的 QRC 会把“作词”“作曲”缩成“词”“曲”，多角色还会写成“词/曲：”，这里都认。
    private const string Role =
        @"(?:作?[词詞]曲?|曲|编曲|編曲|填[词詞]|制作人|製作人|监制|監製|混音|母带|母帶|录音|錄音|和[声聲]|原唱|演唱|" +
        @"lyricist|composer|arranger|lyrics?|music|producer|mixing|mastering|vocals?)";

    private static readonly Regex Pattern = new(
        $@"^\s*{Role}(?:\s*[/／、,，&]\s*{Role})*\s*[:：]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>按出现顺序收集命中的署名行，去重，去掉首尾空白。</summary>
    public static IReadOnlyList<string> Collect(IEnumerable<string?> texts)
    {
        var found = new List<string>();
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;

            var line = text.Trim();
            if (!Pattern.IsMatch(line) || found.Contains(line)) continue;

            found.Add(line);
        }

        return found;
    }
}