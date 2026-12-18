using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Core.Media.Notes;

/// <summary>官方曲目识别表里的一首：规范化后的歌名和艺人名单。</summary>
public sealed record KeyWishTrack(string Title, IReadOnlyList<string> Artists);

/// <summary>
/// 当前播放是不是和麻枝准相关，命中时正在播放页优先展示「献给麻枝准先生的光玉」：
/// 1. 歌名是鳥の詩（QQ 音乐源标成 KEY 作词，实际是麻枝准，Apple Music 原名还原出来的歌名也覆盖）；
/// 2. 艺人、专辑、作词作曲署名里出现麻枝准的常见写法；
/// 3. 歌名+艺人对上官方打包的 tracks.v1.json（小专辑 remix 等没收录的靠第 2 条的署名命中）。
/// 歌词正文不参与判断，只认制作署名行，免得一句歌词提到名字就误触发。
/// </summary>
public static class KeyWishPolicy
{
    private const string TracksResource = "DimensionalRadio.Core.Media.Notes.tracks.v1.json";

    private static readonly Lazy<Dictionary<string, List<KeyWishTrack>>> TracksByTitle = new(LoadTracks);
    // 标题末尾的括号注释：中文译名、Inst.、TV Size 之类，匹配曲目表时去掉再试一次
    private static readonly Regex TrailingBracket = new(@"\s*[\(\[（【][^()\[\]（）【】]*[\)\]）】]\s*$", RegexOptions.Compiled);

    /// <summary>整首歌的信息加所有已到手的歌词署名行里，任意一处命中就算。</summary>
    public static bool Matches(PlaybackSnapshot playback, IEnumerable<LyricDocument> documents)
    {
        // 鸟之诗只看歌名（含 Apple Music 原名还原出的歌名），歌手/专辑字段不带这个判断。
        if (ContainsTitleMarker(playback.Title) || ContainsTitleMarker(playback.CanonicalTitle))
            return true;
        if (ContainsMarker(playback.Artist) || ContainsMarker(playback.Album) ||
            ContainsMarker(playback.CanonicalArtist) || ContainsMarker(playback.CanonicalAlbum))
            return true;

        if (MatchesTrack(playback.Title, playback.Artist) ||
            MatchesTrack(playback.Title, playback.CanonicalArtist) ||
            MatchesTrack(playback.CanonicalTitle, playback.Artist) ||
            MatchesTrack(playback.CanonicalTitle, playback.CanonicalArtist))
            return true;

        foreach (var document in documents)
        {
            if (document.Credits is not { Count: > 0 } credits) continue;
            foreach (var credit in credits)
            {
                if (ContainsMarker(credit)) return true;
            }
        }

        return false;
    }

    /// <summary>歌名和艺人同时对上官方曲目表才算；歌名对上但艺人对不上不算。</summary>
    public static bool MatchesTrack(string? title, string? artist)
    {
        var normalizedTitle = NormalizeText(title);
        if (normalizedTitle.Length == 0) return false;

        var performers = SplitArtists(artist);
        if (performers.Count == 0) return false;

        if (MatchesTitle(normalizedTitle, performers)) return true;

        // 播放器标题常带中文译名或 (Inst.)/(TV Size) 这类后缀，曲目表里没有这些尾巴，去掉末尾括号再对一次
        var baseTitle = StripTrailingBrackets(normalizedTitle);
        return baseTitle != normalizedTitle && MatchesTitle(baseTitle, performers);
    }

    private static bool MatchesTitle(string normalizedTitle, List<string> performers)
    {
        if (normalizedTitle.Length == 0) return false;
        if (!TracksByTitle.Value.TryGetValue(normalizedTitle, out var tracks)) return false;

        foreach (var track in tracks)
        {
            foreach (var performer in performers)
            {
                if (track.Artists.Contains(performer, StringComparer.Ordinal)) return true;
            }
        }

        return false;
    }

    private static string StripTrailingBrackets(string normalizedTitle)
    {
        var title = normalizedTitle;
        while (true)
        {
            var next = TrailingBracket.Replace(title, string.Empty).TrimEnd();
            if (next.Length == 0 || next == title) return title;
            title = next;
        }
    }

