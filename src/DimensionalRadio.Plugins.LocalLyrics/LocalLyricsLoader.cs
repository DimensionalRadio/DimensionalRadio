// 本地歌词/字幕文件解码、解密与解析器：
// - 字幕（.ass / .ssa / .srt）：先经 SubtitleTextConverter 转为标准或增强型 LRC
// - 加密歌词（.krc / .qrc）：依托 Lyricify.Lyrics.Helper 上游解密器（含 QQ 客户端 QMC1 缓存解包）
// - 标准与逐字歌词（.lrc / .yrc）：统一解析为宿主 LyricDocument，并自动合并同目录翻译/罗马音伴随文件
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DimensionalRadio.Plugins.Shared;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Parsers;
using KrcDecrypter = Lyricify.Lyrics.Decrypter.Krc.Decrypter;
using QrcDecrypter = Lyricify.Lyrics.Decrypter.Qrc.Decrypter;

namespace DimensionalRadio.Plugins.LocalLyrics;

internal static class LocalLyricsLoader
{
    private const double TailSeconds = 5.0;
    private const int QmcHeaderBytes = 11;

    private static readonly byte[] QmcHeader =
        [0x98, 0x25, 0xB0, 0xAC, 0xE3, 0x02, 0x83, 0x68, 0xE8, 0xFC, 0x6C];

    private static readonly byte[] Qmc1Key =
    [
        0xc3, 0x4a, 0xd6, 0xca, 0x90, 0x67, 0xf7, 0x52, 0xd8, 0xa1, 0x66, 0x62, 0x9f, 0x5b, 0x09, 0x00,
        0xc3, 0x5e, 0x95, 0x23, 0x9f, 0x13, 0x11, 0x7e, 0xd8, 0x92, 0x3f, 0xbc, 0x90, 0xbb, 0x74, 0x0e,
        0xc3, 0x47, 0x74, 0x3d, 0x90, 0xaa, 0x3f, 0x51, 0xd8, 0xf4, 0x11, 0x84, 0x9f, 0xde, 0x95, 0x1d,
        0xc3, 0xc6, 0x09, 0xd5, 0x9f, 0xfa, 0x66, 0xf9, 0xd8, 0xf0, 0xf7, 0xa0, 0x90, 0xa1, 0xd6, 0xf3,
        0xc3, 0xf3, 0xd6, 0xa1, 0x90, 0xa0, 0xf7, 0xf0, 0xd8, 0xf9, 0x66, 0xfa, 0x9f, 0xd5, 0x09, 0xc6,
        0xc3, 0x1d, 0x95, 0xde, 0x9f, 0x84, 0x11, 0xf4, 0xd8, 0x51, 0x3f, 0xaa, 0x90, 0x3d, 0x74, 0x47,
        0xc3, 0x0e, 0x74, 0xbb, 0x90, 0xbc, 0x3f, 0x92, 0xd8, 0x7e, 0x11, 0x13, 0x9f, 0x23, 0x95, 0x5e,
        0xc3, 0x00, 0x09, 0x5b, 0x9f, 0x62, 0x66, 0xa1, 0xd8, 0x52, 0xf7, 0x67, 0x90, 0xca, 0xd6, 0x4a
    ];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Regex EnhancedWordRegex = new(
        @"<(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LrcLineRegex = new(
        @"^((?:\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\])+)(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LrcTagRegex = new(
        @"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex YrcLineRegex = new(
        @"^\s*\[\d+,\d+\]\(-?\d+,\d+,\d+\)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex KrcLineRegex = new(
        @"^\s*\[\d+,\d+\]<-?\d+,\d+,\d+>",
        RegexOptions.Compiled | RegexOptions.Multiline);

