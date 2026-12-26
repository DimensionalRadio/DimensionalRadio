using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using System.Xml;
using System.Xml.Linq;
using Lyricify.Lyrics.Parsers;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// 次元电台整合源：把 lrcmux（Deezer 逐词、YouTube Music 行级）和 PetitLyrics（日文同步歌词）
/// 收在同一个来源名下。两个渠道并发查，只交总分更高的一份，右键菜单里也只出现一个来源。
/// </summary>
internal static class IntegratedLyricsSource
{
    private const string SourceName = "次元电台整合源";
    private const int LrcmuxMatchScore = 90;
    private const string LrcmuxUrl = "https://api.lrcmux.dev/get";
    private const string PetitLyricsUrl = "https://p0.petitlyrics.com/api/GetPetitLyricsData.php";
    private const string PetitLyricsAppId = "p1110417";
    private const string PetitLyricsTerminalType = "10";

    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SourceBudget = TimeSpan.FromSeconds(4);
    private static readonly object HttpLock = new();
    private static HttpClient? _http;

    private static HttpClient Http
    {
        get
        {
            lock (HttpLock) return _http ??= CreateHttp();
        }
    }

    public static void DisposeHttp()
    {
        HttpClient? client;
        lock (HttpLock)
        {
            client = _http;
            _http = null;
        }
        client?.Dispose();
    }

    // PetitLyrics 的 LSY 二进制布局，字段位置来自实际抓包。
    private const int LsyKeySwitchFlagOffset = 0x19;
    private const int LsyProtectionIdOffset = 0x1a;
    private const int LsyLineCountOffset = 0x38;
    private const int LsyLineLengthOffset = 0x42;
    private const int LsyPayloadStart = 0xcc;
    private const int LsyMaxLines = 10000;
    private const int LsyWrapCentiseconds = 65536;

    public static string DisplayName() => SourceName;

    public static async Task<SourceHit> FindAsync(LyricRequest request, CleaningOptions options, CancellationToken token)
    {
        var documents = new List<LyricDocument?>(2);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(SourceBudget);

        var tasks = new[]
        {
            FindLrcmuxSafeAsync(request, options, budget.Token),
            FindPetitLyricsSafeAsync(request, options, budget.Token)
        };

        try
        {
            await foreach (var finished in Task.WhenEach(tasks).WithCancellation(budget.Token))
                documents.Add(await finished);
        }
        catch (OperationCanceledException)
        {
            // 到预算时间就先交出已经拿到的结果，慢的那个不等了。
        }

        token.ThrowIfCancellationRequested();

        var best = documents
            .Where(document => document is not null)
            .Cast<LyricDocument>()
            .OrderByDescending(document => LyricQuality.Evaluate(document, request.DurationSeconds).Total)
            .FirstOrDefault();

        return new SourceHit(Source.Integrated, best);
    }

