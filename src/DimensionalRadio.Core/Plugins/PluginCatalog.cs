using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Plugins;

/// <summary>插件清单里的一条。字段都在清单里，客户端不做二次补全。</summary>
public sealed record PluginEntry(
    string Id,
    string Name,
    string Description,
    string Author,
    string Version,
    string Kind,
    string Homepage,
    string? DownloadUrl = null,
    string? Md5 = null,
    string? Sha256 = null,
    string? File = null,
    string? FileMd5 = null,
    string? FileSha256 = null,
    IReadOnlyList<PluginDependency>? Deps = null,
    string? Notes = null,
    string? InstallTo = null,
    string? License = null,
    bool Recommended = false,
    string? TermsOfUse = null,
    string? PrivacyPolicy = null)
{
    /// <summary>清单里是否声明了使用协议或隐私政策（安装前需要用户阅读并同意）。</summary>
    public bool HasLegalNotice =>
        !string.IsNullOrWhiteSpace(TermsOfUse) || !string.IsNullOrWhiteSpace(PrivacyPolicy);
    /// <summary>
    /// 给界面显示的类型名。工具、运行时、扩展在用户眼里是一回事，都归"扩展功能"，
    /// 别再拆出一堆没人看得懂的分类。
    /// </summary>
    public string KindText => Kind switch
    {
        "wallpaper" => "壁纸源",
        "work" => "作品源",
        "lyrics" => "歌词源",
        "theme" => "样式包",
        _ => "扩展功能"
    };

    /// <summary>工具和运行时都不是插件 DLL：装到独立目录、不参与加载。</summary>
    public bool IsTool => Kind is "tool" or "runtime";

    /// <summary>
    /// 工具 / 运行时落到哪个目录。installTo 是相对数据根的子路径，
    /// 不写就按 id 建一个目录，省得清单里每条都重复。
    /// </summary>
    public string ToolDirectory => Path.Combine(AppPaths.Root, AppPaths.SanitizeName(InstallTo ?? Id, Id));

    /// <summary>有下载地址才能装；只给了主页的只能去主页看。</summary>
    public bool CanDownload => !string.IsNullOrWhiteSpace(DownloadUrl);

    /// <summary>插件 DLL 的文件名。本地加载时按这个名字去仓库登记里对 SHA-256。</summary>
    public bool HasFile => !string.IsNullOrWhiteSpace(File) && !string.IsNullOrWhiteSpace(FileSha256);
}

/// <summary>插件清单从哪儿拉。国内直连 GitHub 经常不通，让用户自己挑一条能走的路。</summary>
public enum PluginMirror
{
    /// <summary>GitHub 原始地址。</summary>
    GitHub,

    /// <summary>jsDelivr 公共 CDN。快，但 @main 有较长的缓存。</summary>
    JsDelivr,

    /// <summary>gh-proxy 反向代理。不缓存，改完清单基本立刻可见。</summary>
    GhProxy,

    /// <summary>jsdMirror 国内镜像（兼容 jsDelivr 路径规则）。</summary>
    JsdMirror,

    /// <summary>Bili33 CDN（/gh/owner/repo@ref/path 代理 GitHub Raw）。</summary>
    Bili33
}

/// <summary>单条插件仓库线路的连通性与延迟测速结果。</summary>
public sealed record MirrorProbeResult(PluginMirror Mirror, bool Reachable, int LatencyMs);

/// <summary>插件附带的一个依赖文件。和插件本体一样要登记 SHA-256，否则照样拒绝加载。</summary>
public sealed record PluginDependency(string File, string Md5, string? Sha256 = null);

/// <summary>读插件仓库失败。消息直接显示给用户，要带上具体的 HTTP 状态码。</summary>
public sealed class PluginFeedException(string message) : Exception(message);

/// <summary>一份验过维护者签名的清单：原文 + 分离的签名文件内容。</summary>
public sealed record SignedManifest(string Manifest, string Signature);

