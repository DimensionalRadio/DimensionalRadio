using System.Text;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Plugins;

/// <summary>
/// 歌词候选的匹配分：曲名四成、歌手四成、专辑和时长各一成。
/// 网络搜索和本地文件扫描共用这一把尺子，同一个「像不像」不该在两处得出不同答案。
/// 双方时长都在且差出 5 秒以上时，同名也直接判 0 —— 大概率是另一版、试听或剪辑。
/// </summary>
public static partial class LyricMatch
{
    /// <summary>低于这个分就不认，宁可没词也不贴一首别人的歌。</summary>
    public const int MinimumScore = 60;

    private const double TitleWeight = 0.40;
    private const double ArtistWeight = 0.40;
    private const double AlbumWeight = 0.10;
    private const double DurationWeight = 0.10;

    /// <summary>候选和请求的时长差到这个值就直接判 0 分，不认同名不同长度。</summary>
    private const double DurationZeroSeconds = 5;

    /// <summary>曲名相似度低于这个值，其余维度再对也不认 —— 那是同一张专辑里的另一首。</summary>
    private const double TitleGate = 0.75;

    /// <summary>
    /// 打分。候选缺的维度按 0 分算：网络候选本来就都带曲名和歌手，缺专辑就是少一成。
    /// 本地文件名这种可能只有歌名的场景用 <see cref="ScoreAvailable"/>。
    /// </summary>
    public static int Score(LyricRequest request, string? title, IEnumerable<string>? artists, string? album,
        double? durationSeconds) =>
        Combine(request, title, artists, album, durationSeconds, countMissingAsZero: true);

    /// <summary>
    /// 只按实际拿到的维度打分。本地文件名里没有歌手，不能拿「歌手 0 分」否掉一个歌名完全对上的文件。
    /// artists / album / durationSeconds 传 null 就是这一项没有。
    /// </summary>
    public static int ScoreAvailable(LyricRequest request, string? title, IEnumerable<string>? artists, string? album,
        double? durationSeconds) =>
        Combine(request, title, artists, album, durationSeconds, countMissingAsZero: false);

    /// <summary>两个标题像不像，0 到 1。译名括号不算差异，版本词要算。</summary>
    public static double Similarity(string? left, string? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);

        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;