    private static async Task<LyricDocument?> FindLrcmuxSafeAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        try
        {
            return await FindLrcmuxAsync(request, options, token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            LyricsSources.Log?.Invoke($"{SourceName} · lrcmux 取词失败：{exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// lrcmux 按歌名、歌手和时长直接返回增强 LRC；没有时间轴的纯文本不要。
    /// 接口自己完成了匹配，拿不到候选元数据，身份分按“歌名歌手时长都对上、缺专辑”记 90。
    /// </summary>
    private static async Task<LyricDocument?> FindLrcmuxAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        foreach (var (title, artist) in Queries(request))
        {
            var query = new List<string>
            {
                "artist=" + Uri.EscapeDataString(artist),
                "title=" + Uri.EscapeDataString(title),
                "format=lrc",
                "level=word"
            };

            if (request.DurationSeconds is > 0)
                query.Add("duration=" + Math.Round(request.DurationSeconds.Value)
                    .ToString("0", CultureInfo.InvariantCulture));

            using var response = await Http.GetAsync(LrcmuxUrl + "?" + string.Join('&', query), token);
            if (!response.IsSuccessStatusCode) continue;

            var text = await response.Content.ReadAsStringAsync(token);
            if (string.IsNullOrWhiteSpace(text) || !text.Contains('[')) continue;

            var data = LrcParser.Parse(text);
            if (data.Lines is not { Count: > 0 } || !data.Lines.Any(line => line.StartTime is not null)) continue;

            var document = LyricParser.Build(data, SourceName, request.DurationSeconds, options, enhancedLrc: text);
            if (document is not null) return document with { MatchScore = LrcmuxMatchScore };
        }

        return null;
    }

    private static async Task<LyricDocument?> FindPetitLyricsSafeAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        try
        {
            return await FindPetitLyricsAsync(request, options, token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            LyricsSources.Log?.Invoke($"{SourceName} · PetitLyrics 取词失败：{exception.Message}");
            return null;
        }
    }

    private static async Task<LyricDocument?> FindPetitLyricsAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        foreach (var (title, artist) in Queries(request))
        {
            var songs = await RequestPetitAsync(title, artist, request.Album, 3, token);
            if (songs is not { Count: > 0 }) continue;

            var candidates = new List<(PetitSong Song, int Score)>();
            foreach (var song in songs)
            {
                if (string.IsNullOrWhiteSpace(song.LyricsData)) continue;

                var score = LyricMatch.Score(request, song.Title,
                    string.IsNullOrWhiteSpace(song.Artist) ? null : [song.Artist], song.Album,
                    song.DurationMs > 0 ? song.DurationMs / 1000.0 : null);

                if (score >= LyricMatch.MinimumScore) candidates.Add((song, score));
            }

            foreach (var (song, score) in candidates.OrderByDescending(entry => entry.Score))
            {
                var lrc = await DecodePetitAsync(song, title, artist, request.Album, token);
                if (lrc is null) continue;

                var data = LrcParser.Parse(lrc);
                var document = LyricParser.Build(data, SourceName, request.DurationSeconds, options, enhancedLrc: lrc);
                if (document is not null) return document with { MatchScore = score };
            }
        }

        return null;
    }

    /// <summary>返回的可能是逐词 XML、两段拼起来的行同步 LSY，或者纯文本；只有前两种有轴。</summary>
    private static async Task<string?> DecodePetitAsync(PetitSong song, string title, string artist, string? album,
        CancellationToken token)
    {
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(song.LyricsData);
        }
        catch (FormatException)
        {
            return null;
        }

        if (raw.Length == 0) return null;

        if (Array.IndexOf(raw, (byte)0) >= 0 || !Utf8.IsValid(raw))
        {
            var timings = DecodeLsyTimings(raw);
            if (timings is null) return null;

            var text = await FetchPetitTextAsync(title, artist, album, song.LyricsId, token);
            return text is null ? null : JoinLineSync(timings, text);
        }

        var xml = Encoding.UTF8.GetString(raw).TrimStart('\uFEFF').TrimStart();
        if (!xml.StartsWith("<wsy", StringComparison.OrdinalIgnoreCase)) return null;

        return DecodeWordSync(xml);
    }

    private static async Task<string?> FetchPetitTextAsync(string title, string artist, string? album,
        string lyricsId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(lyricsId)) return null;

        var songs = await RequestPetitAsync(title, artist, album, 1, token);