/// <summary>
/// 从 GitHub 仓库拉插件清单。
///
/// 只读清单和它的签名，不下载、不加载任何可执行文件 —— 插件装不装、怎么装是用户和插件作者的事，
/// 客户端不承担加载别人代码的风险。清单地址写死在这里，换仓库改这一行。
/// 清单必须带维护者签名（plugins.json.sig）才认，所以仓库地址可以和密钥分开看：
/// 地址管从哪拿，公钥管谁写的算数。
/// </summary>
public sealed class PluginCatalog
{
    public const string Repository = "DimensionalRadio/DimensionalRadio-Plugins";
    private const string IndexPath = "plugins.json";
    private const string Branch = "main";
    private const string UserAgent = "DimensionalRadio/0.2";

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly PluginMirror _mirror;

    public PluginCatalog(PluginMirror mirror) => _mirror = mirror;

    /// <summary>全部可选仓库线路（顺序同时用于设置页、引导页和测速）。</summary>
    public static IReadOnlyList<PluginMirror> AllMirrors { get; } =
    [
        PluginMirror.GitHub,
        PluginMirror.JsDelivr,
        PluginMirror.JsdMirror,
        PluginMirror.Bili33,
        PluginMirror.GhProxy
    ];

    /// <summary>线路统一展示名称。</summary>
    public static string GetDisplayName(PluginMirror mirror) => mirror switch
    {
        PluginMirror.JsDelivr => "jsDelivr 加速",
        PluginMirror.JsdMirror => "jsdMirror 镜像",
        PluginMirror.Bili33 => "Bili33 CDN",
        PluginMirror.GhProxy => "gh-proxy 镜像",
        _ => "GitHub 直连"
    };

    /// <summary>按选定线路拼任意 GitHub 仓库文件的 Raw 下载地址。</summary>
    public static string BuildRawUrl(PluginMirror mirror, string repository, string branch, string path)
    {
        var cleanPath = path.TrimStart('/');
        return mirror switch
        {
            PluginMirror.JsDelivr => $"https://cdn.jsdelivr.net/gh/{repository}@{branch}/{cleanPath}",
            PluginMirror.JsdMirror => $"https://cdn.jsdmirror.com/gh/{repository}@{branch}/{cleanPath}",
            PluginMirror.Bili33 => $"https://cdn.bili33.top/gh/{repository}@{branch}/{cleanPath}",
            PluginMirror.GhProxy => $"https://gh-proxy.com/https://raw.githubusercontent.com/{repository}/{branch}/{cleanPath}",
            _ => $"https://raw.githubusercontent.com/{repository}/{branch}/{cleanPath}"
        };
    }

