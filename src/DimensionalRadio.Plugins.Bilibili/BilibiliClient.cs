using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>
/// B 站 web 接口的最小封装：搜索、取播放地址、下载。
///
/// 协议对照 Miaoyww/nons-adapter-bilibili（MIT）的 src/api.rs，只搬了壁纸需要的那几个接口，
/// 音轨、MV、歌词那些没有。
///
/// 三个必须遵守的细节：
/// - 接口请求要带 Referer、Origin 和移动端 UA。之前用普通 UA 直连会被判成爬虫返回 412。
/// - 视频 CDN 反过来认桌面浏览器 UA：拿移动端 UA 去下 m4s 一律 403，这条踩过坑。
/// - 搜索和 playurl 需要 WBI 签名，密钥每天从 nav 接口换一次，缓存一天。
/// </summary>
public sealed partial class BilibiliClient
{
    private const string BaseUrl = "https://api.bilibili.com";
    private const string Referer = "https://www.bilibili.com/";
    private const string Origin = "https://www.bilibili.com";

    private const string MobileUa =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 14_0_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 BiliApp/6.66.0";

    /// <summary>下载视频专用，桌面浏览器 UA，CDN 只给这套放行。</summary>
    private const string CdnUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    /// <summary>单条视频最大下载量，防止误点一个几小时的直播回放。四分钟以内的 4K 差不多要 1.5G。</summary>
    public const long MaxDownloadBytes = 1536L * 1024 * 1024;

    private static readonly HttpClient Http = CreateClient();

    private (string Img, string Sub, long Day)? _keys;

    public BilibiliClient(string cookie = "") => Cookie = cookie;

    /// <summary>登录凭据，未登录就是空字符串。</summary>
    public string Cookie { get; set; }

    public bool IsLoggedIn => Cookie.Contains("SESSDATA=", StringComparison.Ordinal);

    public async Task<IReadOnlyList<BilibiliVideo>> SearchAsync(string keyword, int page = 1, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return [];

        if (page == 1 && TryExtractBvid(keyword, out var directBvid))
        {
            try
            {
                var direct = await GetVideoByBvidAsync(directBvid, cancellationToken);
                if (direct is not null) return [direct];
            }
            catch (BilibiliException)
            {
                // 直查失败（如稿件不存在或输入只是长得像 BV 号）时回退走普通关键词搜索。
            }
        }

        var query = await SignAsync(new Dictionary<string, string>
        {
            ["keyword"] = keyword.Trim(),
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["search_type"] = "video"
        }, cancellationToken);

        using var document = await GetAsync($"/x/web-interface/wbi/search/type?{query}", cancellationToken);
        var data = document.RootElement.GetProperty("data");

        if (!data.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            return [];

        var videos = new List<BilibiliVideo>();
        foreach (var item in result.EnumerateArray())
        {
            var bvid = Str(item, "bvid");
            if (string.IsNullOrEmpty(bvid)) continue;

            videos.Add(new BilibiliVideo(
                bvid,
                CleanTitle(Str(item, "title")),
                Str(item, "author"),
                NormalizeImage(Str(item, "pic")),
                Str(item, "duration"),
                item.TryGetProperty("play", out var play) && play.TryGetInt64(out var count) ? count : 0,
                item.TryGetProperty("video_review", out _) ? 1 : 1));
        }

        return videos;
    }

    /// <summary>取第一页的 cid。整条下载时多 P 视频只取第一 P。</summary>
    public async Task<long> GetFirstCidAsync(string bvid, CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync($"/x/player/pagelist?bvid={Uri.EscapeDataString(bvid)}", cancellationToken);
        var pages = document.RootElement.GetProperty("data");

        if (pages.ValueKind != JsonValueKind.Array || pages.GetArrayLength() == 0)
            throw new BilibiliException("这个视频没有可播放的分 P");

        return pages[0].GetProperty("cid").GetInt64();
    }

    /// <summary>列出一个视频的所有分P。单P 视频也会返回一条，面板不用再分情况。</summary>
    public async Task<IReadOnlyList<SourcePart>> GetPartsAsync(string bvid, CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync($"/x/player/pagelist?bvid={Uri.EscapeDataString(bvid)}", cancellationToken);
        var pages = document.RootElement.GetProperty("data");

        if (pages.ValueKind != JsonValueKind.Array || pages.GetArrayLength() == 0)
            throw new BilibiliException("这个视频没有可播放的分 P");

        var parts = new List<SourcePart>();

        foreach (var page in pages.EnumerateArray())
        {
            var cid = page.TryGetProperty("cid", out var cidElement) ? cidElement.GetInt64() : 0;
            if (cid == 0) continue;

            var number = page.TryGetProperty("page", out var numberElement) ? numberElement.GetInt32() : parts.Count + 1;
            var title = Str(page, "part");
            var seconds = page.TryGetProperty("duration", out var durationElement) ? durationElement.GetInt32() : 0;

            parts.Add(new SourcePart(
                cid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                number,
                string.IsNullOrWhiteSpace(title) ? $"P{number}" : title,
                FormatDuration(seconds)));
        }

        return parts;
    }

    /// <summary>
    /// 查询源视频在当前登录态下实际可下载的清晰度档位（按画质从高到低）。
    /// 仅返回接口真正下发了可播流地址的档位，避免菜单里出现源视频本身没有的画质。
    /// </summary>
    public async Task<IReadOnlyList<string>> GetAvailableQualitiesAsync(
        string bvid,
        long cid,
        CancellationToken cancellationToken = default)
    {
        var query = await SignAsync(new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["fnval"] = "4048",
            ["fnver"] = "0",
            ["fourk"] = "1",
            ["qn"] = "120"
        }, cancellationToken);

        using (var document = await GetAsync($"/x/player/wbi/playurl?{query}", cancellationToken))
        {
            var dashQualities = ReadDashAvailableQualities(document.RootElement);
            if (dashQualities.Count > 0) return dashQualities;

            if (ReadDurl(document.RootElement, out _) &&
                ReadDurlQualityLabel(document.RootElement) is { } singleLabel)
                return [singleLabel];
        }

        var plain = $"bvid={Uri.EscapeDataString(bvid)}&cid={cid}&qn=64&platform=html5&high_quality=1";
        using (var document = await GetAsync($"/x/player/playurl?{plain}", cancellationToken, allowLoggedOut: true))
        {
            if (ReadDurl(document.RootElement, out _) &&
                ReadDurlQualityLabel(document.RootElement) is { } fallbackLabel)
                return [fallbackLabel];
        }

        return [];
    }