    /// <summary>
    /// 容忍大小写、空格和写法差异：Jun Maeda / jun  maeda / Maeda Jun / 麻枝准 / 麻枝 準 都认。
    /// 先用粗筛挡掉绝大多数无关文本，避免给每段歌词署名都做去空白分配。
    /// </summary>
    public static bool ContainsMarker(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (!value.Contains("麻枝", StringComparison.Ordinal) &&
            !value.Contains("maeda", StringComparison.OrdinalIgnoreCase))
            return false;

        var compact = string.Concat(value.Where(character => !char.IsWhiteSpace(character))).ToLowerInvariant();
        return compact.Contains("junmaeda", StringComparison.Ordinal) ||
               compact.Contains("maedajun", StringComparison.Ordinal) ||
               compact.Contains("麻枝准", StringComparison.Ordinal) ||
               compact.Contains("麻枝準", StringComparison.Ordinal);
    }

    /// <summary>歌名命中：鳥の詩的几种常见写法（含简体和片假名），以及 Apple Music 原名还原可能给出的罗马字。</summary>
    public static bool ContainsTitleMarker(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Contains("鳥の詩", StringComparison.Ordinal) ||
            value.Contains("鳥ノ詩", StringComparison.Ordinal) ||
            value.Contains("鸟之诗", StringComparison.Ordinal))
            return true;

        var compact = string.Concat(value.Where(character => !char.IsWhiteSpace(character))).ToLowerInvariant();
        return compact.Contains("torinouta", StringComparison.Ordinal);
    }

    /// <summary>全半角、大小写和连续空白统一掉；括号里的版本标记原样保留。</summary>
    public static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var normalized = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        var pendingSpace = false;
        foreach (var character in normalized)
        {
            if (char.IsWhiteSpace(character))
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>把「A / B」「A×B」这类合唱艺人按分隔符拆开再规范化，顺便给带括号注释的名字留一个去掉注释的版本。</summary>
    private static List<string> SplitArtists(string? artist)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(artist)) return result;

        var text = artist.Replace("feat.", ",", StringComparison.OrdinalIgnoreCase)
            .Replace("ft.", ",", StringComparison.OrdinalIgnoreCase)
            .Replace("featuring", ",", StringComparison.OrdinalIgnoreCase);

        foreach (var piece in text.Split(['/', '\\', '、', ',', '，', ';', '；', '&', '×', '·', '|', '+', '＆'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = NormalizeText(piece);
            if (normalized.Length == 0) continue;
            if (!result.Contains(normalized)) result.Add(normalized);

            var bracket = normalized.IndexOfAny(['(', '（']);
            if (bracket <= 0) continue;

            var withoutNote = normalized[..bracket].Trim();
            if (withoutNote.Length > 0 && !result.Contains(withoutNote)) result.Add(withoutNote);
        }

        return result;
    }

    private static Dictionary<string, List<KeyWishTrack>> LoadTracks()
    {
        var map = new Dictionary<string, List<KeyWishTrack>>(StringComparer.Ordinal);
        try
        {
            using var stream = typeof(KeyWishPolicy).Assembly.GetManifestResourceStream(TracksResource);
            if (stream is null) return map;

            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("tracks", out var tracks) ||
                tracks.ValueKind != JsonValueKind.Array)
                return map;

            foreach (var item in tracks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var title = NormalizeText(item.TryGetProperty("title", out var titleValue) &&
                                          titleValue.ValueKind == JsonValueKind.String
                    ? titleValue.GetString()
                    : null);
                if (title.Length == 0) continue;

                var artists = new List<string>();
                if (item.TryGetProperty("artists", out var artistValue) && artistValue.ValueKind == JsonValueKind.Array)
                {
                    foreach (var artist in artistValue.EnumerateArray())
                    {
                        if (artist.ValueKind != JsonValueKind.String) continue;
                        var normalized = NormalizeText(artist.GetString());
                        if (normalized.Length > 0) artists.Add(normalized);
                    }
                }

                if (artists.Count == 0) continue;

                if (!map.TryGetValue(title, out var list))
                {
                    list = [];
                    map[title] = list;
                }

                list.Add(new KeyWishTrack(title, artists));
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            RadioLog.Info($"曲目识别表读不出来：{exception.Message}");
        }

        return map;
    }
}