    /// <summary>按首选镜像把 GitHub Raw 或 Release 地址展开成可回退的候选下载链接。</summary>
    public static IReadOnlyList<string> BuildMirrorCandidateUrls(string url, PluginMirror preferredMirror)
    {
        var trimmed = url?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return string.IsNullOrEmpty(trimmed) ? [] : [trimmed];

        if (string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', 4, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 4)
            {
                var repo = $"{segments[0]}/{segments[1]}";
                var branch = segments[2];
                var path = segments[3];
                return new[]
                    {
                        preferredMirror,
                        PluginMirror.JsDelivr,
                        PluginMirror.JsdMirror,
                        PluginMirror.Bili33,
                        PluginMirror.GhProxy,
                        PluginMirror.GitHub
                    }
                    .Distinct()
                    .Select(mirror => BuildRawUrl(mirror, repo, branch, path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            var proxied = $"https://gh-proxy.com/{trimmed}";
            return preferredMirror == PluginMirror.GitHub
                ? [trimmed, proxied]
                : [proxied, trimmed];
        }

        return [trimmed];
    }

    /// <summary>按选定的镜像拼插件清单地址。</summary>
    public static string BuildUrl(PluginMirror mirror) => BuildRawUrl(mirror, Repository, Branch, IndexPath);

    /// <summary>
    /// 拉一份随时可能变的仓库文件，尽量不让 CDN 缓存遮住最新内容。
    /// 只走 GitHub Raw 和 gh-proxy 两条不落长缓存的线路，并加时间戳与 no-cache 头；
    /// 两条都不通时返回 null，由调用方决定是重试还是按空策略处理。
    /// </summary>
    public static async Task<string?> FetchUncachedRawAsync(
        string repository,
        string branch,
        string path,
        string userAgent = "DimensionalRadio/1.0",
        CancellationToken cancellationToken = default)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return await FetchFromRawChannelAsync(repository, branch, path, viaGhProxy: false, stamp, userAgent, cancellationToken)
            ?? await FetchFromRawChannelAsync(repository, branch, path, viaGhProxy: true, stamp, userAgent, cancellationToken);
    }

    /// <summary>走一条不缓存通道：GitHub Raw 直连，或者经 gh-proxy 转发。拉不到返回 null。</summary>
    private static async Task<string?> FetchFromRawChannelAsync(
        string repository,
        string branch,
        string path,
        bool viaGhProxy,
        long stamp,
        string userAgent,
        CancellationToken cancellationToken)
    {
        var raw = $"{BuildRawUrl(PluginMirror.GitHub, repository, branch, path.TrimStart('/'))}?v={stamp}";
        var url = viaGhProxy ? $"https://gh-proxy.com/{raw}" : raw;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(userAgent);
            request.Headers.CacheControl = new CacheControlHeaderValue
            {
                NoCache = true,
                NoStore = true,
                MaxAge = TimeSpan.Zero
            };
            request.Headers.Pragma.ParseAdd("no-cache");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;

            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 这条通道不通就返回 null，由调用方换下一条。
            return null;
        }
    }

    /// <summary>
    /// 并发探测全部仓库线路的真实 HTTPS 连通性与响应延迟（走系统代理，比 ICMP ping 更贴近实际下载）。
    /// </summary>
    public static async Task<IReadOnlyList<MirrorProbeResult>> ProbeAllMirrorsAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var limit = timeout ?? TimeSpan.FromMilliseconds(3500);
        var tasks = AllMirrors.Select(m => ProbeMirrorAsync(m, limit, cancellationToken)).ToArray();
        return await Task.WhenAll(tasks);
    }

    private static async Task<MirrorProbeResult> ProbeMirrorAsync(
        PluginMirror mirror,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        var url = BuildUrl(mirror);
        var sw = Stopwatch.StartNew();

        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResp = await Http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (headResp.IsSuccessStatusCode)
            {
                sw.Stop();
                return new MirrorProbeResult(mirror, true, Math.Max(1, (int)sw.ElapsedMilliseconds));
            }

            if (headResp.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                sw.Restart();
                using var getReq = new HttpRequestMessage(HttpMethod.Get, url);
                using var getResp = await Http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                if (getResp.IsSuccessStatusCode)
                {
                    sw.Stop();
                    return new MirrorProbeResult(mirror, true, Math.Max(1, (int)sw.ElapsedMilliseconds));
                }
            }
        }
        catch
        {
            // 超时或断连统一视为不可达，不抛异常打断其他线路测速。
        }

