using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// LRCLIB 直连接口：除了普通同步 LRC，还会带一份逐词的 lyricsfile（YAML）。
/// 这里只挑我们真正用得上的字段，把逐词那份转成增强 LRC 交给现有解析器。
/// </summary>
internal static class LrclibClient
{
    private const string SearchUrl = "https://lrclib.net/api/search";
    private static readonly object HttpLock = new();
    private static HttpClient? _http;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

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

    public static async Task<List<LrclibTrack>?> SearchAsync(string title, string artist, string? album,
        CancellationToken token)
    {
        var query = new List<string>
        {
            "track_name=" + Uri.EscapeDataString(title),
            "artist_name=" + Uri.EscapeDataString(artist)
        };
        if (!string.IsNullOrWhiteSpace(album))
            query.Add("album_name=" + Uri.EscapeDataString(album));

        using var response = await Http.GetAsync(SearchUrl + "?" + string.Join('&', query), token);
        if (!response.IsSuccessStatusCode) return null;

        var json = await response.Content.ReadAsStringAsync(token);
        var items = JsonSerializer.Deserialize<List<LrclibItem>>(json, JsonOptions);
        if (items is null) return null;

        var tracks = new List<LrclibTrack>(items.Count);
        foreach (var item in items)
        {
            var enhanced = item.HasWordSync && !string.IsNullOrWhiteSpace(item.LyricsFile)
                ? EnhancedFromLyricsFile(item.LyricsFile)
                : null;

            tracks.Add(new LrclibTrack(
                item.TrackName ?? string.Empty,
                item.ArtistName,
                item.AlbumName,
                item.Duration,
                item.Instrumental,
                item.SyncedLyrics,
                enhanced));
        }

        return tracks;
    }

    /// <summary>
    /// LRCLIB 的歌词文件是固定几层的 YAML：lines → 每行 text/start_ms/end_ms/words → 每个词 text/start_ms。
    /// 不引 YAML 库，照着这个固定结构读就够，坏行直接跳过。
    /// </summary>
    private static string? EnhancedFromLyricsFile(string yaml)
    {
        var lines = new List<ParsedLine>();
        ParsedLine? current = null;
        ParsedWord? currentWord = null;
        var inLines = false;
        var inWords = false;

        foreach (var raw in yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var indent = raw.Length - raw.TrimStart().Length;
            var content = raw.TrimStart();

            if (indent == 0 && !content.StartsWith('-'))
            {
                inLines = content.StartsWith("lines:", StringComparison.Ordinal);
                inWords = false;
                current = null;
                currentWord = null;
                continue;
            }

            if (!inLines) continue;

            if (indent == 0 && content.StartsWith("- ", StringComparison.Ordinal))
            {
                if (!TrySplitField(content[2..], out var key, out var value) || key != "text") continue;

                current = new ParsedLine { Text = ParseScalar(value) };
                lines.Add(current);
                currentWord = null;
                inWords = false;
                continue;
            }

            if (indent == 2 && content.StartsWith("- ", StringComparison.Ordinal))
            {
                if (current is null || !inWords) continue;

                if (!TrySplitField(content[2..], out var key, out var value) || key != "text") continue;

                currentWord = new ParsedWord { Text = ParseScalar(value) };
                current.Words.Add(currentWord);
                continue;
            }

            if (!TrySplitField(content, out var fieldKey, out var fieldValue)) continue;

            if (indent == 2 && current is not null)
            {
                inWords = fieldKey == "words";
                if (fieldKey == "text") current.Text = ParseScalar(fieldValue);
                else if (fieldKey == "start_ms") current.StartMs = ParseMilliseconds(fieldValue);
                else if (fieldKey == "end_ms") current.EndMs = ParseMilliseconds(fieldValue);
                else if (fieldKey == "words") currentWord = null;
            }
            else if (indent == 4 && inWords && currentWord is not null)
            {
                if (fieldKey == "text") currentWord.Text = ParseScalar(fieldValue);
                else if (fieldKey == "start_ms") currentWord.StartMs = ParseMilliseconds(fieldValue);
            }
        }

        var result = new List<string>();
        var hasWords = false;

        foreach (var line in lines)
        {
            if (line.StartMs is not { } lineStart) continue;

            var words = line.Words
                .Where(word => word.StartMs is not null && word.Text.Length > 0)
                .ToList();

            if (words.Count == 0)
            {
                result.Add($"[{LyricParser.FormatTime(lineStart)}]{line.Text}");
                continue;
            }

            hasWords = true;
            var builder = new StringBuilder();
            builder.Append('[').Append(LyricParser.FormatTime(lineStart)).Append(']');

            foreach (var word in words)
                builder.Append('<').Append(LyricParser.FormatTime(word.StartMs!.Value)).Append('>').Append(word.Text);

            if (line.EndMs is { } lineEnd && lineEnd > lineStart)
                builder.Append('<').Append(LyricParser.FormatTime(lineEnd)).Append('>');

            result.Add(builder.ToString());
        }

        return hasWords && result.Count > 0 ? string.Join('\n', result) : null;
    }

    private static bool TrySplitField(string content, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;

        var index = content.IndexOf(':');
        if (index <= 0) return false;

        key = content[..index].Trim();
        if (key.Length == 0) return false;

        value = content[(index + 1)..].TrimStart();
        return true;
    }

    private static string ParseScalar(string raw)
    {
        var value = raw.Trim();
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'");

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(value) ?? value[1..^1];
            }
            catch (JsonException)
            {
                return value[1..^1];
            }
        }

        return value;
    }

    private static int? ParseMilliseconds(string raw) =>
        int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : null;

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "DimensionalRadio/1.0 (https://github.com/DimensionalRadio/DimensionalRadio)");
        return client;
    }

    private sealed class LrclibItem
    {
        [JsonPropertyName("trackName")] public string? TrackName { get; set; }
        [JsonPropertyName("artistName")] public string? ArtistName { get; set; }
        [JsonPropertyName("albumName")] public string? AlbumName { get; set; }
        [JsonPropertyName("duration")] public double Duration { get; set; }
        [JsonPropertyName("instrumental")] public bool Instrumental { get; set; }
        [JsonPropertyName("syncedLyrics")] public string? SyncedLyrics { get; set; }
        [JsonPropertyName("hasWordSync")] public bool HasWordSync { get; set; }
        [JsonPropertyName("lyricsfile")] public string? LyricsFile { get; set; }
    }

    private sealed class ParsedLine
    {
        public string Text { get; set; } = string.Empty;
        public int? StartMs { get; set; }
        public int? EndMs { get; set; }
        public List<ParsedWord> Words { get; } = [];
    }

    private sealed class ParsedWord
    {
        public string Text { get; set; } = string.Empty;
        public int? StartMs { get; set; }
    }
}

internal sealed record LrclibTrack(
    string TrackName,
    string? ArtistName,
    string? AlbumName,
    double Duration,
    bool Instrumental,
    string? SyncedLyrics,
    string? EnhancedLrc);