    // KRC 把译文和罗马音塞在 [language:base64] 里；type=1 是译文，type=2 才是罗马音。
    private static readonly Regex KrcLanguageRegex = new(
        @"^\[language:([A-Za-z0-9+/=]+)\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly Regex QrcLineRegex = new(
        @"^\s*\[\d+,\d+\][^\r\n]*\(-?\d+,\d+\)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    // QQ 音乐缓存里的 qrc 解密出来是整份 XML，歌词正文塞在 LyricContent 属性里。
    // XML 规范会把属性里的换行压成空格，所以得先把正文抠出来再交给解析器。
    // 有些歌词正文自己带未转义的英文引号，不能用第一个引号收尾，得认到属性闭合的 "/> 或 ">。
    private static readonly Regex QrcContentRegex = new(
        "LyricContent=\"([\\s\\S]*?)\"\\s*/?>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 罗马音伴随文件是 QRC 行格式：[开始,时长]音节(开始,时长)…，没有时间轴以外的结构。
    private static readonly Regex QrcMapLineRegex = new(
        @"^\[(\d+),\d+\](.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex QrcWordTagRegex = new(
        @"\(\d+,\d+\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SpaceRegex = new(@"\s+", RegexOptions.Compiled);

    static LocalLyricsLoader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>从本地文件加载并解析为宿主 LyricDocument，自动处理伴随译文/罗马音。</summary>
    public static LyricDocument ParseFile(string filePath, string? sourceLabel = null)
    {
        if (!File.Exists(filePath)) throw new PluginException("文件不存在");

        var bytes = File.ReadAllBytes(filePath);
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var (transMap, romaMap) = ReadCompanionMaps(filePath);
        var label = sourceLabel ?? $"本地 · {Path.GetFileName(filePath)}";

        // ASS/SSA 优先走按 Style 标签的三轨结构化合并（原文 + 译文 + 罗马音），保留真实 End 时间与逐字标签。
        if (ext is ".ass" or ".ssa")
        {
            var rawAss = Decode(bytes);
            var assDoc = TryBuildAssDocument(rawAss, label, transMap, romaMap);
            if (assDoc is not null && assDoc.Lines.Count > 0) return assDoc;
        }

        var text = LoadText(ext, bytes);
        if (string.IsNullOrWhiteSpace(text))
            throw new PluginException("无法识别或解密该歌词/字幕文件");

        var doc = ParseText(text, label, transMap, romaMap);
        if (doc is null || doc.Lines.Count == 0)
            throw new PluginException("文件中没有有效的时间轴歌词行");

        return doc;
    }

    private static LyricDocument? TryBuildAssDocument(string rawAss, string source,
        SortedDictionary<int, string>? extTrans, SortedDictionary<int, string>? extRoma)
    {
        var cues = SubtitleTextConverter.TryParseAssCues(rawAss);
        if (cues is null || cues.Count == 0) return null;

        var mains = cues.Where(c => c.Role == SubtitleTextConverter.AssTrackRole.Main).OrderBy(c => c.StartMs).ToList();
        var transList = cues.Where(c => c.Role == SubtitleTextConverter.AssTrackRole.Translation).OrderBy(c => c.StartMs).ToList();
        var romaList = cues.Where(c => c.Role == SubtitleTextConverter.AssTrackRole.Romanization).OrderBy(c => c.StartMs).ToList();

        // 若整份 ASS 全被识别成单一翻译/罗马音轨（极少见），回退把它当主轨显示，别变空文档。
        if (mains.Count == 0)
        {
            mains = transList.Count > 0 ? transList : romaList;
            transList = [];
            romaList = [];
        }

        // 若没有分轨 Style（全是单一 Default 样式），按同时间戳（±20ms）合并双语。
        if (transList.Count == 0 && romaList.Count == 0)
        {
            var merged = new List<(SubtitleTextConverter.AssCue Main, string? Trans)>();
            foreach (var cue in mains)
            {
                if (merged.Count > 0 && Math.Abs(merged[^1].Main.StartMs - cue.StartMs) <= 20 && merged[^1].Trans is null)
                    merged[^1] = (merged[^1].Main, cue.Text);
                else
                    merged.Add((cue, null));
            }

            var fallbackLines = merged.Select(m => new LyricLine(
                m.Main.StartMs / 1000.0,
                Math.Max(m.Main.StartMs / 1000.0 + 0.1, m.Main.EndMs / 1000.0),
                m.Main.Text,
                Secondary(m.Trans) ?? MatchNearby(extTrans, (int)m.Main.StartMs),
                MatchNearby(extRoma, (int)m.Main.StartMs),
                m.Main.Words)).ToList();
            return new LyricDocument(fallbackLines, source);
        }

        // 三轨按起始时间 ±250ms 贴合合并。
        var lines = new List<LyricLine>(mains.Count);
        foreach (var main in mains)
        {
            var trans = Secondary(FindNearestCue(transList, main.StartMs)) ?? MatchNearby(extTrans, (int)main.StartMs);
            var roma = Secondary(FindNearestCue(romaList, main.StartMs)) ?? MatchNearby(extRoma, (int)main.StartMs);
            lines.Add(new LyricLine(
                main.StartMs / 1000.0,
                Math.Max(main.StartMs / 1000.0 + 0.1, main.EndMs / 1000.0),
                main.Text,
                trans,
                roma,
                main.Words));
        }

        return new LyricDocument(lines, source);
    }

    private static string? FindNearestCue(List<SubtitleTextConverter.AssCue> list, long targetMs)
    {
        if (list.Count == 0) return null;

        string? best = null;
        var bestDiff = 251L;
        foreach (var item in list)
        {
            var diff = Math.Abs(item.StartMs - targetMs);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = item.Text;
            }
            if (item.StartMs > targetMs + 250) break;
        }

        return best;
    }

    /// <summary>按扩展名取纯文本：QRC/KRC 调上游解密，字幕归一化成 LRC，其余自动探测编码。</summary>
    public static string? LoadText(string ext, byte[] bytes) => ext switch
    {
        ".qrc" => DecryptQrc(bytes),
        ".krc" => DecryptKrc(bytes),
        ".srt" or ".ass" or ".ssa" => SubtitleTextConverter.TryConvert(Decode(bytes)),
        _ => Decode(bytes)
    };

    private static LyricDocument? ParseText(string text, string source,
        SortedDictionary<int, string>? extTrans, SortedDictionary<int, string>? extRoma)
    {
        // 1. 优先识别逐字格式（YRC / KRC / QRC）交给上游 Lyricify 解析器
        if (YrcLineRegex.IsMatch(text))
            return ConvertLyricifyData(YrcParser.Parse(text), source, extTrans, extRoma);

        if (KrcLineRegex.IsMatch(text))
        {
            var embedded = ParseKrcLanguages(text);
            return ConvertLyricifyData(KrcParser.Parse(text), source, extTrans, extRoma,
                embedded.Translation, embedded.Romanization);
        }

        // 缓存里的 qrc 是 XML 外壳，先把 LyricContent 抠出来，按正文解析。
        if (text.Contains("LyricContent=", StringComparison.OrdinalIgnoreCase))
        {
            var lyricContent = QrcContentRegex.Match(text);
            if (lyricContent.Success)
                return ConvertLyricifyData(QrcParser.Parse(lyricContent.Groups[1].Value), source, extTrans, extRoma);
        }

        if (QrcLineRegex.IsMatch(text))
            return ConvertLyricifyData(QrcParser.Parse(text), source, extTrans, extRoma);

        // 2. 标准 / 增强型 LRC（含 ASS 转换出来的逐字 LRC，及同时间戳双语自动合并）
        return ParseLrc(text, source, extTrans, extRoma);
    }

    /// <summary>
    /// KRC 的 [language:base64] 里按 type 分轨：0 原文、1 译文、2 音译。
    /// 只取 1 和 2；字段缺、行数不对都由调用方兜住。
    /// </summary>
    private static (IReadOnlyList<string>? Translation, IReadOnlyList<string>? Romanization)
        ParseKrcLanguages(string text)
    {
        var match = KrcLanguageRegex.Match(text);
        if (!match.Success) return (null, null);

        try
        {
            using var document = JsonDocument.Parse(
                Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value)));
            if (!document.RootElement.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                return (null, null);
            }

            IReadOnlyList<string>? translation = null;
            IReadOnlyList<string>? romanization = null;

            foreach (var entry in content.EnumerateArray())
            {
                if (!entry.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number) continue;

                var lines = ReadLanguageLines(entry);
                if (lines.Count == 0) continue;

                if (type.GetInt32() == 1) translation ??= lines;
                else if (type.GetInt32() == 2) romanization ??= lines;
            }

            return (translation, romanization);
        }
        catch
        {
            return (null, null);
        }
    }