    private static IReadOnlyList<string> ReadDashAvailableQualities(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data)) return [];
        if (!data.TryGetProperty("dash", out var dash)) return [];
        if (!dash.TryGetProperty("video", out var videos) || videos.ValueKind != JsonValueKind.Array) return [];

        var found = new Dictionary<int, string>();
        foreach (var video in videos.EnumerateArray())
        {
            var url = Str(video, "baseUrl");
            if (string.IsNullOrEmpty(url)) url = Str(video, "base_url");
            if (string.IsNullOrEmpty(url)) continue;

            var id = video.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var qid) ? qid : 0;
            if (QualityLabelOf(id) is { } label)
                found[id] = label;
        }

        return found
            .OrderByDescending(pair => QualityRank(pair.Key))
            .Select(pair => pair.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? ReadDurlQualityLabel(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data)) return null;
        if (!data.TryGetProperty("quality", out var qualityElement) || !qualityElement.TryGetInt32(out var q)) return null;
        return QualityLabelOf(q);
    }

    private static string? QualityLabelOf(int quality) => quality switch
    {
        120 => "4K",
        116 => "1080P60",
        112 => "1080P+",
        80 => "1080P",
        64 => "720P",
        32 => "480P",
        16 => "360P",
        _ => null
    };

    /// <summary>
    /// 取一条能直接下载的流。
    ///
    /// 先走 DASH：只有这条接口按 qn 给分档画质，登录后能拿到 1080P 及以上。
    /// html5 那套 mp4 单文件接口是个降级货，qn 填多少都只给 720P 以下，
    /// 所以它只用来兜底老视频（没有 dash 的老片子只剩 durl）。
    ///
    /// DASH 只取画面：壁纸不需要声音，无音轨的 fMP4 照样能播。
    /// </summary>
    public async Task<BilibiliStream> GetStreamAsync(string bvid, long cid, int quality = 80, CancellationToken cancellationToken = default)
    {
        var query = await SignAsync(new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["fnval"] = "4048",
            ["fnver"] = "0",
            ["fourk"] = "1",
            ["qn"] = quality.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, cancellationToken);

        using (var document = await GetAsync($"/x/player/wbi/playurl?{query}", cancellationToken))
        {
            if (ReadDashVideo(document.RootElement, quality) is { } dash) return dash;
            if (ReadDurl(document.RootElement, out var single)) return single;
        }

        var plain = $"bvid={Uri.EscapeDataString(bvid)}&cid={cid}&qn={quality}&platform=html5&high_quality=1";
        using (var document = await GetAsync($"/x/player/playurl?{plain}", cancellationToken, allowLoggedOut: true))
        {
            if (ReadDurl(document.RootElement, out var fallback)) return fallback;
        }

        throw new BilibiliException("这个视频没有给出可下载的地址（可能需要大会员，或者是番剧内容）");
    }

    /// <summary>
    /// 预览地址。要的是又快又有声音，所以走 html5 那套完整 mp4，
    /// 它最高只到 720P，但预览就是看个样子，不心疼这点画质。
    /// </summary>
    public async Task<string?> GetPreviewUrlAsync(string bvid, long cid, CancellationToken cancellationToken = default)
    {
        var plain = $"bvid={Uri.EscapeDataString(bvid)}&cid={cid}&qn=64&platform=html5&high_quality=1";

        using (var document = await GetAsync($"/x/player/playurl?{plain}", cancellationToken, allowLoggedOut: true))
        {
            if (ReadDurl(document.RootElement, out var single)) return single.Url;
        }

        // 番剧、付费内容不给 durl，退回 DASH 的画面流，至少能看到画面。
        var query = await SignAsync(new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["fnval"] = "4048",
            ["fnver"] = "0",
            ["fourk"] = "1",
            ["qn"] = "64"
        }, cancellationToken);

        using var fallback = await GetAsync($"/x/player/wbi/playurl?{query}", cancellationToken);
        return ReadDashVideo(fallback.RootElement, 64)?.Url;
    }

    /// <summary>解析 durl（音视频合一的单文件）。</summary>
    private static bool ReadDurl(JsonElement root, out BilibiliStream stream)
    {
        stream = null!;

        if (!root.TryGetProperty("data", out var data)) return false;
        if (!data.TryGetProperty("durl", out var durls)) return false;
        if (durls.ValueKind != JsonValueKind.Array || durls.GetArrayLength() == 0) return false;

        var first = durls[0];
        var url = Str(first, "url");
        if (string.IsNullOrEmpty(url)) return false;

        var size = first.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
        var quality = data.TryGetProperty("quality", out var qualityElement) && qualityElement.TryGetInt32(out var q)
            ? FormatQuality(q)
            : "未知画质";

        stream = new BilibiliStream(url, quality, size);
        return true;
    }

    /// <summary>
    /// 从 DASH 里挑一路视频。接口会把账号能看的档位全列出来，qn 选不选它都照发，
    /// 所以这里得自己按 qn 收口：超过用户选的那档一律不碰，
    /// 同档再比分辨率，同分辨率优先 AVC（硬解最稳）。
    /// </summary>
    private static BilibiliStream? ReadDashVideo(JsonElement root, int requestQuality)
    {
        if (!root.TryGetProperty("data", out var data)) return null;
        if (!data.TryGetProperty("dash", out var dash)) return null;
        if (!dash.TryGetProperty("video", out var videos) || videos.ValueKind != JsonValueKind.Array) return null;

        var limit = QualityRank(requestQuality);

        JsonElement? best = null;
        var bestRank = -1;
        var bestArea = 0;
        var bestIsAvc = false;

        foreach (var video in videos.EnumerateArray())
        {
            var id = video.TryGetProperty("id", out var idElement) ? idElement.GetInt32() : 0;
            var rank = QualityRank(id);
            if (rank > limit) continue;

            var url = Str(video, "baseUrl");
            if (string.IsNullOrEmpty(url)) url = Str(video, "base_url");
            if (string.IsNullOrEmpty(url)) continue;

            var width = video.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
            var height = video.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
            var codec = video.TryGetProperty("codecid", out var c) ? c.GetInt32() : 0;
            var isAvc = codec is 7 or 0;
            var area = width * height;

            var better = best is null
                || rank > bestRank
                || (rank == bestRank && (area > bestArea || (area == bestArea && isAvc && !bestIsAvc)));

            if (better)
            {
                best = video;
                bestRank = rank;
                bestArea = area;
                bestIsAvc = isAvc;
            }
        }

        if (best is not { } pick) return null;

        var pickUrl = Str(pick, "baseUrl");
        if (string.IsNullOrEmpty(pickUrl)) pickUrl = Str(pick, "base_url");
        if (string.IsNullOrEmpty(pickUrl)) return null;

        var qualityId = pick.TryGetProperty("id", out var qualityElement) ? qualityElement.GetInt32() : 0;
        var size = pick.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
        var (audioUrl, audioSize) = PickDashAudio(dash);

        return new BilibiliStream(
            pickUrl,
            audioUrl is null ? FormatQuality(qualityId) + "（仅画面）" : FormatQuality(qualityId),
            size,
            audioUrl,
            audioSize);
    }

    private static (string? Url, long Size) PickDashAudio(JsonElement dash)
    {
        if (!dash.TryGetProperty("audio", out var audios) || audios.ValueKind != JsonValueKind.Array)
            return (null, 0);

        JsonElement? best = null;
        var bestScore = -1L;

        foreach (var audio in audios.EnumerateArray())
        {
            var url = Str(audio, "baseUrl");
            if (string.IsNullOrEmpty(url)) url = Str(audio, "base_url");
            if (string.IsNullOrEmpty(url)) continue;

            var id = audio.TryGetProperty("id", out var idElement) ? idElement.GetInt64() : 0;
            var bandwidth = audio.TryGetProperty("bandwidth", out var bwElement) ? bwElement.GetInt64() : 0;
            var score = id * 1_000_000_000L + bandwidth;
            if (best is null || score > bestScore)
            {
                best = audio;
                bestScore = score;
            }
        }

        if (best is not { } pick) return (null, 0);

        var pickUrl = Str(pick, "baseUrl");
        if (string.IsNullOrEmpty(pickUrl)) pickUrl = Str(pick, "base_url");
        var size = pick.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
        return string.IsNullOrEmpty(pickUrl) ? (null, 0) : (pickUrl, size);
    }

    /// <summary>把 B 站的画质编号排个先后，用来判断哪档更高。</summary>
    private static int QualityRank(int quality) => quality switch
    {
        16 => 0,   // 360P
        32 => 1,   // 480P
        64 => 2,   // 720P
        74 => 3,   // 720P60
        80 => 4,   // 1080P
        112 => 5,  // 1080P+
        116 => 6,  // 1080P60
        120 => 7,  // 4K
        125 => 8,  // HDR
        126 => 9,  // 杜比视界
        127 => 10, // 8K
        _ => 0
    };

    /// <summary>下载到指定路径；完整落入同目录临时文件后再替换，取消时不留下半成品或破坏已有文件。</summary>
    public async Task<long> DownloadAsync(BilibiliStream stream, string path, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var stagingPath = $"{path}.{Guid.NewGuid():N}.download.tmp";
        var videoTemp = $"{path}.{Guid.NewGuid():N}.v.m4s";
        var audioTemp = $"{path}.{Guid.NewGuid():N}.a.m4s";

        try
        {
            long bytes;
            if (string.IsNullOrWhiteSpace(stream.AudioUrl))
            {
                bytes = await DownloadFileAsync(stream.Url, stream.Size, stagingPath, p => progress?.Report(p), cancellationToken);
            }
            else
            {
                await DownloadFileAsync(stream.Url, stream.Size, videoTemp, p => progress?.Report(p * 0.85), cancellationToken);
                await DownloadFileAsync(stream.AudioUrl, stream.AudioSize, audioTemp, p => progress?.Report(0.85 + p * 0.13), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                if (!Fmp4Muxer.TryMux(videoTemp, audioTemp, stagingPath))
                {
                    File.Move(videoTemp, stagingPath, overwrite: true);
                }

                bytes = new FileInfo(stagingPath).Length;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(stagingPath, path, overwrite: true);
            progress?.Report(1.0);
            return bytes;
        }
        finally
        {
            try { if (File.Exists(stagingPath)) File.Delete(stagingPath); } catch { }
            try { if (File.Exists(videoTemp)) File.Delete(videoTemp); } catch { }
            try { if (File.Exists(audioTemp)) File.Delete(audioTemp); } catch { }
        }
    }

    private async Task<long> DownloadFileAsync(string url, long expectedSize, string path, Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Referer", Referer);
        request.Headers.TryAddWithoutValidation("User-Agent", CdnUa);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new BilibiliException($"下载失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

        var total = response.Content.Headers.ContentLength ?? expectedSize;
        if (total > MaxDownloadBytes)
            throw new BilibiliException($"文件有 {total / 1024 / 1024} MB，超过单条上限");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = File.Create(path);

        var buffer = new byte[81920];
        long written = 0;
        int read;

        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            written += read;

            if (total > 0) onProgress?.Invoke((double)written / total);
        }

        return written;
    }

    private async Task<(string Img, string Sub)> GetWbiKeysAsync(CancellationToken cancellationToken)
    {
        var today = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86_400_000;

        if (_keys is { } cached && cached.Day == today) return (cached.Img, cached.Sub);

        // 未登录时 nav 返回 -101「账号未登录」，但 data 里照样有 wbi 密钥，要容忍这个错误码。
        using var document = await GetAsync("/x/web-interface/nav", cancellationToken, allowLoggedOut: true);
        var (img, sub) = WbiSigner.ParseKeys(document.RootElement.GetProperty("data"));

        _keys = (img, sub, today);
        return (img, sub);
    }

    private async Task<string> SignAsync(Dictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        var (img, sub) = await GetWbiKeysAsync(cancellationToken);
        return WbiSigner.Sign(parameters, img, sub, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private async Task<JsonDocument> GetAsync(string pathAndQuery, CancellationToken cancellationToken, bool allowLoggedOut = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + pathAndQuery);
        request.Headers.TryAddWithoutValidation("User-Agent", MobileUa);
        request.Headers.TryAddWithoutValidation("Referer", Referer);
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        if (!string.IsNullOrWhiteSpace(Cookie)) request.Headers.TryAddWithoutValidation("Cookie", Cookie);

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new BilibiliException($"连不上 B 站：{exception.Message}");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                throw new BilibiliException("HTTP 412：请求被 B 站风控拦了，等几分钟再试");

            if (!response.IsSuccessStatusCode)
                throw new BilibiliException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

            var json = await response.Content.ReadAsStringAsync(cancellationToken);

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                throw new BilibiliException("B 站返回的不是 JSON（可能被重定向到网页）");
            }

            var root = document.RootElement;
            var code = root.TryGetProperty("code", out var codeElement) ? codeElement.GetInt32() : 0;

            if (code != 0 && !allowLoggedOut)
            {
                var message = Str(root, "message");
                document.Dispose();
                throw new BilibiliException($"B 站返回错误 {code}：{message}");
            }

            return document;
        }
    }

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>搜索结果标题带 &lt;em class="keyword"&gt; 高亮标签，要清掉再解实体。</summary>
    private static string CleanTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "（无标题）";

        return WebUtility.HtmlDecode(TagPattern().Replace(raw, string.Empty)).Trim();
    }

    private static string? NormalizeImage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("//", StringComparison.Ordinal)) return "https:" + raw;
        return raw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? raw : "https://" + raw;
    }

    private static string FormatQuality(int quality) => quality switch
    {
        16 => "360P",
        32 => "480P",
        64 => "720P",
        74 => "720P60",
        80 => "1080P",
        112 => "1080P+",
        116 => "1080P60",
        120 => "4K",
        125 => "HDR",
        126 => "杜比视界",
        127 => "8K",
        _ => $"{quality}"
    };

    /// <summary>分P 时长，秒转成 mm:ss / h:mm:ss。</summary>
    private static string FormatDuration(int seconds) => seconds >= 3600
        ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}"
        : $"{seconds / 60:00}:{seconds % 60:00}";

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(MobileUa);
        return client;
    }

    /// <summary>按 BV 号直查稿件信息，绕开搜索索引未收录导致搜不到的问题。</summary>
    private async Task<BilibiliVideo?> GetVideoByBvidAsync(string bvid, CancellationToken cancellationToken)
    {
        using var document = await GetAsync($"/x/web-interface/view?bvid={Uri.EscapeDataString(bvid)}", cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        var resolvedBvid = Str(data, "bvid");
        if (string.IsNullOrEmpty(resolvedBvid)) resolvedBvid = bvid;

        var author = data.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.Object
            ? Str(owner, "name")
            : string.Empty;

        var seconds = data.TryGetProperty("duration", out var dur) && dur.TryGetInt32(out var s) ? s : 0;
        var views = data.TryGetProperty("stat", out var stat) && stat.ValueKind == JsonValueKind.Object
            && stat.TryGetProperty("view", out var view) && view.TryGetInt64(out var count)
                ? count
                : 0;
        var parts = data.TryGetProperty("videos", out var videos) && videos.TryGetInt32(out var p) && p > 0 ? p : 1;

        return new BilibiliVideo(
            resolvedBvid,
            CleanTitle(Str(data, "title")),
            author,
            NormalizeImage(Str(data, "pic")),
            FormatDuration(seconds),
            views,
            parts);
    }

    private static bool TryExtractBvid(string input, out string bvid)
    {
        var match = BvidPattern().Match(input);
        if (!match.Success)
        {
            match = BvidUrlPattern().Match(input);
            if (!match.Success)
            {
                bvid = string.Empty;
                return false;
            }
        }

        var raw = match.Groups[1].Value;
        bvid = "BV" + raw[2..];
        return true;
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^\s*(BV[0-9A-Za-z]{10})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BvidPattern();

    [GeneratedRegex(@"/video/(BV[0-9A-Za-z]{10})(?:[/?#]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BvidUrlPattern();
}
