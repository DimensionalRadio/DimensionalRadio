using System.Text.RegularExpressions;

namespace DimensionalRadio.Plugins.LocalLyrics;

/// <summary>
/// 从文件名里读出来的曲目信息。
/// QQ 音乐缓存叫「歌手 - 歌名 - 时长秒 - 专辑_qm.qrc」，酷狗叫「歌手 - 歌名-哈希-id-序列.krc」，
/// 自己整理的 lrc 常常只有歌名，所以切出来的段数不固定，缺的项就留空。
/// </summary>
internal sealed record LocalLyricFile(string Path, string? Title, string? Artist, string? Album, double? DurationSeconds)
{
    /// <summary>酷狗文件名尾部挂的哈希 + 歌曲 id + 序号，切段之前先剁掉。</summary>
    private static readonly Regex KuGouTail = new(@"-[0-9a-f]{32}-\d+-\d{8}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>一到四位的纯数字段就是时长秒数。</summary>
    private static readonly Regex DurationSegment = new(@"^\d{1,4}$", RegexOptions.Compiled);

    public static LocalLyricFile Parse(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        name = KuGouTail.Replace(name, string.Empty);
        if (name.EndsWith("_qm", StringComparison.OrdinalIgnoreCase)) name = name[..^3];

        var segments = name.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        double? duration = null;
        var texts = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            // 纯数字段是 QQ 缓存塞的时长，只有一个的情况当时长用；「0」这种占位直接丢，别混进专辑名。
            if (!DurationSegment.IsMatch(segment))
            {
                texts.Add(segment);
                continue;
            }

            if (duration is null && int.TryParse(segment, out var seconds) && seconds is > 0 and < 4 * 3600)
                duration = seconds;
        }

        if (texts.Count == 0) return new LocalLyricFile(path, null, null, null, duration);
        if (texts.Count == 1) return new LocalLyricFile(path, texts[0], null, null, duration);

        // QQ 的第四段往后是专辑名，名字里自带「 - 」时别切丢了。
        var album = texts.Count > 2 ? string.Join(" - ", texts.Skip(2)) : null;
        return new LocalLyricFile(path, texts[1], texts[0], album, duration);
    }

    /// <summary>QQ 缓存里跟着主文件一起下的译文 / 罗马音副本，由主文件合并显示，不能当独立候选。</summary>
    public static bool IsCompanion(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return name.EndsWith("_qmts", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_qmts_tw", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_qmRoma", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>跟当前这首比一比。曲名和歌手是主力，专辑、时长各占一成，细则见 <see cref="LyricMatch"/>。</summary>
    public int Score(LyricRequest request) =>
        LyricMatch.ScoreAvailable(request, Title, Artist is null ? null : [Artist], Album, DurationSeconds);
}