    private static List<string> ReadLanguageLines(JsonElement entry)
    {
        var lines = new List<string>();
        if (!entry.TryGetProperty("lyricContent", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return lines;
        }

        foreach (var line in content.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Array)
            {
                lines.Add(string.Empty);
                continue;
            }

            var builder = new StringBuilder();
            foreach (var part in line.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String) builder.Append(part.GetString());
            }

            lines.Add(builder.ToString());
        }

        return lines;
    }

    private static LyricDocument? ConvertLyricifyData(LyricsData? data, string source,
        SortedDictionary<int, string>? extTrans, SortedDictionary<int, string>? extRoma,
        IReadOnlyList<string>? embeddedTrans = null, IReadOnlyList<string>? embeddedRoma = null)
    {
        if (data?.Lines is not { Count: > 0 } rawLines) return null;

        // 制作署名行先收一份，后面排序过滤丢了也不影响宿主识别创作者。
        var credits = CreditLines.Collect(rawLines.Select(line => line.Text));

        // KRC 的 [language] 按行对齐；行数对不上就不硬套，免得译文整体错位。
        var embeddedTransByStart = MapEmbedded(rawLines, embeddedTrans);
        var embeddedRomaByStart = MapEmbedded(rawLines, embeddedRoma);

        // 空行先拿文本排掉：逐字行的开始时间是取第一个音节的，空行没音节会直接抛异常。
        var ordered = rawLines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .Where(l => l is not SyllableLineInfo syllable || syllable.Syllables is { Count: > 0 })
            .Where(l => l.StartTime is not null)
            .OrderBy(l => l.StartTime!.Value)
            .ToList();
        if (ordered.Count == 0) return null;

        var result = new List<LyricLine>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var cur = ordered[i];
            var startMs = cur.StartTime!.Value;
            var endMs = cur.EndTime is { } e && e > startMs
                ? e
                : i + 1 < ordered.Count ? ordered[i + 1].StartTime!.Value : startMs + (int)(TailSeconds * 1000);

            var words = new List<LyricWord>();
            if (cur is SyllableLineInfo syllableLine && syllableLine.Syllables is { Count: > 0 })
            {
                foreach (var s in syllableLine.Syllables)
                {
                    if (string.IsNullOrEmpty(s.Text)) continue;
                    words.Add(new LyricWord(s.StartTime / 1000.0, s.EndTime / 1000.0, s.Text));
                }
            }

            var translation = MatchNearby(extTrans, startMs);
            if (translation is null) translation = Secondary(embeddedTransByStart.GetValueOrDefault(startMs));
            var romanization = MatchNearby(extRoma, startMs);
            if (romanization is null) romanization = Secondary(embeddedRomaByStart.GetValueOrDefault(startMs));

            result.Add(new LyricLine(startMs / 1000.0, Math.Max(startMs / 1000.0 + 0.1, endMs / 1000.0),
                cur.Text!.Trim(), translation, romanization, words));
        }

        return new LyricDocument(result, source) { Credits = credits };
    }

    /// <summary>把 KRC 内嵌的逐行译文/音译按开始时间挂到原始行上；行数不一致直接放弃。</summary>
    private static Dictionary<int, string> MapEmbedded(IReadOnlyList<ILineInfo> rawLines,
        IReadOnlyList<string>? lines)
    {
        var map = new Dictionary<int, string>();
        if (lines is null || lines.Count != rawLines.Count) return map;

        for (var i = 0; i < rawLines.Count; i++)
        {
            if (rawLines[i].StartTime is { } start) map.TryAdd(start, lines[i]);
        }

        return map;
    }

    private static LyricDocument? ParseLrc(string text, string source,
        SortedDictionary<int, string>? extTrans, SortedDictionary<int, string>? extRoma)
    {
        var entries = new List<(int StartMs, string Text, List<LyricWord> Words)>();

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var match = LrcLineRegex.Match(line);
            if (!match.Success) continue;

            var tags = LrcTagRegex.Matches(match.Groups[1].Value);
            var body = match.Groups[2].Value.Trim();
            if (body.Length == 0) continue;

            var (plain, words) = ExtractEnhancedWords(body);
            if (string.IsNullOrWhiteSpace(plain)) continue;

            foreach (Match tag in tags)
            {
                var startMs = ParseTagMs(tag);
                entries.Add((startMs, plain, words));
            }
        }

        if (entries.Count == 0) return null;

        var credits = CreditLines.Collect(entries.Select(entry => entry.Text));

        // 同一时间戳出现两行（常见于双语 LRC / 双语 ASS）：第一行主歌词，第二行自动合并为译文。
        entries.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        var merged = new List<(int StartMs, string Text, string? Trans, List<LyricWord> Words)>();
        foreach (var item in entries)
        {
            if (merged.Count > 0 && Math.Abs(merged[^1].StartMs - item.StartMs) <= 20 && merged[^1].Trans is null)
            {
                var prev = merged[^1];
                merged[^1] = (prev.StartMs, prev.Text, item.Text, prev.Words);
            }
            else
            {
                merged.Add((item.StartMs, item.Text, null, item.Words));
            }
        }

        var lines = new List<LyricLine>(merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            var cur = merged[i];
            var start = cur.StartMs / 1000.0;
            var end = i + 1 < merged.Count
                ? merged[i + 1].StartMs / 1000.0
                : start + TailSeconds;
            if (cur.Words.Count > 0 && cur.Words[^1].End > end)
                end = cur.Words[^1].End;

            var trans = Secondary(cur.Trans) ?? MatchNearby(extTrans, cur.StartMs);
            var roma = MatchNearby(extRoma, cur.StartMs);
            lines.Add(new LyricLine(start, Math.Max(start + 0.1, end), cur.Text, trans, roma, cur.Words));
        }

        return new LyricDocument(lines, source) { Credits = credits };
    }

    private static (string Plain, List<LyricWord> Words) ExtractEnhancedWords(string body)
    {
        var matches = EnhancedWordRegex.Matches(body);
        if (matches.Count == 0) return (body.Trim(), []);

        var words = new List<LyricWord>(matches.Count);
        var plain = new StringBuilder();
        for (var i = 0; i < matches.Count; i++)
        {
            var cur = matches[i];
            var startMs = ParseTagMs(cur);
            var segStart = cur.Index + cur.Length;
            var segEnd = i + 1 < matches.Count ? matches[i + 1].Index : body.Length;
            var seg = body[segStart..segEnd];
            if (seg.Length == 0) continue;

            var endMs = i + 1 < matches.Count ? ParseTagMs(matches[i + 1]) : startMs + 300;
            if (endMs <= startMs) endMs = startMs + 100;
            words.Add(new LyricWord(startMs / 1000.0, endMs / 1000.0, seg));
            plain.Append(seg);
        }

        return (plain.ToString().Trim(), words);
    }

    private static int ParseTagMs(Match match)
    {
        var min = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var sec = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var frac = match.Groups[3].Value;
        var ms = frac.Length == 0 ? 0 : int.Parse(frac, CultureInfo.InvariantCulture) * (frac.Length switch
        {
            1 => 100,
            2 => 10,
            _ => 1
        });
        return min * 60_000 + sec * 1_000 + ms;
    }

    private static (SortedDictionary<int, string>? Trans, SortedDictionary<int, string>? Roma) ReadCompanionMaps(string mainPath)
    {
        var dir = Path.GetDirectoryName(mainPath);
        if (string.IsNullOrEmpty(dir)) return (null, null);

        var baseName = Path.GetFileNameWithoutExtension(mainPath);
        if (baseName.EndsWith("_qm", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^3];

        SortedDictionary<int, string>? trans = null;
        SortedDictionary<int, string>? roma = null;

        (string Suffix, bool IsRoma)[] companions =
        [
            (".tlyric", false),
            ("_qmts.qrc", false),
            ("_qmts_tw.qrc", false),
            (".romalrc", true),
            ("_qmRoma.qrc", true)
        ];

        foreach (var (suffix, isRoma) in companions)
        {
            var path = Path.Combine(dir, baseName + suffix);
            if (!File.Exists(path)) continue;
            try
            {
                var text = LoadText(Path.GetExtension(path).ToLowerInvariant(), File.ReadAllBytes(path));
                if (string.IsNullOrWhiteSpace(text)) continue;

                var map = BuildTimeMap(text);
                if (isRoma) roma ??= map;
                else trans ??= map;
            }
            catch
            {
                // 单个伴随文件失败不影响主歌词。
            }
        }

        return (trans, roma);
    }

    private static SortedDictionary<int, string>? BuildTimeMap(string text)
    {
        // QQ 音乐缓存的 _qmts.qrc / _qmRoma.qrc 外面也包着 XML，先把 LyricContent 抠出来，避免第一句和最后一句被吞。
        if (text.Contains("LyricContent=", StringComparison.OrdinalIgnoreCase))
        {
            var lyricContent = QrcContentRegex.Match(text);
            if (lyricContent.Success) text = lyricContent.Groups[1].Value;
        }

        var map = new SortedDictionary<int, string>();
        void Put(int ts, string value)
        {
            if (!map.TryGetValue(ts, out var existing) ||
                (Secondary(existing) is null && Secondary(value) is not null))
            {
                map[ts] = value;
            }
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var lrc = LrcLineRegex.Match(line);
            if (lrc.Success)
            {
                var body = EnhancedWordRegex.Replace(lrc.Groups[2].Value, string.Empty).Trim();
                foreach (Match tag in LrcTagRegex.Matches(lrc.Groups[1].Value))
                    Put(ParseTagMs(tag), body);
                continue;
            }

            // QQ 缓存的罗马音伴随文件是 QRC 行格式，词被 (开始,时长) 切碎，去掉时间标签拼回整行。
            // 空占位行也要留着占坑，避免前面紧贴的词/曲/编曲署名行把第一句正文的罗马音错借走。
            var qrc = QrcMapLineRegex.Match(line);
            if (!qrc.Success) continue;

            var qrcBody = SpaceRegex.Replace(QrcWordTagRegex.Replace(qrc.Groups[2].Value, string.Empty), " ").Trim();
            Put(int.Parse(qrc.Groups[1].Value, CultureInfo.InvariantCulture), qrcBody);
        }

        return map.Values.Any(v => Secondary(v) is not null) ? map : null;
    }

    private static string? MatchNearby(SortedDictionary<int, string>? map, int startMs)
    {
        if (map is null || map.Count == 0) return null;
        if (map.TryGetValue(startMs, out var exact)) return Secondary(exact);

        // 在 ±250ms 窗口里找距离最近的一条，而不是遇到第一条就返回——
        // 否则 QQ 歌词开头词/曲/编曲的 "//" 占位行（仅早几十毫秒）会把第一句真译文截胡。
        var bestDiff = 251;
        string? bestValue = null;
        foreach (var (k, v) in map)
        {
            if (k > startMs + 250) break;
            var diff = Math.Abs(k - startMs);
            if (diff < bestDiff || (diff == bestDiff && Secondary(bestValue) is null && Secondary(v) is not null))
            {
                bestDiff = diff;
                bestValue = v;
            }
        }

        return Secondary(bestValue);
    }

    /// <summary>译文/音译里 trim 完只剩 // 或 \\ 的，是源拿来标"这行没有内容"，按没给处理。</summary>
    private static string? Secondary(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() is "//" or "\\\\" ? null : value;

    private static string? DecryptQrc(byte[] bytes)
    {
        try
        {
            if (bytes.AsSpan().StartsWith(QmcHeader))
            {
                if (bytes.Length <= QmcHeaderBytes) return null;
                var data = (byte[])bytes.Clone();
                for (var i = 0; i < data.Length; i++)
                {
                    var index = i > 0x7FFF ? i % 0x7FFF & 0x7F : i & 0x7F;
                    data[i] ^= Qmc1Key[index];
                }

                var decrypted = QrcDecrypter.DecryptLyrics(
                    Convert.ToHexString(data, QmcHeaderBytes, data.Length - QmcHeaderBytes));
                return string.IsNullOrWhiteSpace(decrypted) ? null : decrypted;
            }

            var hex = Decode(bytes).Trim();
            if (hex.Length < 32 || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit)) return null;
            var text = QrcDecrypter.DecryptLyrics(hex);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static string? DecryptKrc(byte[] bytes)
    {
        try
        {
            var text = KrcDecrypter.DecryptLyrics(Convert.ToBase64String(bytes));
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }
}
