using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DimensionalRadio.Plugins.Hitokoto;

/// <summary>一条一言语录及其来源信息。</summary>
internal sealed record HitokotoQuote(string Text, string From, string FromWho)
{
    public string SourceLine
    {
        get
        {
            var hasFrom = !string.IsNullOrWhiteSpace(From);
            var hasWho = !string.IsNullOrWhiteSpace(FromWho);
            return (hasFrom, hasWho) switch
            {
                (true, true) => $"—— 《{From.Trim()}》 · {FromWho.Trim()}",
                (true, false) => $"—— 《{From.Trim()}》",
                (false, true) => $"—— {FromWho.Trim()}",
                _ => string.Empty
            };
        }
    }

    public string FormatForCopy(bool includeSource) =>
        includeSource && !string.IsNullOrEmpty(SourceLine)
            ? $"{Text}\n{SourceLine}"
            : Text;
}

/// <summary>拉取 v1.hitokoto.cn 公开接口；断网或限流时无缝退回内置精选离线句库。</summary>
internal static class HitokotoClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static int _lastFallbackIndex = -1;

    public static string CustomQuotesPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "hitokoto", "custom-quotes.txt");

    private static readonly HitokotoQuote EmptyCustomHint =
        new("自定义句库还是空的，右键打开「编辑自定义句子」添加你喜欢的句子吧", "桌面一言", string.Empty);

    private static readonly HitokotoQuote[] FallbackQuotes =
    [
        new("人没有牺牲就什么都得不到，为了得到什么东西，就必须付出同等的代价。", "钢之炼金术师", "爱德华·艾尔利克"),
        new("连你自己的选择都不相信的话，那还有谁会相信你呢？", "命运石之门", "冈部伦太郎"),
        new("一切都是命运石之门的选择。", "命运石之门", "冈部伦太郎"),
        new("世界上没有偶然，有的只是必然。", "xxxHOLiC", "壹原侑子"),
        new("我们所度过的每个平凡的日常，也许就是连续发生的奇迹。", "日常", "东云名乃"),
        new("真正重要的东西，总是没有的人比拥有的人更清楚。", "银魂", "坂田银时"),
        new("星光不问赶路人，时光不负有心人。", "次元电台", string.Empty),
        new("就算世界终结，音乐也不会停止。", "Angel Beats!", string.Empty),
        new("我在这里，你在那里，这就是我们的世界。", "CLANNAD", "古河渚"),
        new("重要的不是过去发生了什么，而是现在你想要做什么。", "刀剑神域", "桐人"),
        new("如果声音有形状，那一定是温柔的颜色。", "声之形", string.Empty),
        new("无论身在何处，抬头就能看见同一片星空。", "你的名字。", string.Empty),
        new("春风拂过樱花树下，今年也请多指教。", "四月是你的谎言", string.Empty),
        new("哪怕只有微小的光，也能照亮身旁一步的路。", "紫罗兰永恒花园", string.Empty),
        new("我想知道，“我爱你”究竟是什么意思。", "紫罗兰永恒花园", "薇尔莉特"),
        new("与其后悔没做过，不如笑着去试一次。", "轻音少女", string.Empty),
        new("真正的魔法，是让人露出笑容的力量。", "魔卡少女樱", "木之本樱"),
        new("只要还记得彼此的名字，就总有一天会再见面。", "千与千寻", string.Empty),
        new("在风吹过的地方，听见心跳和旋律的合奏。", "次元电台", string.Empty),
        new("今晚的月色真美，适合把歌单循环到天亮。", "次元电台", string.Empty)
    ];

    public static async Task<HitokotoQuote> FetchAsync(string categoryMode, CancellationToken token, string? currentText = null)
    {
        if (categoryMode == "自定义")
            return PickCustomQuote(currentText) ?? EmptyCustomHint;

        var url = BuildUrl(categoryMode);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("DimensionalRadio-Hitokoto/1.0");
            using var resp = await Http.SendAsync(req, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return PickFallback();

            await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            var root = doc.RootElement;

            var text = root.TryGetProperty("hitokoto", out var t) ? t.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(text)) return PickFallback();

            var from = root.TryGetProperty("from", out var f) ? f.GetString()?.Trim() ?? string.Empty : string.Empty;
            var fromWho = root.TryGetProperty("from_who", out var w) ? w.GetString()?.Trim() ?? string.Empty : string.Empty;
            return new HitokotoQuote(text, from, fromWho);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return PickFallback();
        }
    }

    public static HitokotoQuote PickFallback()
    {
        var idx = Random.Shared.Next(FallbackQuotes.Length);
        if (idx == _lastFallbackIndex && FallbackQuotes.Length > 1)
            idx = (idx + 1 + Random.Shared.Next(FallbackQuotes.Length - 1)) % FallbackQuotes.Length;
        _lastFallbackIndex = idx;
        return FallbackQuotes[idx];
    }

    public static List<HitokotoQuote> LoadCustomQuotes()
    {
        var result = new List<HitokotoQuote>();
        try
        {
            if (!File.Exists(CustomQuotesPath)) return result;
            foreach (var raw in File.ReadAllLines(CustomQuotesPath, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var quote = ParseLine(line);
                if (quote is not null) result.Add(quote);
            }
        }
        catch
        {
        }
        return result;
    }

    public static void SaveCustomQuotes(IEnumerable<HitokotoQuote> quotes)
    {
        var dir = Path.GetDirectoryName(CustomQuotesPath)!;
        Directory.CreateDirectory(dir);
        var lines = quotes
            .Where(q => !string.IsNullOrWhiteSpace(q.Text))
            .Select(FormatLine);
        File.WriteAllLines(CustomQuotesPath, lines, Encoding.UTF8);
    }

    public static bool AddCustomQuote(HitokotoQuote quote)
    {
        var text = quote.Text.Trim();
        if (text.Length == 0) return false;

        var list = LoadCustomQuotes();
        if (list.Any(q => string.Equals(q.Text.Trim(), text, StringComparison.Ordinal)))
            return false;

        list.Add(new HitokotoQuote(text, quote.From.Trim(), quote.FromWho.Trim()));
        SaveCustomQuotes(list);
        return true;
    }

    public static HitokotoQuote? PickCustomQuote(string? excludeText = null)
    {
        var list = LoadCustomQuotes();
        if (list.Count == 0) return null;
        if (list.Count == 1) return list[0];

        var candidates = string.IsNullOrWhiteSpace(excludeText)
            ? list
            : list.Where(q => !string.Equals(q.Text.Trim(), excludeText.Trim(), StringComparison.Ordinal)).ToList();
        var pool = candidates.Count > 0 ? candidates : list;
        return pool[Random.Shared.Next(pool.Count)];
    }

    public static HitokotoQuote? ParseLine(string line)
    {
        var parts = line.Split('|', 3);
        var text = parts[0].Trim();
        if (text.Length == 0) return null;
        var from = parts.Length >= 2 ? parts[1].Trim() : string.Empty;
        var fromWho = parts.Length >= 3 ? parts[2].Trim() : string.Empty;
        return new HitokotoQuote(text, from, fromWho);
    }

    private static string FormatLine(HitokotoQuote q)
    {
        var text = q.Text.Trim().Replace("\r", " ").Replace("\n", " ");
        var from = q.From.Trim();
        var fromWho = q.FromWho.Trim();
        if (from.Length == 0 && fromWho.Length == 0) return text;
        if (fromWho.Length == 0) return $"{text} | {from}";
        return $"{text} | {from} | {fromWho}";
    }

    private static string BuildUrl(string categoryMode) => categoryMode switch
    {
        "动画" => "https://v1.hitokoto.cn/?encode=json&c=a",
        "游戏" => "https://v1.hitokoto.cn/?encode=json&c=c",
        "文学诗词" or "文学与诗词" => "https://v1.hitokoto.cn/?encode=json&c=d&c=i",
        "全部" or "全部分类" => "https://v1.hitokoto.cn/?encode=json",
        _ => "https://v1.hitokoto.cn/?encode=json&c=a&c=b&c=c"
    };
}