        // 第二段必须钉死同一个 lyricsId，不然可能拼到另一个录音版本上。
        var match = songs?.FirstOrDefault(song => string.Equals(song.LyricsId, lyricsId, StringComparison.Ordinal));
        if (match is null || string.IsNullOrWhiteSpace(match.LyricsData)) return null;

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(match.LyricsData);
        }
        catch (FormatException)
        {
            return null;
        }

        if (raw.Length == 0 || Array.IndexOf(raw, (byte)0) >= 0 || !Utf8.IsValid(raw)) return null;

        var text = Encoding.UTF8.GetString(raw).TrimStart('\uFEFF');
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static async Task<List<PetitSong>?> RequestPetitAsync(string title, string artist, string? album,
        int lyricsType, CancellationToken token)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["clientAppId"] = PetitLyricsAppId,
            ["terminalType"] = PetitLyricsTerminalType,
            ["lyricsType"] = lyricsType.ToString(CultureInfo.InvariantCulture),
            ["key_title"] = title,
            ["key_artist"] = artist,
            ["key_album"] = album ?? string.Empty
        });

        using var response = await Http.PostAsync(PetitLyricsUrl, form, token);
        if (!response.IsSuccessStatusCode) return null;

        var xml = await response.Content.ReadAsStringAsync(token);

        try
        {
            var root = XDocument.Parse(xml);
            return root.Descendants("song").Select(ParsePetitSong).ToList();
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static PetitSong ParsePetitSong(XElement element)
    {
        var duration = ParseInt(element.Element("duration")?.Value) ?? 0;

        return new PetitSong(
            (element.Element("lyricsId")?.Value ?? string.Empty).Trim(),
            (element.Element("title")?.Value ?? string.Empty).Trim(),
            (element.Element("artist")?.Value ?? string.Empty).Trim(),
            (element.Element("album")?.Value ?? string.Empty).Trim(),
            duration,
            (element.Element("lyricsData")?.Value ?? string.Empty).Trim());
    }

    private static int? ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    /// <summary>LSY 只带每行时间，字要另取一份纯文本，按行数和顺序一一对上。</summary>
    private static string? JoinLineSync(int[] timings, string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        while (lines.Count > timings.Length && lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        if (lines.Count != timings.Length) return null;

        var builder = new StringBuilder();
        for (var i = 0; i < timings.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;

            builder.Append('[').Append(LyricParser.FormatTime(timings[i])).Append(']').Append(line).Append('\n');
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    /// <summary>逐词 XML：每行以首词起点为准，行尾用最后一个词的结束时间。</summary>
    private static string? DecodeWordSync(string xml)
    {
        try
        {
            var document = XDocument.Parse(xml);
            var timed = new List<WordSyncLine>();

            foreach (var line in document.Descendants("line"))
            {
                var words = new List<WordSyncWord>();

                foreach (var word in line.Elements("word"))
                {
                    var start = ParseInt(word.Element("starttime")?.Value);
                    var text = word.Element("wordstring")?.Value ?? string.Empty;
                    if (start is null || text.Length == 0) continue;

                    var end = ParseInt(word.Element("endtime")?.Value) ?? start.Value;
                    words.Add(new WordSyncWord(Math.Max(0, start.Value), Math.Max(0, end), text));
                }

                if (words.Count == 0) continue;

                words.Sort((left, right) => left.StartMs.CompareTo(right.StartMs));
                timed.Add(new WordSyncLine(line.Element("linestring")?.Value ?? string.Empty, words));
            }

            timed.Sort((left, right) => left.Words[0].StartMs.CompareTo(right.Words[0].StartMs));

            var builder = new StringBuilder();
            foreach (var line in timed) AppendWordSyncLine(builder, line);

            return builder.Length > 0 ? builder.ToString() : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static void AppendWordSyncLine(StringBuilder builder, WordSyncLine line)
    {
        var text = line.Text.Trim();
        if (text.Length == 0) text = string.Concat(line.Words.Select(word => word.Text)).Trim();
        if (text.Length == 0) return;

        var start = line.Words[0].StartMs;
        var aligned = AlignWordTexts(text, line.Words.Select(word => word.Text).ToList());

        if (aligned is null)
        {
            builder.Append('[').Append(LyricParser.FormatTime(start)).Append(']').Append(text).Append('\n');
            return;
        }

        builder.Append('[').Append(LyricParser.FormatTime(start)).Append(']');

        for (var i = 0; i < line.Words.Count; i++)
            builder.Append('<').Append(LyricParser.FormatTime(line.Words[i].StartMs)).Append('>').Append(aligned[i]);

        var end = line.Words.Max(word => word.EndMs);
        if (end > start) builder.Append('<').Append(LyricParser.FormatTime(end)).Append('>');
        builder.Append('\n');
    }

    /// <summary>把 linestring 里的空格分回各个词，保证拼毫秒标签后正文和原行一字不差。</summary>
    private static List<string>? AlignWordTexts(string lineText, List<string> words)
    {
        if (string.Concat(words) == lineText) return words;

        var aligned = new List<string>(words.Count);
        var cursor = 0;

        foreach (var word in words)
        {
            if (word.Length == 0)
            {
                aligned.Add(string.Empty);
                continue;
            }

            var position = lineText.IndexOf(word, cursor, StringComparison.Ordinal);
            if (position < 0) return null;

            var item = word;
            var gap = lineText[cursor..position];
            if (gap.Length > 0)
            {
                if (aligned.Count > 0) aligned[^1] += gap;
                else item = gap + item;
            }

            aligned.Add(item);
            cursor = position + word.Length;
        }

        if (cursor < lineText.Length && aligned.Count > 0) aligned[^1] += lineText[cursor..];
        return string.Concat(aligned) == lineText ? aligned : null;
    }

    private static int[]? DecodeLsyTimings(byte[] raw)
    {
        if (raw.Length < LsyPayloadStart) return null;

        var declaredLines = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(LsyLineCountOffset));
        if (declaredLines is 0 or > LsyMaxLines) return null;

        var lineCount = (int)declaredLines;
        var end = LsyPayloadStart + 2L * lineCount;
        if (raw.Length < end) return null;

        var lineLength = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(LsyLineLengthOffset));
        if (lineLength > 0 && raw.Length != LsyPayloadStart + 2L * lineCount + (long)lineLength * lineCount)
            return null;

        var key = DeriveLsyKey(
            BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(LsyProtectionIdOffset)),
            raw[LsyKeySwitchFlagOffset] != 0);

        var timings = new int[lineCount];
        var wraps = 0;
        var previous = 0;

        for (var i = 0; i < lineCount; i++)
        {
            var centiseconds = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(LsyPayloadStart + 2 * i)) ^ key;

            // u16 时间戳大约 10.9 分钟就会回绕，按原始顺序重新进位。
            if (i > 0 && centiseconds < previous) wraps++;
            previous = centiseconds;

            var milliseconds = (centiseconds + (long)wraps * LsyWrapCentiseconds) * 10;
            if (milliseconds > int.MaxValue) return null;
            timings[i] = (int)milliseconds;
        }

        return timings;
    }

    private static ushort DeriveLsyKey(ushort protectionId, bool switchFlag)
    {
        if (!switchFlag) return protectionId;

        uint key = protectionId;
        var permuted = (key & 0x0003u)
                       | ((key & 0x000cu) << 2)
                       | ((key & 0x0030u) >> 2)
                       | ((key & 0x00c0u) << 2)
                       | ((key & 0x0300u) >> 2)
                       | ((key & 0x0c00u) << 2)
                       | ((key & 0x3000u) >> 2)
                       | (key & 0xc000u);

        return (ushort)permuted;
    }

    private static IEnumerable<(string Title, string Artist)> Queries(LyricRequest request)
    {
        var title = LyricsSourcePolicy.CleanTitle(request);
        var artist = string.Join(" ", LyricCleaning.SplitArtists(request.Artist)
            .Select(value => LyricsSourcePolicy.CleanArtistName(value, request)));

        if (string.IsNullOrWhiteSpace(artist)) artist = request.Artist;

        var cleaned = (Title: string.IsNullOrWhiteSpace(title) ? request.Title : title, Artist: artist);
        yield return cleaned;

        if (!string.Equals(cleaned.Title, request.Title, StringComparison.Ordinal)
            || !string.Equals(cleaned.Artist, request.Artist, StringComparison.Ordinal))
        {
            yield return (request.Title, request.Artist);
        }
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = HttpTimeout
        };

        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "DimensionalRadio/1.0 (https://github.com/DimensionalRadio/DimensionalRadio)");
        return client;
    }

    private sealed record PetitSong(
        string LyricsId,
        string Title,
        string Artist,
        string Album,
        int DurationMs,
        string LyricsData);

    private sealed record WordSyncLine(string Text, List<WordSyncWord> Words);

    private sealed record WordSyncWord(int StartMs, int EndMs, string Text);
}