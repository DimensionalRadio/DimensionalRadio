using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Core.Netdisk;

/// <summary>
/// QQ闪传分享。分享页里先找 fileset_id 走 GetFileList，拿不到或接口失败时退回旧页面里的 file_uuid。
/// 支持多文件和子目录：ListAsync 传目录的 Id 继续往下列。
/// </summary>
public sealed class QqFlashParser
{
    private const string BatchDownloadApi =
        "https://qfile.qq.com/http2rpc/gotrpc/noauth/trpc.qqntv2.richmedia.InnerProxy/BatchDownload";

    private const string GetFileListApi =
        "https://qfile.qq.com/http2rpc/gotrpc/noauth/trpc.file.FileFlashTrans/GetFileList";

    private const string UserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/138.0.0.0 Safari/537.36 Edg/138.0.0.0";

    private static readonly Regex FilesetIdPattern = new(
        "fileset_id[^a-f0-9]*([a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12})",
        RegexOptions.Compiled);

    private static readonly Regex TitlePattern = new(
        "<title>(.*?)</title>",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private readonly HttpClient _http;

    public QqFlashParser(HttpClient? http = null) => _http = http ?? QqHttp.Shared;

    /// <summary>取第一个能下的文件。只有一份文件的分享直接用它。</summary>
    public async Task<QqShareFile> ParseAsync(string shareUrl, CancellationToken cancellationToken = default)
    {
        var html = await QqHttp.GetStringAsync(_http, shareUrl, cancellationToken);
        var fileName = ExtractFileName(html);
        var filesetId = ExtractFilesetId(html);

        if (filesetId is null) return await ParseLegacyAsync(html, fileName, cancellationToken);

        List<QqShareEntry> entries;
        try
        {
            entries = await FetchFileListAsync(shareUrl, filesetId, string.Empty, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // 只有旧页面确实带 file_uuid 才值得回退；否则把接口的真实错误留给界面。
            if (ExtractLegacyUuid(html) is null) throw;
            return await ParseLegacyAsync(html, fileName, cancellationToken);
        }

        foreach (var entry in entries)
        {
            if (entry.IsDirectory) continue;
            if (string.IsNullOrWhiteSpace(entry.PhysicalId))
                throw new QqShareException($"「{entry.Name}」缺少 physical.id");

            var url = await BatchDownloadAsync(entry.PhysicalId, entry.Name, cancellationToken);
            return new QqShareFile(url, entry.Name);
        }

        throw new QqShareException("未找到可下载的文件");
    }

    /// <summary>列目录。dirId 为空就是根目录，子目录传上一层的 Id。</summary>
    public async Task<IReadOnlyList<QqShareEntry>> ListAsync(
        string shareUrl,
        string? dirId = null,
        CancellationToken cancellationToken = default)
    {
        var html = await QqHttp.GetStringAsync(_http, shareUrl, cancellationToken);
        var filesetId = ExtractFilesetId(html)
            ?? throw new QqShareException("无法从页面提取 filesetId");

        return await FetchFileListAsync(shareUrl, filesetId, dirId ?? string.Empty, cancellationToken);
    }

    /// <summary>已知文件 physicalId 时直接换直链，不用再开一次分享页。</summary>
    public Task<string> ResolveAsync(
        string physicalId,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(physicalId)) throw new QqShareException("physicalId 为空");

        return BatchDownloadAsync(physicalId, fileName, cancellationToken);
    }

    private async Task<QqShareFile> ParseLegacyAsync(
        string html,
        string? fileName,
        CancellationToken cancellationToken)
    {
        var fileUuid = ExtractLegacyUuid(html)
            ?? throw new QqShareException("未能提取到文件UUID");

        var url = await BatchDownloadAsync(fileUuid, fileName, cancellationToken);
        return new QqShareFile(url, fileName);
    }

    private async Task<List<QqShareEntry>> FetchFileListAsync(
        string shareUrl,
        string filesetId,
        string parentId,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            fileset_id = filesetId,
            req_infos = new[]
            {
                new
                {
                    parent_id = parentId,
                    req_depth = 1,
                    count = 50,
                    filter_condition = new { file_category = 0 },
                    sort_conditions = new[] { new { sort_field = 0, sort_order = 0 } }
                }
            },
            support_folder_status = true
        };

        using var request = CreateListRequest(shareUrl, JsonSerializer.Serialize(payload));
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new QqShareException($"GetFileList 请求失败，状态码: {(int)response.StatusCode}");

        using var document = QqJson.Parse(body);
        var root = document.RootElement;

        if (QqJson.Int(root, "retcode", -1) != 0)
            throw new QqShareException("GetFileList 请求失败: " + QqJson.String(root, "message", "未知错误"));

        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("file_lists", out var lists) ||
            lists.ValueKind != JsonValueKind.Array ||
            lists.GetArrayLength() == 0)
        {
            throw new QqShareException("GetFileList 响应中缺少 file_lists");
        }