        return new MirrorProbeResult(mirror, false, int.MaxValue);
    }

    /// <summary>
    /// 拉插件清单，验过维护者签名才交出去。
    ///
    /// 清单和签名成对取、成对验。按「用户选的线路 → 其它镜像 → GitHub 不缓存直连」的顺序试，
    /// 哪条先凑齐一对且验签通过就用哪条：某条镜像没同步齐或者挂了一阵，不该把整个插件中心拖垮。
    /// 全都不行才拒绝。
    /// </summary>
    public async Task<IReadOnlyList<PluginEntry>> FetchAsync(CancellationToken cancellationToken = default)
    {
        var signed = await FetchSignedAsync(cancellationToken);

        // 验过签名的清单顺手存成本地信任表，下次启动不联网也按它校验插件。
        PluginIndexCache.Save(signed);
        return ParseIndex(signed.Manifest);
    }

    private async Task<SignedManifest> FetchSignedAsync(CancellationToken cancellationToken)
    {
        foreach (var mirror in FetchOrder())
        {
            var signed = await TryFetchFromMirrorAsync(mirror, cancellationToken);
            if (signed is not null) return signed;
        }

        // 镜像线路全拉不到或者还没同步齐，回 GitHub Raw 和 gh-proxy 两条不缓存通道逐条试。
        // 每条通道都成对取清单和签名，验过了才用 —— 缓存里存着旧签名时，换另一条就能拿到新的。
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var fetched = false;

        foreach (var viaGhProxy in new[] { false, true })
        {
            var freshJson = await FetchFromRawChannelAsync(Repository, Branch, IndexPath, viaGhProxy, stamp, UserAgent, cancellationToken);
            var freshSignature = await FetchFromRawChannelAsync(Repository, Branch, PluginManifestSignature.FileName, viaGhProxy, stamp, UserAgent, cancellationToken);
            if (freshJson is null || freshSignature is null) continue;

            fetched = true;
            if (PluginManifestSignature.Verify(freshJson, freshSignature)) return new SignedManifest(freshJson, freshSignature);
        }

        throw new PluginFeedException(fetched ? "插件清单签名校验失败，已拒绝使用" : "连不上插件仓库");
    }

    /// <summary>用户选的线路打头，其余镜像跟上，全是列表页用的那套镜像地址。</summary>
    private IEnumerable<PluginMirror> FetchOrder()
    {
        yield return _mirror;

        foreach (var mirror in AllMirrors)
        {
            if (mirror != _mirror) yield return mirror;
        }
    }

    private static async Task<SignedManifest?> TryFetchFromMirrorAsync(PluginMirror mirror, CancellationToken cancellationToken)
    {
        // 一条线路超过几秒没动静就当它不通，换下一条。镜像多，别让一个挂掉的拖住整个列表页。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));

        try
        {
            // 清单和签名一起发出去，省一半等待时间。
            var manifestTask = GetTextAsync(BuildUrl(mirror), timeout.Token);
            var signatureTask = GetTextAsync(
                BuildRawUrl(mirror, Repository, Branch, PluginManifestSignature.FileName), timeout.Token);
            await Task.WhenAll(manifestTask, signatureTask);

            var json = manifestTask.Result;
            var signature = signatureTask.Result;
            if (PluginManifestSignature.Verify(json, signature)) return new SignedManifest(json, signature);

            RadioLog.Warn($"{GetDisplayName(mirror)}的清单签名对不上，换下一条线路");
        }
        catch (PluginFeedException exception)
        {
            RadioLog.Warn($"从{GetDisplayName(mirror)}拉取清单失败：{exception.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            RadioLog.Warn($"{GetDisplayName(mirror)}拉取清单超时，换下一条线路");
        }

        return null;
    }

    private static async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await Http.GetAsync(url, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PluginFeedException("连接插件仓库超时");
        }
        catch (HttpRequestException exception)
        {
            throw new PluginFeedException($"连不上插件仓库：{exception.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // 用户点名要看具体的 HTTP 状态，不要含糊成"加载失败"。
                var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? string.Empty : $" {response.ReasonPhrase}";
                throw new PluginFeedException($"HTTP {(int)response.StatusCode}{reason}");
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
    }

    internal static IReadOnlyList<PluginEntry> ParseIndex(string json)
    {
        try
        {
            var index = JsonSerializer.Deserialize<PluginIndex>(json, JsonOptions);
            return index?.Plugins ?? [];
        }
        catch (JsonException)
        {
            throw new PluginFeedException("插件清单不是有效的 JSON");
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    private sealed class PluginIndex
    {
        [JsonPropertyName("plugins")] public List<PluginEntry>? Plugins { get; set; }
    }
}
