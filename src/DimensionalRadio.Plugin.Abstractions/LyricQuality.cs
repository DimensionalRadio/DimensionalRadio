namespace DimensionalRadio.Plugins;

/// <summary>
/// 一份歌词的总分拆解：身份匹配分（0-100 原始分，按四成折算进总分）加上按内容算的质量分。
/// 来源不参与计分，几个源同时交词时总分高的赢。
/// </summary>
public readonly record struct LyricScore(int Match, int Words, int Translation, int Romanization, int Timeline)
{
    /// <summary>
    /// 身份分只占四成，最高 40 分。直取曲库 ID 的源能拿满 100，搜索命中的源通常 83-90，
    /// 不压一下的话这十几分的身份差会把逐字、多语言这些更实在的内容分全部盖过去。
    /// </summary>
    public int MatchContribution => (int)Math.Round(Match * 0.4);

    public int Total => MatchContribution + Words + Translation + Romanization + Timeline;
}

/// <summary>
/// 歌词质量评分：逐字、译文、罗马音、时长贴合各占一部分。
/// 都是按歌词实际内容算出来的，没有哪个来源自带加分；缺项就是零分，不设最低门槛。
/// </summary>
public static class LyricQuality
{
    private const int WordScore = 16;
    private const int TranslationScore = 12;
    private const int RomanizationScore = 10;
    private const int TimelineScore = 12;

    /// <summary>
    /// 逐字看有多少行带逐字时间轴，译文和罗马音看覆盖了多少行，
    /// 时长看最后一句歌词落在整首歌的什么位置：太早说明词截断了，超过时长说明轴对错了版本。
    /// </summary>
    public static LyricScore Evaluate(LyricDocument document, double? durationSeconds)
    {
        var lines = document.Lines;
        var match = Math.Clamp(document.MatchScore, 0, 100);
        if (lines.Count == 0) return new LyricScore(match, 0, 0, 0, 0);

        var wordLines = 0;
        var translationLines = 0;
        var romanizationLines = 0;

        foreach (var line in lines)
        {
            // 只有一段的“逐字”跟整行时间轴没区别，至少两段才算真的逐字。
            if (line.Words.Count >= 2) wordLines++;
            if (IsChineseTranslation(line.Translation)) translationLines++;
            if (!string.IsNullOrWhiteSpace(line.Romanization)) romanizationLines++;
        }

        var total = (double)lines.Count;
        return new LyricScore(
            match,
            (int)Math.Round(WordScore * wordLines / total),
            (int)Math.Round(TranslationScore * translationLines / total),
            (int)Math.Round(RomanizationScore * romanizationLines / total),
            (int)Math.Round(TimelineScore * TimelineFit(lines, durationSeconds)));
    }

    /// <summary>仅将中文译文计入译文质量分，英文/日文/韩文等外语译文不拿译文加分。</summary>
    private static bool IsChineseTranslation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        int cjk = 0, kana = 0, hangul = 0;
        foreach (var ch in text)
        {
            if (ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'))
                cjk++;
            else if (ch is >= '\u3040' and <= '\u30FF')
                kana++;
            else if (ch is >= '\uAC00' and <= '\uD7AF')
                hangul++;
        }

        return cjk > 0 && cjk > kana && cjk > hangul;
    }

    private static double TimelineFit(IReadOnlyList<LyricLine> lines, double? durationSeconds)
    {
        // 拿不到时长就按一半算，对所有候选一视同仁。
        if (durationSeconds is not > 0) return 0.5;

        var ratio = lines[^1].Start / durationSeconds.Value;

        // 最后一句正常落在 65% 之后，尾部留一截尾奏也算正常；超过整首歌长度就是轴对错了版本。
        if (ratio > 1.05) return Math.Clamp(1 - (ratio - 1.05) * 4, 0, 1);

        return Math.Clamp((ratio - 0.35) / 0.30, 0, 1);
    }
}