        if (!lists[0].TryGetProperty("file_list", out var fileList) ||
            fileList.ValueKind != JsonValueKind.Array)
        {
            throw new QqShareException("GetFileList 响应中缺少 file_list");
        }

        return MapEntries(fileList);
    }

    private async Task<string> BatchDownloadAsync(
        string physicalId,
        string? fileName,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            req_head = new { agent = 8 },
            download_info = new[]
            {
                new
                {
                    batch_id = physicalId,
                    scene = new { business_type = 4, app_type = 22, scene_type = 5 },
                    index_node = new { file_uuid = physicalId },
                    url_type = 2,
                    download_scene = 0
                }
            },
            scene_type = 103
        };

        using var request = CreateBatchRequest(JsonSerializer.Serialize(payload));
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new QqShareException($"BatchDownload 请求失败，状态码: {(int)response.StatusCode}");

        using var document = QqJson.Parse(body);
        var root = document.RootElement;

        if (QqJson.Int(root, "retcode", -1) != 0)
            throw new QqShareException("BatchDownload 请求失败: " + body);

        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("download_rsp", out var responses) ||
            responses.ValueKind != JsonValueKind.Array ||
            responses.GetArrayLength() == 0)
        {
            throw new QqShareException("BatchDownload 响应中缺少 download_rsp");
        }

        var url = QqJson.String(responses[0], "url");
        if (string.IsNullOrWhiteSpace(url))
            throw new QqShareException("BatchDownload 响应中缺少 url");

        if (url.StartsWith("&filename=", StringComparison.Ordinal))
            throw new QqShareException("该文件已被和谐");

        if (!string.IsNullOrWhiteSpace(fileName))
            url += (url.Contains('?') ? "&filename=" : "?filename=") + Uri.EscapeDataString(fileName);

        return url;
    }

    private static List<QqShareEntry> MapEntries(JsonElement fileList)
    {
        var entries = new List<QqShareEntry>();

        foreach (var file in fileList.EnumerateArray())
        {
            var isDirectory = file.TryGetProperty("is_dir", out var directory) &&
                              directory.ValueKind == JsonValueKind.True;

            string? physicalId = null;
            if (!isDirectory && file.TryGetProperty("physical", out var physical))
                physicalId = QqJson.Text(physical, "id");

            entries.Add(new QqShareEntry(
                QqJson.String(file, "name"),
                QqJson.String(file, "cli_fileid"),
                isDirectory,
                QqJson.Text(file, "file_size"),
                physicalId));
        }

        return entries;
    }

    private static HttpRequestMessage CreateBaseRequest(string url, string body, string oidb)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.TryAddWithoutValidation("Cookie", "uin=9000002; p_uin=9000002");
        request.Headers.TryAddWithoutValidation("Origin", "https://qfile.qq.com");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("x-oidb", oidb);

        return request;
    }

    private static HttpRequestMessage CreateListRequest(string shareUrl, string body)
    {
        var request = CreateBaseRequest(
            GetFileListApi,
            body,
            "{\"uint32_command\":\"0x93d4\", \"uint32_service_type\":\"1\"}");
        request.Headers.TryAddWithoutValidation("Referer", shareUrl);

        return request;
    }

    private static HttpRequestMessage CreateBatchRequest(string body)
    {
        var request = CreateBaseRequest(
            BatchDownloadApi,
            body,
            "{\"uint32_command\":\"0x9248\", \"uint32_service_type\":\"4\"}");

        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.TryAddWithoutValidation("DNT", "1");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        request.Headers.TryAddWithoutValidation(
            "sec-ch-ua",
            "\"Not)A;Brand\";v=\"8\", \"Chromium\";v=\"138\", \"Microsoft Edge\";v=\"138\"");
        request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"macOS\"");

        return request;
    }

    private static string? ExtractFilesetId(string html)
    {
        var match = FilesetIdPattern.Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ExtractFileName(string html)
    {
        var match = TitlePattern.Match(html);
        if (!match.Success) return null;

        var title = WebUtility.HtmlDecode(match.Groups[1].Value);
        var separator = title.IndexOf('｜');

        return separator >= 0 ? title[..separator] : title;
    }

    /// <summary>旧页面把 file_uuid 藏在一个下载状态字段后面，按原位置截取。</summary>
    private static string? ExtractLegacyUuid(string html)
    {
        const string keyword = "\"download_limit_status\"";
        const string marker = "},\"";

        var start = html.IndexOf(keyword, StringComparison.Ordinal);
        if (start < 0) return null;

        var markerIndex = html.IndexOf(marker, start, StringComparison.Ordinal);
        if (markerIndex < 0) return null;

        var valueStart = markerIndex + marker.Length;
        var valueEnd = html.IndexOf('"', valueStart);
        if (valueEnd < 0) return null;

        return html[valueStart..valueEnd];
    }
}
