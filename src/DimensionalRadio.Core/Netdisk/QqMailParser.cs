using System.Net;
using System.Text.Json;
using System.Web;

namespace DimensionalRadio.Core.Netdisk;

/// <summary>
/// QQ邮箱分享。两种链接各走各的：
/// /ftn/download 是旧版中转站，key/code/func 都在 query 里，直接拼下载入口；
/// /s 是云盘分享，POST 一下拿 302 直链。
/// </summary>
public sealed class QqMailParser
{
    private const string ApiUrl = "https://wx.mail.qq.com/s";
    private const string TransferUrl = "https://iwx.mail.qq.com/ftn/download?func=4&key={0}&code={1}";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/134.0.0.0 Safari/537.36 Edg/134.0.0.0";

    private readonly HttpClient _http;

    public QqMailParser(HttpClient? http = null) => _http = http ?? QqHttp.Shared;

    public async Task<QqShareFile> ParseAsync(string shareUrl, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(shareUrl);
        var query = HttpUtility.ParseQueryString(uri.Query);

        if (uri.AbsolutePath.Equals("/ftn/download", StringComparison.OrdinalIgnoreCase))
        {
            var key = query["key"];
            var code = query["code"];

            if (string.IsNullOrWhiteSpace(key) ||
                string.IsNullOrWhiteSpace(code) ||
                query["func"] is null)
            {
                throw new QqShareException("key 不合法");
            }

            return await ResolveTransferAsync(uri, key, code, cancellationToken);
        }

        if (uri.AbsolutePath.Equals("/s", StringComparison.OrdinalIgnoreCase))
        {
            var shareKey = query["k"];
            if (string.IsNullOrWhiteSpace(shareKey)) throw new QqShareException("链接缺少 k 参数");

            return await ParseCloudAsync(shareUrl, shareKey, cancellationToken);
        }

        throw new QqShareException("不认识的 QQ邮箱链接");
    }

    /// <summary>
    /// 中转站不是拿到 func=4 就完事：第一次 302 会下发 mail5k，
    /// 后面的 CDN 不认这个 Cookie 直接 400，所以这里把跳转跟到底，
    /// 把最终地址和 Cookie 一起交出去。
    /// </summary>
    private async Task<QqShareFile> ResolveTransferAsync(
        Uri shareUri,
        string key,
        string code,
        CancellationToken cancellationToken)
    {
        var direct = string.Format(
            TransferUrl,
            Uri.EscapeDataString(key),
            Uri.EscapeDataString(code));

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = cookies,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };

        using var request = new HttpRequestMessage(HttpMethod.Get, direct);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Referer", shareUri.ToString());
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null) throw new QqShareException("中转站没有返回下载地址");
        if (!response.IsSuccessStatusCode)
            throw new QqShareException($"中转站链接打不开，状态码: {(int)response.StatusCode}");

        var cookie = cookies.GetCookieHeader(finalUri);
        if (string.IsNullOrWhiteSpace(cookie))
            cookie = cookies.GetCookieHeader(new Uri("https://iwx.mail.qq.com"));

        var name = HttpUtility.ParseQueryString(finalUri.Query)["fname"];

        return new QqShareFile(
            finalUri.AbsoluteUri,
            string.IsNullOrWhiteSpace(name) ? null : name,
            response.Content.Headers.ContentLength ?? 0,
            string.IsNullOrWhiteSpace(cookie) ? null : cookie);
    }

    private async Task<QqShareFile> ParseCloudAsync(
        string shareUrl,
        string shareKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("Referer", shareUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["k"] = shareKey
        });

        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new QqShareException($"QQ邮箱接口请求失败，状态码: {(int)response.StatusCode}");

        using var document = QqJson.Parse(body);
        var root = document.RootElement;

        var ret = root.TryGetProperty("head", out var head) ? QqJson.Int(head, "ret", -1) : -1;
        if (ret != 0)
        {
            var message = head.ValueKind == JsonValueKind.Object
                ? QqJson.String(head, "msg")
                : string.Empty;
            if (string.IsNullOrWhiteSpace(message)) message = "未知错误";
            throw new QqShareException("API错误: " + message);
        }

        if (!root.TryGetProperty("body", out var file) || file.ValueKind != JsonValueKind.Object)
            throw new QqShareException("文件信息为空");

        var url = QqJson.String(file, "url");
        if (string.IsNullOrWhiteSpace(url))
            throw new QqShareException("分享链接解析失败, 可能是链接失效");

        return new QqShareFile(
            url.Replace("\\x26", "&", StringComparison.Ordinal),
            QqJson.String(file, "name"),
            QqJson.Long(file, "size"));
    }
}