        return JaroWinkler(a, b);
    }

    /// <summary>
    /// 归一化：先剥译名括号，再全半角统一、转小写。
    /// 网易云曲名「いけないボーダーライン」不带译名，播放器标题带「(禁绝边境线)」，
    /// 不剥的话相似度被译名拖到门槛下。括号里是版本词（Live/伴奏这类）就不剥 —— 版本信息还要留着分辨同名曲。
    /// </summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var lowered = StripTranslationBrackets(value).Normalize(NormalizationForm.FormKC).ToLowerInvariant().Trim();

        // TV Version / TV size / TV edit 是同一种剪短版标记，各平台写法不一，归一成一种再比相似度
        return ShortVersionUnify().Replace(lowered, "tv size");
    }

    /// <summary>
    /// 剥掉标题里所有带汉字的译名括号，不管在中间还是末尾；
    /// 开头括号（艺名自带括号）和版本括号（Live / TV Version 这类）保留。
    /// 「光るなら (若能绽放光芒) (TV Version)」夹在中间的译名也要剥，否则和站内原名对不上。
    /// </summary>
    public static string StripTranslationBrackets(string value)
    {
        var result = TranslationBracket().Replace(value, match =>
            match.Index == 0 || VersionWord().IsMatch(match.Value) ? match.Value : string.Empty).Trim();

        return result.Length > 0 ? result : value.Trim();
    }

    /// <summary>剥掉标题尾部的译名括号；括号里是版本词就原样返回。</summary>
    public static string StripTranslationSuffix(string value)
    {
        var match = TranslationSuffix().Match(value);
        return match.Success && !VersionWord().IsMatch(match.Value) ? value[..match.Index].Trim() : value.Trim();
    }

    private static int Combine(LyricRequest request, string? title, IEnumerable<string>? artists, string? album,
        double? durationSeconds, bool countMissingAsZero)
    {
        var titleScore = Similarity(request.Title, title);

        // 歌名对不上就是别的歌。同专辑其他曲目在歌手、专辑、时长上都能对得很齐，
        // 光靠加权平均拦不住，必须让曲名当硬门槛。
        if (titleScore < TitleGate) return 0;

        // 字符相似度对共同前缀太宽容，"Brave Song" 和 "Bravely You" 能报到 0.87，
        // 因为它们共享 brav 这截开头。拉丁多词标题再补一道词级校验，至少得有一个完整的词一样。
        if (!SharesWord(Normalize(request.Title), Normalize(title))) return 0;

        // 同名不同时长：歌名一样但长度差出 5 秒，基本是另一版、试听或剪辑，直接判 0。
        if (request.DurationSeconds is > 0 && durationSeconds is > 0 &&
            Math.Abs(request.DurationSeconds.Value - durationSeconds.Value) >= DurationZeroSeconds)
        {
            return 0;
        }

        var artistList = artists as IReadOnlyList<string> ?? artists?.ToList();

        var weighted = TitleWeight * titleScore;
        var total = TitleWeight;

        if (artistList is { Count: > 0 })
        {
            total += ArtistWeight;
            weighted += ArtistWeight * BestArtist(request.Artist, artistList);
        }
        else if (countMissingAsZero)
        {
            total += ArtistWeight;
        }

        if (!string.IsNullOrWhiteSpace(album))
        {
            total += AlbumWeight;
            weighted += AlbumWeight * Similarity(request.Album, album);
        }
        else if (countMissingAsZero)
        {
            total += AlbumWeight;
        }

        if (durationSeconds is > 0)
        {
            total += DurationWeight;
            weighted += DurationWeight * DurationSimilarity(request.DurationSeconds, durationSeconds);
        }
        else if (countMissingAsZero)
        {
            total += DurationWeight;
        }

        var penalty = Penalty(request.Title, title);
        return Math.Max(0, (int)Math.Round((weighted / total - penalty) * 100));
    }

    /// <summary>
    /// 1. 版本词互斥：请求不是 TV/Short 版而候选是（或反过来），扣 35 分；伴奏同理扣 40 分。
    /// </summary>
    private static double Penalty(string? requested, string? candidate)
    {
        var penalty = 0.0;
        requested ??= string.Empty;
        candidate ??= string.Empty;

        if (ShortVersionTag().IsMatch(requested) != ShortVersionTag().IsMatch(candidate)) penalty += 0.35;
        if (InstrumentalTag().IsMatch(requested) != InstrumentalTag().IsMatch(candidate)) penalty += 0.40;

        return penalty;
    }

    /// <summary>
    /// 拉丁文多词标题要有足够的共同实词才算同一首。只共享一个 brave 不够，
    /// Brave Song 和 Brave Shine 是两首歌；带版本后缀的同一首要能过，所以按占比算。
    /// 中日文标题不使用空格分词，两边任意一边只有一截时这道门不下判断，交回字符相似度。
    /// </summary>
    private static bool SharesWord(string left, string right)
    {
        var wanted = Tokenize(left);
        if (wanted.Count < 2) return true;

        var offered = Tokenize(right);
        if (offered.Count < 2) return true;

        var total = 0;
        var shared = 0;

        foreach (var word in wanted)
        {
            if (word.Length < 2) continue;

            total += word.Length;
            if (offered.Contains(word)) shared += word.Length;
        }

        return total == 0 || shared * 10 >= total * 6;
    }

    private static HashSet<string> Tokenize(string value)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var start = -1;

        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && char.IsLetterOrDigit(value[i]))
            {
                if (start < 0) start = i;
                continue;
            }

            if (start >= 0)
            {
                words.Add(value[start..i]);
                start = -1;
            }
        }

        return words;
    }

    /// <summary>请求里的歌手可能写了「周杰伦、方文山」，逐个跟候选的每位歌手比，取最高。</summary>
    private static double BestArtist(string? requested, IEnumerable<string>? candidates)
    {
        var wanted = SplitArtists(requested);
        var offered = SplitArtists(candidates);

        var best = 0.0;

        foreach (var one in wanted)
        {
            foreach (var other in offered)
            {
                best = Math.Max(best, Similarity(one, other));
            }
        }

        return best;
    }

    /// <summary>
    /// 拆歌手串时把括号注音也放出来：「Walküre (ワルキューレ)」拆出 Walküre 和 ワルキューレ ——
    /// 站内只写假名（网易云）或只写拉丁名（QQ）的候选都能对上；Jaro 的窗口匹配
    /// 对括号后缀的错位零容忍，整串比过去就是 0。
    /// </summary>
    private static IEnumerable<string> SplitArtists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;

        foreach (var piece in value.Split([',', '，', '、', '/', '&', '＆'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return piece;

            var matches = BracketContent().Matches(piece);

            if (matches.Count == 0) continue;

            foreach (Match match in matches)
            {
                var inner = match.Groups[1].Value.Trim();

                if (inner.Length > 0) yield return inner;
            }

            var bare = string.Join(' ', BracketContent().Replace(piece, " ")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            if (bare.Length > 0) yield return bare;
        }
    }

    private static IEnumerable<string> SplitArtists(IEnumerable<string>? values) =>
        values is null ? [] : values.SelectMany(SplitArtists);

    /// <summary>差 1 秒以内算完全一致，差到 5 秒就完全不算；差到 5 秒在 Combine 里已经直接判 0。</summary>
    private static double DurationSimilarity(double? requested, double? offered)
    {
        if (requested is not > 0 || offered is not > 0) return 0;

        var difference = Math.Abs(requested.Value - offered.Value);

        if (difference <= 1) return 1;
        if (difference >= DurationZeroSeconds) return 0;

        return 1 - (difference - 1) / (DurationZeroSeconds - 1);
    }

    private static double JaroWinkler(string a, string b)
    {
        var jaro = Jaro(a, b);

        if (jaro < 0.7) return jaro;

        var prefix = 0;
        var limit = Math.Min(4, Math.Min(a.Length, b.Length));

        while (prefix < limit && a[prefix] == b[prefix]) prefix++;

        return jaro + prefix * 0.1 * (1 - jaro);
    }

    private static double Jaro(string a, string b)
    {
        var window = Math.Max(0, Math.Max(a.Length, b.Length) / 2 - 1);

        var aMatched = new bool[a.Length];
        var bMatched = new bool[b.Length];
        var matches = 0;

        for (var i = 0; i < a.Length; i++)
        {
            var start = Math.Max(0, i - window);
            var end = Math.Min(i + window + 1, b.Length);

            for (var j = start; j < end; j++)
            {
                if (bMatched[j] || a[i] != b[j]) continue;

                aMatched[i] = true;
                bMatched[j] = true;
                matches++;
                break;
            }
        }

        if (matches == 0) return 0;

        var transpositions = 0;
        var cursor = 0;

        for (var i = 0; i < a.Length; i++)
        {
            if (!aMatched[i]) continue;

            while (!bMatched[cursor]) cursor++;

            if (a[i] != b[cursor]) transpositions++;
            cursor++;
        }

        return (matches / (double)a.Length + matches / (double)b.Length
            + (matches - transpositions / 2.0) / matches) / 3;
    }

    /// <summary>
    /// TV Size / Short / Movie Edit 这类要剪短版标记。
    /// 边界不用 \b：下划线算单词字符，"TV_Size" 会被 \b 判成词内，漏掉版本差异。
    /// </summary>
    [GeneratedRegex(@"(?<![a-z])(tv[\s._-]*(size|ver(sion)?|edit)|short[\s._-]*(ver(sion)?|edit)|movie[\s._-]*edit|game[\s._-]*size)(?![a-z])|TV\s*版",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortVersionTag();

    /// <summary>没有唱人声的版本。边界同理，文件名里的「(Inst_)」要认出来。</summary>
    [GeneratedRegex(@"(?<![a-z])(off[\s._-]*vocal|instrumental|inst[.\s_-]?|karaoke)(?![a-z])|伴奏|纯音乐",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentalTag();

    /// <summary>标题尾部的括号，里面带汉字才可能是译名。</summary>
    [GeneratedRegex(@"\s*[（(][^（）()]*[\p{IsCJKUnifiedIdeographs}][^（）()]*[）)]\s*$")]
    private static partial Regex TranslationSuffix();

    /// <summary>标题里任意位置的括号，里面带汉字才可能是译名。</summary>
    [GeneratedRegex(@"\s*[（(][^（）()]*[\p{IsCJKUnifiedIdeographs}][^（）()]*[）)]")]
    private static partial Regex TranslationBracket();

    /// <summary>剪短版标记的各种写法，归一时统一替换成 tv size。</summary>
    [GeneratedRegex(@"(?<![a-z])tv[\s._-]*(?:size|ver(?:sion)?|edit)(?![a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortVersionUnify();

    /// <summary>这些词说明括号里是版本信息，不是译名。</summary>
    [GeneratedRegex("现场|現場|伴奏|翻唱|混音|重制|重製|倍速|live|remix|cover|acoustic|instrumental",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionWord();

    [GeneratedRegex(@"[（(]([^（）()]+)[)）]")]
    private static partial Regex BracketContent();
}
